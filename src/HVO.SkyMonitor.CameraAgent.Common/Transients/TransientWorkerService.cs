using System.Diagnostics;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Scheduling;
using HVO.SkyMonitor.Processing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Common.Transients;

internal sealed record TransientAssociationDecision(Guid? ExistingEventId, bool Ambiguous);

internal sealed class TransientWorkerService(
    IRawCaptureIngress rawIngress,
    ICameraAgentConfigurationAccessor configurationAccessor,
    IOptions<CameraAgentHostOptions> hostOptions,
    SqliteTransientRuntimeStore store,
    ITransientCandidateJournal candidateJournal,
    TransientDetectorRuntime detector,
    TransientDetectorSourcePreparation detectorPreparation,
    TransientWorkerWakeup wakeup,
    TransientWorkerState state,
    TransientWorkerTelemetry telemetry,
    ITransientRuntimeFaultInjector faultInjector,
    TimeProvider timeProvider,
    ILogger<TransientWorkerService> logger,
    SqliteCaptureScheduleStore? scheduleStore = null,
    CausalSatelliteCoordinator? causalSatellites = null) : BackgroundService
{
    private readonly TransientDetectionOptions _options = hostOptions.Value.TransientDetection;
    private readonly SemaphoreSlim _initializeGate = new(1, 1);
    private CameraModuleConfig? _configuration;
    private long _reportedFrames;
    private long _reportedCandidates;
    private bool _storageUnavailable;

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "The hosted worker records unhealthy state and must remain available for durable recovery after an iteration failure.")]
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_options.Mode == TransientOperatingMode.Off)
        {
            state.Set(TransientWorkerAvailability.Disabled, "mode-disabled", 0, 0);
            return;
        }
        while (!stoppingToken.IsCancellationRequested)
        {
            var worked = false;
            try
            {
                await InitializeAsync(stoppingToken).ConfigureAwait(false);
                if (state.Snapshot.Availability == TransientWorkerAvailability.Starting)
                {
                    state.Set(TransientWorkerAvailability.Healthy, "ready", 0, 0);
                }
                _storageUnavailable = false;
                worked = await ProcessCandidateAsync(stoppingToken).ConfigureAwait(false);
                if (!worked && !_storageUnavailable)
                {
                    worked = await ProcessFrameAsync(stoppingToken).ConfigureAwait(false);
                }
                if (!_storageUnavailable)
                {
                    var totals = await store.ReadTotalsAsync(stoppingToken).ConfigureAwait(false);
                    telemetry.RecordBacklog(totals.Frames - _reportedFrames, "frames");
                    telemetry.RecordBacklog(totals.Candidates - _reportedCandidates, "candidates");
                    _reportedFrames = totals.Frames;
                    _reportedCandidates = totals.Candidates;
                    state.Set(
                        totals.Quarantined > 0 ? TransientWorkerAvailability.Degraded : TransientWorkerAvailability.Healthy,
                        totals.Quarantined > 0 ? "quarantined-work" : "ready",
                        totals.Frames,
                        totals.Candidates);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                state.Set(TransientWorkerAvailability.Unhealthy, "worker-failure", 0, 0);
                TransientWorkerLog.Failed(logger, exception.GetType().Name, exception);
            }
            if (!worked)
            {
                await wakeup.WaitAsync(
                    TimeSpan.FromMilliseconds(_options.WorkerPollIntervalMilliseconds),
                    stoppingToken).ConfigureAwait(false);
            }
        }
    }

    internal async ValueTask<bool> ProcessFrameAsync(CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var frame = await store.ReadNextAsync(cancellationToken).ConfigureAwait(false);
        if (frame is null)
        {
            return false;
        }
        var started = Stopwatch.GetTimestamp();
        var failureStage = "load";
        using var activity = TransientWorkerTelemetry.ActivitySource.StartActivity("transient.causal");
        try
        {
            IReadOnlyList<TransientRuntimeCandidate>? allocations = null;
            if (frame.SatelliteAdmissionPending)
            {
                allocations = await store.ReadAllocationsAsync(frame.RawCaptureRowId, cancellationToken).ConfigureAwait(false);
                if (allocations.Count > 0 && allocations[0].CausalExtraction is { } frozen)
                {
                    var target = await store.LoadWindowAsync(frame.AgentId, frame.CaptureSequence, [0], cancellationToken).ConfigureAwait(false);
                    failureStage = "candidate-persist";
                    var completed = await ResumeCausalBatchAsync(frame, target.GetValueOrDefault(0), frozen, allocations, cancellationToken)
                        .ConfigureAwait(false);
                    Record("causal", completed ? "candidate" : "admission-pending", started, activity);
                    return true;
                }
            }
            var loaded = await store.LoadWindowAsync(
                frame.AgentId, frame.CaptureSequence, [-2, -1, 0], cancellationToken).ConfigureAwait(false);
            if (!loaded.ContainsKey(0))
            {
                throw new InvalidDataException("Transient target evidence is missing.");
            }
            if (loaded.Count != 3)
            {
                var available = loaded.ContainsKey(-2) ? "N-2,N" : loaded.ContainsKey(-1) ? "N-1,N" : "N";
                var startup = frame.CaptureSequence == 1 || frame.CaptureSequence == 2 && loaded.ContainsKey(-1);
                await CompleteFrameAsync(
                    frame, startup ? "causal-context-pending" : TransientTemporalBackgroundReasonCodes.SequenceGap,
                    causalSucceeded: false, cancellationToken, available).ConfigureAwait(false);
                Record("causal", startup ? "pending-context" : "sequence-gap", started, activity);
                return true;
            }
            failureStage = "input";
            var sources = await CreateDetectorSourcesAsync(loaded, cancellationToken).ConfigureAwait(false);
            failureStage = "background";
            var background = TransientTemporalBackgroundFactory.Create(new TransientTemporalBackgroundRequest(
                TransientTemporalBackgroundKind.CausalProvisional,
                sources[0],
                [sources[-2], sources[-1]],
                [],
                TimeSpan.FromSeconds(_options.MaximumAdjacentStartIntervalSeconds)), cancellationToken);
            if (background.Status != TransientTemporalBackgroundStatus.Produced || background.Product is null)
            {
                await CompleteFrameAsync(
                    frame,
                    background.ReasonCode ?? "causal-background-failed",
                    causalSucceeded: false,
                    cancellationToken, "N-2,N-1,N")
                    .ConfigureAwait(false);
                Record("causal", background.Status.ToString(), started, activity);
                return true;
            }
            failureStage = "probe";
            var extractionOptions = TransientCandidateExtractionProfiles.EdgeCrowdedV1;
            var probe = TransientDetectorRuntime.Extract(
                frame.AgentId,
                timeProvider.GetUtcNow(),
                background.Product,
                sources,
                CreateProbeSlots(extractionOptions),
                extractionOptions,
                centered: false,
                cancellationToken);
            if (probe.Status == TransientCandidateExtractionStatus.NoCandidate)
            {
                await CompleteFrameAsync(
                    frame,
                    TransientCandidateExtractionReasonCodes.NoCandidate,
                    causalSucceeded: true,
                    cancellationToken)
                    .ConfigureAwait(false);
                Record("causal", "no-candidate", started, activity);
                return true;
            }
            if (IsBoundedSceneLimit(probe))
            {
                await CompleteFrameAsync(
                    frame,
                    probe.ReasonCode ?? "causal-extraction-limit-exceeded",
                    causalSucceeded: false,
                    cancellationToken)
                    .ConfigureAwait(false);
                Record("causal", "limit-exceeded", started, activity);
                return true;
            }
            if (probe.Status != TransientCandidateExtractionStatus.Produced)
            {
                throw new TransientWorkerExecutionException(probe.ReasonCode ?? "causal-extraction-failed", retryable: false);
            }
            failureStage = "allocation";
            allocations ??= await store.ReadAllocationsAsync(frame.RawCaptureRowId, cancellationToken).ConfigureAwait(false);
            if (allocations.Count == 0 && candidateJournal is SqliteTransientCandidateJournal sqliteJournal)
            {
                var distinctSourceBytes = loaded.Values
                    .DistinctBy(static item => item.Runtime.RawCaptureRowId)
                    .Sum(static item => item.Manifest.Descriptor.Layout.ByteLength);
                if (sqliteJournal.ExceedsConfiguredBatchLimit(probe.Candidates.Count, distinctSourceBytes))
                {
                    const string reason = SqliteTransientRuntimeStore.BatchCapacityExceeded;
                    await CompleteFrameAsync(frame, reason, causalSucceeded: false, cancellationToken).ConfigureAwait(false);
                    Record("causal", "capacity-exceeded", started, activity, reason);
                    return true;
                }
            }
            if (allocations.Count == 0)
            {
                allocations = await AllocateCandidatesAsync(frame, probe.Candidates, cancellationToken).ConfigureAwait(false);
            }
            if (allocations.Count > 0 && allocations[0].CausalExtraction is { } retained)
            {
                failureStage = "candidate-persist";
                var completed = await ResumeCausalBatchAsync(frame, loaded[0], retained, allocations, cancellationToken)
                    .ConfigureAwait(false);
                Record("causal", completed ? "candidate" : "admission-pending", started, activity);
                return true;
            }
            if (allocations.Count != probe.Candidates.Count)
            {
                throw new TransientWorkerExecutionException("transient-runtime.allocation-count-conflict", retryable: false);
            }
            var slots = CreateProbeSlots(extractionOptions);
            for (var index = 0; index < allocations.Count; index++)
            {
                slots[index] = new TransientCandidateIdentitySlot(
                    allocations[index].CandidateId,
                    allocations[index].EventId);
            }
            failureStage = "canonical";
            var canonical = TransientDetectorRuntime.Extract(
                frame.AgentId,
                allocations[0].AllocatedUtc,
                background.Product,
                sources,
                slots,
                extractionOptions,
                centered: false,
                cancellationToken);
            if (canonical.Status != TransientCandidateExtractionStatus.Produced || canonical.Descriptor is null ||
                canonical.Candidates.Count != allocations.Count)
            {
                throw new TransientWorkerExecutionException("transient-runtime.canonical-causal-conflict", retryable: false);
            }
            failureStage = "candidate-persist";
            var persisted = await PersistCausalBatchAsync(frame, loaded[0].Manifest.Descriptor, sources[0].Input.Descriptor,
                canonical.Descriptor, allocations, cancellationToken).ConfigureAwait(false);
            Record("causal", persisted ? "candidate" : "admission-pending", started, activity);
            return true;
        }
        catch (SqliteException exception) when (IsIntegrityFailure(exception))
        {
            await store.QuarantineAsync(
                frame.RawCaptureRowId, "transient-runtime.sqlite-integrity", cancellationToken).ConfigureAwait(false);
            Record("causal", "quarantined", started, activity);
            return true;
        }
        catch (SqliteException exception)
        {
            MarkStorageUnavailable(
                "causal", SqliteStorageReason(exception), started, activity);
            return false;
        }
        catch (Exception exception) when (exception is InvalidDataException or FileNotFoundException or
                                          TransientCandidateIdentityConflictException or TransientWorkerExecutionException)
        {
            var reason = exception is TransientWorkerExecutionException runtime
                ? runtime.ReasonCode ?? "transient-runtime.execution-invalid"
                : exception is FileNotFoundException
                    ? "transient-runtime.evidence-missing"
                    : $"transient-runtime.{failureStage}-invalid";
            await store.QuarantineAsync(frame.RawCaptureRowId, reason, cancellationToken).ConfigureAwait(false);
            state.Set(TransientWorkerAvailability.Degraded, reason, 0, 0);
            TransientWorkerLog.Outcome(logger, "causal", "quarantined", reason);
            Record("causal", "quarantined", started, activity);
            return true;
        }
        catch (TransientCandidateJournalCapacityException exception)
            when (exception.ExceedsConfiguredLimit || exception.CannotClearWhileWaiting)
        {
            const string reason = SqliteTransientRuntimeStore.BatchCapacityExceeded;
            await store.CompleteCausalCapacityOverflowAsync(
                frame.RawCaptureRowId, reason, frame.AgentId, cancellationToken).ConfigureAwait(false);
            Record("causal", "capacity-exceeded", started, activity, reason);
            return true;
        }
        catch (TransientCandidateJournalCapacityException)
        {
            const string reason = "transient-runtime.capacity-backpressure";
            telemetry.Record("causal", "capacity-backpressure", Stopwatch.GetElapsedTime(started));
            activity?.SetTag("transient.stage", "causal");
            activity?.SetTag("transient.outcome", "capacity-backpressure");
            activity?.SetTag("transient.reason", reason);
            activity?.SetStatus(ActivityStatusCode.Error, reason);
            TransientWorkerLog.Outcome(logger, "causal", "capacity-backpressure", reason);
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            MarkStorageUnavailable("causal", "transient-runtime.storage-io", started, activity);
            return false;
        }
    }

    private ValueTask<bool> ResumeCausalBatchAsync(TransientRuntimeFrame frame, TransientLoadedFrame? target,
        TransientCandidateExtractionDescriptorV1 frozen, IReadOnlyList<TransientRuntimeCandidate> allocations,
        CancellationToken cancellationToken)
    {
        // The receipt already measured the entire batch under its original extraction options and masks.
        if (target is null || TransientDetectorRuntime.RestoreInput(target.Manifest.Descriptor, target.Source, frozen) is not { } input)
            throw new InvalidDataException("Retained causal receipt does not bind the target detector input.");
        return PersistCausalBatchAsync(frame, target.Manifest.Descriptor, input, frozen, allocations, cancellationToken);
    }

    private async ValueTask<bool> PersistCausalBatchAsync(TransientRuntimeFrame frame, ReconstructionDescriptor raw,
        TransientDetectorInputDescriptorV1 detectorInput, TransientCandidateExtractionDescriptorV1 extraction,
        IReadOnlyList<TransientRuntimeCandidate> allocations, CancellationToken cancellationToken)
    {
        if (extraction.Background.Kind != TransientTemporalBackgroundKind.CausalProvisional || extraction.CenteredContextConverged ||
            extraction.Candidates.Count != allocations.Count)
            throw new InvalidDataException("Retained causal extraction does not match the allocated batch.");
        var sources = extraction.OrderedSources.Select(static item => item.Source).ToArray();
        var extractionPayload = TransientCandidateExtractionJson.Serialize(extraction);
        var extractionSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(extractionPayload));
        var reservations = new TransientCandidateReservation[allocations.Count];
        for (var index = 0; index < allocations.Count; index++)
        {
            var slot = allocations[index];
            var candidate = extraction.Candidates[index];
            if (slot.SlotOrdinal != index || slot.CandidateId != candidate.CandidateId || slot.EventId != candidate.EventId)
                throw new InvalidDataException("Causal candidate does not match its allocated slot.");
            reservations[index] = new TransientCandidateReservation(slot.CandidateId, slot.EventId, frame.AgentId, sources);
        }

        if (candidateJournal is SqliteTransientCandidateJournal sqliteJournal)
        {
            try
            {
                await sqliteJournal.ReserveBatchAsync(reservations, cancellationToken).ConfigureAwait(false);
            }
            catch (TransientCandidateJournalCapacityException exception)
                when ((exception.ExceedsConfiguredLimit || exception.CannotClearWhileWaiting) &&
                      exception.HasExistingBatchReservations)
            {
                await EnsureExistingPartialBatchCandidatesDrainableAsync(
                    allocations,
                    extraction,
                    extractionPayload,
                    extractionSha256,
                    cancellationToken).ConfigureAwait(false);
                throw;
            }
        }
        else
        {
            for (var index = 0; index < reservations.Length; index++)
            {
                await candidateJournal.ReserveAsync(reservations[index], cancellationToken).ConfigureAwait(false);
            }
        }

        for (var index = 0; index < allocations.Count; index++)
        {
            var slot = allocations[index];
            var candidate = extraction.Candidates[index];
            await store.PersistCausalExtractionAsync(slot.CandidateId, extractionPayload, extractionSha256, cancellationToken)
                .ConfigureAwait(false);
            await candidateJournal.PersistCandidateAsync(slot.CandidateId, slot.EventId, candidate, cancellationToken).ConfigureAwait(false);
            faultInjector.Inject(TransientRuntimeFaultPoint.AfterCandidateJournalCommit);
        }

        var reason = "causal-candidate-persisted";
        if (causalSatellites is { IsEnabled: true })
        {
            var deadline = allocations[0].AllocatedUtc + CausalSatelliteCoordinator.WorkLifetime;
            var admitted = await causalSatellites.AdmitAsync(new(CausalSatelliteCaptureV1.FromDescriptor(raw), extraction,
                detectorInput, allocations.Select(static slot => slot.ObservationId).ToArray()), cancellationToken, deadline)
                .ConfigureAwait(false);
            if (!admitted)
            {
                var now = timeProvider.GetUtcNow();
                if (now < deadline)
                {
                    var retry = now.AddMilliseconds(_options.WorkerPollIntervalMilliseconds);
                    await store.MarkRetryAsync(frame.RawCaptureRowId, SqliteTransientRuntimeStore.SatelliteAdmissionPending,
                        frame.AttemptCount + 1, retry < deadline ? retry : deadline, cancellationToken).ConfigureAwait(false);
                    return false;
                }
                reason = SqliteTransientRuntimeStore.SatelliteAdmissionUnavailable;
            }
        }
        await CompleteFrameAsync(frame, reason, causalSucceeded: true, cancellationToken).ConfigureAwait(false);
        wakeup.Signal();
        return true;
    }

    private async ValueTask EnsureExistingPartialBatchCandidatesDrainableAsync(
        IReadOnlyList<TransientRuntimeCandidate> allocations,
        TransientCandidateExtractionDescriptorV1 extraction,
        byte[] extractionPayload,
        string extractionSha256,
        CancellationToken cancellationToken)
    {
        for (var index = 0; index < allocations.Count; index++)
        {
            var slot = allocations[index];
            var existing = await candidateJournal.ReadAsync(slot.CandidateId, cancellationToken).ConfigureAwait(false);
            if (existing is null || existing.Phase == TransientCandidateWorkflowPhase.Quarantined || existing.SourceHoldReleased)
            {
                continue;
            }
            if (slot.CausalExtraction is null)
            {
                await store.PersistCausalExtractionAsync(slot.CandidateId, extractionPayload, extractionSha256, cancellationToken)
                    .ConfigureAwait(false);
            }
            if (existing.Candidate is null)
            {
                await candidateJournal.PersistCandidateAsync(
                    slot.CandidateId, slot.EventId, extraction.Candidates[index], cancellationToken).ConfigureAwait(false);
            }
        }
    }

    internal static bool IsBoundedSceneLimit(TransientCandidateExtractionOutcome outcome)
        => outcome.Status == TransientCandidateExtractionStatus.LimitExceeded &&
           (string.Equals(
                outcome.ReasonCode,
                TransientCandidateExtractionReasonCodes.CandidateLimit,
                StringComparison.Ordinal) ||
            string.Equals(outcome.Field, "options.maximumForegroundPixels", StringComparison.Ordinal));

    internal async ValueTask<bool> ProcessCandidateAsync(CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var ready = await store.ReadPendingCandidatesAsync(cancellationToken, maximumCount: 1).ConfigureAwait(false);
        if (ready.Count == 0)
        {
            return false;
        }
        var allocation = ready[0];
        try
        {
            var entry = await candidateJournal.ReadAsync(allocation.CandidateId, cancellationToken).ConfigureAwait(false);
            if (entry?.Candidate is null)
            {
                return false;
            }
            var frame = await store.ReadFrameAsync(allocation.TargetRawCaptureRowId, cancellationToken).ConfigureAwait(false);
            var deadlineExpired = timeProvider.GetUtcNow() >= entry.TimeoutUtc;
            var retainedCentered = allocation.ObservationExtraction is { CenteredContextConverged: true };
            var retainedDecision = allocation.ObservationExtraction is null ? null :
                await store.ReadObservationDecisionAsync(allocation, cancellationToken).ConfigureAwait(false);
            var reuseObservation = retainedDecision.HasValue || retainedCentered;
            var causalWindowComplete = !reuseObservation && await store.IsCausalWindowCompleteAsync(
                frame.AgentId, frame.CaptureSequence, cancellationToken).ConfigureAwait(false);
            if (!reuseObservation && !causalWindowComplete && !deadlineExpired)
            {
                return false;
            }
            var loaded = causalWindowComplete
                ? await store.LoadWindowAsync(
                    frame.AgentId, frame.CaptureSequence, [-2, -1, 0, 1, 2], cancellationToken).ConfigureAwait(false)
                : new Dictionary<int, TransientLoadedFrame>();
            var started = Stopwatch.GetTimestamp();
            using var activity = TransientWorkerTelemetry.ActivitySource.StartActivity("transient.centered");
            var observationExtraction = reuseObservation ? allocation.ObservationExtraction! : allocation.CausalExtraction!;
            var forcedState = retainedDecision switch
            {
                TransientEventState.Pending => null,
                not null => retainedDecision,
                _ => deadlineExpired && !retainedCentered ? TransientEventState.NeedsReview : null
            };
            if (causalWindowComplete && loaded.Count == 5)
            {
                var sources = await CreateDetectorSourcesAsync(loaded, cancellationToken).ConfigureAwait(false);
                // Causal evidence freezes every source mask identity. A policy/configuration
                // change must not turn an unfinished candidate into a different automatic verdict.
                var causalMasksMatch = CausalMasksMatch(observationExtraction.Background, sources);
                var knownEvents = await store.ReadKnownEventEvidenceIdsAsync(
                    frame.AgentId, frame.CaptureSequence, cancellationToken).ConfigureAwait(false);
                var background = TransientTemporalBackgroundFactory.Create(new TransientTemporalBackgroundRequest(
                    TransientTemporalBackgroundKind.CenteredFinal,
                    sources[0],
                    [sources[-2], sources[-1], sources[1], sources[2]],
                    knownEvents,
                    TimeSpan.FromSeconds(_options.MaximumAdjacentStartIntervalSeconds),
                    deadlineExpired), cancellationToken);
                if (causalMasksMatch && background.Status == TransientTemporalBackgroundStatus.Produced && background.Product is not null)
                {
                    // A live allocation predates N+2. A refinement cannot predate its last exposure.
                    var lastExposureEnd = sources[2].Input.Descriptor.Source.ObservationEndedUtc;
                    var centeredUtc = lastExposureEnd > allocation.AllocatedUtc ? lastExposureEnd : allocation.AllocatedUtc;
                    var extractionOptions = observationExtraction.Options;
                    var probe = TransientDetectorRuntime.Extract(
                        frame.AgentId,
                        centeredUtc,
                        background.Product,
                        sources,
                        CreateProbeSlots(extractionOptions),
                        extractionOptions,
                        centered: true,
                        cancellationToken);
                    if (probe.Status == TransientCandidateExtractionStatus.NoCandidate)
                    {
                        forcedState = TransientEventState.Rejected;
                    }
                    else if (probe.Status == TransientCandidateExtractionStatus.Produced)
                    {
                        var matches = probe.Candidates
                            .Select((candidate, index) => (candidate, index))
                            .Where(value => GeometryMatches(entry.Candidate, value.candidate, _options.Association))
                            .ToArray();
                        if (matches.Length == 1)
                        {
                            var slots = CreateProbeSlots(extractionOptions);
                            slots[matches[0].index] = new TransientCandidateIdentitySlot(
                                allocation.CandidateId,
                                allocation.EventId);
                            var centered = TransientDetectorRuntime.Extract(
                                frame.AgentId,
                                centeredUtc,
                                background.Product,
                                sources,
                                slots,
                                extractionOptions,
                                centered: true,
                                cancellationToken);
                            if (centered.Status == TransientCandidateExtractionStatus.Produced && centered.Descriptor is not null)
                            {
                                observationExtraction = centered.Descriptor;
                            }
                            else
                            {
                                forcedState = TransientEventState.NeedsReview;
                            }
                        }
                        else
                        {
                            forcedState = TransientEventState.NeedsReview;
                        }
                    }
                    else
                    {
                        forcedState = TransientEventState.NeedsReview;
                    }
                }
                else
                {
                    forcedState = TransientEventState.NeedsReview;
                }
            }
            if (!reuseObservation)
            {
                await store.PersistObservationExtractionAsync(
                    allocation, observationExtraction, forcedState, cancellationToken).ConfigureAwait(false);
            }
            var eventCandidates = await store.ReadEventCandidatesAsync(
                allocation.EventId, cancellationToken).ConfigureAwait(false);
            var assessmentObservations = eventCandidates
                .Where(static candidate => candidate.ObservationExtraction is not null)
                .Select((candidate, ordinal) => TransientObservationFactory.CreateAssessmentObservation(
                    new TransientObservationPromotionRequest(
                        candidate.CandidateId,
                        candidate.ObservationId,
                        ordinal,
                        candidate.ObservationExtraction!)))
                .ToArray();
            if (!assessmentObservations.Any(value =>
                    value.Observation.Extraction.OriginatingCandidateId == allocation.CandidateId))
            {
                throw new InvalidDataException("Accumulated transient event omitted the current candidate observation.");
            }
            var eventHistory = await store.ReadEventHistoryAsync(
                allocation.EventId, allocation.CandidateId, cancellationToken).ConfigureAwait(false);
            var previousEvent = eventHistory.OrderBy(static value => value.Version).LastOrDefault();
            var priorAssessments = eventCandidates
                .Where(candidate => candidate.CandidateId != allocation.CandidateId && candidate.AssessmentExecution is not null)
                .Select(static candidate => candidate.AssessmentExecution!.Assessment)
                .OrderBy(static prior => prior.CreatedUtc)
                .ToArray();
            var lastObservedUtc = assessmentObservations.Max(static value => value.Observation.Source.ObservationEndedUtc);
            var assessmentUtc = observationExtraction.Candidates.Single(c => c.CandidateId == allocation.CandidateId).CreatedUtc;
            if (assessmentUtc < lastObservedUtc)
                assessmentUtc = lastObservedUtc;
            // A causal fallback can predate the preceding frame's centered refinement.
            if (priorAssessments.LastOrDefault() is { } prior && assessmentUtc <= prior.CreatedUtc)
                assessmentUtc = prior.CreatedUtc.AddTicks(1);
            var assessment = TransientAssessmentFactory.Create(new TransientAssessmentExecutionRequest(
                allocation.EventId,
                allocation.AssessmentId,
                assessmentUtc,
                TransientAssessmentAuthority.Authoritative,
                assessmentObservations,
                TransientDetectorRuntime.AssessmentOptions,
                priorAssessments), cancellationToken);
            if (assessment.Status != TransientAssessmentExecutionStatus.Produced || assessment.Descriptor is null)
            {
                forcedState = TransientEventState.NeedsReview;
            }
            var assessmentValue = assessment.Descriptor?.Assessment
                ?? throw new InvalidDataException("Transient assessment did not produce a durable descriptor.");
            await store.PersistAssessmentExecutionAsync(
                allocation.CandidateId, assessment.Descriptor!, cancellationToken).ConfigureAwait(false);
            var eventState = forcedState ?? ResolveEventState(
                assessmentValue,
                entry.Candidate,
                allocation.AssociationAmbiguous);
            var eventObservations = assessmentObservations
                .Select(static value => value.Observation)
                .ToArray();
            var versionUtc = timeProvider.GetUtcNow();
            if (previousEvent is not null && versionUtc <= previousEvent.VersionCreatedUtc)
                versionUtc = previousEvent.VersionCreatedUtc.AddTicks(1);
            if (versionUtc < assessmentUtc)
                versionUtc = assessmentUtc;
            var eventValue = new TransientEventV1(
                TransientEventV1.CurrentSchemaVersion,
                allocation.EventId,
                allocation.EventVersionId,
                (previousEvent?.Version ?? 0) + 1,
                previousEvent?.EventVersionId,
                previousEvent?.VersionCreatedUtc,
                frame.AgentId,
                eventState,
                previousEvent?.EventCreatedUtc ?? allocation.AllocatedUtc,
                versionUtc,
                eventObservations.Min(static value => value.Source.ObservationStartedUtc),
                lastObservedUtc,
                eventObservations,
                assessment.AssessmentHistory.ToArray(),
                [],
                [],
                []);
            var receipt = new TransientFinalizationReceiptV1(
                TransientFinalizationReceiptV1.CurrentSchemaVersion,
                allocation.CandidateId,
                allocation.EventId,
                eventValue,
                new string('0', 64));
            receipt = receipt with
            {
                ReceiptIdentitySha256 = TransientCandidateDeliveryJson.ComputeFinalizationIdentitySha256(receipt)
            };
            await candidateJournal.PersistFinalizationAsync(
                allocation.CandidateId, allocation.EventId, receipt, cancellationToken).ConfigureAwait(false);
            faultInjector.Inject(TransientRuntimeFaultPoint.AfterFinalizationJournalCommit);
            await store.MarkCandidateCompletedAsync(allocation.CandidateId, cancellationToken).ConfigureAwait(false);
            Record("centered", eventState.ToString(), started, activity);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SqliteException exception) when (IsIntegrityFailure(exception))
        {
            await store.QuarantineCandidateAsync(
                allocation.CandidateId,
                allocation.EventId,
                "transient-runtime.centered-sqlite-integrity",
                cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (SqliteException exception)
        {
            MarkStorageUnavailable(
                "centered", SqliteStorageReason(exception), Stopwatch.GetTimestamp(), activity: null);
            return false;
        }
        catch (Exception exception) when (exception is InvalidDataException or FileNotFoundException or
                                          TransientCandidateIdentityConflictException or TransientWorkerExecutionException)
        {
            var reason = exception is TransientWorkerExecutionException runtime
                ? runtime.ReasonCode ?? "transient-runtime.centered-invalid"
                : exception is FileNotFoundException
                    ? "transient-runtime.centered-evidence-missing"
                    : "transient-runtime.centered-evidence-invalid";
            await store.QuarantineCandidateAsync(
                allocation.CandidateId, allocation.EventId, reason, cancellationToken).ConfigureAwait(false);
            TransientWorkerLog.Outcome(logger, "centered", "quarantined", reason);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            MarkStorageUnavailable(
                "centered", "transient-runtime.centered-storage-io", Stopwatch.GetTimestamp(), activity: null);
            return false;
        }
    }

    internal static bool CausalMasksMatch(
        TransientTemporalBackgroundDescriptorV1 causalBackground,
        IReadOnlyDictionary<int, TransientTemporalSource> sources)
        => causalBackground.Sources.All(lineage =>
            sources.Values.SingleOrDefault(source => source.Input.Descriptor.Source.EvidenceId == lineage.EvidenceId) is { } current &&
            lineage.MaskIdentitySha256s.Order(StringComparer.Ordinal).SequenceEqual(
                current.Masks.Select(static mask => mask.MaskIdentitySha256).Append(
                    TransientDetectorMask.Create(TransientDetectorMaskKind.Saturation,
                        new ProcessingAlgorithmIdentity("linear16-saturation-mask", "inclusive-threshold-v1"),
                        current.Input.SaturationMask).MaskIdentitySha256).Order(StringComparer.Ordinal),
                StringComparer.OrdinalIgnoreCase));

    private async ValueTask<IReadOnlyList<TransientRuntimeCandidate>> AllocateCandidatesAsync(
        TransientRuntimeFrame frame,
        IReadOnlyList<TransientCandidateV1> probes,
        CancellationToken cancellationToken)
    {
        var previous = _options.Mode == TransientOperatingMode.Edge && frame.CaptureSequence > 1
            ? await store.ReadAdjacentCandidatesAsync(
                frame.AgentId, frame.CaptureSequence - 1, cancellationToken).ConfigureAwait(false)
            : [];
        var decisions = ResolveAssociations(previous, probes, _options.Association);
        var allocatedUtc = timeProvider.GetUtcNow();
        var output = new List<TransientRuntimeCandidate>(probes.Count);
        for (var index = 0; index < probes.Count; index++)
        {
            var decision = decisions[index];
            var allocation = new TransientRuntimeCandidate(
                Guid.NewGuid(),
                decision.ExistingEventId ?? Guid.NewGuid(),
                frame.RawCaptureRowId,
                index,
                Guid.NewGuid(),
                Guid.NewGuid(),
                Guid.NewGuid(),
                allocatedUtc,
                decision.Ambiguous,
                0,
                allocatedUtc,
                null,
                null,
                null);
            output.Add(allocation);
        }
        return await store.AllocateBatchAsync(frame.RawCaptureRowId, output, cancellationToken,
            requestSatelliteAdmission: causalSatellites is { IsEnabled: true }).ConfigureAwait(false);
    }

    internal static IReadOnlyList<TransientAssociationDecision> ResolveAssociations(
        IReadOnlyList<TransientCandidateV1> previous,
        IReadOnlyList<TransientCandidateV1> probes,
        TransientCandidateAssociationOptions options)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(probes);
        ArgumentNullException.ThrowIfNull(options);
        const int limit = TransientCandidateExtractionProfiles.MaximumCrowdedCandidates;
        if (previous.Count > limit || probes.Count > limit)
            return Enumerable.Repeat(new TransientAssociationDecision(null, true), probes.Count).ToArray();

        var previousDegrees = new int[previous.Count];
        var probeDegrees = new int[probes.Count];
        var lastMatch = new int[probes.Count];
        for (var i = 0; i < probes.Count; i++)
        {
            for (var j = 0; j < previous.Count; j++)
            {
                if (!AssociationMatches(previous[j], probes[i], options)) continue;
                previousDegrees[j]++;
                probeDegrees[i]++;
                lastMatch[i] = j;
            }
        }
        var output = new TransientAssociationDecision[probes.Count];
        for (var index = 0; index < probes.Count; index++)
        {
            var matched = lastMatch[index];
            var uniqueMatch = probeDegrees[index] == 1 && previousDegrees[matched] == 1;
            output[index] = new TransientAssociationDecision(
                uniqueMatch ? previous[matched].EventId : null,
                probeDegrees[index] > 0 && !uniqueMatch);
        }
        return output;
    }

    private ValueTask CompleteFrameAsync(
        TransientRuntimeFrame frame,
        string reason,
        bool causalSucceeded,
        CancellationToken cancellationToken, string? availableContext = null)
        => store.MarkCausalCompletionAsync(
            frame.RawCaptureRowId, reason, causalSucceeded, cancellationToken, availableContext, retireHistoryForAgent: frame.AgentId);

    private async ValueTask<IReadOnlyDictionary<int, TransientTemporalSource>> CreateDetectorSourcesAsync(
        IReadOnlyDictionary<int, TransientLoadedFrame> frames, CancellationToken cancellationToken)
    {
        var configurations = await ResolveConfigurationsAsync(frames, cancellationToken).ConfigureAwait(false);
        var inputs = detectorPreparation.Prepare(configurations, frames, _options.ExposureIntegratedStarMask);
        return await detector.CreateSourcesAsync(inputs, _options, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<IReadOnlyDictionary<int, CameraModuleConfig>> ResolveConfigurationsAsync(
        IReadOnlyDictionary<int, TransientLoadedFrame> frames, CancellationToken cancellationToken)
    {
        var result = new Dictionary<int, CameraModuleConfig>(frames.Count);
        foreach (var (offset, frame) in frames)
        {
            var descriptor = frame.Manifest.Descriptor;
            var admission = descriptor.CycleEvidence?.ScheduleAdmission;
            CameraModuleConfig configuration;
            if (frame.CaptureConfiguration is { } captured)
            {
                configuration = captured with
                {
                    Observatory = _configuration!.Observatory,
                    DeploymentLocation = _configuration.DeploymentLocation,
                    DeploymentLocationRedacted = _configuration.DeploymentLocationRedacted
                };
            }
            else if (admission is not null && scheduleStore is not null)
            {
                CaptureScheduleRevisionSnapshot revision;
                try
                {
                    revision = await scheduleStore.GetRevisionAsync(admission.ScheduleRevisionId, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (KeyNotFoundException exception)
                {
                    throw new TransientWorkerExecutionException("transient-runtime.capture-rig-unavailable", exception);
                }
                if (!string.Equals(revision.ProfileSha256, admission.LocalProfileSha256, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(revision.ScheduleSha256, admission.ScheduleRevisionSha256, StringComparison.OrdinalIgnoreCase))
                    throw new TransientWorkerExecutionException("transient-runtime.capture-rig-mismatch", retryable: false);
                configuration = revision.Profile.ApplyTo(_configuration!);
            }
            else if (admission is null)
            {
                configuration = _configuration!;
            }
            else
            {
                throw new TransientWorkerExecutionException("transient-runtime.capture-rig-unavailable", retryable: false);
            }
            if (!string.Equals(frame.CapturedRigSha256 ?? CameraRigProfileIdentity.ComputeSha256(configuration.Rig),
                    descriptor.Profiles.Rig.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new TransientWorkerExecutionException("transient-runtime.capture-rig-mismatch", retryable: false);
            result.Add(offset, configuration);
        }
        return result;
    }

    internal static bool IsRetryableStorageFailure(SqliteException exception)
        => exception.SqliteErrorCode is 5 or 6 or 9 or 10 or 13 or 14 or 15;

    internal static bool IsIntegrityFailure(SqliteException exception)
        => exception.SqliteErrorCode is 19 or 20 or 24;

    internal static bool IsDatabaseCorruption(SqliteException exception)
        => exception.SqliteErrorCode is 11 or 26;

    private static string SqliteStorageReason(SqliteException exception)
        => IsRetryableStorageFailure(exception)
            ? $"transient-runtime.sqlite-storage-{exception.SqliteErrorCode}"
            : $"transient-runtime.sqlite-unavailable-{exception.SqliteErrorCode}";

    private void MarkStorageUnavailable(string stage, string reason, long started, Activity? activity)
    {
        _storageUnavailable = true;
        state.Set(TransientWorkerAvailability.Unhealthy, reason, 0, 0);
        telemetry.Record(stage, "storage-unavailable", Stopwatch.GetElapsedTime(started));
        activity?.SetTag("transient.stage", stage);
        activity?.SetTag("transient.outcome", "storage-unavailable");
        activity?.SetStatus(ActivityStatusCode.Error, reason);
        TransientWorkerLog.Outcome(logger, stage, "storage-unavailable", reason);
    }

    private static TransientCandidateIdentitySlot[] CreateProbeSlots(TransientCandidateExtractionOptionsV1 options)
        => Enumerable.Range(0, options.MaximumCandidates)
            .Select(static _ => new TransientCandidateIdentitySlot(Guid.NewGuid(), Guid.NewGuid()))
            .ToArray();

    internal static bool AssociationMatches(
        TransientCandidateV1 previous,
        TransientCandidateV1 current,
        TransientCandidateAssociationOptions options)
    {
        var previousSource = previous.ContextSources.Single(source => source.EvidenceId == previous.CenterEvidenceId);
        var currentSource = current.ContextSources.Single(source => source.EvidenceId == current.CenterEvidenceId);
        return currentSource.ObservationStartedUtc > previousSource.ObservationStartedUtc &&
               currentSource.ObservationStartedUtc - previousSource.ObservationStartedUtc <=
                   TimeSpan.FromSeconds(options.MaximumStartIntervalSeconds) &&
               GeometryMatches(previous, current, options);
    }

    internal static bool GeometryMatches(
        TransientCandidateV1 previous,
        TransientCandidateV1 current,
        TransientCandidateAssociationOptions options)
    {
        if (previous.Geometry?.Polyline is not { Count: >= 2 } first ||
            current.Geometry?.Polyline is not { Count: >= 2 } second)
        {
            return false;
        }
        var firstAxis = Axis(first);
        var secondAxis = Axis(second);
        var alignment = Math.Abs(firstAxis.X * secondAxis.X + firstAxis.Y * secondAxis.Y);
        var endpointGap = new[]
        {
            Distance(first[0], second[0]), Distance(first[0], second[^1]),
            Distance(first[^1], second[0]), Distance(first[^1], second[^1])
        }.Min();
        return alignment >= options.MinimumAbsolutePrincipalAxisAlignment &&
               endpointGap <= options.MaximumEndpointGapPixels;
    }

    private static (double X, double Y) Axis(IReadOnlyList<TransientPointV1> points)
    {
        var x = points[^1].X - points[0].X;
        var y = points[^1].Y - points[0].Y;
        var length = Math.Sqrt(x * x + y * y);
        return length > 0 ? (x / length, y / length) : (0, 0);
    }

    private static double Distance(TransientPointV1 first, TransientPointV1 second)
    {
        var x = first.X - second.X;
        var y = first.Y - second.Y;
        return Math.Sqrt(x * x + y * y);
    }

    private static TransientEventState ResolveEventState(
        TransientAssessmentV1 assessment,
        TransientCandidateV1 candidate,
        bool associationAmbiguous)
    {
        if (associationAmbiguous || assessment.Classification == TransientClassification.Unknown ||
            candidate.Reasons.Any(static reason => reason.Kind == TransientReasonKind.Limitation))
        {
            return TransientEventState.NeedsReview;
        }
        return assessment.Classification is TransientClassification.Meteor or
            TransientClassification.Satellite or TransientClassification.Aircraft
                ? TransientEventState.Validated
                : TransientEventState.Rejected;
    }

    private void Record(string stage, string outcome, long started, Activity? activity, string reason = "none")
    {
        var duration = Stopwatch.GetElapsedTime(started);
        telemetry.Record(stage, outcome, duration);
        activity?.SetTag("transient.stage", stage);
        activity?.SetTag("transient.outcome", outcome);
        if (!string.Equals(reason, "none", StringComparison.Ordinal))
        {
            activity?.SetTag("transient.reason", reason);
        }
        activity?.SetStatus(ActivityStatusCode.Ok);
        TransientWorkerLog.Outcome(logger, stage, outcome, reason);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "CA1508:Avoid dead conditional code", Justification = "The second check is required after asynchronous gate acquisition because another caller can initialize concurrently.")]
    private async ValueTask InitializeAsync(CancellationToken cancellationToken)
    {
        if (_configuration is not null)
        {
            return;
        }
        await _initializeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_configuration is null)
            {
                await rawIngress.InitializeAsync(cancellationToken).ConfigureAwait(false);
                var configuration = await configurationAccessor.WaitForConfigurationAsync(cancellationToken).ConfigureAwait(false);
                await store.InitializeAsync(cancellationToken).ConfigureAwait(false);
                _configuration = configuration;
            }
        }
        finally
        {
            _initializeGate.Release();
        }
    }

    public override void Dispose()
    {
        _initializeGate.Dispose();
        base.Dispose();
    }
}

internal static partial class TransientWorkerLog
{
    [LoggerMessage(EventId = 2250, Level = LogLevel.Information,
        Message = "Transient worker stage {Stage} completed with {Outcome}; reason {Reason}")]
    internal static partial void Outcome(ILogger logger, string stage, string outcome, string reason);

    [LoggerMessage(EventId = 2251, Level = LogLevel.Error,
        Message = "Transient worker iteration failed with {FailureType}")]
    internal static partial void Failed(ILogger logger, string failureType, Exception exception);
}
