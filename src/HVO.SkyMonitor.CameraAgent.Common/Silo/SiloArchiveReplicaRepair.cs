namespace HVO.SkyMonitor.CameraAgent.Common.Silo;

/// <summary>Bounds provider repair hints across the archive worker's prefix and receipt batches.</summary>
internal sealed class SiloArchiveReplicaRepair(TimeProvider clock)
{
    private const int WindowLimit = 64;
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan HeadTimeout = TimeSpan.FromSeconds(1);
    private readonly HashSet<SiloExactLocator> _attempted = [];
    private long _windowStart = clock.GetTimestamp();
    private bool _sourceUnavailable;

    internal long SuccessfulHeads { get; private set; }

    internal async ValueTask TriggerAsync(ISiloVersionMetadata source, SiloExactLocator replica, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = clock.GetTimestamp();
        if (clock.GetElapsedTime(_windowStart, now) >= Window)
        {
            _windowStart = now;
            _attempted.Clear();
            _sourceUnavailable = false;
        }
        if (_sourceUnavailable || _attempted.Count >= WindowLimit || !_attempted.Add(replica)) return;

        // Stock Silo can requeue FAILED/PENDING replication on an exact source HEAD.
        // A successful HEAD is a hint only. The archive GET and its digest still decide verification.
        using var timeout = new CancellationTokenSource(HeadTimeout, clock);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            if (await source.ReadVersionLengthAsync(replica.Key, replica.VersionId, request.Token).ConfigureAwait(false) is not null)
                SuccessfulHeads++;
        }
        catch (Exception exception) when (exception is SiloStoreUnavailableException ||
            exception is OperationCanceledException && timeout.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _sourceUnavailable = true;
        }
    }
}
