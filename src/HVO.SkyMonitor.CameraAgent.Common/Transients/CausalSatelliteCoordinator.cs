using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.Processing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Common.Transients;

/// <summary>Explicit local reassessment over immutable inputs selected by the caller.</summary>
public interface ICausalSatelliteReassessment
{
    ValueTask<string> AppendAsync(CausalSatelliteExtractionV1 input, CausalSatellitePredictionEvidence? prediction,
        MeasuredAstrometrySolutionV1? solution, AstrometricMapping? mapping, CancellationToken cancellationToken);
}

internal sealed record CausalSatelliteInputs(CausalSatellitePredictionEvidence? Prediction, MeasuredAstrometrySolutionV1? Solution,
    AstrometricMapping? Mapping, CausalSatelliteReason? Waiting = null);

internal interface ICausalSatelliteInputReader
{
    ValueTask<CausalSatelliteInputs> ReadAsync(CausalSatelliteCaptureV1 capture, CancellationToken cancellationToken);
}

internal sealed class RetainedCausalSatelliteInputReader(SqliteCaptureProcessingStore processing, SiloArtifactStorage silo,
    IOrbitalSnapshotReader snapshots, ICameraAgentRetainedAstrometryService astrometry) : ICausalSatelliteInputReader
{
    public async ValueTask<CausalSatelliteInputs> ReadAsync(CausalSatelliteCaptureV1 capture, CancellationToken cancellationToken)
    {
        var evidence = await processing.ReadCaptureProductsAsync(capture.CaptureId, CaptureSatelliteProducts.InputSchema,
            2, cancellationToken).ConfigureAwait(false);
        if (evidence.Count == 0)
            return new(null, null, null, CausalSatelliteReason.MissingSnapshot);
        if (evidence is not [{ AvailabilityState: "Available" } original])
            return new(new(new(null, null, null, null, null), null, CausalSatelliteReason.PredictionUnavailable), null, null);
        var bytes = await silo.ReadMetadataAsync(original.ArtifactId, original.OutputIdentitySha256,
            CaptureSatelliteProducts.MaximumInputBytes, original.ContentIdentitySha256, cancellationToken).ConfigureAwait(false);
        if (bytes is null)
            return new(null, null, null, CausalSatelliteReason.MissingSnapshot);
        var input = CaptureSatelliteProducts.ParseInput(bytes);
        if (CausalSatelliteCaptureV1.FromDescriptor(input.Descriptor) != capture)
            return new(new(new(ProcessingIdentity.ComputePayloadSha256(bytes), null, null, null, null), null,
                CausalSatelliteReason.CaptureMismatch), null, null);

        var manifest = CaptureSatelliteProducts.ReadSnapshotManifest(input);
        byte[]? prediction = null;
        OrbitalSnapshotReadResult? snapshot = null;
        if (input.Plan is not null && manifest is not null)
        {
            var outputs = await processing.ReadCaptureProductsAsync(capture.CaptureId, CaptureOrbitalPredictionJson.SchemaVersion,
                2, cancellationToken).ConfigureAwait(false);
            if (outputs is [{ AvailabilityState: "Available" } result] &&
                result.NodeId == original.NodeId && original.Variant == result.Variant + "-inputs")
            {
                prediction = await silo.ReadMetadataAsync(result.ArtifactId, result.OutputIdentitySha256,
                    CaptureOrbitalPredictionJson.MaximumOutputBytes, result.ContentIdentitySha256, cancellationToken).ConfigureAwait(false);
                if (prediction is null)
                    return new(null, null, null, CausalSatelliteReason.PredictionUnavailable);
                if (input.SnapshotRecords is null)
                    snapshot = await snapshots.ReadExactAsync(manifest.ManifestSha256, cancellationToken).ConfigureAwait(false);
            }
            else if (outputs.Count == 0)
                return new(null, null, null, CausalSatelliteReason.PredictionUnavailable);
        }

        var predictionBytes = prediction is null ? (ReadOnlyMemory<byte>?)null : new ReadOnlyMemory<byte>(prediction);
        var pinned = CausalSatellitePredictionEvidence.Read(bytes, predictionBytes, snapshot);
        if (pinned.Product is null)
            return new(pinned, null, null);
        if (pinned.Product.Input.Availability.Mode != CaptureOrbitalAssessmentMode.OriginalAvailability)
            return new(pinned, null, null, CausalSatelliteReason.PredictionUnavailable);
        var measured = await astrometry.GetAsync(capture.CaptureId, cancellationToken).ConfigureAwait(false);
        return measured.Solution is null
            ? new(pinned, null, null, CausalSatelliteReason.MissingMeasuredGeometry)
            : new(pinned, measured.Solution, measured.Mapping);
    }
}

