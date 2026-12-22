using HVO.SkyMonitor.LocalFiles;
using Microsoft.Win32.SafeHandles;

namespace HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;

/// <summary>
/// Opens retained evidence without waiting for the writer of a FIFO. The integrity ledger reads evidence while it
/// holds its mutation barrier, and the caller can also hold the projected-scene deletion lease.
/// </summary>
internal static class RetainedEvidenceFile
{
    /// <summary>Returns null for an absent entry, and for one that is not a regular file with a supported name.</summary>
    private static SafeFileHandle? Open(string path, long maxBytes, out bool regular)
    {
        try { return OpenSupportedName(path, maxBytes, out regular); }
        catch (ArgumentException)
        {
            // Linux allows a backslash in a name, and the confined open refuses it. Callers handle such an entry
            // like any other that they cannot read, instead of failing on an unexpected exception.
            regular = false;
            return null;
        }
    }

    private static SafeFileHandle? OpenSupportedName(string path, long maxBytes, out bool regular)
    {
        using var opened = SecureFileSystem.OpenRegularFileReadOnlyNoFollow(
            Path.GetDirectoryName(path)!, Path.GetFileName(path), maxBytes);
        regular = opened.Status is not (RegularFileOpenStatus.FileNonRegular or RegularFileOpenStatus.FileIsDirectory);
        return opened.Status switch
        {
            RegularFileOpenStatus.Opened => opened.DetachHandle(),
            RegularFileOpenStatus.NotFound or RegularFileOpenStatus.FileNonRegular or RegularFileOpenStatus.FileIsDirectory => null,
            RegularFileOpenStatus.FilePermissionDenied or RegularFileOpenStatus.DirectoryPermissionDenied or
                RegularFileOpenStatus.FileSymbolicLink or RegularFileOpenStatus.DirectorySymbolicLink =>
                throw new UnauthorizedAccessException("Retained evidence is not accessible without following a link."),
            _ => throw new IOException($"Retained evidence could not be opened safely ({opened.Status}).")
        };
    }

    internal static byte[]? Read(string path, out bool regular)
    {
        using var file = Open(path, Array.MaxLength, out regular);
        if (file is null) return null;
        var bytes = GC.AllocateUninitializedArray<byte>(checked((int)RandomAccess.GetLength(file)));
        var offset = 0;
        while (offset < bytes.Length)
        {
            var read = RandomAccess.Read(file, bytes.AsSpan(offset), offset);
            if (read == 0) throw new EndOfStreamException("Retained evidence ended while it was read.");
            offset += read;
        }
        return bytes;
    }

    /// <summary>
    /// Flushes a file through the descriptor whose type was checked, so that a FIFO substituted for the name
    /// cannot block. The journal database can exceed the size that <see cref="Read"/> accepts.
    /// </summary>
    internal static void Sync(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            // A flush needs a writable handle there, and no FIFO can occupy the name.
            DurableSync.RequireRegularFile(path);
            DurableSync.File(path);
            return;
        }
        using var file = Open(path, long.MaxValue, out var regular) ?? throw (regular
            ? new FileNotFoundException("Retained evidence disappeared before it was flushed.", path)
            : new InvalidDataException("Retained evidence is not a regular file with a supported name."));
        DurableSync.File(file, path);
    }
}
