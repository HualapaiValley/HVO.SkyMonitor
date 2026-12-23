using System.Diagnostics;
using System.Threading.Channels;
using HVO.SkyMonitor.CameraAgent.Common.Concurrency;

namespace HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;

public sealed class ProjectedSceneStageLifecycleCoordinator(TimeProvider? timeProvider = null) : IDisposable
{
    private readonly DrainingGate _gate = new(nameof(ProjectedSceneStageLifecycleCoordinator));
    private readonly ProjectedScenePendingRegistrations _pending = new();
    private long _gateHoldTicks;

    internal TimeSpan GateHoldDuration => TimeSpan.FromTicks(Interlocked.Read(ref _gateHoldTicks));

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly object _timing = new();
    private long? _activeHoldStart;

    internal (TimeSpan Total, TimeSpan Active) ReadGateTiming()
    {
        lock (_timing)
        {
            var active = _activeHoldStart is { } start ? _timeProvider.GetElapsedTime(start) : TimeSpan.Zero;
            return (GateHoldDuration, active);
        }
    }

    private void RecordAcquired()
    {
        lock (_timing)
        {
            Debug.Assert(_activeHoldStart is null);
            _activeHoldStart = _timeProvider.GetTimestamp();
        }
    }

    private void Release(long waitStarted)
    {
        lock (_timing)
        {
            Debug.Assert(_activeHoldStart is not null);
            Interlocked.Add(ref _gateHoldTicks, _timeProvider.GetElapsedTime(waitStarted).Ticks);
            _activeHoldStart = null;
        }
        _gate.Release();
    }

    internal async ValueTask<bool> RegisterPendingAsync(string stageKey, CancellationToken cancellationToken)
    {
        var started = _timeProvider.GetTimestamp();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        RecordAcquired();
        try
        {
            // A new stage under this key needs its own cleanup.
            lock (_removedStages) _removedStages.Remove(stageKey);
            return _pending.Add(stageKey);
        }
        finally
        {
            Release(started);
        }
    }

    internal async ValueTask ResolvePendingAsync(string stageKey)
    {
        var started = _timeProvider.GetTimestamp();
        // Registrations are in memory only, so none is left to resolve once the host has disposed this.
        if (!await _gate.TryWaitAsync(CancellationToken.None).ConfigureAwait(false)) return;
        RecordAcquired();
        try
        {
            _pending.Remove(stageKey);
        }
        finally
        {
            Release(started);
        }
    }

    internal async ValueTask<ReconciliationLease> AcquireReconciliationLeaseAsync(
        CancellationToken cancellationToken)
    {
        var started = _timeProvider.GetTimestamp();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        RecordAcquired();
        try
        {
            return new ReconciliationLease(this, new HashSet<string>(_pending, StringComparer.Ordinal), started);
        }
        catch
        {
            Release(started);
            throw;
        }
    }

    // The reconciliation service holds a lease for a whole pass, which can outlive the host's shutdown deadline.
    public void Dispose() => _gate.Dispose();