internal sealed partial class CausalSatelliteCoordinator(CausalSatelliteJournal journal, ICausalSatelliteInputReader inputs,
    IOptions<CameraAgentHostOptions> hostOptions, TimeProvider clock, ILogger<CausalSatelliteCoordinator> logger)
    : BackgroundService, ICausalSatelliteReassessment
{
    internal static readonly TimeSpan WorkLifetime = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan ExecutionLimit = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly Meter Meter = new("HVO.CameraAgent.CausalSatellite");
    private static readonly Counter<long> Work = Meter.CreateCounter<long>("causal_satellite.work");
    private static readonly Counter<long> Candidates = Meter.CreateCounter<long>("causal_satellite.candidates");
    private static readonly Counter<long> Revisions = Meter.CreateCounter<long>("causal_satellite.revisions");
    private static readonly Histogram<double> Latency = Meter.CreateHistogram<double>("causal_satellite.latency", "ms");
    private static readonly Histogram<int> Confidence = Meter.CreateHistogram<int>("causal_satellite.compatibility", "1");
    private readonly SemaphoreSlim execution = new(1);
    internal bool IsEnabled => hostOptions.Value.TransientDetection.CausalSatelliteAssociationEnabled &&
        hostOptions.Value.TransientDetection.Mode == TransientOperatingMode.Edge;

    internal async ValueTask AdmitAsync(CausalSatelliteExtractionV1 input, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        try
        {
            var (state, inserted) = await journal.AdmitAsync(input, now, now + WorkLifetime, cancellationToken).ConfigureAwait(false);
            if (inserted && state == CausalSatelliteWorkState.Dropped)
                Work.Add(1, new KeyValuePair<string, object?>("outcome", "queue-full"));
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            Work.Add(1, new KeyValuePair<string, object?>("outcome", "admission-failed"));
            Failed(logger, error);
        }
    }

    public override void Dispose()
    {
        base.Dispose();
        execution.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!IsEnabled) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await ProcessNextAsync(stoppingToken).ConfigureAwait(false)) continue;
            }
            catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
            {
                Work.Add(1, new KeyValuePair<string, object?>("outcome", "journal-failed"));
                Failed(logger, error);
            }
            await Task.Delay(PollInterval, clock, stoppingToken).ConfigureAwait(false);
        }
    }

    internal async ValueTask<bool> ProcessNextAsync(CancellationToken cancellationToken)
    {
        var job = await journal.ReadNextAsync(clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        if (job is null || !await execution.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return false;
        var started = Stopwatch.GetTimestamp();
        try
        {
            var remaining = job.ExpiresUtc - clock.GetUtcNow();
            var resolved = new CausalSatelliteInputs(null, null, null);
            if (remaining <= TimeSpan.Zero)
            {
                var reason = job.Waiting ?? CausalSatelliteReason.Deadline;
                var unavailable = job.WaitingPin is { } pin ? new CausalSatellitePredictionEvidence(pin, null, reason) : null;
                var expired = CausalSatelliteAssociation.Assess(job.Input, unavailable, null, null, reason, cancellationToken);
                await CompleteAsync(expired, started, cancellationToken).ConfigureAwait(false);
                return true;
            }
            using var timer = new CancellationTokenSource(remaining < ExecutionLimit ? remaining : ExecutionLimit, clock);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(timer.Token, cancellationToken);
            CausalSatelliteAssessmentV1 result;
            try
            {
                resolved = await inputs.ReadAsync(job.Input.Capture, budget.Token).ConfigureAwait(false);
                budget.Token.ThrowIfCancellationRequested();
                if (resolved.Waiting is { } waiting)
                {
                    await journal.DeferAsync(job, clock.GetUtcNow() + PollInterval, waiting, resolved.Prediction?.Pin, cancellationToken).ConfigureAwait(false);
                    return false;
                }
                result = CausalSatelliteAssociation.Assess(job.Input, resolved.Prediction, resolved.Solution,
                    resolved.Mapping, budget.Token);
                budget.Token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (timer.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                result = CausalSatelliteAssociation.Assess(job.Input, resolved.Prediction, resolved.Solution, resolved.Mapping,
                    CausalSatelliteReason.Deadline, cancellationToken);
            }
            catch (Exception error) when (error is ArgumentException or InvalidDataException or JsonException)
            {
                Failed(logger, error);
                result = CausalSatelliteAssociation.Assess(job.Input, null, null, null,
                    CausalSatelliteReason.PredictionUnavailable, cancellationToken);
            }
            await CompleteAsync(result, started, cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally { execution.Release(); }
    }

    public async ValueTask<string> AppendAsync(CausalSatelliteExtractionV1 input, CausalSatellitePredictionEvidence? prediction,
        MeasuredAstrometrySolutionV1? solution, AstrometricMapping? mapping, CancellationToken cancellationToken)
    {
        if (!await execution.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("Causal satellite reassessment is at capacity.");
        try
        {
            using var timer = new CancellationTokenSource(ExecutionLimit, clock);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(timer.Token, cancellationToken);
            var assessment = CausalSatelliteAssociation.Assess(input, prediction, solution, mapping, budget.Token);
            budget.Token.ThrowIfCancellationRequested();
            var id = await journal.AppendAssessmentAsync(assessment, budget.Token).ConfigureAwait(false);
            Revisions.Add(1);
            return id;
        }
        finally { execution.Release(); }
    }

    private async ValueTask CompleteAsync(CausalSatelliteAssessmentV1 result, long started, CancellationToken cancellationToken)
    {
        if (await journal.CompleteAsync(result, cancellationToken).ConfigureAwait(false) is null) return;
        Work.Add(1, new KeyValuePair<string, object?>("outcome", result.Reason.ToString()));
        Latency.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        foreach (var candidate in result.Candidates)
        {
            Candidates.Add(1, new KeyValuePair<string, object?>("disposition", candidate.Disposition.ToString()));
            if (candidate.Alternatives.Count > 0)
                Confidence.Record(candidate.Alternatives[0].ScoreMillionths);
        }
    }

    [LoggerMessage(EventId = 5751, Level = LogLevel.Warning, Message = "Causal satellite evidence work failed.")]
    private static partial void Failed(ILogger logger, Exception exception);
}
