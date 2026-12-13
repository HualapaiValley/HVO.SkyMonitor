using HVO.SkyMonitor.CameraAgent.Common.Silo;

namespace HVO.SkyMonitor.CameraAgent.Tests.Silo;

/// <summary>
/// Declare before the live SQLite client so these handles close only after the client closes.
/// A read-and-close observer can itself drop the process's POSIX locks.
/// </summary>
internal sealed class SiloLiveFileObserver(string directory) : IDisposable
{
    private readonly Dictionary<string, FileStream> _streams = new(StringComparer.Ordinal);

    internal Dictionary<string, byte[]> Capture()
    {
        var snapshot = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(directory))
        {
            if (Path.GetFileName(path) == SiloStateRoot.LockFileName) continue;
            if (!_streams.TryGetValue(path, out var stream))
            {
                stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
                _streams.Add(path, stream);
            }
            stream.Position = 0;
            var bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            snapshot.Add(path, bytes);
        }
        return snapshot;
    }

    public void Dispose()
    {
        foreach (var stream in _streams.Values) stream.Dispose();
    }
}
