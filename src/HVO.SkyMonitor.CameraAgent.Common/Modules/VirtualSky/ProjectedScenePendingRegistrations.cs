using System.Collections;

namespace HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;

/// <summary>
/// Tracks registrations under the lifecycle semaphore and observes changes during an unlocked ownership read.
/// </summary>
internal sealed class ProjectedScenePendingRegistrations : IEnumerable<string>
{
    private readonly Dictionary<string, int> _pending = new(StringComparer.Ordinal);
    private readonly object _snapshotGate = new();
    private readonly HashSet<OwnerSnapshot> _snapshots = [];

    internal bool Add(string stageKey)
    {
        _pending[stageKey] = _pending.GetValueOrDefault(stageKey) + 1;
        RecordActivity(stageKey);
        // Every registration owns a reference, including registrations of an already pending key.
        return true;
    }

    internal void Remove(string stageKey)
    {
        if (_pending.TryGetValue(stageKey, out var count) && count > 1)
            _pending[stageKey] = count - 1;
        else
            _pending.Remove(stageKey);
        RecordActivity(stageKey);
    }

    public IEnumerator<string> GetEnumerator() => _pending.Keys.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private void RecordActivity(string stageKey)
    {
        lock (_snapshotGate)
        {
            foreach (var snapshot in _snapshots) snapshot.Record(stageKey);
        }
    }

    internal OwnerSnapshot BeginSnapshot()
    {
        lock (_snapshotGate)
        {
            var snapshot = new OwnerSnapshot(this);
            _snapshots.Add(snapshot);
            return snapshot;
        }
    }

    internal sealed class OwnerSnapshot(ProjectedScenePendingRegistrations owner) : IDisposable
    {
        // A stalled provider must not retain an unbounded history of capture keys.
        private const int MaximumActivityKeys = 4096;
        private readonly HashSet<string> _activity = new(StringComparer.Ordinal);

        internal bool Overflowed { get; private set; }

        internal void Record(string stageKey)
        {
            if (!Overflowed && _activity.Add(stageKey) && _activity.Count > MaximumActivityKeys)
            {
                Overflowed = true;
                _activity.Clear();
            }
        }

        // The deletion lease excludes register and resolve while the caller reads this collection.
        internal void Protect(HashSet<string> keys) => keys.UnionWith(_activity);

        public void Dispose()
        {
            lock (owner._snapshotGate) owner._snapshots.Remove(this);
        }
    }
}
