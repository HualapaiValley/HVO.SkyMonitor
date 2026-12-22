using HVO.SkyMonitor.LocalFiles;
using Microsoft.Win32.SafeHandles;

namespace HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;

/// <summary>
/// Opens retained evidence without waiting for the writer of a FIFO. The integrity ledger reads evidence while it
/// holds its mutation barrier, and the caller can also hold the projected-scene deletion lease.
/// </summary>
internal static class RetainedEvidenceFile
{
    /// <summary>Returns null for an absent entry, and for one that is not a regular file.</summary>
    private static SafeFileHandle? Open(string path, out bool regular)
    {
        using var opened = SecureFileSystem.OpenRegularFileReadOnlyNoFollow(
            Path.GetDirectoryName(path)!, Path.GetFileName(path), Array.MaxLength);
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
        using var file = Open(path, out regular);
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
}
