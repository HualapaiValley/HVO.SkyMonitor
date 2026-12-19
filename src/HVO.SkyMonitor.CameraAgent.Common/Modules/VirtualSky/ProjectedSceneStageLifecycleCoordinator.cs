using System.Diagnostics;

namespace HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;

public sealed class ProjectedSceneStageLifecycleCoordinator(TimeProvider? timeProvider = null) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HashSet<string> _pending = new(StringComparer.Ordinal);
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
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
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

    public void Dispose() => _gate.Dispose();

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
            PendingStageKeys = pendingStageKeys;
            _started = started;
        }

        internal IReadOnlySet<string> PendingStageKeys { get; }

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            if (owner is null) return;
            owner.Release(_started);
        }
    }
}
