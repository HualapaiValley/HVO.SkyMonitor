using System.Security.Cryptography;
using HVO.SkyMonitor.CameraAgent.Common.Deployment;
using System.Text;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;

namespace HVO.SkyMonitor.CameraAgent.Common.Capture;

public enum CaptureAdmissionState
{
    Initializing,
    Running,
    PauseRequested,
    Paused,
    Unavailable
}

internal enum CaptureBoundaryKind
{
    Exposure,
    Motor,
    MotorCleanup,
    Configuration
}

public sealed record CaptureAdmissionSnapshot(
    CaptureAdmissionState State,
    long Version,
    DateTimeOffset UpdatedUtc,
    bool IsInitialized);

public sealed record CaptureControlCommandResult(
    CaptureAdmissionState State,
    long Version,
    bool Changed,
    bool Replayed,
    DateTimeOffset RequestedUtc,
    DateTimeOffset CompletedUtc);

/// <summary>
/// One durable pause or resume command as the operator receipts list shows it. The idempotency key and payload hash
/// are deliberately omitted; <see cref="Actor"/> is the stored actor string and must be mapped before display.
/// </summary>
public sealed record CaptureControlCommandRecord(
    CaptureAdmissionState TargetState,
    string Actor,
    string? Reason,
    bool IsComplete,
    CaptureAdmissionState? ResultState,
    bool Changed,
    DateTimeOffset RequestedUtc,
    DateTimeOffset? CompletedUtc);

public sealed class CaptureControlValidationException : InvalidOperationException
{
    public CaptureControlValidationException()
    {
    }

    public CaptureControlValidationException(string message) : base(message)
    {
    }

    public CaptureControlValidationException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

public sealed class CaptureControlConflictException : InvalidOperationException
{
    public CaptureControlConflictException()
    {
    }

    public CaptureControlConflictException(string message) : base(message)
    {
    }

    public CaptureControlConflictException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

public sealed class CaptureAdmissionUnavailableException : InvalidOperationException
{
    public CaptureAdmissionUnavailableException()
        : base("Capture admission is unavailable because durable publication did not complete.")
    {
    }

    public CaptureAdmissionUnavailableException(string message)
        : base(message)
    {
    }

    public CaptureAdmissionUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

public sealed class CaptureAdmissionCoordinator : IDisposable
{
    public const int MaxRecentCommands = 50;
    private const int GateRunning = 1;
    private const int GateClosed = 2;
    private readonly IRawCaptureIngress _rawCaptureIngress;
    private readonly SqliteCaptureControlStore _store;
    private readonly CaptureControlTelemetry _telemetry;
    private readonly CaptureRuntimeState? _captureRuntimeState;
    private readonly CaptureMaintenanceGate? _maintenance;
    private readonly bool _pauseFreshOnStartup;
    private readonly TransientDetectionOptions _transientOptions;
    private readonly IConfiguration? _configuration;
    private readonly SemaphoreSlim _initializeGate = new(1, 1);
    private readonly SemaphoreSlim _commandGate = new(1, 1);
    private readonly object _drainGate = new();
    private readonly object _maintenanceGate = new();
    private TaskCompletionSource _runningSignal = NewSignal();
    private TaskCompletionSource? _drainedSignal;
    private CaptureAdmissionSnapshot _snapshot;
    private int _gateState;
    private int _inFlight;
    private int _maintenanceInFlight;
    private readonly HashSet<CaptureMaintenanceLease> _maintenanceLeases = [];
    private TaskCompletionSource? _maintenanceDrainedSignal;
    private int _failedPublicationDuringDrain;
    private int _failClosed;
    // Written only under the command gate. A sweep defers normal exposures between its bounded operations.
    private bool _focusHold;
    private bool _awaitingEvidenceRecovery;
    private bool _disposed;
    private readonly FirstBootPauseIdentity? _firstBootPause;

    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "The DI container owns the lifecycle intent store.")]
    private readonly CameraAgentControlStore? _lifecycleControls;
    private readonly CaptureLaneState? _laneState;

    public CaptureAdmissionCoordinator(
        IRawCaptureIngress rawCaptureIngress,
        IOptions<CameraAgentHostOptions> options,
        TimeProvider timeProvider,
        CaptureControlTelemetry telemetry,
        CaptureRuntimeState? captureRuntimeState = null,
        CaptureMaintenanceGate? maintenanceGate = null,
        CameraAgentControlStore? lifecycleControls = null,
        IConfiguration? configuration = null,
        CaptureLaneState? laneState = null)
    {
        ArgumentNullException.ThrowIfNull(rawCaptureIngress);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(telemetry);
        _rawCaptureIngress = rawCaptureIngress;
        _telemetry = telemetry;
        _captureRuntimeState = captureRuntimeState;
        _maintenance = maintenanceGate;
        _lifecycleControls = lifecycleControls;
        _laneState = laneState;
        var configured = options.Value;
        _transientOptions = configured.TransientDetection;
        _configuration = configuration;
        _pauseFreshOnStartup = configured.ProvisioningStartupGate.Enabled;
        _firstBootPause = configured.FirstBootPause.Identity;
        _store = new SqliteCaptureControlStore(
            Path.Combine(Path.GetFullPath(configured.RawIngressRoot), "journal", "raw-ingress.db"),
            configured.RawIngressSqliteBusyTimeoutSeconds,
            timeProvider);
        _snapshot = new CaptureAdmissionSnapshot(
            CaptureAdmissionState.Initializing,
            0,
            timeProvider.GetUtcNow(),
            false);
        // Last, once every field is set: code admission depends on reaches the barrier through the gate.
        maintenanceGate?.Attach(this);
    }

    public CaptureAdmissionSnapshot Snapshot => Volatile.Read(ref _snapshot);

    internal Task CaptureRunningSignal => Volatile.Read(ref _runningSignal).Task;

    public async ValueTask InitializeAsync(CancellationToken cancellationToken)
    {
        if (Snapshot.IsInitialized)
        {
            return;
        }

        await _initializeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Snapshot.IsInitialized)
            {
                return;
            }

