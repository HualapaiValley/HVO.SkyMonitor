using System.Buffers.Binary;
using System.Runtime.InteropServices;
using HVO.SkyMonitor.CameraAgent.Common.Automation.Scripts;

namespace HVO.SkyMonitor.CameraAgent.Tests.Automation;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Automation")]
public sealed class CustomScriptSyscallPolicyTests
{
    private const uint X64 = 0xc000003e;
    private const uint Arm64 = 0xc00000b7;
    private const uint Allow = 0x7fff0000;
    private const uint PermissionDenied = 0x00050001;
    private const uint KillProcess = 0x80000000;

    [TestMethod]
    public void X64PolicyPermitsTheVerifiedShellOperationsAndRetainsTheSecurityBoundary()
    {
        var filter = CustomScriptSyscallPolicy.ForArchitecture(Architecture.X64)!.CreateFilter();
        // rt_sigsuspend, wait4, getdents64, getgroups, utimensat, access, faccessat, faccessat2.
        uint[] shell = [130, 61, 217, 115, 280, 21, 269, 439];
        foreach (var nr in shell) Assert.AreEqual(Allow, Evaluate(filter, X64, nr), $"Required syscall {nr}");
        // memfd_create, unshare, mount, socket, ptrace, io_uring_setup, bpf, execveat, personality, x32 read.
        uint[] denied = [319, 272, 165, 41, 101, 425, 321, 322, 135, 0x40000000];
        foreach (var nr in denied) Assert.AreEqual(PermissionDenied, Evaluate(filter, X64, nr), $"Forbidden syscall {nr}");
    }

    [TestMethod]
    public void Arm64PolicyPermitsNativeShellOperationsAndDeniesOtherKernelInterfaces()
    {
        var filter = CustomScriptSyscallPolicy.ForArchitecture(Architecture.Arm64)!.CreateFilter();
        // openat, newfstatat, unlinkat, dup3, pipe2, ppoll, pselect6, execve, rt_sigsuspend, wait4,
        // getdents64, getgroups, utimensat, faccessat, faccessat2. openat's dirfd must not be mistaken for clone flags.
        uint[] shell = [56, 79, 35, 24, 59, 73, 72, 221, 133, 260, 61, 158, 88, 48, 439];
        foreach (var nr in shell) Assert.AreEqual(Allow, Evaluate(filter, Arm64, nr, 16, uint.MaxValue), $"Required syscall {nr}");
        // Legacy x64 numbers can name AIO, xattr and mount operations here. Also cover personality, ptrace,
        // anonymous files, keys, namespaces, alternate exec and memory protection, and the modern mount API.
        uint[] denied = [0, 1, 2, 4, 5, 7, 9, 10, 39, 40, 41, 92, 97, 117, 217, 218, 219, 241, 242, 243,
            265, 268, 269, 270, 271, 277, 279, 280, 281, 282, 288, 425, 426, 427, 428, 429, 430, 431, 432,
            433, 438, 442, 447, 9999, uint.MaxValue];
        foreach (var nr in denied) Assert.AreEqual(PermissionDenied, Evaluate(filter, Arm64, nr), $"Forbidden syscall {nr}");
        for (uint nr = 180; nr <= 212; nr++) // POSIX queues, SysV IPC, socket through recvmsg
            Assert.AreEqual(PermissionDenied, Evaluate(filter, Arm64, nr), $"Forbidden IPC/network syscall {nr}");
    }

