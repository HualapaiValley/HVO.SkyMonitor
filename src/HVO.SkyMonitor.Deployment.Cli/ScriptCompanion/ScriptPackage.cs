using System.Runtime.InteropServices;
using System.Security.Cryptography;
using HVO.SkyMonitor.CameraAgent.Common.Automation.Scripts;

namespace HVO.SkyMonitor.Deployment;

/// <summary>
/// Fixed executables extracted from Debian 13 packages by the release administrator. The installer only copies
/// approved file bytes into the private service directory. No maintainer scripts, global tools or sysctls.
/// </summary>
internal static partial class ScriptPackage
{
    internal const string Root = "/var/lib/hvo-script";
    internal const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    internal const UnixFileMode Readable = UnixFileMode.UserRead | UnixFileMode.GroupRead;
    internal const UnixFileMode Executable = Readable | UnixFileMode.UserExecute | UnixFileMode.GroupExecute;
    internal const UnixFileMode Traverse = Executable | UnixFileMode.OtherExecute;
    internal const UnixFileMode IpcMode = Private | UnixFileMode.GroupExecute | UnixFileMode.SetGroup;

    internal static string DirectoryFor(Guid instance) => $"{Root}/{instance:N}";

    internal static IEnumerable<(string Name, string Digest)> Tools(Architecture architecture) => architecture switch
    {
        Architecture.X64 =>
        [
            ("bwrap", "573236e5328ac2ebb08f59ae3a9805b4f8d12bdef14be8af4450d5463294985f"),
            ("busybox", "7ae95c260622412ceba6eb9f45d68f616cdc091a1d71d6c0a08b5875bb2c31dd"),
            ("prlimit", "06275e616ca2b721482aeb564260489be3fdc6d5f86836b4a78e96485845f060"),
            ("systemd-run", "fb8ee22411b3c0cdd56547df9915f387a5d5c7af3e05bbfe5332fda220d4732b")
        ],
        Architecture.Arm64 =>
        [
            ("bwrap", "b3b829e18a7d43ee589dc37e351cb9480ff7301b493d8227b8c754294638b976"),
            ("busybox", "7d93682be37cf6ed46699f6fff546b80bf133cf8ec342c2d04bc23387f78bc34"),
            ("prlimit", "fdf7f9a19d4368b5049b0c57875e7b51e86de04f3f410bd000bfbc86155620ed"),
            ("systemd-run", "78227d5b9a545c2e8dceeb412eda21add3986b35f6d5af1253c5c7c26f00ef54")
        ],
        _ => throw new PlatformNotSupportedException()
    };

    internal static string Machine()
    {
        var id = File.ReadAllText("/etc/machine-id").TrimEnd('\n');
        if (id.Length != 32 || !id.All(char.IsAsciiHexDigitLower) || id.All(static digit => digit == '0'))
            throw new InvalidDataException();
        return ScriptBinding.Hash(Convert.FromHexString(id));
    }

    internal static void RequireProfile()
    {
        var os = File.ReadAllLines("/usr/lib/os-release");
        if (!OperatingSystem.IsLinux() || !BitConverter.IsLittleEndian ||
            RuntimeInformation.OSArchitecture != RuntimeInformation.ProcessArchitecture ||
            CustomScriptSyscallPolicy.ForArchitecture(RuntimeInformation.ProcessArchitecture) is null ||
            !os.Contains("ID=debian", StringComparer.Ordinal) || !os.Contains("VERSION_CODENAME=trixie", StringComparer.Ordinal) ||
            !LinuxCustomScriptSandbox.HasProtectedCgroupMount(File.ReadAllText("/proc/self/mountinfo")))
            throw new InvalidDataException();
    }

    // An ACL can grant access beyond the intended owning group. Refuse it, including inherited defaults.
    [LibraryImport("libc", EntryPoint = "lgetxattr", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint GetAttribute(string path, string name, nint value, nuint size);

    private static void RequireAbsent(string path, string attribute)
    {
        if (GetAttribute(path, attribute, 0, 0) != -1 || Marshal.GetLastPInvokeError() != 61) // ENODATA
            throw new InvalidDataException();
    }

    internal static void RequireDirectory(string path, uint uid, uint gid, UnixFileMode? mode)
    {
        var node = NativeLinux.GetNodeIdentity(path);
        if (node.Type != 0x4000 || node.Uid != uid || node.Gid != gid ||
            (mode.HasValue ? node.Mode != mode : (node.Mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0))
            throw new InvalidDataException();
        RequireAbsent(path, "system.posix_acl_access");
        RequireAbsent(path, "system.posix_acl_default");
    }

    internal static void RequireRoot()
    {
        foreach (var ancestor in new[] { "/", "/var", "/var/lib", Root })
            RequireDirectory(ancestor, 0, 0, null);
    }

    internal static FileStream Open(string path, uint group, UnixFileMode mode, long limit)
    {
        var node = NativeLinux.GetNodeIdentity(path);
        if (node is not { Uid: 0, LinkCount: 1, Type: NativeLinux.RegularFileNodeType } ||
            node.Gid != group || node.Mode != mode) throw new InvalidDataException();
        RequireAbsent(path, "system.posix_acl_access");
        RequireAbsent(path, "security.capability");
        var stream = File.OpenRead(path);
        try
        {
            if (NativeLinux.GetOpenNodeIdentity(stream.SafeFileHandle, path) != node || stream.Length <= 0 || stream.Length > limit)
                throw new InvalidDataException();
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    internal static byte[] Read(string path, uint group, int limit)
    {
        using var stream = Open(path, group, Readable, limit);
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new InvalidDataException();
        return bytes;
    }

    internal static void VerifyTools(string directory, uint group)
    {
        RequireDirectory(directory, 0, group, Executable);
        foreach (var (name, digest) in Tools(RuntimeInformation.ProcessArchitecture))
        {
            using var stream = Open(Path.Combine(directory, name), group, Executable, 4 * 1024 * 1024);
            if (Convert.ToHexStringLower(SHA256.HashData(stream)) != digest) throw new InvalidDataException();
            if (name == "busybox")
            {
                stream.Position = 0;
                if (!LinuxCustomScriptSandbox.IsStaticElf(stream, CustomScriptSyscallPolicy.Native)) throw new InvalidDataException();
            }
        }
    }
}
