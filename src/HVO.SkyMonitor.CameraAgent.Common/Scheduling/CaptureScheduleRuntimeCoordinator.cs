using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.Modules;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace HVO.SkyMonitor.CameraAgent.Common.Scheduling;

public sealed record CaptureScheduleRuntimeSnapshot(
    CaptureScheduleRevisionSnapshot Revision,
    string? PendingRevisionId,
    CameraModuleConfig Configuration,
    CaptureSchedulePreview Preview,
    CaptureLocationProvenance Location)
{
    public CaptureScheduleDecision? CurrentDecision { get; init; }

    public long? PreparedStateVersion { get; init; }

    internal CaptureSchedulePreview? AdmissionExpansion { get; init; }

    internal CaptureSchedulePreview AdmissionPolicy => AdmissionExpansion ?? Preview;
}

public sealed record CaptureScheduleGrant(
    CaptureScheduleRevisionSnapshot Revision,
    CaptureScheduleSetpointProfile Profile,
    string ProfileKey,
    CaptureScheduleDecision Decision,
    CaptureScheduleAdmissionEvidence Evidence)
{
    public bool AdmissionWasInterrupted { get; init; }

    public long AdmissionStateVersion { get; init; }
}

public readonly record struct CaptureScheduleCaptureContext(
    CaptureScheduleRuntimeSnapshot Snapshot,
    CancellationToken RevisionChanged);

public sealed record CaptureScheduleOperatorState(
    long StateVersion,
    CaptureScheduleRevisionSnapshot ActiveRevision,
    CaptureScheduleRevisionSnapshot? PendingRevision,
    IReadOnlyList<CaptureScheduleRevisionSnapshot> History,
    CaptureScheduleDecision Decision,
    CaptureSchedulePreview Preview,
    IReadOnlyList<CaptureScheduleOverride> Overrides,
    string FileConfigurationProfileSha256 = "");

