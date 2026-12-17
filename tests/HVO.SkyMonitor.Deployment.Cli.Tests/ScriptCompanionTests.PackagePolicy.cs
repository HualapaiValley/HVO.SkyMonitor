using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using HVO.SkyMonitor.CameraAgent.Common.Automation.Scripts;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

public sealed partial class ScriptCompanionTests
{
    [TestMethod]
    public void CompanionPackageDirectoryRequiresTheRecordedNodeOwnerGroupAndMode()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Directory.CreateDirectory(Path.Combine(root.FullName, "package"), ScriptPackage.Private).FullName;
            var node = NativeLinux.GetNodeIdentity(path);
            ScriptPackage.RequireDirectory(path, node.Uid, node.Gid, node.Mode);
            ScriptPackage.RequireDirectory(path, node.Uid, node.Gid, null);
            Assert.ThrowsExactly<InvalidDataException>(() =>
                ScriptPackage.RequireDirectory(path, node.Uid ^ 1u, node.Gid, node.Mode));
            Assert.ThrowsExactly<InvalidDataException>(() =>
                ScriptPackage.RequireDirectory(path, node.Uid, node.Gid ^ 1u, node.Mode));
            Assert.ThrowsExactly<InvalidDataException>(() =>
                ScriptPackage.RequireDirectory(path, node.Uid, node.Gid, node.Mode ^ UnixFileMode.GroupRead));
            var alias = Directory.CreateSymbolicLink(Path.Combine(root.FullName, "alias"), path);
            Assert.ThrowsExactly<InvalidDataException>(() =>
                ScriptPackage.RequireDirectory(alias.FullName, node.Uid, node.Gid, node.Mode));
            Assert.AreEqual(node, NativeLinux.GetNodeIdentity(path));
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    public void CompanionAdmissionRefusesSubstitutedPackageInputsWithoutChangingTheirTargets()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var binding = CompanionBinding(ScriptInventory.Parse(Encoding.UTF8.GetBytes(Document), Instance));
            var retained = Path.Combine(root.FullName, "retained");
            File.WriteAllText(retained, "operator material");
            var before = NativeLinux.GetNodeIdentity(retained);
            var entry = File.CreateSymbolicLink(Path.Combine(root.FullName, "hvo-script"), retained);
            var tools = Directory.CreateSymbolicLink(Path.Combine(root.FullName, "tools"), root.CreateSubdirectory("empty").FullName);

            Assert.ThrowsExactly<InvalidDataException>(() => ScriptProvisioning.VerifyExecutable(root.FullName, binding));
            Assert.ThrowsExactly<InvalidDataException>(() => ScriptPackage.Read(entry.FullName, binding.ServiceGid, 4096));
            Assert.ThrowsExactly<InvalidDataException>(() => ScriptPackage.VerifyTools(tools.FullName, binding.ServiceGid));
            Assert.AreEqual(retained, entry.LinkTarget);
            Assert.AreEqual(before, NativeLinux.GetNodeIdentity(retained));
            Assert.AreEqual("operator material", File.ReadAllText(retained));
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    public void CompanionEffectiveServiceIdentityAllowsNoExtraGroupsOrRootIds()
    {
        Assert.IsTrue(Accepted("123", "456", string.Empty));
        Assert.IsFalse(Accepted("123", "456", "456 789"));
        Assert.IsFalse(Accepted("0", "456", "456"));
        Assert.IsFalse(Accepted("123", "0", string.Empty));
        Assert.AreEqual("/user.slice/user-123.slice/user@123.service/app.slice", ScriptIdentity.Slice(123));

        static bool Accepted(string uid, string gid, string groups) => ScriptIdentity.SafeStatus(
        [
            $"Uid:\t{uid}\t{uid}\t{uid}\t{uid}", $"Gid:\t{gid}\t{gid}\t{gid}\t{gid}",
            $"Groups:\t{groups}", "NoNewPrivs:\t1",
            "CapInh:\t0000000000000000", "CapPrm:\t0000000000000000",
            "CapEff:\t0000000000000000", "CapAmb:\t0000000000000000"
        ], uid, gid);
    }

    [TestMethod]
    [DataRow("50000 100001", true)]
    [DataRow("50001 100001", false)]
    [DataRow("0 100000", false)]
    [DataRow("1 0", false)]
    [DataRow("50000", false)]
    [DataRow("50000 100000 0", false)]
    [DataRow("50000 max", false)]
    [DataRow("50000 9223372036854775808", false)]
    public void CompanionEffectiveCpuLimitRequiresABoundedPositiveQuotaAndPeriod(string cpu, bool expected) =>
        Assert.AreEqual(expected, ScriptIdentity.ServiceLimits("201326592", "0", "64", cpu));

