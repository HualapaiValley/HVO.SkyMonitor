using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HVO.SkyMonitor.CameraAgent.Common.Silo;

internal static class SiloArchiveScratchAdvice
{
    internal const int Sequential = 2;
    internal const int WillNeed = 3;

    internal static void PrepareForRead(SafeFileHandle handle)
    {
        if (!OperatingSystem.IsLinux() || !Environment.Is64BitProcess || handle.IsClosed || handle.IsInvalid)
            return;

        try
        {
            // Advisory only. The filesystem may reject or ignore either hint.
            _ = Advise(handle, 0, 0, Sequential);
            _ = Advise(handle, 0, 0, WillNeed);
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            // The same file is readable on hosts that do not expose this libc entry point.
        }
        // Closing the final descriptor reclaims this unlinked inode's cache. DONTNEED can
        // submit dirty pages for writeback before close, contending with active restores.
    }

    [SuppressMessage("Interoperability", "SYSLIB1054", Justification = "Use SafeHandle marshalling without enabling unsafe code for this project.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("libc", EntryPoint = "posix_fadvise", ExactSpelling = true)]
    internal static extern int Advise(SafeFileHandle handle, long offset, long length, int advice);
}
