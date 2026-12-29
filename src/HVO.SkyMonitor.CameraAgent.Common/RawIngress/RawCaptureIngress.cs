using System.Collections.Concurrent;
using System.Security.Cryptography;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Storage;
using HVO.SkyMonitor.CameraAgent.Common.Logging;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;
using HVO.SkyMonitor.CameraAgent.Common.Deployment;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;

namespace HVO.SkyMonitor.CameraAgent.Common.RawIngress;

internal sealed partial class RawCaptureIngress :
    IRawCaptureIngress,
    IRawEvidenceOperations,
    IRawIngressRecoveryControl,
    IRawIngressWakeupReporter,
    ICaptureLaneStore,
    IProcessingLaneQuarantineOperations,
    IOperationsQueueSnapshotRefresher,
    IProjectedSceneStageOwnerProvider,
    IHostedLifecycleService,
    IDisposable
{
    private readonly CameraAgentHostOptions _options;
    private readonly IStorageCapacityProvider _capacityProvider;
    private readonly RawIngressState _state;
    private readonly TimeProvider _timeProvider;
    private readonly RawIngressTelemetry _telemetry;
    private readonly ILogger<RawCaptureIngress> _logger;
    private readonly IRawIngressFaultInjector _faultInjector;
    private readonly SemaphoreSlim _initializeGate = new(1, 1);
    private readonly SemaphoreSlim _acceptGate = new(1, 1);
    private readonly SqliteRawCaptureJournal _journal;
    private readonly RawIngressFileStore _files;
    private readonly CaptureLanePolicy _lanePolicy;
    private readonly SqliteCaptureLaneStore _laneStore;
    private readonly CaptureLaneState? _laneState;
    private readonly CaptureLaneTelemetry? _laneTelemetry;
    private readonly CapturePipelineTraceStore? _captureTraceStore;
    private bool _initialized;
    private readonly Capture.CaptureMaintenanceGate? _maintenanceGate;
    private int _completedInitializations;
    private bool _maintenanceDeferred;
    // Every request for the raw reconciliation increments the first; a raw pass that left nothing for later records the
    // count it read before it ran, so a request made while it ran still needs another pass.
    private long _reconciliationRequests = 1;
    private long _reconciledRequests;
    private readonly ConcurrentQueue<(ProjectedSceneStageLifecycleCoordinator Lifecycle, string Key)> _deferredStages = new();
    private bool _journalValidated;
    // Read startup is monotonic. Capture recovery can invalidate operational readiness later.
    private bool _readStartupValidated;
    private bool _evidenceUnavailable;
    private bool _capacityRevalidationRequired;
    private long _minimumRecoveryCapacityBytes;
    private FileStream? _processLock;
    private readonly IProjectedSceneStagingReconciler? _projectedSceneStaging;
    private readonly ProjectedSceneStageLifecycleCoordinator? _projectedSceneLifecycle;
    private readonly ProcessingGraphOperationsCoordinator? _graphOperations;
    private readonly SqliteCaptureProcessingStore? _processingStore;
    private readonly SiloInstalledStorage? _silo;
    private readonly SiloInstalledSettings? _siloSettings;
    private readonly SiloArtifactStorage? _siloArtifacts;
    private readonly IServiceProvider? _storagePolicyServices;

    public RawCaptureIngress(
        IOptions<CameraAgentHostOptions> options,
        IStorageCapacityProvider capacityProvider,
        RawIngressState state,
        TimeProvider timeProvider,
        RawIngressTelemetry telemetry,
        ILogger<RawCaptureIngress> logger,
        IRawIngressFaultInjector faultInjector,
        CaptureLanePolicy? lanePolicy = null,
        ICaptureLaneFaultInjector? laneFaultInjector = null,
        CaptureLaneState? laneState = null,
        CaptureLaneTelemetry? laneTelemetry = null,
        CapturePipelineTraceStore? captureTraceStore = null,
        IProjectedSceneStagingReconciler? projectedSceneStaging = null,
        ProjectedSceneStageLifecycleCoordinator? projectedSceneLifecycle = null,
        ProcessingGraphOperationsCoordinator? graphOperations = null,
        Capture.CaptureMaintenanceGate? maintenanceGate = null,
        CenteredExposureProductChanges? centeredProductChanges = null,
        CenteredWindowWakeup? centeredWindowWakeup = null,
        SqliteCaptureProcessingStore? processingStore = null,
        SiloInstalledStorage? silo = null,
        SiloInstalledSettings? siloSettings = null,
        SiloArtifactStorage? siloArtifacts = null,
        IServiceProvider? storagePolicyServices = null)
    {
        _options = options.Value;
        _capacityProvider = capacityProvider;
        _state = state;
        _timeProvider = timeProvider;
        _telemetry = telemetry;
        _logger = logger;
        _faultInjector = faultInjector;
        _lanePolicy = lanePolicy ?? new CaptureLanePolicy(options);
        _laneState = laneState;
        _laneTelemetry = laneTelemetry;
        _captureTraceStore = captureTraceStore;
        _projectedSceneStaging = projectedSceneStaging;
        _projectedSceneLifecycle = projectedSceneLifecycle ?? (projectedSceneStaging as ProjectedSceneStagingStore)?.Lifecycle;
        _graphOperations = graphOperations;
        _processingStore = processingStore;
        _silo = silo;
        _siloSettings = siloSettings;
        _siloArtifacts = siloArtifacts;
        _storagePolicyServices = storagePolicyServices;
        _maintenanceGate = maintenanceGate;
        if (maintenanceGate is not null) maintenanceGate.CaptureRunning += RunDeferredMaintenance;
        var resolvedLaneFaultInjector = laneFaultInjector ?? new NullCaptureLaneFaultInjector();
        var root = Path.GetFullPath(_options.RawIngressRoot);
        _journal = new SqliteRawCaptureJournal(
            Path.Combine(root, "journal", "raw-ingress.db"),
            _options.RawIngressSqliteBusyTimeoutSeconds,
            telemetry.RecordLockWait,
            faultInjector,
            telemetry.RecordTransaction,
            telemetry.RecordCheckpoint,
            _options.CaptureDistribution,
            resolvedLaneFaultInjector,
            timeProvider.GetUtcNow,
            _options.TransientDetection, centeredProductChanges: centeredProductChanges,
            centeredWindowWakeup: centeredWindowWakeup,
            firstBootPause: _options.FirstBootPause.Identity,
            usesSilo: silo is not null,
            writerGeneration: siloSettings?.WriterGeneration ?? 1,
            logger: logger);
        _files = new RawIngressFileStore(
            root,
            faultInjector,
            telemetry.RecordFileFlush,
            telemetry.RecordDirectorySync);
        _laneStore = new SqliteCaptureLaneStore(
            root,
            _options.RawIngressSqliteBusyTimeoutSeconds,
            _options.CaptureDistribution,
            _lanePolicy,
            timeProvider,
            resolvedLaneFaultInjector,
            laneTelemetry is null ? null : new Action<TimeSpan>(laneTelemetry.RecordLockWait),
            InvalidateEvidence,
            centeredProductChanges,
            processingStore is null ? null : processingStore.NotifyLiveAstrometryPublished,
            siloArtifacts,
            _projectedSceneLifecycle is null ? null : _projectedSceneLifecycle.RequestReconciliation,
            _projectedSceneLifecycle is null ? null : _projectedSceneLifecycle.ConsumeStageRemoval);
    }

    // Generic Host awaits this phase before starting the listener or any background worker.
    // The read-only result grants no initialization or admission authority.
    Task IHostedLifecycleService.StartingAsync(CancellationToken cancellationToken)
        => _journal.ValidateSchemaForStartupAsync(cancellationToken);

    Task IHostedService.StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    Task IHostedLifecycleService.StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    Task IHostedLifecycleService.StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    Task IHostedService.StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    Task IHostedLifecycleService.StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async ValueTask InitializeAsync(CancellationToken cancellationToken)
        => _ = await InitializeCoreAsync(allowEvidenceUnavailable: false, readStartupOnly: false, cancellationToken).ConfigureAwait(false);

    async ValueTask IRawCaptureIngress.InitializeForReadAsync(CancellationToken cancellationToken)
        => _ = await InitializeCoreAsync(allowEvidenceUnavailable: true, readStartupOnly: true, cancellationToken).ConfigureAwait(false);

    // A maintenance caller must keep the pause signal separate from cancellation of a durable operation.
    internal async ValueTask InitializeForMaintenanceAsync(CancellationToken cancellationToken, CancellationToken interruptionToken)
        => _ = await InitializeCoreAsync(allowEvidenceUnavailable: false, readStartupOnly: false, cancellationToken, interruptionToken).ConfigureAwait(false);

    private async ValueTask<bool> InitializeCoreAsync(
        bool allowEvidenceUnavailable, bool readStartupOnly,
        CancellationToken cancellationToken, CancellationToken interruptionToken = default)
    {
        if ((readStartupOnly && Volatile.Read(ref _readStartupValidated)) || Volatile.Read(ref _initialized))
        {
            return true;
        }
        using var interruption = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, interruptionToken);
        var waitToken = interruption.Token;
        await _initializeGate.WaitAsync(waitToken).ConfigureAwait(false);
        SemaphoreSlim? lifecycleGate = null;
        var lifecycleAcquired = false;
        try
        {
            if ((readStartupOnly && _readStartupValidated) || _initialized)
            {
                return true;
            }
            // Recovery readiness belongs to this serialized validation result, never a later flag read.
            if (allowEvidenceUnavailable && _journalValidated && _evidenceUnavailable) return false;
            _faultInjector.Inject(RawIngressFaultPoint.BeforeInitializationLifecycleLock);
            lifecycleGate = RawIngressLifecycleLock.ForRoot(_options.RawIngressRoot);
            await lifecycleGate.WaitAsync(waitToken).ConfigureAwait(false);
            lifecycleAcquired = true;
            var wasUnhealthy = _state.Snapshot.Availability == RawIngressAvailability.Unhealthy;
            try
            {
                Volatile.Write(ref _journalValidated, false);
                Volatile.Write(ref _evidenceUnavailable, false);
                _faultInjector.AfterInitializationStateReset();
                _files.EnsureRootIsPhysical();
                _processLock ??= AcquireProcessLock();
                using var initializationActivity = RawIngressTelemetry.ActivitySource.StartActivity("raw-ingress.initialize");
                await SqliteTransientRuntimeStore.ValidateExistingRuntimeSchemaAsync(
                    _options.RawIngressRoot,
                    _options.RawIngressSqliteBusyTimeoutSeconds,
                    inspectionSourceOpenedSeam: null,
                    cancellationToken).ConfigureAwait(false);
                await _journal.InitializeAsync(_lanePolicy.Definitions, cancellationToken).ConfigureAwait(false);
                // Existing journals can need index builds. Complete them under the startup lease before any
                // accept can reach its SQLite writer, regardless of how long one index takes to build.
                if (_processingStore is not null)
                    await _processingStore.InitializeAsync(cancellationToken).ConfigureAwait(false);
                Volatile.Write(ref _journalValidated, true);
                Volatile.Write(ref _readStartupValidated, true);
                initializationActivity?.SetStatus(System.Diagnostics.ActivityStatusCode.Ok);
                using var reconciliationActivity = RawIngressTelemetry.ActivitySource.StartActivity("raw-ingress.reconcile");
                // Capture opening after a held start reruns only what that start deferred: the raw pass that already ran
                // in this process runs again only if it left work for later or a failure invalidated it since.
                var requests = Interlocked.Read(ref _reconciliationRequests);
                var reconcileRaw = requests != Volatile.Read(ref _reconciledRequests);
                // Only this initializer consumes registrations. A later handoff requests its own raw pass.
                var deferredStages = reconcileRaw ? _deferredStages.Count : 0;
                var siloIntents = reconcileRaw ? await ReadSiloRawIntentsAsync(cancellationToken).ConfigureAwait(false) : null;
                var reconciliation = reconcileRaw
                    ? await new RawIngressReconciler(
                        _options.RawIngressRoot,
                        _journal,
                        _telemetry.RecordFileFlush,
                        _telemetry.RecordDirectorySync,
                        _lanePolicy.Definitions,
                        _faultInjector.OpenPayloadForVerification,
                        PrepareRecoveredCenteredAdmissionAsync, siloIntents, _siloSettings?.MaximumStagedFiles)
                         .RunAsync(EnterInitializationMaintenanceAsync, cancellationToken, interruptionToken).ConfigureAwait(false)
                    : new RawIngressReconciliationSummary(0, 0, 0, 0, 0, 0);
                if (siloIntents is not null && reconciliation.MaintenanceDeferred == 0)
                {
                    foreach (var (artifactId, _) in siloIntents) ReleaseSiloRawIntent(artifactId);
                }
                await _journal.InitializeStageExceptionsAsync(waitToken).ConfigureAwait(false);
                if (reconciliation.MaintenanceDeferred == 0)
                {
                    // Recovery committed the sidecar or settled its debris. Resolving through the coordinator
                    // also protects the key in every owner snapshot that started before that commit.
                    for (var i = 0; i < deferredStages && _deferredStages.TryDequeue(out var stage); i++)
                        await stage.Lifecycle.ResolvePendingAsync(stage.Key).ConfigureAwait(false);
                }
                var projectedSceneBacklog = 0;
                var projectedSceneOwnershipBlocked = false;
                var heldBy = HeldBy();
                if (reconciliation.MaintenanceDeferred > 0)
                {
                    _logger.MaintenanceHeld("Raw-ingress evidence quarantine", heldBy);
                }
                var stagesHeld = false;
                if (_projectedSceneStaging is not null && _projectedSceneLifecycle is null)
                {
                    // Without the coordinator shared with stage writers, a pending stage cannot be excluded from
                    // deletion. Keep every stage and leave capture admission available.
                    _logger.ProjectedSceneStageCoordinatorMissing();
                    projectedSceneBacklog = 1;
                    reconciliation = reconciliation with { ProjectedSceneStageBacklog = projectedSceneBacklog };
                }
                else if (_projectedSceneStaging is not null && _projectedSceneLifecycle!.OwnershipRetryRemaining > TimeSpan.Zero)
                {
                    // Raw evidence is validated on every call. Only the refused ownership read waits for its backoff.
                    projectedSceneBacklog = 1;
                    projectedSceneOwnershipBlocked = true;
                    reconciliation = reconciliation with { ProjectedSceneStageBacklog = projectedSceneBacklog };
                }
                else if (_projectedSceneStaging is not null)
                {
                    // Stage cleanup deletes unowned stages, so it runs only under the maintenance barrier, as the
                    // background reconciliation does.
                    using var maintenance = await EnterInitializationMaintenanceAsync(cancellationToken).ConfigureAwait(false);
                    if (maintenance.Held)
                    {
                        stagesHeld = true;
                        _logger.MaintenanceHeld("Startup projected-scene stage reconciliation", heldBy);
                    }
                    else
                    {
                        using var stageInterruption = CancellationTokenSource.CreateLinkedTokenSource(waitToken, maintenance.InterruptionToken);
                        try
                        {
                            using var stageLease = await _projectedSceneLifecycle!.AcquireReconciliationLeaseAsync(
                                GetOwnedStageKeysAsync, stageInterruption.Token).ConfigureAwait(false);
                            projectedSceneBacklog = stageLease is null ? 1 :
                                (await _projectedSceneStaging.ReconcileAsync(
                                    stageLease.ProtectedStageKeys, cancellationToken, stageInterruption.Token).ConfigureAwait(false)).BacklogCount;
                            stagesHeld = stageInterruption.IsCancellationRequested;
                        }
                        catch (OperationCanceledException) when (stageInterruption.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                        {
                            stagesHeld = true;
                        }
                        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                            InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
                        {
                            projectedSceneOwnershipBlocked = _projectedSceneLifecycle!.OwnershipBlocked;
                            if (projectedSceneOwnershipBlocked && exception is InvalidDataException)
                                _logger.ProjectedSceneStageOwnershipBlocked(_projectedSceneLifecycle.OwnershipFailures,
                                    _projectedSceneLifecycle.OwnershipRetryDelay.TotalSeconds, exception);
                            else
                                _logger.ProjectedSceneStageReconciliationFailed(exception);
                            projectedSceneBacklog = 1;
                        }
                        reconciliation = reconciliation with { ProjectedSceneStageBacklog = projectedSceneBacklog };
                    }
                }
                // Whatever was held runs again once capture admission opens (CaptureMaintenanceGate.CaptureRunning).
                Volatile.Write(ref _maintenanceDeferred, reconciliation.MaintenanceDeferred > 0 || stagesHeld);
                await _laneStore.InitializeLanesAsync(cancellationToken).ConfigureAwait(false);
                await RefreshLaneStateAsync(cancellationToken).ConfigureAwait(false);
                reconciliationActivity?.SetStatus(System.Diagnostics.ActivityStatusCode.Ok);
                _telemetry.RecordReconciliation(reconciliation);
                if (reconcileRaw) _state.RecordReconciliation(reconciliation);
                _logger.RawIngressSqliteSucceeded("checkpoint");
                var held = await _journal.ReadHeldTotalsAsync(cancellationToken).ConfigureAwait(false);
                var health = await _journal.ReadHealthTotalsAsync(cancellationToken).ConfigureAwait(false);
                RevalidateCapacityAfterFailure();
                var baseAvailability = health.FailureCount > 0
                    ? RawIngressAvailability.Unhealthy
                    : health.QuarantineCount > 0 || reconciliation.MaintenanceDeferred > 0
                        ? RawIngressAvailability.Degraded
                        : RawIngressAvailability.Accepting;
                var baseReason = baseAvailability == RawIngressAvailability.Accepting
                    ? "accepting"
                    : reconciliation.MaintenanceDeferred > 0 && health.QuarantineCount == 0
                        ? "reconciliation-held"
                        : "reconciliation-findings";
                _state.Set(
                    baseAvailability,
                    baseReason,
                    held.Count,
                    held.Bytes,
                    health.QuarantineCount,
                    health.QuarantineBytes,
                    held.Oldest);
                CheckSiloPressure(held.Count, held.Bytes, held.Count > 0 ? checked(held.LargestAdmissionBytes + 64) : 0);
                _state.SetProjectedSceneBacklog(projectedSceneBacklog, projectedSceneOwnershipBlocked);
                if (baseAvailability == RawIngressAvailability.Unhealthy)
                {
                    Volatile.Write(ref _evidenceUnavailable, true);
                    throw new InvalidDataException("Raw ingress has committed records with missing evidence.");
                }
                if (reconcileRaw)
                {
                    _logger.RawIngressReconciled(
                        reconciliation.Inspected,
                        reconciliation.Recovered,
                        reconciliation.Cleaned,
                        reconciliation.Quarantined,
                        reconciliation.MissingEvidence);
                }
                if (reconciliation.Quarantined > 0)
                {
                    _logger.RawIngressQuarantined(reconciliation.Quarantined, reconciliation.QuarantineBytes);
                }
                _logger.RawIngressInitialized(SqliteRawCaptureJournal.CurrentSchemaVersion, held.Count);
                if (wasUnhealthy)
                {
                    _logger.RawIngressRecovered();
                }
                // A held quarantine is found again by the next pass.
                if (reconcileRaw && reconciliation.MaintenanceDeferred == 0)
                    Volatile.Write(ref _reconciledRequests, requests);
                Interlocked.Increment(ref _completedInitializations);
                Volatile.Write(ref _initialized, true);
                // A resume can notify us after the maintenance lease releases but before this publication, and processing
                // can report evidence while this ran. Recheck after publishing: an earlier one is covered here, and a later
                // one invalidates us.
                if (Interlocked.Read(ref _reconciliationRequests) != requests ||
                    Volatile.Read(ref _maintenanceDeferred) && _maintenanceGate?.HeldBy == Capture.CaptureAdmissionState.Running)
                    Volatile.Write(ref _initialized, false);
                return true;
            }
            catch (OperationCanceledException)
            {
                // Shutdown during initialization is not an integrity failure: no Critical log, availability untouched.
                throw;
            }
            catch (InvalidDataException) when (_journalValidated && _evidenceUnavailable)
            {
                // The validated journal has already published its evidence health and retained quarantine.
                Interlocked.Increment(ref _reconciliationRequests);
                _telemetry.RecordFailure("initialization", "evidence-unavailable");
                if (allowEvidenceUnavailable) return false;
                throw;
            }
            catch (Exception exception)
            {
                Interlocked.Increment(ref _reconciliationRequests);
                var reason = FailureReason(exception);
                SetAvailabilityPreservingTotals(RawIngressAvailability.Unhealthy, "initialization-failed");
                _telemetry.RecordFailure("initialization", reason);
                _logger.RawIngressIntegrityFailed(reason);
                if (exception is Microsoft.Data.Sqlite.SqliteException)
                {
                    _logger.RawIngressSqliteFailed("initialization");
                }
                throw;
            }
        }
        finally
        {
            if (lifecycleAcquired)
            {
                lifecycleGate!.Release();
                if (SiloAdmissionsReady) _silo?.PublicationWakeup.Signal();
            }
            _initializeGate.Release();
        }
    }

    public async ValueTask<IReadOnlySet<string>> GetOwnedStageKeysAsync(CancellationToken cancellationToken)
        => await _journal.ReadOwnedStageKeysAsync(cancellationToken).ConfigureAwait(false);

    async ValueTask<RawCaptureGraphBinding?> IRawCaptureIngress.PrepareGraphBindingAsync(
        CameraModuleConfig configuration,
        CaptureLoopSubmission submission,
        CancellationToken cancellationToken)
        => await PrepareGraphBindingAsync(configuration, submission, cancellationToken).ConfigureAwait(false);

    private async ValueTask<RawCaptureGraphBinding?> PrepareGraphBindingAsync(
        CameraModuleConfig configuration,
        CaptureLoopSubmission submission,
        CancellationToken cancellationToken)
    {
        if (_graphOperations is null || submission.Result.Frame is not { } frame) return null;
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var ids = RawCaptureDescriptorFactory.CreateStableIds(configuration, submission, _siloSettings?.WriterGeneration ?? 1);
        var paths = _files.GetPaths(RawCaptureDescriptorFactory.ResolveExposureStartedUtc(submission, frame), ids.ArtifactId);
        var entry = _silo is null ? null :
            await _journal.ReadSiloAdmissionByArtifactAsync(ids.ArtifactId, cancellationToken).ConfigureAwait(false);
        var evidence = entry?.ManifestJson;
        if (evidence is null)
        {
            RawIngressFileStore.EnsureNoSymbolicLinks(_options.RawIngressRoot, paths.SidecarAbsolutePath);
            if (File.Exists(paths.SidecarAbsolutePath))
                evidence = await File.ReadAllBytesAsync(paths.SidecarAbsolutePath, cancellationToken).ConfigureAwait(false);
        }
        var revisionId = frame.Metadata.Scene?.CaptureGraphRevisionId;
        if (evidence is not null)
        {
            var parsed = CaptureContractJson.ParseManifest(evidence);
            if (!parsed.IsValid || parsed.Document?.Manifest is not { } manifest ||
                manifest.Descriptor.Capture.CaptureId != ids.CaptureId ||
                manifest.Descriptor.Artifact.ArtifactId != ids.ArtifactId ||
                manifest.Descriptor.Capture.AgentId != configuration.AgentId ||
                manifest.RelativeArtifactPath != paths.PayloadRelativePath)
                throw new RawIngressConflictException("Existing immutable sidecar differs from the capture identity.");
            if (revisionId is not null && revisionId != manifest.CaptureGraphRevisionId)
                throw new RawIngressConflictException("Captured scene graph differs from the already published graph binding.");
            revisionId = manifest.CaptureGraphRevisionId;
        }
        var revision = await _graphOperations.SelectLiveRevisionAsync(
            configuration, retainedCapture: false, cancellationToken, revisionId).ConfigureAwait(false);
        return new(revision, evidence is not null);
    }

    public ValueTask<RawCaptureReceipt?> AcceptAsync(
        CameraModuleConfig configuration,
        CaptureLoopSubmission submission,
        CancellationToken cancellationToken)
        => AcceptAsync(configuration, submission, binding: null, cancellationToken);

    ValueTask<RawCaptureReceipt?> IRawCaptureIngress.AcceptAsync(
        CameraModuleConfig configuration,
        CaptureLoopSubmission submission,
        RawCaptureGraphBinding? binding,
        CancellationToken cancellationToken)
        => AcceptAsync(configuration, submission, binding, cancellationToken);

    private async ValueTask<RawCaptureReceipt?> AcceptAsync(
        CameraModuleConfig configuration,
        CaptureLoopSubmission submission,
        RawCaptureGraphBinding? binding,
        CancellationToken cancellationToken,
        CenteredExposureBindingV1? centered = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(submission);
        if (configuration.CenteredExposure is not null && (centered is null || binding is null))
            throw new InvalidOperationException("Centered raw admission requires a frozen graph and dispatched target.");
        if (submission.Result.Frame is not { } frame)
        {
            return null;
        }
        if (centered is not null && frame.Metadata.Scene?.CaptureGraphRevisionId is { } renderedRevision &&
            renderedRevision != binding?.Revision.State.RevisionId)
            throw new RawIngressConflictException("The rendered scene does not match the reserved centered graph.");
        ArgumentException.ThrowIfNullOrWhiteSpace(configuration.AgentId);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        using var activity = RawIngressTelemetry.ActivitySource.StartActivity("raw-ingress.accept");
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        await _acceptGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var lifecycleGate = RawIngressLifecycleLock.ForRoot(_options.RawIngressRoot);
        var lifecycleAcquired = false;
        var payloadPublished = false;
        try
        {
            var stableIds = RawCaptureDescriptorFactory.CreateStableIds(configuration, submission, _siloSettings?.WriterGeneration ?? 1);
            var existingCapture = await _journal.ReadCommittedCaptureStateAsync(
                stableIds.CaptureId, cancellationToken).ConfigureAwait(false);
            if (existingCapture.Exists && !existingCapture.EvidenceRetained)
            {
                throw new RawIngressConflictException("Committed capture evidence is no longer retained.");
            }
            if (!existingCapture.Exists)
            {
                await _laneStore.EnsureCanAcceptAsync(frame.PixelData.Length, cancellationToken).ConfigureAwait(false);
            }
            // Physical staging has already selected this immutable revision. Other ingress callers select once
            // here, before publication, so the sidecar also retains the choice across a pre-journal interruption.
            binding ??= await PrepareGraphBindingAsync(configuration, submission, cancellationToken).ConfigureAwait(false);
            _faultInjector.Inject(RawIngressFaultPoint.BeforeAcceptanceLifecycleLock);
            await lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            lifecycleAcquired = true;
            // An audited write-off can settle while a retry waits for this lock. Recheck the durable
            // state before opening or publishing any old identity; fresh captures keep their single read.
            if (existingCapture.Exists &&
                !(await _journal.ReadCommittedCaptureStateAsync(stableIds.CaptureId, cancellationToken).ConfigureAwait(false)).EvidenceRetained)
            {
                throw new RawIngressConflictException("Committed capture evidence is no longer retained.");
            }
            if (!Volatile.Read(ref _initialized))
            {
                throw new InvalidDataException("Raw ingress requires reconciliation before accepting another capture.");
            }
            using var siloSpace = existingCapture.Exists ? null : ReserveSiloCaptureSpace(frame.PixelData.Length);
            if (!existingCapture.Exists)
            {
                EnsureSiloBinding();
                EnsureCapacity(frame.PixelData.Length);
            }
            var centeredRequest = centered is null ? null : await _journal.ReadCenteredRequestAsync(
                centered.Source, stableIds.CaptureId, cancellationToken).ConfigureAwait(false);
            if (centeredRequest is not null && centeredRequest != submission.Request.RequestedSetpoint)
                throw new RawIngressConflictException("The centered retry differs from the dispatched settings request.");
            var payloadSha256 = Convert.ToHexString(SHA256.HashData(frame.PixelData.Span));
            if (_silo is not null && !existingCapture.Exists)
            {
                var previewIdentity = new RawCaptureIdentity(configuration.AgentId, long.MaxValue, stableIds.CaptureId, stableIds.ArtifactId);
                var preview = RawCaptureDescriptorFactory.Create(configuration, submission, previewIdentity, payloadSha256,
                    _timeProvider.GetUtcNow(), centered is null ? null : binding!.Revision.Pipeline);
                var previewPaths = _files.GetPaths(preview.Timing.ExposureStartedUtc, stableIds.ArtifactId);
                if (!File.Exists(previewPaths.SidecarAbsolutePath))
                {
                    var capacityManifest = new ArtifactManifestV2(ArtifactManifestV2.CurrentSchemaVersion, preview,
                        previewPaths.PayloadRelativePath, frame.Metadata.Scene)
                    {
                        CaptureGraphRevisionId = binding?.Revision.State.RevisionId,
                        CenteredExposure = centered
                    };
                    await EnsureSiloCapacityAsync(frame.PixelData.Length, capacityManifest, cancellationToken).ConfigureAwait(false);
                }
            }
            _faultInjector.Inject(RawIngressFaultPoint.BeforeIdentityReservation);
            cancellationToken.ThrowIfCancellationRequested();

            // Sequence reservation is the point of no cancellation. From here forward the identity may become
            // externally visible in an immutable sidecar, so publication and journal commit must converge rather
            // than consume a sequence without a durable capture or risk reusing a visible identity.
            var identity = await _journal.ReserveIdentityAsync(
                configuration.AgentId,
                stableIds.CaptureId,
                stableIds.ArtifactId,
                CancellationToken.None).ConfigureAwait(false);
            _faultInjector.Inject(RawIngressFaultPoint.AfterIdentityReservation);
            var paths = _files.GetPaths(
                RawCaptureDescriptorFactory.ResolveExposureStartedUtc(submission, frame),
                identity.ArtifactId);
            ArtifactManifestV2 manifest;
            byte[] manifestJson;
            if (_silo is not null && existingCapture.Exists ||
                File.Exists(paths.PayloadAbsolutePath) || File.Exists(paths.SidecarAbsolutePath))
            {
                var pendingSilo = _silo is not null && existingCapture.Exists &&
                    await _journal.HasPendingSiloAdmissionAsync(identity.CaptureId, CancellationToken.None).ConfigureAwait(false);
                manifest = _silo is not null && existingCapture.Exists &&
                    (!pendingSilo || !File.Exists(paths.PayloadAbsolutePath) || !File.Exists(paths.SidecarAbsolutePath))
                    ? await ReadSiloRetryManifestAsync(identity.ArtifactId, payloadSha256, frame.PixelData.Length,
                        pendingSilo, CancellationToken.None).ConfigureAwait(false)
                    : await RawIngressFileStore.ReadAndValidateExistingAsync(paths, frame.PixelData, identity,
                        CancellationToken.None).ConfigureAwait(false);
                if (manifest.CenteredExposure != centered)
                    throw new RawIngressConflictException("Existing immutable capture differs from the centered attempt binding.");
                if (manifest.CaptureGraphRevisionId is not null && frame.Metadata.Scene is { } retryScene &&
                    (manifest.Scene is null || !string.Equals(
                        CaptureContractJson.ComputeCanonicalJsonSha256(retryScene),
                        CaptureContractJson.ComputeCanonicalJsonSha256(manifest.Scene), StringComparison.Ordinal)))
                    throw new RawIngressConflictException("Existing immutable scene differs from the retry evidence.");
                if (_graphOperations is not null && manifest.CaptureGraphRevisionId is { } retainedRevision &&
                    !string.Equals(retainedRevision, binding?.Revision.State.RevisionId, StringComparison.Ordinal))
                {
                    binding = new(await _graphOperations.SelectLiveRevisionAsync(
                        configuration, retainedCapture: false, CancellationToken.None, retainedRevision).ConfigureAwait(false), true);
                }
                var expectedDescriptor = RawCaptureDescriptorFactory.Create(
                    configuration,
                    submission,
                    identity,
                    payloadSha256,
                    manifest.Descriptor.Timing.DurableIngressUtc, centered is null ? null : binding!.Revision.Pipeline);
                if (manifest.Descriptor.CycleEvidence is null)
                {
                    expectedDescriptor = expectedDescriptor with { CycleEvidence = null };
                }
                if (manifest.Descriptor.CenteredAcquisition?.Module is { RequestedSetpoint: null } &&
                    expectedDescriptor.CenteredAcquisition is { Module: { } reporting } acquisition)
                {
                    expectedDescriptor = expectedDescriptor with
                    {
                        CenteredAcquisition = acquisition with { Module = reporting with { RequestedSetpoint = null } }
                    };
                }
                if (manifest.Descriptor.Location is null)
                {
                    expectedDescriptor = expectedDescriptor with { Location = null };
                }
                if (manifest.Descriptor.Timing.SetpointAppliedUtc is null)
                {
                    expectedDescriptor = expectedDescriptor with
                    {
                        Timing = expectedDescriptor.Timing with { SetpointAppliedUtc = null }
                    };
                }
                var existingLayout = manifest.Descriptor.Layout;
                var expectedLayout = expectedDescriptor.Layout;
                expectedDescriptor = expectedDescriptor with
                {
                    Layout = expectedLayout with
                    {
                        SampleDepthBits = existingLayout.StoredCodeTransform is null
                            ? existingLayout.SampleDepthBits
                            : expectedLayout.SampleDepthBits,
                        Readout = existingLayout.Readout is null ? null : expectedLayout.Readout,
                        StoredCodeTransform = existingLayout.StoredCodeTransform is null
                            ? null
                            : expectedLayout.StoredCodeTransform,
                        LevelCodeSpace = existingLayout.LevelCodeSpace is null
                            ? null
                            : expectedLayout.LevelCodeSpace
                    }
                };
                if (!string.Equals(
                        CaptureContractJson.ComputeDescriptorSha256(expectedDescriptor),
                        CaptureContractJson.ComputeDescriptorSha256(manifest.Descriptor),
                        StringComparison.Ordinal))
                {
                    throw new RawIngressConflictException("Existing immutable descriptor differs from the retry facts.");
                }
                manifestJson = CaptureContractJson.Serialize(manifest);
            }
            else
            {
                // Old immutable evidence is adopted above. Every newly published scene-bearing capture must
                // have staged its canonical product before this boundary; a cache cannot recover after restart.
                if (centered is null && frame.Metadata.Scene is { RequiresProjectedScene: false })
                    throw new InvalidOperationException(
                        "Scene-bearing raw capture requires an enabled ProjectedScene node and durable scene staging.");
                var previewDescriptor = RawCaptureDescriptorFactory.Create(
                    configuration,
                    submission,
                    identity,
                    payloadSha256,
                    _timeProvider.GetUtcNow(), centered is null ? null : binding!.Revision.Pipeline);
                var previewManifest = new ArtifactManifestV2(
                    ArtifactManifestV2.CurrentSchemaVersion,
                    previewDescriptor,
                    paths.PayloadRelativePath,
                    frame.Metadata.Scene)
                {
                    CaptureGraphRevisionId = binding?.Revision.State.RevisionId,
                    CenteredExposure = centered
                };
                var validation = previewManifest.Validate();
                if (!validation.IsValid)
                {
                    throw new InvalidOperationException($"Raw ingress descriptor is invalid ({validation.ReasonCode}).");
                }
                _faultInjector.Inject(RawIngressFaultPoint.ValidationCompleted);
                await RecordSiloRawIntentAsync(identity.ArtifactId, previewDescriptor.Timing.ExposureStartedUtc).ConfigureAwait(false);
                using (var payloadActivity = RawIngressTelemetry.ActivitySource.StartActivity("payload.publish"))
                {
                    await _files.PublishPayloadAsync(paths, frame.PixelData, CancellationToken.None).ConfigureAwait(false);
                    payloadPublished = true;
                    payloadActivity?.SetStatus(System.Diagnostics.ActivityStatusCode.Ok);
                }
                var descriptor = RawCaptureDescriptorFactory.Create(
                    configuration,
                    submission,
                    identity,
                    payloadSha256,
                    _timeProvider.GetUtcNow(), centered is null ? null : binding!.Revision.Pipeline);
                manifest = new ArtifactManifestV2(
                    ArtifactManifestV2.CurrentSchemaVersion,
                    descriptor,
                    paths.PayloadRelativePath,
                    frame.Metadata.Scene)
                {
                    CaptureGraphRevisionId = binding?.Revision.State.RevisionId,
                    CenteredExposure = centered
                };
                validation = manifest.Validate();
                if (!validation.IsValid)
                {
                    throw new InvalidOperationException($"Raw ingress descriptor is invalid ({validation.ReasonCode}).");
                }
                manifestJson = CaptureContractJson.Serialize(manifest);
                using (var sidecarActivity = RawIngressTelemetry.ActivitySource.StartActivity("sidecar.publish"))
                {
                    await _files.PublishSidecarAsync(paths, manifestJson, CancellationToken.None).ConfigureAwait(false);
                    sidecarActivity?.SetStatus(System.Diagnostics.ActivityStatusCode.Ok);
                }
            }

            var committedDescriptor = manifest.Descriptor;
            var manifestSha256 = CaptureContractJson.ComputeManifestSha256(manifestJson);
            var entry = new RawIngressJournalEntry(
                identity.AgentId,
                identity.CaptureSequence,
                identity.CaptureId,
                identity.ArtifactId,
                CaptureContractJson.ComputeDescriptorSha256(committedDescriptor),
                manifestSha256,
                payloadSha256,
                frame.PixelData.Length,
                paths.PayloadRelativePath,
                paths.SidecarRelativePath,
                manifestJson,
                    committedDescriptor.Timing.ExposureStartedUtc,
                    committedDescriptor.Timing.DurableIngressUtc,
                    EvidenceOrigin: GalleryEvidenceClassifier.Classify(manifest))
            {
                CenteredExposure = centered
            };
            var committedTiming = submission.Result.AcquisitionTiming is null
                ? null
                : submission.Result.AcquisitionTiming with
                {
                    SetpointAppliedUtc = committedDescriptor.Timing.SetpointAppliedUtc
                };
            var committedSubmission = submission with
            {
                CycleEvidence = committedDescriptor.CycleEvidence,
                CenteredAcquisition = committedDescriptor.CenteredAcquisition,
                Result = submission.Result with { AcquisitionTiming = committedTiming }
            };
            ProcessingLiveExecutionSeed? liveExecution = null;
            var durableConfiguration = configuration;
            if (_graphOperations is not null && binding is not null)
            {
                var prepared = _graphOperations.PrepareBoundLiveExecution(
                    configuration,
                    identity.CaptureId,
                    identity.ArtifactId,
                    committedDescriptor.Timing.DurableIngressUtc,
                    binding.Revision);
                liveExecution = prepared.Seed;
                durableConfiguration = prepared.Configuration;
            }
            // The centered sidecar is the durable source of the submission projection in both admission paths.
            var context = centered is null
                ? CaptureLaneEnvelopeSerializer.Serialize(durableConfiguration, committedSubmission)
                : SerializeCenteredLaneEnvelope(durableConfiguration, committedDescriptor, centeredRequest);
            var predecessorContextSha256 = centered is not null &&
                committedDescriptor.CenteredAcquisition?.Module?.RequestedSetpoint is null
                ? SerializeCenteredLaneEnvelope(durableConfiguration, committedDescriptor).Sha256
                : null;
            RawIngressOutcome outcome;
            using (var commitActivity = RawIngressTelemetry.ActivitySource.StartActivity("sqlite.commit"))
            {
                _faultInjector.Inject(RawIngressFaultPoint.BeforeJournalCommit);
                outcome = await _journal.CommitAsync(
                    entry,
                    context.Json,
                    context.Sha256,
                    _lanePolicy.Definitions,
                    liveExecution,
                    centeredRequest,
                    predecessorContextSha256,
                    CancellationToken.None).ConfigureAwait(false);
                if (outcome == RawIngressOutcome.Committed)
                {
                    _silo?.PublicationWakeup.Signal();
                    _graphOperations?.NotifyLiveWorkAccepted();
                }
                if (outcome == RawIngressOutcome.Committed && _laneTelemetry is not null)
                {
                    foreach (var laneOutcome in await _journal.ReadLaneOutcomesAsync(
                                 entry.CaptureId, CancellationToken.None).ConfigureAwait(false))
                    {
                        _laneTelemetry.RecordWork(laneOutcome.Lane, laneOutcome.Required, laneOutcome.State);
                        _logger.CaptureLaneWorkCreated(laneOutcome.Lane, laneOutcome.Required, laneOutcome.State);
                    }
                }
                _faultInjector.Inject(RawIngressFaultPoint.AfterJournalCommit);
                ReleaseSiloRawIntent(identity.ArtifactId);
                commitActivity?.SetStatus(System.Diagnostics.ActivityStatusCode.Ok);
            }
            _logger.RawIngressSqliteSucceeded("commit");
            var held = await _journal.ReadHeldTotalsAsync(CancellationToken.None).ConfigureAwait(false);
            _state.UpdateBaseHeldData(held.Count, held.Bytes, held.Oldest);
            CheckSiloPressure(held.Count, held.Bytes,
                outcome == RawIngressOutcome.Committed ? checked(entry.PayloadLength + entry.ManifestJson.LongLength + 64) : 0);
            var receipt = new RawCaptureReceipt(
                outcome,
                manifest with { Scene = null },
                new StoredFrameReference(
                    paths.PayloadRelativePath,
                    paths.PayloadAbsolutePath,
                    committedDescriptor.Timing.ExposureStartedUtc,
                    FrameArtifactRole.Raw),
                manifestSha256);
            _faultInjector.Inject(RawIngressFaultPoint.BeforeWakeUpNotification);
            var duration = System.Diagnostics.Stopwatch.GetElapsedTime(started);
            _telemetry.RecordCommit(outcome, frame.PixelData.Length, duration);
            await RefreshLaneStateAsync(CancellationToken.None).ConfigureAwait(false);
            if (outcome == RawIngressOutcome.Committed)
            {
                _logger.RawIngressCommitted(frame.PixelData.Length, duration.TotalMilliseconds);
            }
            else
            {
                _logger.RawIngressExisting(duration.TotalMilliseconds);
            }
            activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Ok);
            if (activity is not null)
            {
                _captureTraceStore?.Record(
                    identity.CaptureSequence,
                    identity.CaptureId,
                    identity.ArtifactId,
                    activity.Context);
            }
            return receipt;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The caller's own cancellation (host shutdown, a revision change, a timeout) is not a storage failure:
            // availability is left alone and nothing is logged at Error. A cancellation that is not the caller's
            // falls through to the failure path below: every store call here either honours the caller's token or
            // runs on CancellationToken.None, so a stray cancellation is a store anomaly wherever it surfaces.
            _telemetry.RecordCancellation(lifecycleAcquired ? "accept" : "admission");
            if (lifecycleAcquired)
            {
                _logger.RawIngressCanceled("accept");
                if (payloadPublished)
                {
                    // The journal commit cannot be interrupted, but a payload published without its sidecar or its
                    // commit would make every retry of this capture a conflict until the reconciler recovers or
                    // quarantines it, so the next accept re-initializes first.
                    RequireReconciliation();
                }
            }
            throw;
        }
        catch (CaptureLaneBackpressureException)
        {
            throw;
        }
        catch (RawIngressConflictException)
        {
            throw;
        }
        catch (Exception exception)
        {
            if (_state.Snapshot.Availability != RawIngressAvailability.Unhealthy)
            {
                await SetFailureAvailabilityAsync("accept-failed").ConfigureAwait(false);
            }
            var reason = FailureReason(exception);
            _telemetry.RecordFailure("accept", reason);
            _logger.RawIngressRefused("accept", reason);
            if (exception is Microsoft.Data.Sqlite.SqliteException)
            {
                _logger.RawIngressSqliteFailed("commit");
            }
            activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error, reason);
            RequireReconciliation();
            throw;
        }
        finally
        {
            if (lifecycleAcquired)
            {
                lifecycleGate.Release();
            }
            _acceptGate.Release();
        }
    }

    async ValueTask<RawCapturePublicationState> IRawCaptureIngress.GetPublicationStateAsync(
        CameraModuleConfig configuration,
        CaptureLoopSubmission submission,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(submission);
        if (submission.Result.Frame is null) return RawCapturePublicationState.DefinitelyNotCommitted;
        if (!Volatile.Read(ref _journalValidated)) return RawCapturePublicationState.Unknown;
        try
        {
            var ids = RawCaptureDescriptorFactory.CreateStableIds(configuration, submission, _siloSettings?.WriterGeneration ?? 1);
            if (await _journal.IsCaptureArtifactCommittedAsync(ids.CaptureId, ids.ArtifactId, cancellationToken)
                    .ConfigureAwait(false))
                return RawCapturePublicationState.Committed;
            var frame = submission.Result.Frame;
            var paths = _files.GetPaths(RawCaptureDescriptorFactory.ResolveExposureStartedUtc(submission, frame), ids.ArtifactId);
            return DurablePathExists(paths.PayloadAbsolutePath) || DurablePathExists(paths.SidecarAbsolutePath)
                ? RawCapturePublicationState.Unknown
                : RawCapturePublicationState.DefinitelyNotCommitted;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            return RawCapturePublicationState.Unknown;
        }
    }

    async ValueTask IRawCaptureIngress.BindRecoveredLiveExecutionsAsync(
        CameraModuleConfig configuration,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (_graphOperations is null) return;
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var lifecycleGate = RawIngressLifecycleLock.ForRoot(_options.RawIngressRoot);
        await lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await foreach (var entry in _journal.EnumerateUnboundLiveCapturesAsync(cancellationToken).ConfigureAwait(false))
            {
                var parsed = CaptureContractJson.ParseManifest(entry.ManifestJson);
                if (!parsed.IsValid || parsed.Document?.Manifest is not { } manifest)
                    throw new InvalidDataException("A recovered raw capture has an invalid committed manifest.");
                var descriptor = manifest.Descriptor;
                var existingEnvelope = await _journal.ReadRecoveredLaneEnvelopeAsync(entry, cancellationToken)
                    .ConfigureAwait(false);
                var recoveredConfiguration = manifest.CenteredExposure is { } centered
                    ? (await _journal.ReadCenteredRunAsync(centered, cancellationToken).ConfigureAwait(false)).Configuration
                    : existingEnvelope?.Configuration ?? configuration;
                var prepared = await _graphOperations.PrepareRecoveredLiveExecutionAsync(
                    recoveredConfiguration with { AgentId = descriptor.Capture.AgentId },
                    descriptor.Capture.CaptureId,
                    descriptor.Artifact.ArtifactId,
                    descriptor.Timing.DurableIngressUtc,
                    cancellationToken, manifest.CaptureGraphRevisionId).ConfigureAwait(false);
                var envelope = existingEnvelope is null
                    ? CreateRecoveredEnvelope(prepared.Configuration, descriptor)
                    : existingEnvelope with { Configuration = prepared.Configuration };
                var context = CaptureLaneEnvelopeSerializer.Serialize(envelope.Configuration, envelope.Submission);
                await _journal.BindRecoveredLiveExecutionAsync(
                    entry, context.Json, context.Sha256, prepared.Seed,
                    manifestFallback: existingEnvelope is null && manifest.CaptureGraphRevisionId is not null,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    private static (byte[] Json, string Sha256) SerializeCenteredLaneEnvelope(
        CameraModuleConfig configuration, ReconstructionDescriptor descriptor, CaptureSetpoint? requested = null)
    {
        var envelope = CreateRecoveredEnvelope(configuration, descriptor, requested);
        return CaptureLaneEnvelopeSerializer.Serialize(envelope.Configuration, envelope.Submission);
    }

    private static CaptureLaneEnvelope CreateRecoveredEnvelope(
        CameraModuleConfig configuration,
        ReconstructionDescriptor descriptor,
        CaptureSetpoint? dispatchedRequest = null)
    {
        var acquisition = descriptor.CenteredAcquisition;
        var reporting = acquisition?.Module;
        var requested = dispatchedRequest ?? reporting?.RequestedSetpoint ?? new CaptureSetpoint(
            descriptor.Controls.RequestedExposure,
            descriptor.Controls.RequestedGain,
            null,
            null);
        var effective = new CaptureSetpoint(
            descriptor.Controls.EffectiveExposure,
            descriptor.Controls.EffectiveGain,
            null,
            null);
        var effectiveInterval = acquisition?.EffectiveInterval ?? configuration.Rig.Pipeline.CaptureInterval;
        var request = new CaptureRequest(
            descriptor.Timing.RequestedStartUtc,
            reporting?.RequestedInterval ?? effectiveInterval,
            reporting?.RequestMode ?? CaptureMode.Still,
            requested);
        var result = new CaptureResult(null, reporting?.ReportedSetpoint ?? effective,
            reporting?.ProcessingLatency ?? TimeSpan.Zero, reporting?.ResultMode ?? CaptureMode.Still,
            reporting?.RequiresImmediateUpload ?? false)
        {
            AcquisitionTiming = new CaptureAcquisitionTiming(
                descriptor.Timing.ExposureStartedUtc,
                descriptor.Timing.ExposureEndedUtc,
                descriptor.Timing.ReadoutCompletedUtc)
            {
                SetpointAppliedUtc = descriptor.Timing.SetpointAppliedUtc
            }
        };
        return new CaptureLaneEnvelope(
            configuration with { AgentId = descriptor.Capture.AgentId },
            new CaptureLoopSubmission(
                request,
                result,
                acquisition?.ModuleCallStartedUtc ??
                    descriptor.CycleEvidence?.ModuleCallStartedUtc ?? descriptor.Timing.RequestedStartUtc,
                effectiveInterval,
                acquisition?.ModuleDuration ?? TimeSpan.Zero)
            {
                CycleEvidence = descriptor.CycleEvidence,
                CenteredAcquisition = acquisition
            });
    }

    private static bool DurablePathExists(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    internal async ValueTask<IReadOnlyList<Guid>> GetRetentionHoldsAsync(CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        return await ReadRetentionHoldsAsync(cancellationToken).ConfigureAwait(false);
    }

    internal async ValueTask<IReadOnlyList<Guid>> GetRetentionHoldsUnderLifecycleLockAsync(
        CancellationToken cancellationToken)
    {
        if (!Volatile.Read(ref _journalValidated))
        {
            throw new InvalidOperationException(
                "Raw ingress must be initialized before retention reads are made under the lifecycle lock.");
        }
        return await ReadRetentionHoldsAsync(cancellationToken).ConfigureAwait(false);
    }

    public void InvalidateEvidence()
    {
        SetAvailabilityPreservingTotals(RawIngressAvailability.Unhealthy, "committed-evidence-unavailable");
        _telemetry.RecordFailure("processing", "evidence-unavailable");
        _logger.RawIngressRefused("processing", "evidence-unavailable");
        RequireReconciliation();
    }

    internal void DeferStageResolution(ProjectedSceneStageLifecycleCoordinator lifecycle, string key)
    {
        _deferredStages.Enqueue((lifecycle, key));
        // A concurrent initialization may have already taken its snapshot, or the publication probe itself failed.
        RequireReconciliation();
    }

    /// <summary>Makes the next operation re-initialize, running the raw ingress reconciliation again.</summary>
    private void RequireReconciliation()
    {
        Interlocked.Increment(ref _reconciliationRequests);
        Volatile.Write(ref _initialized, false);
    }

    public void ReportWakeup(bool queued) => _telemetry.RecordWakeup(queued);

    public async ValueTask InitializeLanesAsync(CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _laneStore.InitializeLanesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask EnsureCanAcceptAsync(long payloadLength, CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _laneStore.EnsureCanAcceptAsync(payloadLength, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await RefreshLaneStateAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    public ValueTask<CaptureLaneLease?> ClaimAsync(
        CaptureLaneDefinition lane,
        string owner,
        CameraModuleConfig fallbackConfiguration,
        CancellationToken cancellationToken)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        return ClaimCoreAsync(lane, owner, fallbackConfiguration, started, cancellationToken);
    }

    public ValueTask<bool> RenewAsync(CaptureLaneLease lease, CancellationToken cancellationToken)
        => _laneStore.RenewAsync(lease, cancellationToken);

    public async ValueTask CompleteAsync(CaptureLaneLease lease, CancellationToken cancellationToken)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        await _laneStore.CompleteAsync(lease, cancellationToken).ConfigureAwait(false);
        _logger.CaptureLaneCompleted(lease.Lane);
        _laneTelemetry?.RecordAcknowledgement(
            lease,
            CaptureLaneHandlerOutcome.Completed,
            System.Diagnostics.Stopwatch.GetElapsedTime(started));
        await RefreshHeldStateAsync(cancellationToken).ConfigureAwait(false);
        await RefreshLaneStateAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<CaptureLaneHandlerOutcome> FailAsync(
        CaptureLaneLease lease,
        CaptureLaneHandlerResult result,
        CancellationToken cancellationToken)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var (actualOutcome, siloEvidenceRestored) = await _laneStore.FailAsync(lease, result, cancellationToken).ConfigureAwait(false);
        var reason = NormalizeLaneReason(result.Reason);
        // This outcome is what makes the raw pass verify the capture's payload in full. It commits after the handler
        // reported the evidence, so a pass that report started can have run before it.
        if (actualOutcome == CaptureLaneHandlerOutcome.TerminalFailure && reason == "evidence-unavailable")
            RequireReconciliation();
        if (siloEvidenceRestored && actualOutcome == CaptureLaneHandlerOutcome.RetryableFailure)
        {
            _logger.CaptureLaneSiloEvidenceRestored(lease.Lane);
        }
        else if (actualOutcome is CaptureLaneHandlerOutcome.RetryableFailure or CaptureLaneHandlerOutcome.Deferred)
        {
            _logger.CaptureLaneRetryScheduled(
                lease.Lane,
                actualOutcome == CaptureLaneHandlerOutcome.Deferred ? lease.Attempt : lease.Attempt + 1,
                reason);
        }
        else if (actualOutcome == CaptureLaneHandlerOutcome.Abandoned)
        {
            // Abandonment can repeat for every frame while a superseded plan stays active; the condition itself is
            // reported once through processing health, so the per-frame record stays at Debug.
            _logger.CaptureLaneAbandoned(lease.Lane, siloEvidenceRestored ? "raw-evidence-revalidated" : reason);
        }
        else
        {
            _logger.CaptureLaneTerminal(lease.Lane, "quarantined", reason);
        }
        _laneTelemetry?.RecordAcknowledgement(
            lease,
            actualOutcome,
            System.Diagnostics.Stopwatch.GetElapsedTime(started));
        await RefreshLaneStateAsync(CancellationToken.None).ConfigureAwait(false);
        await RefreshHeldStateAsync(cancellationToken).ConfigureAwait(false);
        return actualOutcome;
    }

    public async ValueTask ReleaseAsync(CaptureLaneLease lease, CancellationToken cancellationToken)
    {
        await _laneStore.ReleaseAsync(lease, cancellationToken).ConfigureAwait(false);
        await RefreshHeldStateAsync(cancellationToken).ConfigureAwait(false);
        await RefreshLaneStateAsync(cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<IReadOnlyList<CaptureLaneBacklog>> ReadBacklogsAsync(CancellationToken cancellationToken)
        => _laneStore.ReadBacklogsAsync(cancellationToken);

    internal Task<bool> HasActiveMeteorDrainWorkAsync(CancellationToken cancellationToken)
        => _journal.HasActiveMeteorDrainWorkAsync(cancellationToken);

    private static string FailureReason(Exception exception) => exception switch
    {
        RawIngressConflictException => "conflict",
        UnauthorizedAccessException => "permission",
        InvalidDataException => "integrity",
        InvalidOperationException => "invalid-state",
        IOException => "io",
        Microsoft.Data.Sqlite.SqliteException => "sqlite",
        OperationCanceledException => "canceled",
        _ => "unexpected"
    };

    private FileStream AcquireProcessLock()
    {
        var path = Path.Combine(Path.GetFullPath(_options.RawIngressRoot), "journal", "raw-ingress.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        RawIngressFileStore.EnsureNoSymbolicLinks(_options.RawIngressRoot, path);
        var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.WriteThrough);
        try
        {
            RawIngressFileStore.EnsureNoSymbolicLinks(_options.RawIngressRoot, path);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private void EnsureCapacity(long payloadLength)
    {
        _state.RecordCapturePayloadBytes(payloadLength);
        StorageCapacity capacity;
        try
        {
            capacity = _capacityProvider.GetCapacity(_options.RawIngressRoot);
        }
        catch
        {
            _capacityRevalidationRequired = true;
            SetAvailabilityPreservingTotals(RawIngressAvailability.Unhealthy, "capacity-probe-failed");
            throw;
        }
        var requiredBytes = checked(payloadLength + _options.RawIngressReserveBytes);
        if (capacity.AvailableBytes < requiredBytes)
        {
            _capacityRevalidationRequired = true;
            Interlocked.Exchange(ref _minimumRecoveryCapacityBytes, requiredBytes);
            SetAvailabilityPreservingTotals(RawIngressAvailability.Unhealthy, "capacity-exhausted");
            throw new IOException("Raw ingress does not have enough available capacity for the next capture.");
        }
        _capacityRevalidationRequired = false;
        Interlocked.Exchange(ref _minimumRecoveryCapacityBytes, 0);
    }

    private void RevalidateCapacityAfterFailure()
    {
        if (!_capacityRevalidationRequired)
        {
            return;
        }
        var capacity = _capacityProvider.GetCapacity(_options.RawIngressRoot);
        var requiredBytes = Interlocked.Read(ref _minimumRecoveryCapacityBytes);
        if (requiredBytes > 0 && capacity.AvailableBytes < requiredBytes)
        {
            throw new IOException("Raw ingress capacity has not recovered enough for the last refused capture.");
        }
        _capacityRevalidationRequired = false;
        Interlocked.Exchange(ref _minimumRecoveryCapacityBytes, 0);
    }

    private void SetAvailabilityPreservingTotals(RawIngressAvailability availability, string reason)
        => _state.UpdateBaseStatus(availability, reason);

    private async Task SetFailureAvailabilityAsync(string reason)
    {
        try
        {
            var held = await _journal.ReadHeldTotalsAsync(CancellationToken.None).ConfigureAwait(false);
            var health = await _journal.ReadHealthTotalsAsync(CancellationToken.None).ConfigureAwait(false);
            _state.Set(
                RawIngressAvailability.Unhealthy,
                reason,
                held.Count,
                held.Bytes,
                health.QuarantineCount,
                health.QuarantineBytes,
                held.Oldest);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            SetAvailabilityPreservingTotals(RawIngressAvailability.Unhealthy, reason);
        }
    }

    private async Task RefreshHeldStateAsync(CancellationToken cancellationToken)
    {
        var held = await _journal.ReadHeldTotalsAsync(cancellationToken).ConfigureAwait(false);
        _state.UpdateBaseHeldData(held.Count, held.Bytes, held.Oldest);
    }

    private async ValueTask<CaptureLaneLease?> ClaimCoreAsync(
        CaptureLaneDefinition lane,
        string owner,
        CameraModuleConfig fallbackConfiguration,
        long started,
        CancellationToken cancellationToken)
    {
        using var activity = CaptureLaneTelemetry.ActivitySource.StartActivity("capture-lanes.claim");
        var lease = await _laneStore.ClaimAsync(
            lane, owner, fallbackConfiguration, cancellationToken).ConfigureAwait(false);
        _laneTelemetry?.RecordClaim(
            lane,
            lease is not null,
            System.Diagnostics.Stopwatch.GetElapsedTime(started));
        activity?.SetTag("lane", lane.Name);
        activity?.SetTag("result", lease is null ? "empty" : "claimed");
        activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Ok);
        if (lease is not null)
        {
            _logger.CaptureLaneClaimed(lane.Name, lease.Attempt);
            if (lease.Attempt > 1)
            {
                _logger.CaptureLaneRecovered(lane.Name, lease.Attempt);
            }
        }
        await RefreshLaneStateAsync(cancellationToken).ConfigureAwait(false);
        return lease;
    }

    private async Task RefreshLaneStateAsync(CancellationToken cancellationToken)
    {
        if (_laneState is null)
        {
            return;
        }
        try
        {
            _faultInjector.BeforeLaneStateRefresh();
            var prior = _laneState.Snapshot;
            _laneState.Update(await _laneStore.ReadBacklogsAsync(cancellationToken).ConfigureAwait(false));
            _laneState.ClearUnhealthy("lane-state-unavailable");
            var current = _laneState.Snapshot;
            if (current.Availability != prior.Availability || !string.Equals(current.Reason, prior.Reason, StringComparison.Ordinal))
            {
                if (current.Availability == CaptureLaneAvailability.Healthy)
                {
                    if (_logger.IsEnabled(LogLevel.Information))
                    {
                        _logger.CaptureLanePressureRecovered(current.Availability.ToString());
                    }
                }
                else
                {
                    _logger.CaptureLanePressureChanged(current.Availability.ToString(), current.Reason);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            _laneState.SetUnhealthy("lane-state-unavailable");
            throw;
        }
    }

    public async ValueTask RefreshOperationsQueueSnapshotsAsync(CancellationToken cancellationToken)
    {
        await RefreshHeldStateAsync(cancellationToken).ConfigureAwait(false);
        await RefreshLaneStateAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string NormalizeLaneReason(string reason)
        => !string.IsNullOrWhiteSpace(reason) && reason.Length <= 64 &&
           reason.All(static character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-')
            ? reason
            : "handler-failure";

    /// <summary>
    /// The interruption-bearing maintenance entry for a deletion or move this initialization makes, held while capture is paused.
    /// Admission initialization waits for the first raw-ingress initialization, so no pause can be acknowledged before
    /// that one ends, and the durable admission state this journal records decides. A later re-initialization runs
    /// while admission can be paused, so it needs a maintenance lease, which it takes without initializing admission.
    /// </summary>
    private async ValueTask<Capture.CaptureMaintenanceEntry> EnterInitializationMaintenanceAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _completedInitializations) > 0 && _maintenanceGate is not null)
            return _maintenanceGate.EnterIfInitialized();
        return await _journal.HasDurablePauseAsync(cancellationToken).ConfigureAwait(false)
            ? new Capture.CaptureMaintenanceEntry(null, Capture.CaptureAdmissionState.Paused)
            : default;
    }

    private Capture.CaptureAdmissionState HeldBy()
        => Volatile.Read(ref _completedInitializations) > 0 && _maintenanceGate?.HeldBy is { } state &&
           state != Capture.CaptureAdmissionState.Unavailable
            ? state
            : Capture.CaptureAdmissionState.Paused;

    /// <summary>Runs the reconciliation a held initialization deferred, on the next operation after capture opens.</summary>
    private void RunDeferredMaintenance()
    {
        if (Volatile.Read(ref _maintenanceDeferred)) Volatile.Write(ref _initialized, false);
    }

    public void Dispose()
    {
        if (_maintenanceGate is not null) _maintenanceGate.CaptureRunning -= RunDeferredMaintenance;
        _initializeGate.Dispose();
        _acceptGate.Dispose();
        _processLock?.Dispose();
    }
}
