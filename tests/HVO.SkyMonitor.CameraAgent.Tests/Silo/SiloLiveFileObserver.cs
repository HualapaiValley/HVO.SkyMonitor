using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using Microsoft.Win32.SafeHandles;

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
            var stream = StreamFor(path);
            stream.Position = 0;
            var bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            snapshot.Add(path, bytes);
        }
        return snapshot;
    }

    internal (short Type, long Start, long Length) ReadTransactionLock(string path)
    {
        const int OfdGetLock = 36;
        const short WriteLock = 1;
        // Probe SQLite's shared-lock range. An OFD query finds the process's POSIX lock
        // without modifying it or relying on a system-wide /proc/locks traversal.
        var request = new FileLock { Type = WriteLock, Start = 0x40000002, Length = 510 };
        if (Fcntl(StreamFor(path).SafeFileHandle, OfdGetLock, ref request) != 0)
            throw new IOException("Unable to query the SQLite transaction lock.", new Win32Exception(Marshal.GetLastPInvokeError()));
        Assert.AreEqual(Environment.ProcessId, request.Owner, "SQLite must still hold its transaction lock.");
        return (request.Type, request.Start, request.Length);
    }

    private FileStream StreamFor(string path)
    {
        if (!_streams.TryGetValue(path, out var stream))
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
            _streams.Add(path, stream);
        }
        return stream;
    }

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private struct FileLock
    {
        [FieldOffset(0)] internal short Type;
        [FieldOffset(8)] internal long Start;
        [FieldOffset(16)] internal long Length;
        [FieldOffset(24)] internal int Owner;
    }

    [SuppressMessage("Interoperability", "SYSLIB1054", Justification = "Use the same safe libc interop as the production replacement probe.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("libc", EntryPoint = "fcntl", ExactSpelling = true, SetLastError = true)]
    private static extern int Fcntl(SafeFileHandle file, int command, ref FileLock request);

    public void Dispose()
    {
        foreach (var stream in _streams.Values) stream.Dispose();
    }
}