    [TestMethod]
    public void CompanionServiceUnitBindsRestartAndDrainToTheDedicatedSlice()
    {
        var lines = ScriptProvisioning.Unit(Instance, Digest).Split('\n');
        Assert.AreEqual($"ExecStart={ScriptPackage.DirectoryFor(Instance)}/service/hvo-script internal-script-companion {Instance:N} {Digest}",
            lines.Single(line => line.StartsWith("ExecStart=", StringComparison.Ordinal)));
        foreach (var setting in new[]
        {
            "Slice=app.slice", "UMask=0007", "LimitCORE=0", "TasksMax=64", "MemorySwapMax=0", "CPUQuota=50%",
            "KillMode=control-group", "TimeoutStopSec=340", "Restart=on-failure", "RestartSec=10"
        })
        {
            var prefix = setting[..(setting.IndexOf('=', StringComparison.Ordinal) + 1)];
            Assert.AreEqual(setting, lines.Single(line => line.StartsWith(prefix, StringComparison.Ordinal)));
        }
    }

    [TestMethod]
    public void CompanionDelegationMustBelongToTheUnifiedCgroupMount()
    {
        const string mount = "31 30 0:29 / /sys/fs/cgroup rw - cgroup2 cgroup rw,nsdelegate";
        Assert.IsTrue(LinuxCustomScriptSandbox.HasProtectedCgroupMount("unrelated\n" + mount));
        Assert.IsFalse(LinuxCustomScriptSandbox.HasProtectedCgroupMount(
            mount.Replace("/sys/fs/cgroup", "/other", StringComparison.Ordinal)));
        Assert.IsFalse(LinuxCustomScriptSandbox.HasProtectedCgroupMount(
            mount.Replace("cgroup2", "cgroup", StringComparison.Ordinal)));
        Assert.IsFalse(LinuxCustomScriptSandbox.HasProtectedCgroupMount(
            mount.Replace("nsdelegate", "nsdelegate-extra", StringComparison.Ordinal)));
        Assert.IsFalse(LinuxCustomScriptSandbox.HasProtectedCgroupMount(mount + " - extra"));
    }

    [TestMethod]
    [DataRow(Architecture.X64, 62, "hvo-custom-script-linux-x64-v4")]
    [DataRow(Architecture.Arm64, 183, "hvo-custom-script-linux-arm64-v1")]
    public void CompanionInterpreterAndFilterRequireTheSameApprovedAbi(Architecture target, int machine, string identity)
    {
        var policy = CustomScriptSyscallPolicy.ForArchitecture(target)!;
        Assert.AreEqual(identity, policy.Identity);
        // The in-memory CLI filter must name this ABI, fail closed on a mismatch and deny unlisted calls.
        var filter = policy.CreateFilter();
        Assert.AreEqual(0, filter.Length % 8);
        byte[] guard =
        [
            0x20, 0, 0, 0, 4, 0, 0, 0, // Load seccomp_data.arch.
            0x15, 0, 1, 0, (byte)machine, 0, 0, 0xc0, // Skip the refusal only on the native ABI.
            6, 0, 0, 0, 0, 0, 0, 0x80 // KILL_PROCESS.
        ];
        byte[] defaultDeny = [6, 0, 0, 0, 1, 0, 5, 0];
        CollectionAssert.AreEqual(guard, filter[..guard.Length]);
        CollectionAssert.AreEqual(defaultDeny, filter[^defaultDeny.Length..]);

        // Only a header and two program-table records, with no instructions or on-disk file.
        const int load = 64;
        const int second = load + 56;
        var bytes = new byte[second + 56];
        "\u007fELF\u0002\u0001\u0001"u8.CopyTo(bytes);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(16), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(18), (ushort)machine);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(24), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(32), load);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(52), load);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(54), 56);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(56), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(load), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(load + 4), 5);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(load + 32), 2);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(load + 40), 2);

        Assert.IsTrue(Accepted(bytes));
        Assert.IsFalse(Accepted(bytes[..63]));
        Assert.IsFalse(Accepted(bytes[..^1]));
        Reject(18, 0); // Wrong ABI.
        Reject(24, 2); // Entry just beyond the file-backed bytes.
        Reject(54, 55); // Corrupt program-header stride.
        Reject(load + 4, 4); // Readable only.
        Reject(load + 40, 1); // File segment exceeds its memory extent.
        Reject(second, 2); // PT_DYNAMIC after a qualifying PT_LOAD.
        Reject(second, 3); // PT_INTERP.

        bool Accepted(byte[] header)
        {
            using var stream = new MemoryStream(header, writable: false);
            return LinuxCustomScriptSandbox.IsStaticElf(stream, policy);
        }

        void Reject(int offset, byte replacement)
        {
            var changed = (byte[])bytes.Clone();
            changed[offset] = replacement;
            Assert.IsFalse(Accepted(changed));
        }
    }
}
