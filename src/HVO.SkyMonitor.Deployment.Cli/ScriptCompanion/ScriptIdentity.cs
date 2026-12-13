using System.Globalization;
using System.Runtime.InteropServices;
using HVO.SkyMonitor.CameraAgent.Common.Automation.Scripts;

namespace HVO.SkyMonitor.Deployment;

internal static partial class ScriptIdentity
{
    private static readonly string[] Controllers = ["cpu", "memory", "pids"];
    private static readonly string[] Capabilities = ["CapEff", "CapPrm", "CapInh", "CapAmb"];

    [LibraryImport("libc", EntryPoint = "getpwuid_r")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial int GetUser(uint uid, byte* entry, byte* buffer, nuint length, out nint result);

    [LibraryImport("libc", EntryPoint = "getgrgid_r")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial int GetGroup(uint gid, byte* entry, byte* buffer, nuint length, out nint result);

    [LibraryImport("libc", EntryPoint = "getgrouplist", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int Groups(string user, uint group, out uint first, ref int count);

    internal static unsafe void RequireAccount(ScriptBinding binding)
    {
        // Both supported targets use the 64-bit Linux passwd ABI. Never request a shadow entry.
        const int length = 16384;
        byte* entry = stackalloc byte[48];
        byte* buffer = stackalloc byte[length];
        if (IntPtr.Size != 8 || GetUser(binding.ServiceUid, entry, buffer, length, out var result) != 0 ||
            result == 0 || *(uint*)(entry + 20) != binding.ServiceGid ||
            Marshal.PtrToStringUTF8(*(nint*)entry) is not { } name ||
            name != "hvo-sc-" + binding.Instance.ToString("N")[..24] ||
            Marshal.PtrToStringUTF8(*(nint*)(entry + 32)) != ScriptPackage.DirectoryFor(binding.Instance) + "/home" ||
            Marshal.PtrToStringUTF8(*(nint*)(entry + 40)) != "/usr/sbin/nologin")
            throw new InvalidDataException();
        RequirePrivateGroup(binding.ClientUid, binding.ClientGid);
        RequirePrivateGroup(binding.ServiceUid, binding.ServiceGid);
        var count = 1;
        if (Groups(name, binding.ServiceGid, out var group, ref count) != 1 || group != binding.ServiceGid)
            throw new InvalidDataException();
    }

    private static unsafe void RequirePrivateGroup(uint uid, uint gid)
    {
        const int length = 16384;
        byte* entry = stackalloc byte[48];
        byte* buffer = stackalloc byte[length];
        if (GetUser(uid, entry, buffer, length, out var result) != 0 || result == 0 ||
            *(uint*)(entry + 20) != gid || Marshal.PtrToStringUTF8(*(nint*)entry) is not { } user ||
            GetGroup(gid, entry, buffer, length, out result) != 0 || result == 0 ||
            Marshal.PtrToStringUTF8(*(nint*)entry) != user)
            throw new InvalidDataException();
        // Reject an explicitly shared group even when an administrator chose a private-looking name.
        var members = *(nint**)(entry + 24);
        if (members == null || (members[0] != 0 && (Marshal.PtrToStringUTF8(members[0]) != user || members[1] != 0)))
            throw new InvalidDataException();
    }

    internal static string Slice(uint uid) => FormattableString.Invariant(
        $"/user.slice/user-{uid}.slice/user@{uid}.service/app.slice");

    internal static void RequireService(ScriptBinding binding)
    {
        var uid = binding.ServiceUid.ToString(CultureInfo.InvariantCulture);
        var gid = binding.ServiceGid.ToString(CultureInfo.InvariantCulture);
        if (NativeLinux.getuid() != binding.ServiceUid || NativeLinux.getgid() != binding.ServiceGid ||
            Environment.ProcessPath != ScriptPackage.DirectoryFor(binding.Instance) + "/service/hvo-script" ||
            Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") != "/run/user/" + uid ||
            File.ReadAllText("/proc/self/cgroup").TrimEnd('\n') != "0::" + Slice(binding.ServiceUid) + "/" + ScriptProvisioning.UnitName ||
            !SafeStatus(File.ReadAllLines("/proc/self/status"), uid, gid))
            throw new InvalidDataException();
        var controllers = File.ReadAllText("/sys/fs/cgroup" + Slice(binding.ServiceUid) + "/cgroup.subtree_control")
            .Split([' ', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var unit = "/sys/fs/cgroup" + Slice(binding.ServiceUid) + "/" + ScriptProvisioning.UnitName;
        if (!Controllers.All(controller => controllers.Contains(controller, StringComparer.Ordinal)) ||
            !ServiceLimits(Read("memory.max"), Read("memory.swap.max"), Read("pids.max"), Read("cpu.max")))
            throw new InvalidDataException();

        string Read(string name) => File.ReadAllText(Path.Combine(unit, name)).Trim();
    }

    internal static bool ServiceLimits(string memory, string swap, string tasks, string cpu)
    {
        var values = cpu.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return memory == "201326592" && swap == "0" && tasks == "64" && values.Length == 2 &&
            long.TryParse(values[0], NumberStyles.None, CultureInfo.InvariantCulture, out var quota) &&
            long.TryParse(values[1], NumberStyles.None, CultureInfo.InvariantCulture, out var period) &&
            quota > 0 && quota <= period / 2;
    }

    internal static bool SafeStatus(IEnumerable<string> lines, string uid, string gid)
    {
        var fields = lines.Select(static line => line.Split(':', 2)).Where(static pair => pair.Length == 2)
            .ToDictionary(static pair => pair[0], static pair => pair[1].Trim(), StringComparer.Ordinal);
        return uid != "0" && gid != "0" && fields.GetValueOrDefault("Uid") == string.Join('\t', Enumerable.Repeat(uid, 4)) &&
            fields.GetValueOrDefault("Gid") == string.Join('\t', Enumerable.Repeat(gid, 4)) &&
            fields.GetValueOrDefault("Groups") is { } groups && (groups.Length == 0 || groups == gid) &&
            fields.GetValueOrDefault("NoNewPrivs") == "1" &&
            Capabilities.All(name => fields.GetValueOrDefault(name) == "0000000000000000");
    }

    internal static bool NoRemainingScopes(uint uid) => !Directory.EnumerateDirectories(
        "/sys/fs/cgroup" + Slice(uid), "hvo-custom-script-*.scope", SearchOption.TopDirectoryOnly).Any();
}