public sealed class CaptureScheduleRuntimeCoordinator(
    SqliteCaptureScheduleStore store,
    CaptureAdmissionCoordinator admissionCoordinator,
    RawIngressState rawIngressState,
    CaptureLaneState captureLaneState,
    ICaptureProcessingPipelineFactory pipelineFactory,
    TimeProvider timeProvider,
    ISolarEventCalculator? solarEventCalculator = null,
    ICameraModuleConfigurationValidator? moduleConfigurationValidator = null,
    IProcessingGraphOperations? graphOperations = null) : IDisposable
{
    internal const int OperatorHistoryCount = 20;
    private static readonly TimeSpan MaximumClosedPoll = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MinimumPoll = TimeSpan.FromMilliseconds(1);
    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed",
        Justification = "The dependency injection container owns the schedule store.")]
    private readonly SqliteCaptureScheduleStore _store = store;
    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed",
        Justification = "The dependency injection container owns the admission coordinator.")]
    private readonly CaptureAdmissionCoordinator _admissionCoordinator = admissionCoordinator;
    private readonly RawIngressState _rawIngressState = rawIngressState;
    private readonly CaptureLaneState _captureLaneState = captureLaneState;
    private readonly ICaptureProcessingPipelineFactory _pipelineFactory = pipelineFactory;
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly ISolarEventCalculator _solarEvents = solarEventCalculator ?? new AstronomyEngineSolarEventCalculator();
    private readonly ICameraModuleConfigurationValidator? _moduleConfigurationValidator = moduleConfigurationValidator;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _stateGate = new();
    private CaptureScheduleRuntimeSnapshot? _snapshot;
    private CancellationTokenSource _revisionChanged = new();

    public CaptureScheduleRuntimeSnapshot? Snapshot => Volatile.Read(ref _snapshot);

    public CancellationToken RevisionChanged => _revisionChanged.Token;

    public CaptureScheduleCaptureContext CaptureContext
    {
        get
        {
            lock (_stateGate)
            {
                return new CaptureScheduleCaptureContext(
                    _snapshot ?? throw new InvalidOperationException("Capture schedule runtime is not initialized."),
                    _revisionChanged.Token);
            }
        }
    }

    public async Task<CaptureScheduleRuntimeSnapshot> InitializeAsync(
        CameraModuleConfig configuration,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (Snapshot is { } current)
        {
            return current;
        }
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Snapshot is { } initialized)
            {
                return initialized;
            }
            var durable = await _store.InitializeRuntimeAsync(configuration,
                candidate => ValidateConfiguration(candidate), cancellationToken).ConfigureAwait(false);
            var activeConfiguration = durable.ActiveRevision.Profile.ApplyTo(configuration);
            ValidateConfiguration(activeConfiguration, activeProfile: true);
            var snapshot = await CreateSnapshotAsync(
                durable.ActiveRevision,
                durable.PendingRevision?.RevisionId,
                activeConfiguration,
                _timeProvider.GetUtcNow(),
                cancellationToken)
                .ConfigureAwait(false);
            lock (_stateGate)
            {
                Volatile.Write(ref _snapshot, snapshot);
            }
            return snapshot;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<CaptureScheduleRuntimeSnapshot> PrepareStartupAsync(CaptureScheduleRevisionSnapshot revision,
        CameraModuleConfig configuration, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(revision);
        ArgumentNullException.ThrowIfNull(configuration);
        ValidateConfiguration(configuration);
        var state = await _store.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        if (state.PendingRevision?.RevisionId != revision.RevisionId ||
            Snapshot?.Revision.RevisionId != state.ActiveRevision.RevisionId)
        {
            throw new CaptureScheduleStoreConflictException("The pending schedule changed before startup preparation.");
        }
        var prepared = await CreateSnapshotAsync(revision, null, configuration, _timeProvider.GetUtcNow(),
            cancellationToken).ConfigureAwait(false);
        return prepared with { PreparedStateVersion = state.Version };
    }

    public Task CommitPreparedStartupAsync(CaptureScheduleRuntimeSnapshot prepared,
        Func<CancellationToken, Task> commit, CancellationToken cancellationToken)
        => CommitPreparedAttachmentAsync(prepared, commit, cancellationToken);

    internal async Task<CaptureScheduleCaptureContext> CommitPreparedAttachmentAsync(CaptureScheduleRuntimeSnapshot prepared,
        Func<CancellationToken, Task> commit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        ArgumentNullException.ThrowIfNull(commit);
        return await _admissionCoordinator.ExecuteConfigurationBoundaryAsync(async token =>
            {
                await _gate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    var state = await _store.GetSnapshotAsync(token).ConfigureAwait(false);
                    if (prepared.PreparedStateVersion != state.Version ||
                        state.PendingRevision?.RevisionId != prepared.Revision.RevisionId ||
                        Snapshot?.Revision.RevisionId != state.ActiveRevision.RevisionId)
                    {
                        throw new CaptureScheduleStoreConflictException("The schedule changed before startup commit.");
                    }
                    try
                    {
                        await commit(token).ConfigureAwait(false);
                        CancellationTokenSource previous;
                        CaptureScheduleCaptureContext committed;
                        lock (_stateGate)
                        {
                            Volatile.Write(ref _snapshot, prepared);
                            previous = Interlocked.Exchange(ref _revisionChanged, new CancellationTokenSource());
                            committed = new(prepared, _revisionChanged.Token);
                        }
                        try
                        {
                            await previous.CancelAsync().ConfigureAwait(false);
                        }
                        finally
                        {
                            previous.Dispose();
                        }
                        return committed;
                    }
                    catch
                    {
                        _admissionCoordinator.FailClosed();
                        throw;
                    }
                }
                finally
                {
                    _gate.Release();
                }
            }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<CaptureScheduleGrant> WaitForGrantAsync(CancellationToken cancellationToken)
    {
        var admissionWasInterrupted = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = Snapshot ?? throw new InvalidOperationException("Capture schedule runtime is not initialized.");
            var now = _timeProvider.GetUtcNow().ToUniversalTime();
            snapshot = await EnsurePreviewAsync(snapshot, now, cancellationToken).ConfigureAwait(false);
            var overrides = await _store.GetActiveOverridesAsync(
                snapshot.Revision.RevisionId, now, cancellationToken).ConfigureAwait(false);
            var admissionSnapshot = _admissionCoordinator.Snapshot;
            var decision = CaptureScheduleEvaluator.Evaluate(
                snapshot.Revision.Definition,
                snapshot.AdmissionPolicy,
                new CaptureScheduleEvaluationRequest(
                    now,
                    ResolveSafetyState(_rawIngressState.Snapshot, _captureLaneState.Snapshot),
                    admissionSnapshot.State != CaptureAdmissionState.Running,
                    overrides));
            if (!await RecordDecisionAsync(snapshot, decision, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }
            if (decision.Admitted)
            {
                return CreateGrant(snapshot, decision, admissionSnapshot.Version) with
                {
                    AdmissionWasInterrupted = admissionWasInterrupted
                };
            }
            admissionWasInterrupted = true;
            var delay = decision.NextTransitionUtc is { } transition
                ? transition - now
                : MaximumClosedPoll;
            delay = Min(Max(delay, MinimumPoll), MaximumClosedPoll);
            await Task.Delay(delay, _timeProvider, cancellationToken).ConfigureAwait(false);
        }
    }

    internal async Task<CaptureScheduleGrant?> ConfirmGrantAsync(
        CaptureScheduleGrant grant,
        string admissionId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(grant);
        var snapshot = Snapshot;
        if (snapshot is null || !string.Equals(
                snapshot.Revision.RevisionId, grant.Revision.RevisionId, StringComparison.Ordinal))
        {
            return null;
        }
        var now = _timeProvider.GetUtcNow().ToUniversalTime();
        snapshot = await EnsurePreviewAsync(snapshot, now, cancellationToken).ConfigureAwait(false);
        var overrides = await _store.GetActiveOverridesAsync(
            snapshot.Revision.RevisionId, now, cancellationToken).ConfigureAwait(false);
        var admissionSnapshot = _admissionCoordinator.Snapshot;
        var decision = CaptureScheduleEvaluator.Evaluate(
            snapshot.Revision.Definition,
            snapshot.AdmissionPolicy,
            new CaptureScheduleEvaluationRequest(
                now,
                ResolveSafetyState(_rawIngressState.Snapshot, _captureLaneState.Snapshot),
                admissionSnapshot.State != CaptureAdmissionState.Running,
                overrides));
        if (!await RecordDecisionAsync(snapshot, decision, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }
        if (!decision.Admitted ||
            !string.Equals(decision.SetpointProfileId, grant.Profile.Id, StringComparison.Ordinal) ||
            !string.Equals(decision.Interval?.Id, grant.Decision.Interval?.Id, StringComparison.Ordinal) ||
            !string.Equals(decision.OverrideId, grant.Decision.OverrideId, StringComparison.Ordinal) ||
            snapshot.Configuration.CenteredExposure is not null &&
                (decision.OpenSegment != grant.Decision.OpenSegment || decision.DecisionUtc < grant.Decision.DecisionUtc))
        {
            return null;
        }
        var consumed = await _store.GrantAdmissionAsync(
            admissionId,
            snapshot.Revision.RevisionId,
            decision.ConsumeOneShotOverride ? decision.OverrideId : null,
            decision.DecisionUtc,
            cancellationToken).ConfigureAwait(false);
        return consumed
            ? CreateGrant(snapshot, decision, admissionSnapshot.Version) with
            {
                AdmissionWasInterrupted = grant.AdmissionWasInterrupted ||
                    grant.AdmissionStateVersion != admissionSnapshot.Version
            }
            : null;
    }

    public async Task<CaptureScheduleStoreSnapshot> StageAsync(
        LocalCaptureProfileDefinition profile,
        string idempotencyKey,
        long? expectedVersion,
        string actor,
        string? reason,
        CancellationToken cancellationToken)
        => await StageCoreAsync(
            profile, basisRevisionId: null, idempotencyKey, expectedVersion, actor, reason, cancellationToken)
            .ConfigureAwait(false);

    public async Task<CaptureScheduleStoreSnapshot> StageFromBasisAsync(
        LocalCaptureProfileDefinition profile,
        string basisRevisionId,
        string idempotencyKey,
        long? expectedVersion,
        string actor,
        string? reason,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(basisRevisionId);
        return await StageCoreAsync(
            profile, basisRevisionId, idempotencyKey, expectedVersion, actor, reason, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<CaptureScheduleStoreSnapshot> StageCoreAsync(
        LocalCaptureProfileDefinition profile,
        string? basisRevisionId,
        string idempotencyKey,
        long? expectedVersion,
        string actor,
        string? reason,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = Snapshot ?? throw new InvalidOperationException("Capture schedule runtime is not initialized.");
            void ValidateNewProfile() => ValidateConfiguration(profile.ApplyTo(current.Configuration));
            var result = basisRevisionId is null
                ? await _store.StageWithCurrentAsync(
                    profile,
                    idempotencyKey,
                    expectedVersion,
                    actor,
                    reason,
                    cancellationToken,
                    ValidateNewProfile).ConfigureAwait(false)
                : await _store.StageWithCurrentFromBasisAsync(
                    profile,
                    basisRevisionId,
                    idempotencyKey,
                    expectedVersion,
                    actor,
                    reason,
                    cancellationToken,
                    ValidateNewProfile)
                    .ConfigureAwait(false);
            lock (_stateGate)
            {
                Volatile.Write(ref _snapshot, current with
                {
                    PendingRevisionId = result.Current.PendingRevision?.RevisionId
                });
            }
            return result.Receipt;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Projects the current schedule without recording an admission evaluation.</summary>
    public Task<CaptureScheduleOperatorState> GetOperatorStateAsync(CancellationToken cancellationToken)
        => GetOperatorStateAsync(readOnly: false, cancellationToken);

    /// <summary>Projects a warm schedule without publishing rollover previews or initializing durable state.</summary>
    public Task<CaptureScheduleOperatorState> ReadOperatorStateAsync(CancellationToken cancellationToken)
        => GetOperatorStateAsync(readOnly: true, cancellationToken);

    private async Task<CaptureScheduleOperatorState> GetOperatorStateAsync(
        bool readOnly, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = Snapshot ?? throw new InvalidOperationException("Capture schedule runtime is not initialized.");
            var now = _timeProvider.GetUtcNow().ToUniversalTime();
            if (readOnly)
            {
                if (now < current.Preview.PreviewStartUtc || now >= current.Preview.PreviewEndUtc)
                {
                    current = await CreateSnapshotAsync(current.Revision, current.PendingRevisionId,
                        current.Configuration, now, cancellationToken, persistPreview: false).ConfigureAwait(false);
                }
            }
            else
            {
                current = await EnsurePreviewAsync(current, now, cancellationToken).ConfigureAwait(false);
            }

            var overrides = await _store.GetActiveOverridesAsync(
                current.Revision.RevisionId, now, readOnly, cancellationToken).ConfigureAwait(false);
            var decision = CaptureScheduleEvaluator.Evaluate(
                current.Revision.Definition,
                current.AdmissionPolicy,
                new CaptureScheduleEvaluationRequest(
                    now,
                    ResolveSafetyState(_rawIngressState.Snapshot, _captureLaneState.Snapshot),
                    _admissionCoordinator.Snapshot.State != CaptureAdmissionState.Running,
                    overrides));
            var durableState = await _store.GetOperatorStateAsync(OperatorHistoryCount, cancellationToken, readOnly).ConfigureAwait(false);
            var durable = durableState.Snapshot;
            if (!string.Equals(
                    durable.ActiveRevision.RevisionId,
                    current.Revision.RevisionId,
                    StringComparison.Ordinal) ||
                !string.Equals(
                    Snapshot?.Revision.RevisionId,
                    current.Revision.RevisionId,
                    StringComparison.Ordinal))
            {
                continue;
            }
            return new CaptureScheduleOperatorState(
                durable.Version,
                durable.ActiveRevision,
                durable.PendingRevision,
                durableState.History,
                decision,
                current.Preview,
                overrides,
                durableState.FileConfigurationProfileSha256);
        }
    }

    /// <summary>
    /// Expands the active schedule over local calendar days starting at <paramref name="firstLocalDate"/>,
    /// for callers that need the expected windows of a past or future night (the observing-day page,
    /// #988). The active revision is what would have admitted captures on that night only if it was
    /// active then; the caller states that caveat. Returns null before the runtime initializes.
    /// </summary>
    public CaptureSchedulePreview? ExpandActive(DateOnly firstLocalDate, int dayCount)
    {
        if (dayCount is < 1 or > 31)
        {
            throw new ArgumentOutOfRangeException(nameof(dayCount));
        }
        var current = Snapshot;
        if (current is null)
        {
            return null;
        }
        var now = _timeProvider.GetUtcNow().ToUniversalTime();
        var observer = current.Configuration.ResolveObservatory(now);
        var timeZone = TimeZoneInfo.FindSystemTimeZoneById(observer.TimeZoneId);
        return CaptureScheduleIntervalExpander.Expand(
            current.Revision.Profile.Schedule, firstLocalDate, dayCount, timeZone, observer, _solarEvents);
    }

    public CaptureSchedulePreview Preview(LocalCaptureProfileDefinition profile, int dayCount)
        => PreviewCore(profile, dayCount, basis: null);

    public CaptureSchedulePreview Preview(LocalCaptureProfileDefinition profile, int dayCount, LocalCaptureProfileDefinition basis)
    {
        ArgumentNullException.ThrowIfNull(basis);
        return PreviewCore(profile, dayCount, basis);
    }

    private CaptureSchedulePreview PreviewCore(LocalCaptureProfileDefinition profile, int dayCount, LocalCaptureProfileDefinition? basis)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (dayCount is < 1 or > 31)
        {
            throw new ArgumentOutOfRangeException(nameof(dayCount));
        }
        var current = Snapshot ?? throw new InvalidOperationException("Capture schedule runtime is not initialized.");
        ValidateSubmittedProfile(profile);
        CaptureProcessingPipelineFactory.EnsureRetiredStepsAreCarriedForward(
            profile.ProcessingSteps, (basis ?? current.Revision.Profile).ProcessingSteps);
        var candidate = profile.ApplyTo(current.Configuration);
        ValidateConfiguration(candidate);
        var now = _timeProvider.GetUtcNow().ToUniversalTime();
        var observer = candidate.ResolveObservatory(now);
        var timeZone = TimeZoneInfo.FindSystemTimeZoneById(observer.TimeZoneId);
        var localDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, timeZone).DateTime);
        return CaptureScheduleIntervalExpander.Expand(
            profile.Schedule, localDate, dayCount, timeZone, observer, _solarEvents);
    }

    /// <summary>
    /// Replays a recorded revision command with its original action before considering a fresh version check.
    /// The store verifies the complete command and the runtime keeps the current durable state, not the old receipt.
    /// </summary>
    public async Task<CaptureScheduleStoreSnapshot?> TryReplayRevisionAsync(
        string revisionId,
        string idempotencyKey,
        long? expectedVersion,
        string actor,
        string? reason,
        CancellationToken cancellationToken)
    {
        var command = await _store.FindRevisionCommandAsync(idempotencyKey, cancellationToken).ConfigureAwait(false);
        if (command is not { } recorded) return null;
        // The settings enum accepts case-insensitive choices and resolves them to the stored identifier.
        var target = string.Equals(revisionId, recorded.RevisionId, StringComparison.OrdinalIgnoreCase)
            ? recorded.RevisionId
            : revisionId;
        // A recorded command is immutable: this call can only replay or reject its content. Do not prepare or
        // publish its old configuration at a capture boundary; the runtime must keep the current revision.
        var result = recorded.Rollback
            ? await _store.RollbackWithCurrentAsync(target, idempotencyKey, expectedVersion, actor, reason,
                cancellationToken).ConfigureAwait(false)
            : await _store.ActivateWithCurrentAsync(target, idempotencyKey, expectedVersion, actor, reason,
                cancellationToken).ConfigureAwait(false);
        return result.Receipt;
    }

    public async Task<CaptureScheduleStoreSnapshot> ActivateAsync(
        string revisionId,
        string idempotencyKey,
        long? expectedVersion,
        string actor,
        string? reason,
        CancellationToken cancellationToken)
        => (await ActivateWithDispositionAsync(
            revisionId, idempotencyKey, expectedVersion, actor, reason, cancellationToken)
            .ConfigureAwait(false)).Receipt;

    /// <summary>Activates a revision and preserves the store's atomic replay disposition.</summary>
    public Task<CaptureScheduleMutationResult> ActivateWithDispositionAsync(
        string revisionId,
        string idempotencyKey,
        long? expectedVersion,
        string actor,
        string? reason,
        CancellationToken cancellationToken)
        => ApplyRevisionAsync(
            revisionId, idempotencyKey, expectedVersion, actor, reason, rollback: false, cancellationToken);

    public async Task<CaptureScheduleStoreSnapshot> RollbackAsync(
        string revisionId,
        string idempotencyKey,
        long? expectedVersion,
        string actor,
        string? reason,
        CancellationToken cancellationToken)
        => (await RollbackWithDispositionAsync(
            revisionId, idempotencyKey, expectedVersion, actor, reason, cancellationToken)
            .ConfigureAwait(false)).Receipt;

    /// <summary>Rolls back a revision and preserves the store's atomic replay disposition.</summary>
    public Task<CaptureScheduleMutationResult> RollbackWithDispositionAsync(
        string revisionId,
        string idempotencyKey,
        long? expectedVersion,
        string actor,
        string? reason,
        CancellationToken cancellationToken)
        => ApplyRevisionAsync(
            revisionId, idempotencyKey, expectedVersion, actor, reason, rollback: true, cancellationToken);

    private async Task<CaptureScheduleMutationResult> ApplyRevisionAsync(
        string revisionId,
        string idempotencyKey,
        long? expectedVersion,
        string actor,
        string? reason,
        bool rollback,
        CancellationToken cancellationToken)
    {
        var current = Snapshot ?? throw new InvalidOperationException("Capture schedule runtime is not initialized.");
        var target = await _store.GetRevisionAsync(revisionId, cancellationToken).ConfigureAwait(false);
        var targetConfiguration = target.Profile.ApplyTo(current.Configuration);
        ValidateConfiguration(targetConfiguration);
        var prepared = await CreateSnapshotAsync(
            target,
            current.PendingRevisionId,
            targetConfiguration,
            _timeProvider.GetUtcNow(),
            cancellationToken).ConfigureAwait(false);
        return await _admissionCoordinator.ExecuteConfigurationBoundaryAsync(
            async boundaryToken =>
            {
                await _gate.WaitAsync(boundaryToken).ConfigureAwait(false);
                try
                {
                    var latest = Snapshot ?? throw new InvalidOperationException("Capture schedule runtime is not initialized.");
                    if (latest.Revision.RevisionId != current.Revision.RevisionId ||
                        !ReferenceEquals(latest.Configuration, current.Configuration))
                    {
                        throw new CaptureScheduleStoreConflictException("The active schedule changed before activation.");
                    }
                    var result = rollback
                        ? await _store.RollbackWithCurrentAsync(
                            revisionId, idempotencyKey, expectedVersion, actor, reason, boundaryToken).ConfigureAwait(false)
                        : await _store.ActivateWithCurrentAsync(
                            revisionId, idempotencyKey, expectedVersion, actor, reason, boundaryToken).ConfigureAwait(false);
                    var actual = result.Current;
                    if (string.Equals(actual.ActiveRevision.RevisionId, target.RevisionId, StringComparison.Ordinal) &&
                        !string.Equals(latest.Revision.RevisionId, target.RevisionId, StringComparison.Ordinal))
                    {
                        CancellationTokenSource priorSignal;
                        lock (_stateGate)
                        {
                            Volatile.Write(ref _snapshot, prepared with
                            {
                                PendingRevisionId = actual.PendingRevision?.RevisionId
                            });
                            priorSignal = Interlocked.Exchange(
                                ref _revisionChanged, new CancellationTokenSource());
                        }
                        try
                        {
                            await priorSignal.CancelAsync().ConfigureAwait(false);
                        }
                        finally
                        {
                            priorSignal.Dispose();
                        }
                    }
                    return result;
                }
                finally
                {
                    _gate.Release();
                }
            },
            cancellationToken).ConfigureAwait(false);
    }

    internal static CaptureScheduleSafetyState ResolveSafetyState(
        RawIngressSnapshot ingress,
        CaptureLaneSnapshot lanes)
    {
        if (ingress.Availability == RawIngressAvailability.Unhealthy)
        {
            return ingress.Reason is "capacity-probe-failed" or "capacity-exhausted"
                ? CaptureScheduleSafetyState.StorageUnavailable
                : CaptureScheduleSafetyState.IngressUnavailable;
        }
        if (lanes.Availability == CaptureLaneAvailability.Unhealthy)
        {
            return CaptureScheduleSafetyState.RequiredLaneUnavailable;
        }
        if (ingress.Availability == RawIngressAvailability.Initializing ||
            lanes.Availability == CaptureLaneAvailability.Initializing)
        {
            return CaptureScheduleSafetyState.Unknown;
        }
        return CaptureScheduleSafetyState.Available;
    }

    public void Dispose()
    {
        _revisionChanged.Dispose();
        _gate.Dispose();
    }

    private async Task<CaptureScheduleRuntimeSnapshot> EnsurePreviewAsync(
        CaptureScheduleRuntimeSnapshot snapshot,
        DateTimeOffset utc,
        CancellationToken cancellationToken)
    {
        if (utc >= snapshot.Preview.PreviewStartUtc && utc < snapshot.Preview.PreviewEndUtc)
        {
            return snapshot;
        }
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = Snapshot ?? throw new InvalidOperationException("Capture schedule runtime is not initialized.");
            if (!string.Equals(current.Revision.RevisionId, snapshot.Revision.RevisionId, StringComparison.Ordinal))
            {
                return current;
            }
            if (utc >= current.Preview.PreviewStartUtc && utc < current.Preview.PreviewEndUtc)
            {
                return current;
            }
            var refreshed = await CreateSnapshotAsync(
                current.Revision,
                current.PendingRevisionId,
                current.Configuration,
                utc,
                cancellationToken).ConfigureAwait(false);
            refreshed = refreshed with { CurrentDecision = current.CurrentDecision };
            lock (_stateGate)
            {
                Volatile.Write(ref _snapshot, refreshed);
            }
            return refreshed;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<CaptureScheduleRuntimeSnapshot> CreateSnapshotAsync(
        CaptureScheduleRevisionSnapshot revision,
        string? pendingRevisionId,
        CameraModuleConfig configuration,
        DateTimeOffset utc,
        CancellationToken cancellationToken,
        bool persistPreview = true)
    {
        var effectiveProfileSha256 = LocalCaptureProfileContract.ComputeEffectiveSha256(configuration);
        if (!string.Equals(revision.ProfileSha256, effectiveProfileSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                "The capture schedule revision identity does not match its effective runtime configuration.");
        }
        var location = configuration.DeploymentLocation?.ToProvenance()
            ?? throw new InvalidOperationException("A validated deployment location is required for capture scheduling.");
        var observer = configuration.ResolveObservatory(utc);
        var timeZone = TimeZoneInfo.FindSystemTimeZoneById(observer.TimeZoneId);
        var localDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utc, timeZone).DateTime);
        var preview = persistPreview
            ? await _store.TryReadPreviewAsync(revision, location, utc, cancellationToken).ConfigureAwait(false)
            : null;
        if (preview is null)
        {
            preview = CaptureScheduleIntervalExpander.Expand(
                revision.Definition, localDate, 1, timeZone, observer, _solarEvents);
            if (persistPreview)
                await _store.PersistPreviewAsync(revision, location, preview, cancellationToken).ConfigureAwait(false);
        }
        CaptureSchedulePreview? admissionExpansion = null;
        if (configuration.CenteredExposure is not null)
        {
            // A selected window can cover four local days. An always-open fallback
            // can also span the gap to the previous or next weekly window.
            var padding = revision.Definition.LegacyAlwaysOpen && revision.Definition.WeeklyWindows.Count > 0 ? 11 : 4;
            var firstDate = localDate.AddDays(-padding);
            var start = CaptureScheduleTimeZone.ResolveDay(firstDate, timeZone).StartUtc;
            if (persistPreview)
            {
                admissionExpansion = await _store.TryReadPreviewAsync(revision, location, utc,
                    CaptureScheduleIntervalExpander.AdmissionAlgorithmVersion, start, cancellationToken).ConfigureAwait(false);
            }
            if (admissionExpansion is null)
            {
                admissionExpansion = CaptureScheduleIntervalExpander.ExpandAdmission(
                    revision.Definition, firstDate, 2 * padding + 1, timeZone, observer, _solarEvents);
                if (persistPreview)
                    await _store.PersistPreviewAsync(revision, location, admissionExpansion, cancellationToken).ConfigureAwait(false);
            }
        }
        return new CaptureScheduleRuntimeSnapshot(revision, pendingRevisionId, configuration, preview, location)
        {
            AdmissionExpansion = admissionExpansion
        };
    }

    private void ValidateConfiguration(CameraModuleConfig configuration, bool activeProfile = false)
    {
        try
        {
            FileCameraAgentConfigurationLoader.ValidateConfig(configuration);
            _moduleConfigurationValidator?.Validate(configuration);
            configuration = graphOperations?.ExpandConfiguredProfile(configuration) ?? configuration;
            // Schedule and named-rig edits can carry forward a saved pipeline verbatim.
            // Omit retired nodes during validation without rewriting that pipeline.
            var graph = activeProfile
                ? _pipelineFactory.CreateActiveProfileGraph(configuration)
                : _pipelineFactory.CreateBootstrapGraph(configuration);
            graph.DisposeSteps();
        }
        catch (CaptureProfileCompatibilityException)
        {
            throw;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or
            JsonException or NotSupportedException or ValidationException)
        {
            throw new CaptureProfileCompatibilityException(
                "The local capture profile is incompatible with this CameraAgent.", exception);
        }
    }

    private static void ValidateSubmittedProfile(LocalCaptureProfileDefinition profile)
    {
        var validation = LocalCaptureProfileContract.Validate(profile);
        if (!validation.IsValid)
        {
            throw new ArgumentException(
                $"The local capture profile is invalid ({validation.FieldPath}).",
                nameof(profile));
        }
    }

    private async Task<bool> RecordDecisionAsync(
        CaptureScheduleRuntimeSnapshot snapshot,
        CaptureScheduleDecision decision,
        CancellationToken cancellationToken)
    {
        try
        {
            await _store.RecordDecisionAsync(
                snapshot.Revision.RevisionId, decision, cancellationToken).ConfigureAwait(false);
        }
        catch (CaptureScheduleStoreConflictException)
        {
            return false;
        }
        lock (_stateGate)
        {
            if (_snapshot is not { } current || !string.Equals(
                    current.Revision.RevisionId, snapshot.Revision.RevisionId, StringComparison.Ordinal))
            {
                return false;
            }
            Volatile.Write(ref _snapshot, current with { CurrentDecision = decision });
        }
        return true;
    }

    private static CaptureScheduleGrant CreateGrant(
        CaptureScheduleRuntimeSnapshot snapshot,
        CaptureScheduleDecision decision,
        long admissionStateVersion)
    {
        var interval = decision.Interval ?? throw new InvalidOperationException("An admitted schedule decision needs an interval.");
        var profile = snapshot.Revision.Definition.SetpointProfiles.Single(item =>
            string.Equals(item.Id, decision.SetpointProfileId, StringComparison.Ordinal));
        var policy = snapshot.AdmissionPolicy;
        var segment = snapshot.AdmissionExpansion is not null ? decision.OpenSegment : null;
        var legacy = segment is not null && interval.Source == CaptureScheduleIntervalSource.LegacyCompatibility;
        var start = segment?.StartUtc ?? (legacy ? decision.DecisionUtc : interval.StartUtc);
        var end = segment?.EndUtc ?? interval.EndUtc;
        if (legacy && snapshot.Revision.Definition.WeeklyWindows.Count > 0 && end > policy.PreviewEndUtc)
        {
            // The shutter request cannot extend beyond the evaluated recurring policy.
            // This dispatch limit does not enter the durable continuity segment.
            end = policy.PreviewEndUtc;
        }
        var evidence = new CaptureScheduleAdmissionEvidence(
            CaptureScheduleAdmissionEvidence.CurrentSchemaVersion,
            snapshot.Revision.RevisionId,
            snapshot.Revision.ScheduleSha256,
            snapshot.Revision.ProfileSha256,
            profile.Id,
            decision.Reason,
            interval.Source,
            decision.DecisionUtc,
            start,
            end,
            interval.Id,
            policy.ExpansionAlgorithmVersion,
            policy.ExpansionSha256,
            policy.TimeZoneRuleSha256,
            snapshot.Location.LocationId,
            snapshot.Location.Version,
            interval.SolarAlgorithmVersion ??
                (policy.SolarAlgorithmVersion == "none" ? null : policy.SolarAlgorithmVersion),
            decision.OverrideId);
        return new CaptureScheduleGrant(
            snapshot.Revision,
            profile,
            string.Concat(snapshot.Revision.RevisionId, ":", profile.Id),
            decision,
            evidence)
        {
            AdmissionStateVersion = admissionStateVersion
        };
    }

    private static TimeSpan Max(TimeSpan left, TimeSpan right) => left >= right ? left : right;

    private static TimeSpan Min(TimeSpan left, TimeSpan right) => left <= right ? left : right;
}