    private readonly Channel<bool> _reconciliationWake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true
    });

    internal void RequestReconciliation() => _reconciliationWake.Writer.TryWrite(true);

    internal void ConsumeReconciliationRequest() => _reconciliationWake.Reader.TryRead(out _);

    internal async ValueTask WaitForReconciliationRequestAsync(TimeSpan delay, TimeProvider clock, CancellationToken stoppingToken)
    {
        using var timeout = new CancellationTokenSource(delay, clock);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, stoppingToken);
        try
        {
            await _reconciliationWake.Reader.ReadAsync(wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !stoppingToken.IsCancellationRequested)
        {
        }
    }

    internal async ValueTask<ReconciliationLease?> AcquireReconciliationLeaseAsync(
        Func<CancellationToken, ValueTask<IReadOnlySet<string>>> readOwners,
        CancellationToken cancellationToken)
    {
        // A capture may register, publish and resolve while SQLite is reading. The observer protects
        // that key even if neither the database snapshot nor the final pending set contains it.
        using var snapshot = _pending.BeginSnapshot();
        IReadOnlySet<string> owned;
        try
        {
            owned = await readOwners(cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            // Retained evidence that cannot prove ownership blocks every deletion until it is resolved.
            RecordOwnershipFailure();
            throw;
        }
        // Any successful reader ends the block, so the background service need not wait out its backoff.
        ResetOwnershipRetry();
        var protectedKeys = new HashSet<string>(owned, StringComparer.Ordinal);
        var lease = await AcquireReconciliationLeaseAsync(cancellationToken).ConfigureAwait(false);
        var handedOff = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (snapshot.Overflowed)
            {
                RequestReconciliation();
                return null;
            }
            snapshot.Protect(protectedKeys);
            protectedKeys.UnionWith(lease.ProtectedStageKeys);
            lease.ProtectedStageKeys = protectedKeys;
            handedOff = true;
            return lease;
        }
        finally
        {
            if (!handedOff) lease.Dispose();
        }
    }

    internal static readonly TimeSpan MinimumPassInterval = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan MaximumOwnershipRetryDelay = TimeSpan.FromMinutes(5);
    private readonly object _ownership = new();
    private int _ownershipFailures;
    private long _lastOwnershipFailure;

    /// <summary>Consecutive ownership reads refused because of retained evidence. Zero when ownership can be read.</summary>
    internal int OwnershipFailures => Volatile.Read(ref _ownershipFailures);

    internal bool OwnershipBlocked => OwnershipFailures > 0;

    /// <summary>Doubles from the minimum pass interval up to the periodic interval.</summary>
    internal TimeSpan OwnershipRetryDelay
    {
        get
        {
            var delay = MinimumPassInterval * (1 << Math.Clamp(OwnershipFailures - 1, 0, 6));
            return delay < MaximumOwnershipRetryDelay ? delay : MaximumOwnershipRetryDelay;
        }
    }

    /// <summary>
    /// The time left until an automatic pass can read ownership again. Startup, periodic initialization and the
    /// background service share it, so that none of them defeats the backoff of another.
    /// </summary>
    internal TimeSpan OwnershipRetryRemaining
    {
        get
        {
            lock (_ownership)
            {
                if (!OwnershipBlocked) return TimeSpan.Zero;
                var remaining = OwnershipRetryDelay - _timeProvider.GetElapsedTime(_lastOwnershipFailure);
                return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
            }
        }
    }

    private void RecordOwnershipFailure()
    {
        lock (_ownership)
        {
            _ownershipFailures++;
            _lastOwnershipFailure = _timeProvider.GetTimestamp();
        }
    }

    /// <summary>
    /// Ends the backoff after ownership was verified or retained evidence was repaired. The next pass runs at once.
    /// If it is refused again, the backoff starts from the minimum.
    /// </summary>
    internal void ResetOwnershipRetry()
    {
        lock (_ownership)
        {
            if (_ownershipFailures == 0) return;
            _ownershipFailures = 0;
        }
        RequestReconciliation();
    }

    private const int MaximumRemovedStages = 1024;
    private readonly HashSet<string> _removedStages = new(StringComparer.Ordinal);
    private long? _lastImmediateCleanup;

    /// <summary>
    /// Admits at most one immediate cleanup per pass interval. A burst of completions then shares the
    /// ownership read of one background pass instead of repeating it for each capture.
    /// </summary>
    internal bool TryBeginImmediateCleanup()
    {
        if (OwnershipBlocked) return false;
        lock (_removedStages)
        {
            if (_lastImmediateCleanup is { } last && _timeProvider.GetElapsedTime(last) < MinimumPassInterval) return false;
            _lastImmediateCleanup = _timeProvider.GetTimestamp();
            return true;
        }
    }

    /// <summary>Records, under the deletion lease, a stage that no longer has any file.</summary>
    internal void RecordStageRemoved(string stageKey)
    {
        lock (_removedStages)
        {
            // Forgetting a removal only costs a redundant pass.
            if (_removedStages.Count >= MaximumRemovedStages) _removedStages.Clear();
            _removedStages.Add(stageKey);
        }
    }

    /// <summary>Whether the immediate cleanup already removed this stage, so its settlement needs no pass.</summary>
    internal bool ConsumeStageRemoval(string stageKey)
    {
        lock (_removedStages) return _removedStages.Remove(stageKey);
    }

    internal sealed class ReconciliationLease : IDisposable
    {
        private ProjectedSceneStageLifecycleCoordinator? _owner;
        private readonly long _started;

        internal ReconciliationLease(
            ProjectedSceneStageLifecycleCoordinator owner,
            IReadOnlySet<string> pendingStageKeys,
            long started)
        {
            _owner = owner;
            ProtectedStageKeys = pendingStageKeys;
            _started = started;
        }

        internal IReadOnlySet<string> ProtectedStageKeys { get; set; }

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            if (owner is null) return;
            owner.Release(_started);
        }
    }
}
