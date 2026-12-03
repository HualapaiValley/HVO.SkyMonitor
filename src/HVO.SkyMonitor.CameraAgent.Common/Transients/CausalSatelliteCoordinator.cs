using System.Diagnostics;
using System.Diagnostics.Metrics;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.LocalFiles;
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

internal sealed record CausalSatelliteRetainedEvidence(DurableCaptureProduct Original, CaptureSatelliteInputV1 Input,
    CaptureOrbitalPredictionPlanV1? Plan, string Sha256);

internal sealed class CausalSatelliteInputCache
{
    internal CausalSatelliteRetainedEvidence? Evidence { get; set; }
}

internal interface ICausalSatelliteInputReader
{
    ValueTask<CausalSatelliteInputs> ReadAsync(CausalSatelliteCaptureV1 capture, CancellationToken cancellationToken,
        CausalSatellitePredictionPinV1? waitingPin = null, CausalSatelliteInputCache? cache = null);
}

internal sealed class RetainedCausalSatelliteInputReader(SqliteCaptureProcessingStore processing, SiloArtifactStorage silo,
    IOrbitalSnapshotReader snapshots, ICameraAgentRetainedAstrometryService astrometry) : ICausalSatelliteInputReader
{
    public async ValueTask<CausalSatelliteInputs> ReadAsync(CausalSatelliteCaptureV1 capture, CancellationToken cancellationToken,
        CausalSatellitePredictionPinV1? waitingPin = null, CausalSatelliteInputCache? cache = null)
    {
        var measured = await astrometry.GetAsync(capture.CaptureId, cancellationToken).ConfigureAwait(false);
        var astrometryTerminal = measured.Availability == "CadenceSkipped" || measured.Reason is
            CameraAgentRetainedAstrometryService.InvalidEvidence or CameraAgentRetainedAstrometryService.AmbiguousEvidence or "astrometry.inputs-unavailable";
        if (measured.Solution is null && waitingPin is { PredictionSha256: not null })
            return WithoutAstrometry(waitingPin);

        if (cache?.Evidence is not { } retained)
        {
            var products = await processing.ReadCaptureProductsAsync(capture.CaptureId, CaptureSatelliteProducts.InputSchema,
                2, cancellationToken, includeReassessments: false).ConfigureAwait(false);
            if (products.Count == 0)
                return astrometryTerminal ? WithoutAstrometry(waitingPin) : new(null, null, null, CausalSatelliteReason.MissingSnapshot);
            if (products is not [{ AvailabilityState: "Available" } product])
                return new(new(new(null, null, null, null, null), null, CausalSatelliteReason.PredictionUnavailable), null, null);
            var bytes = await silo.ReadMetadataAsync(product.ArtifactId, product.OutputIdentitySha256,
                CaptureSatelliteProducts.MaximumInputBytes, product.ContentIdentitySha256, cancellationToken).ConfigureAwait(false);
            if (bytes is null)
                return astrometryTerminal ? WithoutAstrometry(waitingPin) : new(null, null, null, CausalSatelliteReason.MissingSnapshot);
            var (parsedInput, parsedPlan) = CaptureSatelliteProducts.ReadInputHeader(bytes);
            var hash = ProcessingIdentity.ComputePayloadSha256(bytes);
            if (CausalSatelliteCaptureV1.FromDescriptor(parsedInput.Descriptor) != capture)
                return new(new(new(hash, null, null, null, null), null, CausalSatelliteReason.CaptureMismatch), null, null);

            retained = new(product, parsedInput, parsedPlan, hash);
            if (cache is not null) cache.Evidence = retained;
        }
        var (original, input, plan, evidenceSha256) = retained;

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
        if (snapshot?.UnavailableReason == OrbitalSnapshotUnavailableReason.StorageUnavailable)
            return new(unavailable, null, null, CausalSatelliteReason.Deadline);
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
    private const int PersistentJournalFailures = 3;
    private const int MaximumJournalBackoffExponent = 4;
    private const string MeterName = "HVO.SkyMonitor.CameraAgent.CausalSatellite";
    private static readonly Meter Meter = new(MeterName);
    private static readonly Counter<long> Work = Meter.CreateCounter<long>("causal_satellite.work");
    private static readonly Counter<long> Candidates = Meter.CreateCounter<long>("causal_satellite.candidates");
    private static readonly Counter<long> Revisions = Meter.CreateCounter<long>("causal_satellite.revisions");
    private static readonly Histogram<double> Latency = Meter.CreateHistogram<double>("causal_satellite.latency", "ms");
    private static readonly Histogram<int> Confidence = Meter.CreateHistogram<int>("causal_satellite.compatibility", "1");
    private readonly SemaphoreSlim polling = new(1);
    private readonly SemaphoreSlim execution = new(1);
    private readonly Dictionary<(Guid CaptureId, string Extraction, DateTimeOffset ExpiresUtc), CausalSatelliteInputCache> waitingInputs = [];
    internal bool IsEnabled => hostOptions.Value.TransientDetection.CausalSatelliteAssociationEnabled &&
        hostOptions.Value.TransientDetection.Mode == TransientOperatingMode.Edge;

    internal async ValueTask<bool> AdmitAsync(CausalSatelliteExtractionV1 input, CancellationToken cancellationToken,
        DateTimeOffset? expiresUtc = null)
    {
        var now = clock.GetUtcNow();
        try
        {
            var (state, inserted) = await journal.AdmitAsync(input, now, expiresUtc ?? now + WorkLifetime, cancellationToken).ConfigureAwait(false);
            if (inserted && state == CausalSatelliteWorkState.Dropped)
                Work.Add(1, new KeyValuePair<string, object?>("outcome", "queue-full"));
            return true;
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            Work.Add(1, new KeyValuePair<string, object?>("outcome", "admission-failed"));
            Failed(logger, error);
            return false;
        }
    }

    public override void Dispose()
    {
        base.Dispose();
        polling.Dispose();
        execution.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!IsEnabled) return;
        using var healthMeter = new Meter(MeterName);
        var consecutiveFailures = 0;
        healthMeter.CreateObservableGauge("causal_satellite.journal.degraded",
            () => Volatile.Read(ref consecutiveFailures) >= PersistentJournalFailures ? 1 : 0,
            description: "Whether the causal satellite journal has failed three consecutive worker attempts.");
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var delay = PollInterval;
                try
                {
                    var processed = await ProcessNextAsync(stoppingToken).ConfigureAwait(false);
                    if (consecutiveFailures != 0)
                    {
                        Volatile.Write(ref consecutiveFailures, 0);
                        JournalRecovered(logger);
                    }
                    if (processed) continue;
                }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                {
                    RetryAfterForeignCancellation(logger);
                }
                catch (Exception error) when (!stoppingToken.IsCancellationRequested)
                {
                    var failures = Math.Min(consecutiveFailures + 1, MaximumJournalBackoffExponent);
                    Volatile.Write(ref consecutiveFailures, failures);
                    delay *= 1 << failures;
                    Work.Add(1, new KeyValuePair<string, object?>("outcome", "journal-failed"));
                    if (failures == 1) Failed(logger, error);
                    if (failures == PersistentJournalFailures) JournalDegraded(logger, error);
                }
                await Task.Delay(delay, clock, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    internal async ValueTask<bool> ProcessNextAsync(CancellationToken cancellationToken)
    {
        if (!await polling.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return false;
        try
        {
            var now = clock.GetUtcNow();
            foreach (var (key, _) in waitingInputs)
                if (key.ExpiresUtc <= now) waitingInputs.Remove(key);

            var job = await journal.ReadNextAsync(now, cancellationToken, logger).ConfigureAwait(false);
            if (job is null || !await execution.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return false;
            try { return await ProcessAsync(job, cancellationToken).ConfigureAwait(false); }
            finally { execution.Release(); }
        }
        finally { polling.Release(); }
    }

    private async ValueTask<bool> ProcessAsync(CausalSatelliteJob job, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var cacheKey = (job.Input.Capture.CaptureId, job.Input.Extraction.ExtractionIdentitySha256, job.ExpiresUtc);
        waitingInputs.Remove(cacheKey, out var cache);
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
            cache ??= new();
            CausalSatelliteInputs? resolved = null;
            CausalSatelliteAssessmentV1? result = null;
            try
            {
                resolved = await inputs.ReadAsync(job.Input.Capture, budget.Token, job.WaitingPin, cache).ConfigureAwait(false);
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
                    if (cache.Evidence is not null) waitingInputs[cacheKey] = cache;
                    await journal.DeferAsync(job, now + PollInterval, waiting, pin, cancellationToken).ConfigureAwait(false);
                    return false;
                }
                result = AssessUnavailable(job, pin, waiting, cancellationToken);
            }
            await CompleteAsync(result, started, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception error) when (error is not (OperationCanceledException or SqliteException or IOException or UnauthorizedAccessException) &&
            !cancellationToken.IsCancellationRequested)
        {
            waitingInputs.Remove(cacheKey);
            Failed(logger, error);
            await journal.FailAsync(job, cancellationToken).ConfigureAwait(false);
            Work.Add(1, new KeyValuePair<string, object?>("outcome", "work-failed"));
            return true;
        }
    }

    private static bool IsStorageFailure(Exception error) => error is SqliteException or UnauthorizedAccessException or
        IOException and not (FileNotFoundException or DirectoryNotFoundException or EndOfStreamException or
            FileSystemFaultException { Kind: FileSystemFaultKind.NotFound or FileSystemFaultKind.Containment });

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

    [LoggerMessage(EventId = 5754, Level = LogLevel.Error, Message = "The causal satellite journal is degraded after repeated failures.")]
    private static partial void JournalDegraded(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 5755, Level = LogLevel.Information, Message = "The causal satellite journal recovered.")]
    private static partial void JournalRecovered(ILogger logger);

    [LoggerMessage(EventId = 5756, Level = LogLevel.Debug, Message = "A causal satellite operation was canceled independently of worker shutdown. Retrying at the normal poll interval.")]
    private static partial void RetryAfterForeignCancellation(ILogger logger);
}
