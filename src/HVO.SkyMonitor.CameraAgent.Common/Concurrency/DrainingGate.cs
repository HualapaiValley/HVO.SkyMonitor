namespace HVO.SkyMonitor.CameraAgent.Common.Concurrency;

/// <summary>
/// An exclusive asynchronous gate that drains before it is disposed. Closing refuses new callers. Every caller
/// admitted earlier, including one still waiting, keeps a usable semaphore until it has left.
/// </summary>
/// <remarks>
/// The container can dispose a singleton while a worker that outlived its shutdown deadline still holds the gate.
/// Disposing the semaphore then would strand its waiters and make the holder's release throw.
/// </remarks>
internal sealed class DrainingGate(string ownerName) : IDisposable
{
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private readonly Lock _admission = new();
    private int _admitted;
    private bool _closed;
    private Action? _onDrained;

    /// <summary>Callers that hold or await the gate.</summary>
    internal int Admitted
    {
        get { lock (_admission) return _admitted; }
    }

    /// <summary>Enters the gate. After close, cancellation of the caller takes precedence over disposal.</summary>
    internal async ValueTask WaitAsync(CancellationToken cancellationToken)
    {
        if (await TryWaitAsync(cancellationToken).ConfigureAwait(false)) return;
        cancellationToken.ThrowIfCancellationRequested();
        throw new ObjectDisposedException(ownerName);
    }

    /// <summary>Enters the gate, or returns false when it was already closed.</summary>
    internal async ValueTask<bool> TryWaitAsync(CancellationToken cancellationToken)
    {
        lock (_admission)
        {
            if (_closed) return false;
            _admitted++;
        }
        try
        {
            await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch
        {
            Leave();
            throw;
        }
    }

    internal void Release()
    {
        _semaphore.Release();
        Leave();
    }

    /// <summary>
    /// Refuses new callers. The last admitted caller, or this call when there is none, disposes the semaphore and
    /// then runs <paramref name="onDrained"/> once. Later calls have no effect.
    /// </summary>
    internal void Close(Action? onDrained = null)
    {
        lock (_admission)
        {
            if (_closed) return;
            _closed = true;
            _onDrained = onDrained;
            if (_admitted != 0) return;
        }
        Retire();
    }

    public void Dispose() => Close();

    private void Leave()
    {
        lock (_admission)
        {
            if (--_admitted != 0 || !_closed) return;
        }
        Retire();
    }

    private void Retire()
    {
        _semaphore.Dispose();
        _onDrained?.Invoke();
    }
}