    [TestMethod]
    [DataRow(Architecture.X64, X64, 56U, 9U, 10U)]
    [DataRow(Architecture.Arm64, Arm64, 220U, 222U, 226U)]
    public void ArchitectureAndArgumentFiltersPrecedeEveryAllow(Architecture architecture, uint auditArch, uint clone, uint mmap, uint mprotect)
    {
        var filter = CustomScriptSyscallPolicy.ForArchitecture(architecture)!.CreateFilter();
        foreach (var foreign in new[] { architecture == Architecture.X64 ? Arm64 : X64, 0x40000003U, 0x40000028U, auditArch & ~0x40000000U })
            Assert.AreEqual(KillProcess, Evaluate(filter, foreign, clone), $"Foreign ABI {foreign:X8}");
        Assert.AreEqual(0x00050026U, Evaluate(filter, auditArch, 435), "clone3 must return ENOSYS.");
        Assert.AreEqual(Allow, Evaluate(filter, auditArch, clone, 16, 17), "Ordinary fork-style clone with SIGCHLD.");
        uint[] namespaces = [0x80, 0x20000, 0x02000000, 0x04000000, 0x08000000, 0x10000000, 0x20000000, 0x40000000];
        foreach (var flag in namespaces)
            Assert.AreEqual(PermissionDenied, Evaluate(filter, auditArch, clone, 16, flag | 17), $"Namespace bit {flag:X8}");
        foreach (var nr in new[] { mmap, mprotect })
        {
            Assert.AreEqual(Allow, Evaluate(filter, auditArch, nr, 32, 3), "Read/write pages.");
            Assert.AreEqual(PermissionDenied, Evaluate(filter, auditArch, nr, 32, 5), "Executable pages.");
        }
    }

    [TestMethod]
    public async Task UnsupportedOrForeignArchitecturesRefuseAvailabilityAndExecution()
    {
        foreach (var architecture in Enum.GetValues<Architecture>().Append((Architecture)int.MaxValue))
        {
            if (architecture is not (Architecture.X64 or Architecture.Arm64))
                Assert.IsNull(CustomScriptSyscallPolicy.ForArchitecture(architecture));
            else if (architecture == RuntimeInformation.ProcessArchitecture) continue;
            Assert.AreEqual("script.sandbox-architecture-unqualified", LinuxCustomScriptSandbox.ProbeUnavailableReason(architecture));
            var result = await LinuxCustomScriptSandbox.ExecuteAsync(CustomScriptTaskAdapterTests.Script("exit 42"), architecture, default).ConfigureAwait(false);
            Assert.AreEqual("isolation-unavailable", result.Status);
            Assert.IsNull(result.ExitCode);
            Assert.AreEqual(0L, result.StdoutBytes + result.StderrBytes);
        }
        if (!OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64)
        {
            var descriptor = CustomScriptTaskAdapterTests.Adapter(CustomScriptTaskAdapterTests.Script()).Describe();
            Assert.AreEqual("script.sandbox-linux-required", descriptor.UnavailableReason);
            Assert.IsEmpty(descriptor.Targets);
            var result = await LinuxCustomScriptSandbox.ExecuteAsync(CustomScriptTaskAdapterTests.Script(), default).ConfigureAwait(false);
            Assert.AreEqual("isolation-unavailable", result.Status);
            Assert.IsNull(result.ExitCode);
        }
    }

    private static uint Evaluate(byte[] policy, uint auditArch, uint syscall, int argumentOffset = 0, uint argumentValue = 0)
    {
        var data = new byte[64];
        BinaryPrimitives.WriteUInt32LittleEndian(data, syscall);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), auditArch);
        if (argumentOffset != 0) BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(argumentOffset), argumentValue);
        uint accumulator = 0;
        for (var index = 0; index < policy.Length / 8; index++)
        {
            var instruction = policy.AsSpan(index * 8, 8);
            var value = BinaryPrimitives.ReadUInt32LittleEndian(instruction[4..]);
            switch (BinaryPrimitives.ReadUInt16LittleEndian(instruction))
            {
                case 0x20: accumulator = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)value)); break;
                case 0x15: index += accumulator == value ? instruction[2] : instruction[3]; break;
                case 0x45: index += (accumulator & value) != 0 ? instruction[2] : instruction[3]; break;
                case 0x06: return value;
                default: Assert.Fail("Unsupported BPF instruction in the qualification evaluator."); break;
            }
        }
        Assert.Fail("The policy must return a bounded disposition.");
        return 0;
    }
}
