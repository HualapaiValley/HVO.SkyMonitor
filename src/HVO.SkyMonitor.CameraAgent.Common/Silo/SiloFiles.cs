using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HVO.SkyMonitor.CameraAgent.Common.Silo;

/// <summary>
/// Bind a private inspection to the file set it describes. The State-root lock serializes CameraAgent, but
/// SQLite clients do not take it. Before renaming a database, also exclude SQLite readers and writers.
/// </summary>
internal sealed class SiloFiles
{
    private readonly Dictionary<string, Stamp?> _files;

    private SiloFiles(IEnumerable<string> paths) => _files = paths.ToDictionary(path => path, Read, StringComparer.Ordinal);

    internal static SiloFiles Capture(params IEnumerable<string> paths) => new(paths);

    // Concurrent connections can legitimately change length and timestamps. They cannot change
    // the database inode. Require the same main file on either side of an existing-only open.
    internal static (ulong Device, ulong Inode)? Identity(string path) =>
        Read(path) is { } file ? (file.Device, file.Inode) : null;

    internal void RequireUnchanged()
    {
        foreach (var (path, expected) in _files)
        {
            if (Read(path) != expected)
                throw new IOException("Silo database files changed during inspection. Stop all writers and preserve the complete file set.");
        }
    }

    private readonly record struct Stamp(ulong Device, ulong Inode, long Length, long Seconds, uint Nanoseconds);

    private static Stamp? Read(string path)
    {
        if (OperatingSystem.IsLinux())
        {
            const uint required = 0x385; // STATX_TYPE | STATX_NLINK | STATX_INO | STATX_SIZE | STATX_CTIME
            if (Statx(-100, path, 0x100, required, out var file) != 0)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error == 2) return null;
                throw new IOException("Unable to inspect Silo database files.", new Win32Exception(error));
            }
            if ((file.Mask & required) != required) throw PhysicalFileRequired();
            if (!IsLinkedRegularFile(file.Mode, file.Links)) return null;
            return new(file.Device, file.Inode, file.Length, file.Seconds, file.Nanoseconds);
        }
        var info = new FileInfo(path);
        if (info.LinkTarget is not null || Directory.Exists(path))
            throw PhysicalFileRequired();
        return info.Exists ? new(0, 0, info.Length, info.LastWriteTimeUtc.Ticks, 0) : null;
    }

    internal static bool IsLinkedRegularFile(ushort mode, uint links)
    {
        if ((mode & 0xf000) != 0x8000 || links > 1) throw PhysicalFileRequired();
        // A path lookup can race SQLite's last-close unlink and return the already unlinked inode.
        return links != 0;
    }

    private static IOException PhysicalFileRequired() =>
        new("Silo database and recovery files must be regular physical files.");

    internal static void CreateNew(string path)
    {
        using var exclusive = SiloFileLease.Replace(path);
        using var file = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    }

    internal static SafeFileHandle? LockForReplacement(string path)
    {
        if (!OperatingSystem.IsLinux() || Read(path) is null) return null;
        // The caller already excluded local clients. Cover the entire inode, including lock bytes past EOF.
        var file = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        var request = new FileLock { Type = 1 }; // F_WRLCK, SEEK_SET, start 0, through EOF
        if (Fcntl(file, 37, ref request) == 0) return file; // F_OFD_SETLK
        var error = Marshal.GetLastPInvokeError();
        file.Dispose();
        throw SiloFileLease.Busy(new Win32Exception(error));
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Status
    {
        [FieldOffset(0)] internal uint Mask;
        [FieldOffset(16)] internal uint Links;
        [FieldOffset(28)] internal ushort Mode;
        [FieldOffset(32)] internal ulong Inode;
        [FieldOffset(40)] internal long Length;
        [FieldOffset(96)] internal long Seconds;
        [FieldOffset(104)] internal uint Nanoseconds;
        [FieldOffset(136)] internal ulong Device;
    }

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private struct FileLock
    {
        [FieldOffset(0)] internal short Type;
    }

    [SuppressMessage("Interoperability", "SYSLIB1054", Justification = "Keep the existing safe libc interop boundary.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("libc", EntryPoint = "statx", CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true, SetLastError = true)]
    private static extern int Statx(int directory, string path, int flags, uint mask, out Status result);

    [SuppressMessage("Interoperability", "SYSLIB1054", Justification = "SafeHandle marshalling without enabling unsafe code.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("libc", EntryPoint = "fcntl", ExactSpelling = true, SetLastError = true)]
    private static extern int Fcntl(SafeFileHandle file, int command, ref FileLock request);
}
