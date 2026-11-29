using System.Diagnostics;
using System.Diagnostics.Metrics;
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
    ValueTask<CausalSatelliteInputs> ReadAsync(CausalSatelliteCaptureV1 capture, CancellationToken cancellationToken,
        CausalSatellitePredictionPinV1? waitingPin = null);
}

internal sealed class RetainedCausalSatelliteInputReader(SqliteCaptureProcessingStore processing, SiloArtifactStorage silo,
    IOrbitalSnapshotReader snapshots, ICameraAgentRetainedAstrometryService astrometry) : ICausalSatelliteInputReader
{
    public async ValueTask<CausalSatelliteInputs> ReadAsync(CausalSatelliteCaptureV1 capture, CancellationToken cancellationToken,
        CausalSatellitePredictionPinV1? waitingPin = null)
    {
        var measured = await astrometry.GetAsync(capture.CaptureId, cancellationToken).ConfigureAwait(false);
        var astrometryTerminal = measured.Availability == "CadenceSkipped" || measured.Reason is
            CameraAgentRetainedAstrometryService.InvalidEvidence or CameraAgentRetainedAstrometryService.AmbiguousEvidence or "astrometry.inputs-unavailable";
        if (measured.Solution is null && waitingPin is { PredictionSha256: not null })
            return WithoutAstrometry(waitingPin);

        var evidence = await processing.ReadCaptureProductsAsync(capture.CaptureId, CaptureSatelliteProducts.InputSchema,
            2, cancellationToken).ConfigureAwait(false);
        if (evidence.Count == 0)
            return astrometryTerminal ? WithoutAstrometry(waitingPin) : new(null, null, null, CausalSatelliteReason.MissingSnapshot);
        if (evidence is not [{ AvailabilityState: "Available" } original])
            return new(new(new(null, null, null, null, null), null, CausalSatelliteReason.PredictionUnavailable), null, null);
        var bytes = await silo.ReadMetadataAsync(original.ArtifactId, original.OutputIdentitySha256,
            CaptureSatelliteProducts.MaximumInputBytes, original.ContentIdentitySha256, cancellationToken).ConfigureAwait(false);
        if (bytes is null)
            return astrometryTerminal ? WithoutAstrometry(waitingPin) : new(null, null, null, CausalSatelliteReason.MissingSnapshot);
        var (input, plan) = CaptureSatelliteProducts.ReadInputHeader(bytes);
        var evidenceSha256 = ProcessingIdentity.ComputePayloadSha256(bytes);
        if (CausalSatelliteCaptureV1.FromDescriptor(input.Descriptor) != capture)
            return new(new(new(evidenceSha256, null, null, null, null), null,
                CausalSatelliteReason.CaptureMismatch), null, null);

        if (plan is null || plan.SnapshotManifest is not { } manifest)
        {
            var snapshotId = CaptureSatelliteProducts.ReadSnapshotManifest(input)?.ManifestSha256;
            return new(new(new(evidenceSha256, null, snapshotId, plan?.Availability, plan?.Model), null,
                snapshotId is null ? CausalSatelliteReason.MissingSnapshot : CausalSatelliteReason.PredictionUnavailable), null, null);
        }

        var outputs = await processing.ReadCaptureProductsAsync(capture.CaptureId, CaptureOrbitalPredictionJson.SchemaVersion,
            2, cancellationToken).ConfigureAwait(false);
        var output = SelectPrediction(outputs, original);
        var pin = new CausalSatellitePredictionPinV1(evidenceSha256, output?.ContentIdentitySha256, manifest.ManifestSha256,
            plan.Availability, plan.Model);
        var unavailable = new CausalSatellitePredictionEvidence(pin, null, CausalSatelliteReason.PredictionUnavailable);
        if (plan.Availability.Mode != CaptureOrbitalAssessmentMode.OriginalAvailability)
            return new(unavailable, null, null);
        if (output is null)
        {
            if (outputs.Count != 0)
                return new(unavailable, null, null);
            return astrometryTerminal ? WithoutAstrometry(pin) : new(unavailable, null, null, CausalSatelliteReason.PredictionUnavailable);
        }
        if (measured.Solution is null)
            return WithoutAstrometry(pin);

        var prediction = await silo.ReadMetadataAsync(output.ArtifactId, output.OutputIdentitySha256,
            CaptureOrbitalPredictionJson.MaximumOutputBytes, output.ContentIdentitySha256, cancellationToken).ConfigureAwait(false);
        if (prediction is null)
            return new(unavailable, null, null, CausalSatelliteReason.PredictionUnavailable);
        var snapshot = input.SnapshotRecords is null
            ? await snapshots.ReadExactAsync(manifest.ManifestSha256, cancellationToken).ConfigureAwait(false) : null;
        var pinned = CausalSatellitePredictionEvidence.Read(input, evidenceSha256, prediction, snapshot);
        return new(pinned, measured.Solution, measured.Mapping);

        CausalSatelliteInputs WithoutAstrometry(CausalSatellitePredictionPinV1? pin)
        {
            const CausalSatelliteReason reason = CausalSatelliteReason.MissingMeasuredGeometry;
            return new(pin is null ? null : new(pin, null, reason), null, null, astrometryTerminal ? null : reason);
        }
    }

    private static DurableCaptureProduct? SelectPrediction(IReadOnlyList<DurableCaptureProduct> outputs, DurableCaptureProduct evidence)
    {
        if (outputs is [{ AvailabilityState: "Available" } result] &&
            result.NodeId == evidence.NodeId && evidence.Variant == result.Variant + "-inputs")
            return result;
        return null;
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
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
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
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                Work.Add(1, new KeyValuePair<string, object?>("outcome", "journal-failed"));
                Failed(logger, error);
            }
            await Task.Delay(PollInterval, clock, stoppingToken).ConfigureAwait(false);
        }
    }

    internal async ValueTask<bool> ProcessNextAsync(CancellationToken cancellationToken)
    {
        if (!await execution.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return false;
        try
        {
            var job = await journal.ReadNextAsync(clock.GetUtcNow(), cancellationToken, logger).ConfigureAwait(false);
            if (job is null) return false;
            return await ProcessAsync(job, cancellationToken).ConfigureAwait(false);
        }
        finally { execution.Release(); }
    }

    private async ValueTask<bool> ProcessAsync(CausalSatelliteJob job, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            var remaining = job.ExpiresUtc - clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                var expired = AssessUnavailable(job, job.WaitingPin, job.Waiting ?? CausalSatelliteReason.Deadline, cancellationToken);
                await CompleteAsync(expired, started, cancellationToken).ConfigureAwait(false);
                return true;
            }
            using var timer = new CancellationTokenSource(remaining < ExecutionLimit ? remaining : ExecutionLimit, clock);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(timer.Token, cancellationToken);
            CausalSatelliteInputs? resolved = null;
            CausalSatelliteAssessmentV1? result = null;
            try
            {
                resolved = await inputs.ReadAsync(job.Input.Capture, budget.Token, job.WaitingPin).ConfigureAwait(false);
                budget.Token.ThrowIfCancellationRequested();
                if (resolved.Waiting is null)
                {
                    result = CausalSatelliteAssociation.Assess(job.Input, resolved.Prediction, resolved.Solution,
                        resolved.Mapping, budget.Token);
                    budget.Token.ThrowIfCancellationRequested();
                }
            }
            catch (OperationCanceledException) when (timer.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                var prediction = resolved?.Prediction ?? UnavailablePrediction(job.WaitingPin, CausalSatelliteReason.Deadline);
                result = CausalSatelliteAssociation.Assess(job.Input, prediction, resolved?.Solution, resolved?.Mapping,
                    CausalSatelliteReason.Deadline, cancellationToken);
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested && IsStorageFailure(error))
            {
                InputStorageFailed(logger, job.Input.Capture.CaptureId, error);
            }
            catch (Exception error) when (error is not OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                Failed(logger, error);
                result = AssessUnavailable(job, resolved?.Prediction?.Pin ?? job.WaitingPin,
                    CausalSatelliteReason.PredictionUnavailable, cancellationToken);
            }
            if (result is null)
            {
                var now = clock.GetUtcNow();
                var waiting = resolved?.Waiting ?? job.Waiting ?? CausalSatelliteReason.Deadline;
                var pin = resolved?.Prediction?.Pin ?? job.WaitingPin;
                if (now < job.ExpiresUtc)
                {
                    await journal.DeferAsync(job, now + PollInterval, waiting, pin, cancellationToken).ConfigureAwait(false);
                    return false;
                }
                result = AssessUnavailable(job, pin, waiting, cancellationToken);
            }
            await CompleteAsync(result, started, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception error) when (error is not OperationCanceledException && !cancellationToken.IsCancellationRequested && !IsStorageFailure(error))
        {
            Failed(logger, error);
            await journal.FailAsync(job, cancellationToken).ConfigureAwait(false);
            Work.Add(1, new KeyValuePair<string, object?>("outcome", "work-failed"));
            return true;
        }
    }

    private static bool IsStorageFailure(Exception error) => error is SqliteException or IOException or UnauthorizedAccessException;

    private static CausalSatelliteAssessmentV1 AssessUnavailable(CausalSatelliteJob job, CausalSatellitePredictionPinV1? pin,
        CausalSatelliteReason reason, CancellationToken cancellationToken) =>
        CausalSatelliteAssociation.Assess(job.Input, UnavailablePrediction(pin, reason), null, null, reason, cancellationToken);

    private static CausalSatellitePredictionEvidence? UnavailablePrediction(CausalSatellitePredictionPinV1? pin, CausalSatelliteReason reason) =>
        pin is null ? null : new(pin, null, reason);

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
            var (id, inserted) = await journal.AppendAssessmentAsync(assessment, budget.Token).ConfigureAwait(false);
            if (inserted) Revisions.Add(1);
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
            if (candidate.Disposition is CausalSatelliteDisposition.LikelySatellite or CausalSatelliteDisposition.Ambiguous &&
                candidate.Alternatives.Count > 0)
                Confidence.Record(candidate.Alternatives[0].ScoreMillionths);
        }
    }

    [LoggerMessage(EventId = 5751, Level = LogLevel.Warning, Message = "Causal satellite evidence work failed.")]
    private static partial void Failed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 5752, Level = LogLevel.Warning, Message = "Causal satellite input storage failed for capture {CaptureId}.")]
    private static partial void InputStorageFailed(ILogger logger, Guid captureId, Exception exception);
}