            if (_lifecycleControls is not null)
                await _lifecycleControls.ReadAsync(cancellationToken).ConfigureAwait(false);
            var evidenceReady = await _rawCaptureIngress.InitializeForOperationsAsync(cancellationToken).ConfigureAwait(false);
            if (!evidenceReady && Volatile.Read(ref _awaitingEvidenceRecovery)) return;
            var recovered = await _store.InitializeAsync(_pauseFreshOnStartup, cancellationToken, _firstBootPause).ConfigureAwait(false);
            Volatile.Write(ref _awaitingEvidenceRecovery, !evidenceReady);
            SetSnapshot(evidenceReady ? recovered : recovered with { State = CaptureAdmissionState.Unavailable, IsInitialized = false });
            if (evidenceReady && recovered.State == CaptureAdmissionState.Running)
            {
                OpenGate();
            }
            else
            {
                CloseGate();
            }
        }
        catch
        {
            CloseGate();
            var current = Snapshot;
            Volatile.Write(ref _snapshot, current with
            {
                State = CaptureAdmissionState.Unavailable,
                UpdatedUtc = DateTimeOffset.UtcNow,
                IsInitialized = false
            });
            throw;
        }
        finally
        {
            _initializeGate.Release();
        }
    }

    public const string MeteorModeConfigurationKey = "CameraAgent:TransientDetection:Mode";
    private const string MeteorRequiredConfigurationKey = "CameraAgent:TransientDetection:Required";
    private const string MeteorTimeoutConfigurationKey = "CameraAgent:TransientDetection:CandidateTimeoutMinutes";

    /// <summary>Holds the capture command gate across a meteor policy drain check and its settings write.</summary>
    public async Task<T> DuringMeteorDrainAsync<T>(Func<string?, CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        await _commandGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var blocked = await ReadMeteorDrainBlockAsync(cancellationToken).ConfigureAwait(false);
            return await action(blocked, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _commandGate.Release();
        }
    }

    public async ValueTask<string?> ReadMeteorDrainBlockAsync(CancellationToken cancellationToken)
    {
        if (_transientOptions.Mode != TransientOperatingMode.Edge)
            return null;
        if (Snapshot is not { IsInitialized: true, State: CaptureAdmissionState.Paused })
            return "Pause capture on the Control page before turning the meteor lane off or changing its Required or Candidate timeout setting.";

        if (_rawCaptureIngress is not RawCaptureIngress ingress)
            return "The durable meteor-lane backlog could not be verified.";
        return await ingress.HasActiveMeteorDrainWorkAsync(cancellationToken).ConfigureAwait(false)
            ? "The meteor lane has pending or unresolved durable work. Resolve quarantined work and let the lane drain before changing its policy."
            : null;
    }

    /// <summary>
    /// Enters one destructive maintenance pass (retention, derived-product or projected-scene stage cleanup), or
    /// returns <see langword="null"/> when capture admission is not running and maintenance deletions are held.
    /// </summary>
    /// <remarks>
    /// A pass holds the lease for everything it might delete, including any lock it waits for. A pause closes the
    /// admission gate before it is made durable, so no new lease is granted after that, and it waits for every
    /// outstanding lease before it reports itself complete. Acknowledging a pause is therefore a deletion barrier.
    /// </remarks>
    internal async ValueTask<CaptureMaintenanceLease?> TryEnterMaintenanceAsync(CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        lock (_maintenanceGate)
        {
            var snapshot = Snapshot;
            if (!snapshot.IsInitialized || snapshot.State != CaptureAdmissionState.Running ||
                Volatile.Read(ref _gateState) != GateRunning)
            {
                return null;
            }
            var lease = new CaptureMaintenanceLease(this);
            _maintenanceLeases.Add(lease);
            _maintenanceInFlight++;
            return lease;
        }
    }

    /// <summary>
    /// The non-initializing form of <see cref="TryEnterMaintenanceAsync"/>, for a deletion on a path admission
    /// initialization itself waits for: before admission is initialized it grants nothing.
    /// </summary>
    internal CaptureMaintenanceLease? TryEnterMaintenanceIfInitialized()
    {
        lock (_maintenanceGate)
        {
            var snapshot = Snapshot;
            if (!snapshot.IsInitialized || snapshot.State != CaptureAdmissionState.Running ||
                Volatile.Read(ref _gateState) != GateRunning)
            {
                return null;
            }
            var lease = new CaptureMaintenanceLease(this);
            _maintenanceLeases.Add(lease);
            _maintenanceInFlight++;
            return lease;
        }
    }

    private void ReleaseMaintenance(CaptureMaintenanceLease lease)
    {
        lock (_maintenanceGate)
        {
            _maintenanceLeases.Remove(lease);
            if (--_maintenanceInFlight == 0)
            {
                _maintenanceDrainedSignal?.TrySetResult();
                _maintenanceDrainedSignal = null;
            }
        }
    }

    private Task WaitForMaintenanceDrainAsync()
    {
        lock (_maintenanceGate)
        {
            if (_maintenanceInFlight == 0)
            {
                return Task.CompletedTask;
            }
            _maintenanceDrainedSignal ??= NewSignal();
            return _maintenanceDrainedSignal.Task;
        }
    }

    internal ValueTask<CaptureAdmissionLease> EnterAsync(CancellationToken cancellationToken)
    {
        if (TryEnter())
        {
            return ValueTask.FromResult(new CaptureAdmissionLease(this));
        }
        return WaitToEnterAsync(cancellationToken);
    }

    public Task<CaptureControlCommandResult> PauseAsync(
        string idempotencyKey,
        long? expectedVersion,
        string actor,
        string? reason,
        CancellationToken cancellationToken)
        => ExecuteCommandAsync(
            CaptureControlTarget.Paused,
            idempotencyKey,
            expectedVersion,
            actor,
            reason,
            cancellationToken);

    public Task<CaptureControlCommandResult> ResumeAsync(
        string idempotencyKey,
        long? expectedVersion,
        string actor,
        string? reason,
        CancellationToken cancellationToken)
        => ExecuteCommandAsync(
            CaptureControlTarget.Running,
            idempotencyKey,
            expectedVersion,
            actor,
            reason,
            cancellationToken);

    /// <summary>
    /// Reads the most recent durable pause and resume commands, newest first. The read is bounded by
    /// <paramref name="limit"/> through the table's insertion order and never scans the full command history.
    /// </summary>
    public async Task<IReadOnlyList<CaptureControlCommandRecord>> GetRecentCommandsAsync(
        int limit,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, MaxRecentCommands);
        ObjectDisposedException.ThrowIf(_disposed, this);
        _ = await _rawCaptureIngress.InitializeForOperationsAsync(cancellationToken).ConfigureAwait(false);
        return await _store.ReadRecentCommandsAsync(limit, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The installer-owned first-boot pause of a Silo-layout instance (#1966), or null when none is configured. Read-only:
    /// it reports whether the seeded pause exists, is still the latest accepted command, and whether its first resume
    /// has been accepted.
    /// </summary>
    public async Task<FirstBootPauseStatus?> ReadFirstBootPauseAsync(CancellationToken cancellationToken)
    {
        if (_firstBootPause is not { } seed) return null;
        ObjectDisposedException.ThrowIf(_disposed, this);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        return await _store.ReadFirstBootPauseAsync(seed, cancellationToken).ConfigureAwait(false);
    }

    public FirstBootPauseIdentity? FirstBootPause => _firstBootPause;

    /// <summary>Reads a completed, changed pause only while it remains the latest accepted capture command.</summary>
    public Task<long?> ReadCompletedPauseVersionAsync(string idempotencyKey, long expectedVersion, string actor,
        CancellationToken cancellationToken) => _store.ReadCompletedPauseVersionAsync(idempotencyKey, expectedVersion, actor, cancellationToken);

    internal const string LifecycleAdmissionConflictMessage =
        "An installer lifecycle operation is pending; wait for its terminal receipt before starting capture work.";

    internal async Task EnsureLifecycleCaptureAllowedAsync(CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        ThrowIfLifecycleAdmissionHeld();
        ThrowIfMeteorRestartPending();
    }

    private void ThrowIfMeteorRestartPending()
    {
        if (_transientOptions.Mode != TransientOperatingMode.Edge)
            return;

        if ((Enum.TryParse<TransientOperatingMode>(_configuration?[MeteorModeConfigurationKey], true, out var mode) &&
                mode == TransientOperatingMode.Off) ||
            (bool.TryParse(_configuration?[MeteorRequiredConfigurationKey], out var required) && required != _transientOptions.Required) ||
            (int.TryParse(_configuration?[MeteorTimeoutConfigurationKey], System.Globalization.CultureInfo.InvariantCulture, out var timeout) &&
                timeout != _transientOptions.CandidateTimeoutMinutes))
        {
            throw new CaptureControlConflictException("Restart to apply the staged meteor policy or revert the change before resuming capture.");
        }
    }

    private void ThrowIfLifecycleAdmissionHeld()
    {
        if (_lifecycleControls?.AdmissionHeld == true)
            throw new CaptureControlConflictException(LifecycleAdmissionConflictMessage);
    }

    internal Task<T> ExecuteCaptureBoundaryAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
        => ExecuteBoundaryAsync(CaptureBoundaryKind.Exposure, action, cancellationToken);

    internal async Task FailFocusClosedAsync()
    {
        await _commandGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            FailClosed();
            _captureRuntimeState?.CaptureFailed("focus-restoration-unverified");
        }
        finally { _commandGate.Release(); }
    }

    internal async Task WithFocusHoldAsync(Func<Task> operation, CancellationToken cancellationToken)
    {
        await ExecuteCaptureBoundaryAsync(token =>
        {
            token.ThrowIfCancellationRequested();
            if (_focusHold || Snapshot.State == CaptureAdmissionState.Unavailable)
                throw new CaptureControlConflictException("Capture admission is unavailable for motorized focus.");
            _focusHold = true;
            return Task.FromResult(true);
        }, cancellationToken).ConfigureAwait(false);
        try
        {
            await operation().ConfigureAwait(false);
        }
        finally
        {
            await _commandGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                _focusHold = false;
                if (Snapshot.State == CaptureAdmissionState.Running) OpenGate();
            }
            finally
            {
                _commandGate.Release();
            }
        }
    }

    /// <summary>Serializes configuration publication without admitting an exposure, including module startup during verification.</summary>
    internal Task<T> ExecuteConfigurationBoundaryAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
        => ExecuteBoundaryAsync(CaptureBoundaryKind.Configuration, action, cancellationToken);

    internal async Task<T> ExecuteBoundaryAsync<T>(CaptureBoundaryKind kind,
        Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (!Snapshot.IsInitialized) throw new CaptureAdmissionUnavailableException("Raw evidence requires audited recovery.");
        await _commandGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var reopen = Snapshot.State == CaptureAdmissionState.Running;
        try
        {
            var motorOperation = kind is CaptureBoundaryKind.Motor or CaptureBoundaryKind.MotorCleanup;
            var requireLifecycleAdmission = kind is not (CaptureBoundaryKind.Configuration or CaptureBoundaryKind.MotorCleanup);
            if (motorOperation && Snapshot.State == CaptureAdmissionState.Unavailable)
                throw new CaptureAdmissionUnavailableException();
            if (kind != CaptureBoundaryKind.Configuration && _focusHold != motorOperation)
                throw new CaptureControlConflictException("A motorized focus session has exclusive capture admission.");
            if (requireLifecycleAdmission)
            {
                ThrowIfLifecycleAdmissionHeld();
                ThrowIfMeteorRestartPending();
            }
            Interlocked.Exchange(ref _failedPublicationDuringDrain, 0);
            CloseGate();
            await WaitForDrainAsync(cancellationToken).ConfigureAwait(false);
            if (Volatile.Read(ref _failedPublicationDuringDrain) != 0)
            {
                FailClosed();
                _captureRuntimeState?.CaptureFailed("activation-publication-failed");
                throw new CaptureAdmissionUnavailableException();
            }
            // A lifecycle claim may arrive while scheduled exposures finish draining. This is the admission boundary;
            // once the action starts, the existing command gate lets a later pause wait for it without cancelling it.
            if (requireLifecycleAdmission)
            {
                ThrowIfLifecycleAdmissionHeld();
                ThrowIfMeteorRestartPending();
            }
            return await action(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (reopen && Snapshot.State == CaptureAdmissionState.Running)
            {
                OpenGate();
            }
            _commandGate.Release();
        }
    }

    internal void FailClosed()
    {
        Interlocked.Exchange(ref _failClosed, 1);
        CloseGate();
        SetSnapshot(Snapshot with { State = CaptureAdmissionState.Unavailable, UpdatedUtc = DateTimeOffset.UtcNow });
    }

    private async Task<CaptureControlCommandResult> ExecuteCommandAsync(
        CaptureControlTarget target,
        string idempotencyKey,
        long? expectedVersion,
        string actor,
        string? reason,
        CancellationToken cancellationToken,
        CapturePauseOwnership? requiredPause = null)
    {
        ValidateCommand(idempotencyKey, expectedVersion, actor, reason);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (!Snapshot.IsInitialized) throw new CaptureAdmissionUnavailableException("Raw evidence requires audited recovery.");
        await _commandGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _failClosed) != 0)
            {
                throw new CaptureAdmissionUnavailableException("Capture admission requires verified restart recovery.");
            }
            if (target == CaptureControlTarget.Running) ThrowIfMeteorRestartPending();
            if (target == CaptureControlTarget.Running && _lifecycleControls is not null)
            {
                var authority = await _lifecycleControls.ReadResumeAuthorityAsync(actor, cancellationToken).ConfigureAwait(false);
                if (!authority.Allowed)
                    throw new CaptureControlConflictException(LifecycleAdmissionConflictMessage);
                if (authority.PauseOwner is { } owner)
                {
                    if (requiredPause is not null)
                        throw new CaptureControlConflictException(LifecycleAdmissionConflictMessage);
                    requiredPause = new CapturePauseOwnership(
                        $"lifecycle:{owner.OperationId:D}:pause", owner.ExpectedCaptureVersion, actor);
                }
            }
            var prior = Snapshot;
            if (target == CaptureControlTarget.Paused)
            {
                Interlocked.Exchange(ref _failedPublicationDuringDrain, 0);
                CloseGate();
            }

            CaptureControlStoreResult started;
            try
            {
                started = await _store.BeginAsync(
                    target,
                    idempotencyKey,
                    expectedVersion,
                    actor,
                    reason,
                    cancellationToken, requiredPause, _firstBootPause).ConfigureAwait(false);
            }
            catch
            {
                if (target == CaptureControlTarget.Paused && Snapshot.State == CaptureAdmissionState.Running)
                {
                    OpenGate();
                }
                throw;
            }

            if (started.IsReplay)
            {
                ApplyGate(prior.State);
                _telemetry.RecordAdmissionCommand(target.ToString(), "replayed");
                return ToResult(started, true);
            }

            SetSnapshot(started.Snapshot);
            if (started.IsComplete)
            {
                ApplyGate(started.Snapshot.State);
                _telemetry.RecordAdmissionCommand(target.ToString(), started.Changed ? "changed" : "no-op");
                return ToResult(started, false);
            }

            // Once PauseRequested is durable, request cancellation must not leave capture admission half-drained.
            await WaitForDrainAsync(CancellationToken.None).ConfigureAwait(false);
            // The pause is acknowledged only after every destructive maintenance pass that entered while admission was
            // running has finished, and none can enter once the gate is closed, so no deletion follows the acknowledgement.
            await WaitForMaintenanceDrainAsync().ConfigureAwait(false);
            if (Volatile.Read(ref _failedPublicationDuringDrain) != 0)
            {
                FailClosed();
                _captureRuntimeState?.CaptureFailed("pause-publication-failed");
                _telemetry.RecordAdmissionCommand("Paused", "unavailable");
                throw new CaptureAdmissionUnavailableException();
            }
            var completed = await _store.CompletePauseAsync(idempotencyKey, CancellationToken.None).ConfigureAwait(false);
            SetSnapshot(completed.Snapshot);
            _telemetry.RecordAdmissionCommand("Paused", "changed");
            return ToResult(completed, false);
        }
        finally
        {
            _commandGate.Release();
        }
    }

    private static CaptureControlCommandResult ToResult(CaptureControlStoreResult result, bool replayed)
        => new(
            result.Snapshot.State,
            result.Snapshot.Version,
            result.Changed,
            replayed,
            result.RequestedUtc,
            result.CompletedUtc ?? result.RequestedUtc);

    private void ApplyGate(CaptureAdmissionState state)
    {
        if (state == CaptureAdmissionState.Running)
        {
            OpenGate();
        }
        else
        {
            CloseGate();
        }
    }

    private Task? StoragePressureRelease => (_rawCaptureIngress as RawCaptureIngress)?.SiloAdmissionPressureRelease;

    private Task? AdmissionPressureRelease => StoragePressureRelease ?? _laneState?.LiveAdmissionRelease;

    private bool CanEnter() => Volatile.Read(ref _gateState) == GateRunning &&
        _lifecycleControls?.AdmissionHeld != true && AdmissionPressureRelease is null;

    private bool TryEnter()
    {
        if (!CanEnter())
        {
            return false;
        }
        Interlocked.Increment(ref _inFlight);
        if (CanEnter())
        {
            return true;
        }
        Release(published: true);
        return false;
    }

    private async ValueTask<CaptureAdmissionLease> WaitToEnterAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _awaitingEvidenceRecovery))
            {
                await InitializeAsync(cancellationToken).ConfigureAwait(false);
                if (Volatile.Read(ref _awaitingEvidenceRecovery))
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
                    continue;
                }
            }
            if (_lifecycleControls?.AdmissionHeld == true)
                await _lifecycleControls.WaitForAdmissionReleaseAsync(cancellationToken).ConfigureAwait(false);
            if (AdmissionPressureRelease is { } pressureRelease)
            {
                await pressureRelease.WaitAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }
            var signal = CaptureRunningSignal;
            if (TryEnter())
            {
                return new CaptureAdmissionLease(this);
            }
            await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void CloseGate()
    {
        CaptureMaintenanceLease[] leases;
        lock (_maintenanceGate)
        {
            if (Interlocked.Exchange(ref _gateState, GateClosed) == GateRunning)
            {
                Volatile.Write(ref _runningSignal, NewSignal());
            }
            leases = _maintenanceLeases.ToArray();
        }
        // Cancellation callbacks run outside admission's lock. Each lease serializes interruption with its disposal.
        // Signalling never releases a lease: an active deletion must finish before the pause can be acknowledged.
        foreach (var lease in leases) lease.RequestInterruption();
    }

    private void OpenGate()
    {
        if (_focusHold || Volatile.Read(ref _failClosed) != 0)
        {
            return;
        }
        // Callers open admission only after Running has committed durably.
        Volatile.Write(ref _gateState, GateRunning);
        Volatile.Read(ref _runningSignal).TrySetResult();
        _maintenance?.NotifyRunning();
    }

    private Task WaitForDrainAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _inFlight) == 0)
        {
            return Task.CompletedTask;
        }
        lock (_drainGate)
        {
            if (_inFlight == 0)
            {
                return Task.CompletedTask;
            }
            _drainedSignal ??= NewSignal();
            return _drainedSignal.Task.WaitAsync(cancellationToken);
        }
    }

    private void Release(bool published)
    {
        if (!published && Volatile.Read(ref _gateState) == GateClosed)
        {
            Interlocked.Exchange(ref _failedPublicationDuringDrain, 1);
        }
        if (Interlocked.Decrement(ref _inFlight) != 0)
        {
            return;
        }
        lock (_drainGate)
        {
            _drainedSignal?.TrySetResult();
            _drainedSignal = null;
        }
    }

    private void SetSnapshot(CaptureAdmissionSnapshot snapshot)
        => Volatile.Write(ref _snapshot, snapshot);

    private static TaskCompletionSource NewSignal()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void ValidateCommand(
        string idempotencyKey,
        long? expectedVersion,
        string actor,
        string? reason)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 128)
        {
            throw new CaptureControlValidationException("Idempotency key is required and must not exceed 128 characters.");
        }
        if (expectedVersion < 0)
        {
            throw new CaptureControlValidationException("Expected version must not be negative.");
        }
        if (string.IsNullOrWhiteSpace(actor) || actor.Length > 128)
        {
            throw new CaptureControlValidationException("Actor is required and must not exceed 128 characters.");
        }
        if (reason?.Length > 512)
        {
            throw new CaptureControlValidationException("Reason must not exceed 512 characters.");
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _initializeGate.Dispose();
        _commandGate.Dispose();
    }

    /// <summary>One destructive maintenance pass admitted while capture was running; disposing it releases the pass.</summary>
    internal sealed class CaptureMaintenanceLease(CaptureAdmissionCoordinator owner) : IDisposable
    {
        private int _disposed;
        private readonly CancellationTokenSource _interruption = new();

        internal CancellationToken InterruptionToken => _interruption.Token;

        internal void RequestInterruption()
        {
            lock (_interruption)
            {
                if (_disposed == 0) _interruption.Cancel();
            }
        }

        public void Dispose()
        {
            lock (_interruption)
            {
                if (_disposed != 0) return;
                _disposed = 1;
                _interruption.Dispose();
            }
            owner.ReleaseMaintenance(this);
        }
    }

    [SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "The readonly lease implements IDisposable and delegates idempotent disposal to shared reference state so struct copies cannot double-release admission.")]
    internal readonly struct CaptureAdmissionLease : IDisposable
    {
        private readonly CaptureAdmissionLeaseState? _state;

        internal CaptureAdmissionLease(CaptureAdmissionCoordinator owner) => _state = new(owner);

        internal void MarkPublished() => _state?.MarkPublished();

        internal void MarkNoPublicationRequired() => _state?.MarkNoPublicationRequired();

        public void Dispose() => _state?.Dispose();
    }

    private sealed class CaptureAdmissionLeaseState(CaptureAdmissionCoordinator owner) : IDisposable
    {
        private int _published;
        private int _publicationRequired = 1;
        private int _disposed;

        internal void MarkPublished() => Volatile.Write(ref _published, 1);

        internal void MarkNoPublicationRequired() => Volatile.Write(ref _publicationRequired, 0);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Release(
                    Volatile.Read(ref _published) != 0 || Volatile.Read(ref _publicationRequired) == 0);
            }
        }
    }
}

