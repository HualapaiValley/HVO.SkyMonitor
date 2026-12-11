namespace HVO.SkyMonitor.CameraAgent.Common.Silo.S3;

/// <summary>Shares the read transport for one archive configuration until its last reader releases it.</summary>
internal sealed class SiloArchiveReadPool(TimeProvider clock) : IDisposable
{
    private readonly object _gate = new();
    private Entry? _current;
    private bool _disposed;

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000", Justification = "The pool owns the store until its entry is retired and released.")]
    internal Lease Rent(SiloArchiveStore.Connection connection)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_current?.Connection != connection)
            {
                Retire();
                _current = new(connection, SiloArchiveStore.Create(connection, clock));
            }

            var entry = _current;
            entry.Users++;
            return new(entry.Store, () => Release(entry));
        }
    }

    private void Release(Entry entry)
    {
        lock (_gate)
        {
            if (--entry.Users == 0 && entry != _current)
                entry.Store.Dispose();
        }
    }

    private void Retire()
    {
        var entry = _current;
        _current = null;
        if (entry is { Users: 0 })
            entry.Store.Dispose();
    }

    internal void Reset()
    {
        lock (_gate)
            Retire();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            Retire();
        }
    }

    private sealed class Entry(SiloArchiveStore.Connection connection, SiloArchiveStore store)
    {
        internal SiloArchiveStore.Connection Connection { get; } = connection;
        internal SiloArchiveStore Store { get; } = store;
        internal int Users { get; set; }
    }

    internal sealed class Lease(SiloArchiveStore store, Action release) : IDisposable
    {
        private Action? _release = release;
        internal SiloArchiveStore Store { get; } = store;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}
