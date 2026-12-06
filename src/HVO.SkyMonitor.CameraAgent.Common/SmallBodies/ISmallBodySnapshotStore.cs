using HVO.SkyMonitor.Astronomy.SmallBodies;

namespace HVO.SkyMonitor.CameraAgent.Common.SmallBodies;

public interface ISmallBodySnapshotStore : ISmallBodySnapshotReader
{
    ValueTask InitializeAsync(CancellationToken cancellationToken);

    ValueTask<SmallBodySnapshot> ImportAsync(ReadOnlyMemory<byte> manifest, ReadOnlyMemory<byte> payload,
        SmallBodyObserverBinding observer, CancellationToken cancellationToken);

    ValueTask<bool> RollbackAsync(string manifestSha256, SmallBodyObserverBinding observer, CancellationToken cancellationToken);
}