internal sealed record CapturePauseOwnership(string IdempotencyKey, long? ExpectedVersion, string Actor, string? Reason = null);

/// <summary>
/// Read-only status of a Silo-layout instance's installer-owned first-boot pause (#1966). <see cref="InForce"/> means
/// the seeded pause is still the latest accepted capture command, so only its first resume can lift it.
/// </summary>
public sealed record FirstBootPauseStatus(Guid Id, bool Seeded, bool InForce, bool Resumed, string State, long Version);

internal enum CaptureControlTarget
{
    Running,
    Paused
}

internal sealed record CaptureControlStoreResult(
    CaptureAdmissionSnapshot Snapshot,
    bool Changed,
    bool IsReplay,
    bool IsComplete,
    DateTimeOffset RequestedUtc,
    DateTimeOffset? CompletedUtc);

internal sealed class SqliteCaptureControlStore(
    string databasePath,
    int busyTimeoutSeconds,
    TimeProvider timeProvider)
{
    private readonly string _databasePath = Path.GetFullPath(databasePath);
    private readonly int _busyTimeoutSeconds = busyTimeoutSeconds;
    private readonly TimeProvider _timeProvider = timeProvider;

    internal async Task<CaptureAdmissionSnapshot> InitializeAsync(
        bool pauseFreshOnStartup,
        CancellationToken cancellationToken,
        FirstBootPauseIdentity? firstBootPause = null)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = BeginImmediate(connection);
        var snapshot = await ReadStateAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        var now = UtcNow();
        if (firstBootPause is not null && snapshot.State == CaptureAdmissionState.Running && snapshot.Version == 0)
        {
            // The raw-ingress schema transaction seeds the first-boot pause (#1966), so a configured instance whose
            // committed state is still running at version 0 was created without it. Admission stays closed rather than
            // pausing late over a state that was durably open.
            throw new InvalidDataException("The first-boot pause is missing from a fresh capture control state.");
        }
        if (snapshot.State == CaptureAdmissionState.PauseRequested)
        {
            snapshot = await UpdateStateAsync(
                connection, transaction, CaptureAdmissionState.Paused, snapshot.Version + 1, now, cancellationToken)
                .ConfigureAwait(false);
        }
        else if (pauseFreshOnStartup && snapshot.State == CaptureAdmissionState.Running && snapshot.Version == 0)
        {
            snapshot = await UpdateStateAsync(
                connection, transaction, CaptureAdmissionState.Paused, 1, now, cancellationToken)
                .ConfigureAwait(false);
        }
        using (var recover = connection.CreateCommand())
        {
            recover.Transaction = transaction;
            recover.CommandText = """
                UPDATE capture_control_commands
                SET status = 'completed', result_state = $state, result_version = $version,
                    changed = 1, completed_unix_ms = $completed
                WHERE status = 'pending';
                """;
            recover.Parameters.AddWithValue("$state", StoreState(snapshot.State));
            recover.Parameters.AddWithValue("$version", snapshot.Version);
            recover.Parameters.AddWithValue("$completed", now.ToUnixTimeMilliseconds());
            await recover.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return snapshot;
    }

    internal async Task<CaptureControlStoreResult> BeginAsync(
        CaptureControlTarget target,
        string idempotencyKey,
        long? expectedVersion,
        string actor,
        string? reason,
        CancellationToken cancellationToken,
        CapturePauseOwnership? requiredPause = null,
        FirstBootPauseIdentity? firstBootPause = null)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = BeginImmediate(connection);
        var payloadHash = PayloadHash(target, expectedVersion, actor, reason);
        var replay = await ReadCommandAsync(
            connection, transaction, idempotencyKey, payloadHash, target, expectedVersion, actor, reason, cancellationToken)
            .ConfigureAwait(false);
        if (replay is not null)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return replay with { IsReplay = true };
        }

        var current = await ReadStateAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        if (expectedVersion.HasValue && expectedVersion.Value != current.Version)
        {
            throw new CaptureControlConflictException("Capture control version does not match the expected version.");
        }

        if (target == CaptureControlTarget.Running && firstBootPause is { } seed)
        {
            // Read under this write transaction. While the seeded pause is the latest accepted command, it is the only
            // pause in force and only its own first resume may lift it; that resume then passes the owned-pause check
            // below. Once any later command is accepted, including a no-op operator pause, the first resume is refused
            // and the latest command's owner decides, so an intervening pause is never overwritten.
            var seededPauseIsLatest = string.Equals(
                await ReadLatestCommandKeyAsync(connection, transaction, cancellationToken).ConfigureAwait(false),
                seed.PauseKey,
                StringComparison.Ordinal);
            var firstResume = string.Equals(actor, seed.Actor, StringComparison.Ordinal);
            if (firstResume && !seededPauseIsLatest)
                throw new CaptureControlConflictException("A later accepted capture command superseded the installer's first-boot pause.");
            if (!firstResume && seededPauseIsLatest)
                throw new CaptureControlConflictException("The installer's first-boot pause is in force; only its first resume can lift it.");
            if (firstResume)
            {
                if (current.State != CaptureAdmissionState.Paused ||
                    await ReadOwnedLatestPauseVersionAsync(connection, transaction, seed.Actor, cancellationToken).ConfigureAwait(false) != current.Version)
                    throw new CaptureControlConflictException("The installer no longer owns the current capture pause.");
                requiredPause = null;
            }
            else if (current.State != CaptureAdmissionState.Running &&
                     actor.StartsWith(InstallerLifecycleActorPrefix, StringComparison.Ordinal))
            {
                // Under a first-boot profile an installer resume never lifts a pause it does not own, whether or not a
                // lifecycle receipt is active and whatever version it names: a completed, changed pause by the same
                // installer owner must still be the latest accepted command at the current version, read in this write
                // transaction. The owner is the installer operation, so the pause and the resume keep their own keys.
                if (await ReadOwnedLatestPauseVersionAsync(connection, transaction, actor, cancellationToken).ConfigureAwait(false) !=
                    current.Version)
                    throw new CaptureControlConflictException("An installer resume can lift only its own pause while that pause is the latest accepted command.");
            }
        }

        // Accepted no-op commands also supersede intent. Check command order under the same write transaction as resume.
        if (requiredPause is { } owned && (target != CaptureControlTarget.Running || current.State != CaptureAdmissionState.Paused ||
            await ReadOwnedPauseVersionAsync(connection, transaction, owned, cancellationToken)
                .ConfigureAwait(false) != current.Version))
            throw new CaptureControlConflictException("A later accepted capture command superseded the installer's pause.");

        var now = UtcNow();
        var sameTarget = target == CaptureControlTarget.Running
            ? current.State == CaptureAdmissionState.Running
            : current.State is CaptureAdmissionState.Paused or CaptureAdmissionState.PauseRequested;
        if (sameTarget)
        {
            await InsertCommandAsync(
                connection, transaction, idempotencyKey, payloadHash, target, expectedVersion, actor, reason,
                "completed", current.State, current.Version, false, now, now, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new CaptureControlStoreResult(current, false, false, true, now, now);
        }

        var nextState = target == CaptureControlTarget.Running
            ? CaptureAdmissionState.Running
            : CaptureAdmissionState.PauseRequested;
        var next = await UpdateStateAsync(
            connection, transaction, nextState, current.Version + 1, now, cancellationToken).ConfigureAwait(false);
        var complete = target == CaptureControlTarget.Running;
        await InsertCommandAsync(
            connection, transaction, idempotencyKey, payloadHash, target, expectedVersion, actor, reason,
            complete ? "completed" : "pending", complete ? next.State : null, complete ? next.Version : null,
            true, now, complete ? now : null, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new CaptureControlStoreResult(next, true, false, complete, now, complete ? now : null);
    }

    internal async Task<CaptureControlStoreResult> CompletePauseAsync(
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = BeginImmediate(connection);
        var current = await ReadStateAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        if (current.State != CaptureAdmissionState.PauseRequested)
        {
            throw new InvalidDataException("Capture pause completion requires a durable pause request.");
        }
        var now = UtcNow();
        var completed = await UpdateStateAsync(
            connection, transaction, CaptureAdmissionState.Paused, current.Version + 1, now, cancellationToken)
            .ConfigureAwait(false);
        DateTimeOffset requestedUtc;
        using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = """
                UPDATE capture_control_commands
                SET status = 'completed', result_state = 'paused', result_version = $version,
                    completed_unix_ms = $completed
                WHERE idempotency_key = $key AND status = 'pending'
                RETURNING requested_unix_ms;
                """;
            update.Parameters.AddWithValue("$version", completed.Version);
            update.Parameters.AddWithValue("$completed", now.ToUnixTimeMilliseconds());
            update.Parameters.AddWithValue("$key", idempotencyKey);
            var requested = await update.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (requested is null)
            {
                throw new InvalidDataException("The durable capture pause command is missing.");
            }
            requestedUtc = DateTimeOffset.FromUnixTimeMilliseconds(Convert.ToInt64(
                requested, System.Globalization.CultureInfo.InvariantCulture));
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new CaptureControlStoreResult(completed, true, false, true, requestedUtc, now);
    }

    internal async Task<long?> ReadCompletedPauseVersionAsync(string idempotencyKey, long expectedVersion, string actor,
        CancellationToken cancellationToken)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await ReadOwnedPauseVersionAsync(connection, null, new CapturePauseOwnership(idempotencyKey, expectedVersion, actor), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Writes the first-boot pause inside the caller's schema-creation transaction: the control state becomes paused at
    /// version 1 and a completed, changed pause owned by the first-boot identity at expected version 0 is recorded.
    /// </summary>
    internal static async Task SeedFirstBootPauseAsync(
        SqliteConnection connection, SqliteTransaction transaction, FirstBootPauseIdentity seed, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var current = await ReadStateAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        if (current.State != CaptureAdmissionState.Running || current.Version != 0)
            throw new InvalidDataException("The first-boot pause can be seeded only into a new capture control state.");
        _ = await UpdateStateAsync(connection, transaction, CaptureAdmissionState.Paused, 1, now, cancellationToken).ConfigureAwait(false);
        await InsertCommandAsync(
            connection, transaction, seed.PauseKey,
            PayloadHash(CaptureControlTarget.Paused, 0, seed.Actor, FirstBootPauseIdentity.PauseReason),
            CaptureControlTarget.Paused, 0, seed.Actor, FirstBootPauseIdentity.PauseReason,
            "completed", CaptureAdmissionState.Paused, 1, true, now, now, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Install a new owned pause and invalidate every capture-control version from the superseded writer.</summary>
    internal async Task SeedRecoveryPauseAsync(FirstBootPauseIdentity seed, long floor, CancellationToken cancellationToken)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = BeginImmediate(connection);
        var current = await ReadStateAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        var latest = await ReadLatestCommandKeyAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        if (latest == seed.PauseKey && current is { State: CaptureAdmissionState.Paused } && current.Version == floor)
            return;
        if (current.Version >= floor)
            throw new InvalidDataException("The capture-control journal already reached this recovery generation.");
        var now = UtcNow();
        _ = await UpdateStateAsync(connection, transaction, CaptureAdmissionState.Paused, floor, now, cancellationToken).ConfigureAwait(false);
        await InsertCommandAsync(connection, transaction, seed.PauseKey,
            PayloadHash(CaptureControlTarget.Paused, current.Version, seed.Actor, FirstBootPauseIdentity.PauseReason),
            CaptureControlTarget.Paused, current.Version, seed.Actor, FirstBootPauseIdentity.PauseReason,
            "completed", CaptureAdmissionState.Paused, floor, true, now, now, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    internal async Task<FirstBootPauseStatus> ReadFirstBootPauseAsync(FirstBootPauseIdentity seed, CancellationToken cancellationToken,
        bool readOnly = false)
    {
        using var connection = readOnly
            ? await OpenReadOnlyAsync(cancellationToken).ConfigureAwait(false)
            : await OpenAsync(cancellationToken).ConfigureAwait(false);
#pragma warning disable CA1849 // Microsoft.Data.Sqlite exposes deferred transactions only through the synchronous overload.
        using var transaction = readOnly
            ? connection.BeginTransaction(deferred: true)
            : (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
#pragma warning restore CA1849
        var state = await ReadStateAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        var latest = await ReadLatestCommandKeyAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT
              EXISTS(SELECT 1 FROM capture_control_commands WHERE idempotency_key = $pause AND actor = $actor
                       AND status = 'completed' AND changed = 1 AND result_state = 'paused'),
              EXISTS(SELECT 1 FROM capture_control_commands WHERE idempotency_key = $resume AND actor = $actor
                       AND status = 'completed' AND changed = 1 AND result_state = 'running');
            """;
        command.Parameters.AddWithValue("$pause", seed.PauseKey);
        command.Parameters.AddWithValue("$resume", seed.ResumeKey);
        command.Parameters.AddWithValue("$actor", seed.Actor);
        bool seeded;
        bool resumed;
        using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            _ = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            seeded = reader.GetInt64(0) != 0;
            resumed = reader.GetInt64(1) != 0;
        }
        return new FirstBootPauseStatus(
            seed.Id,
            seeded,
            seeded && string.Equals(latest, seed.PauseKey, StringComparison.Ordinal),
            resumed,
            StoreState(state.State),
            state.Version);
    }

    private const string InstallerLifecycleActorPrefix = "installer-lifecycle:";

    private static async Task<long?> ReadOwnedLatestPauseVersionAsync(SqliteConnection connection, SqliteTransaction transaction,
        string actor, CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT result_version FROM capture_control_commands
            WHERE actor = $actor
              AND target_state = 'paused' AND result_state = 'paused' AND status = 'completed' AND changed = 1
              AND rowid = (SELECT MAX(rowid) FROM capture_control_commands);
            """;
        command.Parameters.AddWithValue("$actor", actor);
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is null or DBNull ? null : Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<string?> ReadLatestCommandKeyAsync(SqliteConnection connection, SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT idempotency_key FROM capture_control_commands ORDER BY rowid DESC LIMIT 1;";
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }

    private static async Task<long?> ReadOwnedPauseVersionAsync(SqliteConnection connection, SqliteTransaction? transaction,
        CapturePauseOwnership ownership, CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT result_version FROM capture_control_commands
            WHERE idempotency_key = $key AND actor = $actor AND expected_version IS $expected
              AND ($reason IS NULL OR reason = $reason)
              AND target_state = 'paused' AND result_state = 'paused' AND status = 'completed' AND changed = 1
              AND rowid = (SELECT MAX(rowid) FROM capture_control_commands);
            """;
        command.Parameters.AddWithValue("$key", ownership.IdempotencyKey);
        command.Parameters.AddWithValue("$actor", ownership.Actor);
        command.Parameters.AddWithValue("$expected", ownership.ExpectedVersion is { } expected ? expected : DBNull.Value);
        command.Parameters.AddWithValue("$reason", (object?)ownership.Reason ?? DBNull.Value);
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is null or DBNull ? null : Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    internal async Task<IReadOnlyList<CaptureControlCommandRecord>> ReadRecentCommandsAsync(
        int limit,
        CancellationToken cancellationToken)
    {
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT target_state, actor, reason, status, result_state, changed, requested_unix_ms, completed_unix_ms
            FROM capture_control_commands
            ORDER BY rowid DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", limit);
        var records = new List<CaptureControlCommandRecord>(limit);
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var complete = string.Equals(reader.GetString(3), "completed", StringComparison.Ordinal);
            records.Add(new CaptureControlCommandRecord(
                string.Equals(reader.GetString(0), "running", StringComparison.Ordinal)
                    ? CaptureAdmissionState.Running
                    : CaptureAdmissionState.Paused,
                reader.GetString(1),
                NullableString(reader, 2),
                complete,
                NullableString(reader, 4) is { } resultState ? ParseState(resultState) : null,
                reader.GetInt64(5) != 0,
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(6)),
                NullableLong(reader, 7) is { } completed ? DateTimeOffset.FromUnixTimeMilliseconds(completed) : null));
        }
        return records;
    }

    private static async Task<CaptureControlStoreResult?> ReadCommandAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string idempotencyKey,
        string payloadHash,
        CaptureControlTarget target,
        long? expectedVersion,
        string actor,
        string? reason,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT target_state, expected_version, actor, reason, payload_sha256, status,
                   result_state, result_version, changed, requested_unix_ms, completed_unix_ms
            FROM capture_control_commands
            WHERE idempotency_key = $key;
            """;
        command.Parameters.AddWithValue("$key", idempotencyKey);
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }
        var exact = string.Equals(reader.GetString(0), StoreTarget(target), StringComparison.Ordinal) &&
            NullableLong(reader, 1) == expectedVersion &&
            string.Equals(reader.GetString(2), actor, StringComparison.Ordinal) &&
            NullableString(reader, 3) == reason &&
            string.Equals(reader.GetString(4), payloadHash, StringComparison.Ordinal);
        if (!exact)
        {
            throw new CaptureControlConflictException("Idempotency key is already associated with another command payload.");
        }
        if (!string.Equals(reader.GetString(5), "completed", StringComparison.Ordinal))
        {
            throw new CaptureControlConflictException("Idempotent command completion is still pending.");
        }
        var state = ParseState(reader.GetString(6));
        var version = reader.GetInt64(7);
        var requested = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(9));
        var completed = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(10));
        return new CaptureControlStoreResult(
            new CaptureAdmissionSnapshot(state, version, completed, true),
            reader.GetBoolean(8),
            false,
            true,
            requested,
            completed);
    }

    private static async Task InsertCommandAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string idempotencyKey,
        string payloadHash,
        CaptureControlTarget target,
        long? expectedVersion,
        string actor,
        string? reason,
        string status,
        CaptureAdmissionState? resultState,
        long? resultVersion,
        bool changed,
        DateTimeOffset requestedUtc,
        DateTimeOffset? completedUtc,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO capture_control_commands(
                idempotency_key, target_state, expected_version, actor, reason, payload_sha256,
                status, result_state, result_version, changed, requested_unix_ms, completed_unix_ms)
            VALUES ($key, $target, $expected, $actor, $reason, $payload,
                    $status, $result_state, $result_version, $changed, $requested, $completed);
            """;
        command.Parameters.AddWithValue("$key", idempotencyKey);
        command.Parameters.AddWithValue("$target", StoreTarget(target));
        command.Parameters.AddWithValue("$expected", expectedVersion.HasValue ? expectedVersion.Value : DBNull.Value);
        command.Parameters.AddWithValue("$actor", actor);
        command.Parameters.AddWithValue("$reason", (object?)reason ?? DBNull.Value);
        command.Parameters.AddWithValue("$payload", payloadHash);
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$result_state", resultState is null ? DBNull.Value : StoreState(resultState.Value));
        command.Parameters.AddWithValue("$result_version", resultVersion.HasValue ? resultVersion.Value : DBNull.Value);
        command.Parameters.AddWithValue("$changed", changed ? 1 : 0);
        command.Parameters.AddWithValue("$requested", requestedUtc.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$completed", completedUtc is null ? DBNull.Value : completedUtc.Value.ToUnixTimeMilliseconds());
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<CaptureAdmissionSnapshot> ReadStateAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT state, version, updated_unix_ms FROM capture_control_state WHERE state_key = 1;";
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidDataException("Capture control state is missing.");
        }
        return new CaptureAdmissionSnapshot(
            ParseState(reader.GetString(0)),
            reader.GetInt64(1),
            DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2)),
            true);
    }

    private static async Task<CaptureAdmissionSnapshot> UpdateStateAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CaptureAdmissionState state,
        long version,
        DateTimeOffset updatedUtc,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE capture_control_state
            SET state = $state, version = $version, updated_unix_ms = $updated
            WHERE state_key = 1;
            """;
        command.Parameters.AddWithValue("$state", StoreState(state));
        command.Parameters.AddWithValue("$version", version);
        command.Parameters.AddWithValue("$updated", updatedUtc.ToUnixTimeMilliseconds());
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
        {
            throw new InvalidDataException("Capture control state update failed.");
        }
        return new CaptureAdmissionSnapshot(state, version, updatedUtc, true);
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "The interpolated value is a validated integer option used only in a PRAGMA statement.")]
    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = true,
            DefaultTimeout = _busyTimeoutSeconds
        }.ToString());
        await Sqlite.SqliteConnectionConfigurationGate.OpenAndConfigureAsync(
            connection,
            async (configuredConnection, token) =>
        {
            using var command = configuredConnection.CreateCommand();
            command.CommandText = $"PRAGMA busy_timeout = {_busyTimeoutSeconds * 1000};";
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            command.CommandText = "PRAGMA foreign_keys = ON;";
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            command.CommandText = "PRAGMA synchronous = FULL;";
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private async Task<SqliteConnection> OpenReadOnlyAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = _busyTimeoutSeconds
        }.ToString());
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static SqliteTransaction BeginImmediate(SqliteConnection connection)
    {
#pragma warning disable CA1849 // Microsoft.Data.Sqlite exposes immediate transactions only through the synchronous overload.
        return connection.BeginTransaction(deferred: false);
#pragma warning restore CA1849
    }

    private DateTimeOffset UtcNow()
    {
        var milliseconds = _timeProvider.GetUtcNow().ToUniversalTime().ToUnixTimeMilliseconds();
        return DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
    }

    private static string PayloadHash(
        CaptureControlTarget target,
        long? expectedVersion,
        string actor,
        string? reason)
    {
        var payload = string.Concat(
            StoreTarget(target), "\n",
            expectedVersion?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null", "\n",
            actor.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), ":", actor, "\n",
            reason is null ? "null" : string.Concat(reason.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), ":", reason));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    }

    private static long? NullableLong(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);

    private static string? NullableString(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static string StoreTarget(CaptureControlTarget target)
        => target == CaptureControlTarget.Running ? "running" : "paused";

    private static string StoreState(CaptureAdmissionState state)
        => state switch
        {
            CaptureAdmissionState.Running => "running",
            CaptureAdmissionState.PauseRequested => "pause_requested",
            CaptureAdmissionState.Paused => "paused",
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, "State cannot be persisted.")
        };

    private static CaptureAdmissionState ParseState(string state)
        => state switch
        {
            "running" => CaptureAdmissionState.Running,
            "pause_requested" => CaptureAdmissionState.PauseRequested,
            "paused" => CaptureAdmissionState.Paused,
            _ => throw new InvalidDataException("Capture control state is invalid.")
        };
}
