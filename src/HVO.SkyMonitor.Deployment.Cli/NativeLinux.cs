using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HVO.SkyMonitor.Deployment;

internal static partial class NativeLinux
{
    private const int AtFileDescriptorCurrentWorkingDirectory = -100;
    private const int AtSymbolicLinkNoFollow = 0x100;
    private const int AtEmptyPath = 0x1000;
    private const uint StatxType = 0x00000001;
    private const uint StatxLinkCount = 0x00000004;
    private const uint StatxUid = 0x00000008;
    private const uint StatxGid = 0x00000010;
    private const uint StatxMode = 0x00000002;
    private const uint StatxInode = 0x00000100;
    private const uint StatxMountId = 0x00001000;
    private const uint StatxChangeTime = 0x00000080;
    private const uint DirectoryType = 0x4000;
    private const uint RegularFileType = 0x8000;
    internal const uint SocketNodeType = 0xC000;
    internal const uint RegularFileNodeType = RegularFileType;
    private const uint TypeMask = 0xF000;
    private const int OpenReadOnly = 0;
    private const int OpenReadWrite = 2;
    private const int OpenCreate = 0x40;
    // O_DIRECTORY and O_NOFOLLOW take the asm-generic values (0x10000, 0x20000) on x86, loongarch, riscv, and
    // s390, but the arm and powerpc ABIs override them (0x4000, 0x8000); the default values name other flags
    // there, so they must be selected per architecture. Mirrors LinuxOpenFlags in CameraAgent.Common, which the
    // deployment CLI does not reference.
    private static readonly int OpenDirectory = GetOpenDirectoryFlag(RuntimeInformation.ProcessArchitecture);
    private static readonly int OpenNoFollow = GetOpenNoFollowFlag(RuntimeInformation.ProcessArchitecture);
    private const int OpenCloseOnExec = 0x80000;
    private const int OpenNonBlocking = 0x800;
    private const int OpenPath = 0x200000;
    private const int AtRemoveDirectory = 0x200;
    private const uint RenameNoReplace = 1;
    private const int TimeError = 5;
    private const int StatusUnsynchronized = 0x0040;
    private const int NoSuchFileOrDirectory = 2;
    private const int OperationNotPermitted = 1;
    private const int PermissionDenied = 13;
    private const int LockExclusive = 2;
    private const int LockNonBlocking = 4;
    private const int LockRelease = 8;
    private const int WouldBlock = 11;

    internal static int GetOpenDirectoryFlag(Architecture architecture)
        => architecture switch
        {
            Architecture.Arm or Architecture.Arm64 or Architecture.Armv6 or Architecture.Ppc64le => 0x4000,
            Architecture.X86 or Architecture.X64 or Architecture.LoongArch64 or Architecture.RiscV64 or Architecture.S390x => 0x10000,
            _ => throw new PlatformNotSupportedException($"Linux O_DIRECTORY is not configured for {architecture}.")
        };

    internal static int GetOpenNoFollowFlag(Architecture architecture)
        => architecture switch
        {
            Architecture.Arm or Architecture.Arm64 or Architecture.Armv6 or Architecture.Ppc64le => 0x8000,
            Architecture.X86 or Architecture.X64 or Architecture.LoongArch64 or Architecture.RiscV64 or Architecture.S390x => 0x20000,
            _ => throw new PlatformNotSupportedException($"Linux O_NOFOLLOW is not configured for {architecture}.")
        };

    [LibraryImport("libc")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static partial uint getuid();

    [LibraryImport("libc")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static partial uint getgid();

    /// <summary>The name of the account <paramref name="uid"/>, or <see langword="null"/> when the host has none.</summary>
    public static string? UserName(uint uid)
    {
        var entry = getpwuid(uid);
        return entry == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(entry));
    }

    [LibraryImport("libc")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial IntPtr getpwuid(uint uid);

    [LibraryImport("libc", EntryPoint = "access", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int Access(string path, int mode);

    internal static bool CanWriteAndSearch(string path) => Access(path, 3) == 0;

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int chown(string path, uint owner, uint group);

    [LibraryImport("libc", EntryPoint = "statx", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int StatX(
        int directoryFileDescriptor,
        string path,
        int flags,
        uint mask,
        out LinuxFileStatus status);

    [LibraryImport("libc", EntryPoint = "link", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int Link(string existingPath, string newPath);

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int Open(string path, int flags);

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int OpenWithMode(string path, int flags, uint mode);

    [LibraryImport("libc", EntryPoint = "openat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int OpenAt(int directoryFileDescriptor, string path, int flags);

    [LibraryImport("libc", EntryPoint = "openat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int OpenAtWithMode(int directoryFileDescriptor, string path, int flags, uint mode);

    [LibraryImport("libc", EntryPoint = "flock", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int FLock(int fileDescriptor, int operation);

    [LibraryImport("libc", EntryPoint = "unlinkat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int UnlinkAt(int directoryFileDescriptor, string path, int flags);

    [LibraryImport("libc", EntryPoint = "renameat2", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int RenameAt2(
        int oldDirectoryFileDescriptor,
        string oldPath,
        int newDirectoryFileDescriptor,
        string newPath,
        uint flags);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int FSync(int fileDescriptor);

    [LibraryImport("libc", EntryPoint = "fchmod", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int FChmod(int fileDescriptor, uint mode);

    [LibraryImport("libc", EntryPoint = "adjtimex", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int AdjTime(ref LinuxTimeState state);

    public static void ChangeOwner(string path, uint uid, uint gid)
    {
        if (chown(path, uid, gid) != 0)
        {
            throw new InstallerException($"Could not assign runtime ownership to '{path}'.");
        }
    }

    public static uint GetLinkCount(string path)
    {
        if (StatX(
                AtFileDescriptorCurrentWorkingDirectory,
                path,
                AtSymbolicLinkNoFollow,
                StatxLinkCount,
                out var status) != 0 ||
            (status.Mask & StatxLinkCount) == 0)
        {
            throw new InstallerException($"Could not authenticate protected file '{path}'.");
        }
        return status.LinkCount;
    }

    public static UnixPathIdentity GetDirectoryIdentity(string path)
    {
        const uint mask = StatxType | StatxMode | StatxLinkCount | StatxUid | StatxGid;
        if (StatX(
                AtFileDescriptorCurrentWorkingDirectory,
                path,
                AtSymbolicLinkNoFollow,
                mask,
                out var status) != 0 ||
            (status.Mask & mask) != mask ||
            (status.Mode & TypeMask) != DirectoryType ||
            status.LinkCount < 2)
        {
            throw new InstallerException($"Directory '{path}' could not be authenticated.");
        }
        return new UnixPathIdentity(status.Uid, status.Gid, (UnixFileMode)(status.Mode & 0x0FFF));
    }

    public static UnixNodeIdentity GetNodeIdentity(string path)
        => TryGetNodeIdentity(path)
            ?? throw new InstallerException($"Entry '{path}' could not be authenticated.");

    public static UnixNodeIdentity? TryGetNodeIdentity(string path)
    {
        const uint mask = StatxType | StatxMode | StatxLinkCount | StatxUid | StatxGid | StatxInode | StatxMountId;
        if (StatX(AtFileDescriptorCurrentWorkingDirectory, path, AtSymbolicLinkNoFollow, mask, out var status) != 0)
        {
            if (Marshal.GetLastPInvokeError() == NoSuchFileOrDirectory)
            {
                return null;
            }
            throw new InstallerException($"Entry '{path}' could not be authenticated.");
        }
        if ((status.Mask & mask) != mask)
        {
            throw new InstallerException($"Entry '{path}' could not be authenticated.");
        }
        return ToNodeIdentity(status);
    }

    /// <summary>
    /// The identity of what <paramref name="path"/> names, links followed, or <see langword="null"/> when it does not exist
    /// or cannot be examined.
    /// </summary>
    public static UnixNodeIdentity? TryGetTargetNodeIdentity(string path)
    {
        const uint mask = StatxType | StatxMode | StatxLinkCount | StatxUid | StatxGid | StatxInode | StatxMountId;
        return StatX(AtFileDescriptorCurrentWorkingDirectory, path, 0, mask, out var status) == 0 && (status.Mask & mask) == mask
            ? ToNodeIdentity(status)
            : null;
    }

    [LibraryImport("libc", EntryPoint = "realpath", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial IntPtr RealPath(string path, IntPtr resolved);

    [LibraryImport("libc", EntryPoint = "free")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial void Free(IntPtr pointer);

    /// <summary>
    /// <paramref name="path"/> with every link in it resolved, as realpath(3) and <c>realpath -e</c> resolve it, or
    /// <see langword="null"/> when any part of it does not exist or cannot be searched.
    /// </summary>
    public static string? TryResolvePath(string path)
    {
        var resolved = RealPath(path, IntPtr.Zero);
        if (resolved == IntPtr.Zero) return null;
        try
        {
            return Marshal.PtrToStringUTF8(resolved);
        }
        finally
        {
            Free(resolved);
        }
    }

    public static UnixNodeIdentity GetTargetNodeIdentity(string path)
    {
        const uint mask = StatxType | StatxMode | StatxLinkCount | StatxUid | StatxGid | StatxInode | StatxMountId;
        if (StatX(AtFileDescriptorCurrentWorkingDirectory, path, 0, mask, out var status) != 0 || (status.Mask & mask) != mask)
            throw new InstallerException($"Entry target '{path}' could not be authenticated.");
        return ToNodeIdentity(status);
    }

    public static SafeFileHandle OpenReadOnlyNoFollow(string path)
    {
        // The caller authenticates the file type on the opened handle. A FIFO must not block that check.
        var descriptor = Open(path, OpenReadOnly | OpenNoFollow | OpenCloseOnExec | OpenNonBlocking);
        return descriptor >= 0
            ? new SafeFileHandle(descriptor, ownsHandle: true)
            : throw new InstallerException($"Protected file '{path}' could not be opened without following links.");
    }

    public static SafeFileHandle OpenLockFile(string path)
    {
        var descriptor = OpenWithMode(
            path,
            OpenReadWrite | OpenCreate | OpenNoFollow | OpenCloseOnExec,
            0x180);
        return descriptor >= 0
            ? new SafeFileHandle(descriptor, ownsHandle: true)
            : throw new InstallerException($"Operation lock '{path}' could not be opened safely.");
    }

    public static SafeFileHandle OpenReadWriteNoFollow(string path)
    {
        var descriptor = OpenWithMode(
            path,
            OpenReadWrite | OpenCreate | OpenNoFollow | OpenCloseOnExec,
            0x180);
        return descriptor >= 0
            ? new SafeFileHandle(descriptor, ownsHandle: true)
            : throw new InstallerException($"Protected file '{path}' could not be opened for writing without following links.");
    }

    public static SafeFileHandle OpenDirectoryNoFollow(string path)
    {
        var descriptor = Open(path, OpenReadOnly | OpenDirectory | OpenNoFollow | OpenCloseOnExec);
        return descriptor >= 0
            ? new SafeFileHandle(descriptor, ownsHandle: true)
            : throw new InstallerException($"Directory '{path}' could not be opened without following links.");
    }

    public static SafeFileHandle? TryOpenDirectoryAt(SafeFileHandle parent, string name)
    {
        var descriptor = OpenAt(
            parent.DangerousGetHandle().ToInt32(), name,
            OpenReadOnly | OpenDirectory | OpenNoFollow | OpenCloseOnExec | OpenNonBlocking);
        return descriptor >= 0 ? new SafeFileHandle(descriptor, ownsHandle: true) : null;
    }

    // O_PATH pins a directory for named lookups without requesting permission to list it.
    // Only ENOENT means absent. A link, non-directory or denied search must stop the walk.
    public static SafeFileHandle? TryOpenDirectoryPathAt(SafeFileHandle? parent, string name)
    {
        var descriptor = OpenAt(parent?.DangerousGetHandle().ToInt32() ?? AtFileDescriptorCurrentWorkingDirectory,
            name, OpenPath | OpenDirectory | OpenNoFollow | OpenCloseOnExec);
        if (descriptor >= 0) return new SafeFileHandle(descriptor, ownsHandle: true);
        if (Marshal.GetLastPInvokeError() == NoSuchFileOrDirectory) return null;
        throw InstallerException.Refused("A directory in the recorded PATH program location could not be searched without following links.");
    }

    public static SafeFileHandle OpenNodeAt(SafeFileHandle parent, string name)
    {
        var descriptor = OpenAt(
            parent.DangerousGetHandle().ToInt32(), name,
            OpenReadOnly | OpenNoFollow | OpenCloseOnExec | OpenNonBlocking);
        return descriptor >= 0
            ? new SafeFileHandle(descriptor, ownsHandle: true)
            : throw new InstallerException($"Entry '{name}' could not be opened without following links.");
    }

    /// <summary>
    /// Opens or creates (mode <c>0600</c>) a lock file through an already-authenticated parent directory without
    /// following a final link.
    /// </summary>
    public static SafeFileHandle OpenLockFileAt(SafeFileHandle parent, string name, string path)
    {
        var descriptor = OpenAtWithMode(
            parent.DangerousGetHandle().ToInt32(), name,
            OpenReadWrite | OpenCreate | OpenNoFollow | OpenCloseOnExec, 0x180);
        return descriptor >= 0
            ? new SafeFileHandle(descriptor, ownsHandle: true)
            : throw new InstallerException($"Lock '{path}' could not be opened safely.");
    }

    /// <summary>
    /// Takes an exclusive <c>flock</c> on the open file description without waiting. Unlike the record locks
    /// <see cref="FileStream.Lock(long, long)"/> takes, it also excludes a second descriptor in the same process.
    /// Returns <see langword="false"/> only when another holder has it.
    /// </summary>
    public static bool TryLockExclusive(SafeFileHandle handle, string path)
    {
        if (FLock(handle.DangerousGetHandle().ToInt32(), LockExclusive | LockNonBlocking) == 0) return true;
        return Marshal.GetLastPInvokeError() == WouldBlock
            ? false
            : throw new InstallerException($"Lock '{path}' could not be taken.");
    }

    public static void Unlock(SafeFileHandle handle) => _ = FLock(handle.DangerousGetHandle().ToInt32(), LockRelease);

    /// <summary>
    /// When <paramref name="path"/> last changed status, not following a final symbolic link: its inode change time, which
    /// a rename into place (publication), a write, a chmod or a chown all advance, unlike its modification time, which a
    /// rename keeps.
    /// </summary>
    public static DateTimeOffset GetChangeTimeUtc(string path)
    {
        if (StatX(AtFileDescriptorCurrentWorkingDirectory, path, AtSymbolicLinkNoFollow, StatxChangeTime, out var status) != 0 ||
            (status.Mask & StatxChangeTime) != StatxChangeTime)
        {
            throw new InstallerException($"The change time of '{path}' could not be read.");
        }
        return DateTimeOffset.FromUnixTimeSeconds(status.ChangeTimeSeconds).AddTicks(status.ChangeTimeNanoseconds / 100);
    }

    public static UnixFileIdentity GetOpenFileIdentity(SafeFileHandle handle, string path)
    {
        const uint mask = StatxType | StatxMode | StatxLinkCount | StatxUid | StatxGid;
        if (StatX(handle.DangerousGetHandle().ToInt32(), string.Empty, AtEmptyPath, mask, out var status) != 0 ||
            (status.Mask & mask) != mask ||
            (status.Mode & TypeMask) != RegularFileType)
        {
            throw new InstallerException($"Protected file '{path}' could not be authenticated.");
        }
        return new UnixFileIdentity(
            status.Uid,
            status.Gid,
            (UnixFileMode)(status.Mode & 0x0FFF),
            status.LinkCount);
    }

    public static UnixNodeIdentity GetOpenNodeIdentity(SafeFileHandle handle, string path)
    {
        const uint mask = StatxType | StatxMode | StatxLinkCount | StatxUid | StatxGid | StatxInode | StatxMountId;
        if (StatX(handle.DangerousGetHandle().ToInt32(), string.Empty, AtEmptyPath, mask, out var status) != 0 ||
            (status.Mask & mask) != mask)
        {
            throw new InstallerException($"Entry '{path}' could not be authenticated.");
        }
        return ToNodeIdentity(status);
    }

    public static UnixNodeIdentity GetNodeIdentityAt(SafeFileHandle parent, string name)
    {
        const uint mask = StatxType | StatxMode | StatxLinkCount | StatxUid | StatxGid | StatxInode | StatxMountId;
        if (StatX(parent.DangerousGetHandle().ToInt32(), name, AtSymbolicLinkNoFollow, mask, out var status) != 0 ||
            (status.Mask & mask) != mask)
        {
            throw new InstallerException($"Entry '{name}' changed during authenticated deletion.");
        }
        return ToNodeIdentity(status);
    }

    public static void UnlinkNodeAt(SafeFileHandle parent, string name, bool directory)
    {
        if (UnlinkAt(parent.DangerousGetHandle().ToInt32(), name, directory ? AtRemoveDirectory : 0) != 0)
        {
            throw new InstallerException($"Entry '{name}' could not be removed through its authenticated parent.");
        }
    }

    public static void RenameNodeAt(SafeFileHandle parent, string oldName, string newName)
    {
        if (!TryRenameNodeAt(parent, oldName, newName))
        {
            throw new InstallerException($"Entry '{oldName}' could not be renamed through its authenticated parent.");
        }
    }

    /// <summary>
    /// Renames an entry without replacing an existing one. Returns <see langword="false"/> only when the kernel denies
    /// the caller write access to the parent, which the purge handoff resolves through its narrow privileged helper;
    /// every other failure is a refusal.
    /// </summary>
    public static bool TryRenameNodeAt(SafeFileHandle parent, string oldName, string newName)
    {
        var descriptor = parent.DangerousGetHandle().ToInt32();
        if (RenameAt2(descriptor, oldName, descriptor, newName, RenameNoReplace) == 0) return true;
        return IsAccessDenied(Marshal.GetLastPInvokeError())
            ? false
            : throw new InstallerException($"Entry '{oldName}' could not be renamed through its authenticated parent.");
    }

    /// <summary>
    /// Removes an empty directory. Returns <see langword="false"/> only when the kernel denies the caller write access
    /// to the parent; a non-empty, replaced, or missing directory is a refusal.
    /// </summary>
    public static bool TryRemoveDirectoryAt(SafeFileHandle parent, string name)
    {
        if (UnlinkAt(parent.DangerousGetHandle().ToInt32(), name, AtRemoveDirectory) == 0) return true;
        return IsAccessDenied(Marshal.GetLastPInvokeError())
            ? false
            : throw new InstallerException($"Entry '{name}' could not be removed through its authenticated parent.");
    }

    /// <summary>Returns the identity of an entry without following a final link, or <see langword="null"/> when absent.</summary>
    public static UnixNodeIdentity? TryGetNodeIdentityAt(SafeFileHandle parent, string name)
    {
        const uint mask = StatxType | StatxMode | StatxLinkCount | StatxUid | StatxGid | StatxInode | StatxMountId;
        if (StatX(parent.DangerousGetHandle().ToInt32(), name, AtSymbolicLinkNoFollow, mask, out var status) != 0)
        {
            if (Marshal.GetLastPInvokeError() == NoSuchFileOrDirectory) return null;
            throw new InstallerException($"Entry '{name}' could not be authenticated.");
        }
        if ((status.Mask & mask) != mask) throw new InstallerException($"Entry '{name}' could not be authenticated.");
        return ToNodeIdentity(status);
    }

    public static void FlushOpenDirectory(SafeFileHandle directory)
    {
        if (FSync(directory.DangerousGetHandle().ToInt32()) != 0)
        {
            throw new InstallerException("An authenticated directory could not be flushed to disk.");
        }
    }

    private static bool IsAccessDenied(int error) => error is PermissionDenied or OperationNotPermitted;

    public static void MakeOpenDirectoryOwnerWritable(SafeFileHandle handle)
    {
        if (FChmod(handle.DangerousGetHandle().ToInt32(), 0x1C0) != 0)
        {
            throw new InstallerException("Authenticated deletion could not make a directory owner-writable.");
        }
    }

    /// <summary>
    /// Runs after each directory is flushed to disk. Durability tests record the order of directory syncs here;
    /// production leaves it empty.
    /// </summary>
    internal static Action<string> DirectoryFlushed { get; set; } = static _ => { };

    public static void FlushDirectory(string path)
    {
        using var descriptor = new SafeFileHandle(
            Open(path, OpenReadOnly | OpenDirectory | OpenNoFollow | OpenCloseOnExec),
            ownsHandle: true);
        if (descriptor.IsInvalid || FSync(descriptor.DangerousGetHandle().ToInt32()) != 0)
        {
            throw new InstallerException($"Directory '{path}' could not be flushed to disk.");
        }
        DirectoryFlushed(path);
    }

    internal static void FlushProgramFile(SafeFileHandle handle)
    {
        if (FSync(handle.DangerousGetHandle().ToInt32()) != 0)
            throw new InstallerException("The installed program's metadata could not be flushed to disk.");
    }

    public static bool IsClockSynchronized()
    {
        var state = new LinuxTimeState();
        var result = AdjTime(ref state);
        return result >= 0 && result != TimeError && (state.Status & StatusUnsynchronized) == 0 &&
               DateTimeOffset.UtcNow.Year >= 2025;
    }

    public static void CreateHardLink(string existingPath, string newPath)
    {
        if (Link(existingPath, newPath) != 0)
        {
            throw new InstallerException("Could not create the hard-link test fixture.");
        }
    }

    private static UnixNodeIdentity ToNodeIdentity(LinuxFileStatus status)
        => new(
            status.Uid,
            status.Gid,
            (UnixFileMode)(status.Mode & 0x0FFF),
            status.Mode & TypeMask,
            status.LinkCount,
            status.Inode,
            status.DeviceMajor,
            status.DeviceMinor,
            status.MountId);

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxFileStatus
    {
        [FieldOffset(0)] internal uint Mask;
        [FieldOffset(16)] internal uint LinkCount;
        [FieldOffset(20)] internal uint Uid;
        [FieldOffset(24)] internal uint Gid;
        [FieldOffset(28)] internal ushort Mode;
        [FieldOffset(32)] internal ulong Inode;
        [FieldOffset(96)] internal long ChangeTimeSeconds;
        [FieldOffset(104)] internal uint ChangeTimeNanoseconds;
        [FieldOffset(136)] internal uint DeviceMajor;
        [FieldOffset(140)] internal uint DeviceMinor;
        [FieldOffset(144)] internal ulong MountId;
    }

    [StructLayout(LayoutKind.Explicit, Size = 208)]
    private struct LinuxTimeState
    {
        [FieldOffset(40)] internal int Status;
    }
}

internal sealed record UnixPathIdentity(uint Uid, uint Gid, UnixFileMode Mode);
internal sealed record UnixFileIdentity(uint Uid, uint Gid, UnixFileMode Mode, uint LinkCount);
internal sealed record UnixNodeIdentity(
    uint Uid,
    uint Gid,
    UnixFileMode Mode,
    uint Type,
    uint LinkCount,
    ulong Inode,
    uint DeviceMajor,
    uint DeviceMinor,
    ulong MountId);
