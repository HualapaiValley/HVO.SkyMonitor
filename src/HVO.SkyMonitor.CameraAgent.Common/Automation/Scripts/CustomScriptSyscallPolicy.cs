using System.Buffers.Binary;
using System.Runtime.InteropServices;
using HVO.SkyMonitor.Deployment.Contracts;

namespace HVO.SkyMonitor.CameraAgent.Common.Automation.Scripts;

/// <summary>One little-endian Linux ABI binds the registration digest, static interpreter and seccomp filter.</summary>
internal sealed class CustomScriptSyscallPolicy(string identity, ushort elfMachine, uint clone, uint mmap, uint mprotect, uint[] allowedSyscalls)
{
    internal string Identity { get; } = identity;
    internal ushort ElfMachine { get; } = elfMachine;

    private static readonly CustomScriptSyscallPolicy X64 = new(CameraAgentCustomScriptPackage.X64Policy, 62, 56, 9, 10,
        [0, 1, 2, 3, 4, 5, 6, 7, 8, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25,
         26, 27, 28, 32, 33, 34, 35, 39, 57, 58, 59, 60, 61, 62, 63, 72, 73, 74, 75, 76, 77, 78,
         79, 80, 81, 82, 83, 84, 85, 86, 87, 88, 89, 90, 91, 95, 96, 97, 98, 99, 100, 102, 104,
         107, 108, 110, 111, 112, 131, 137, 138, 158, 186, 201, 202, 204, 218, 219, 228, 230, 231,
         234, 257, 258, 262, 263, 264, 267, 269, 270, 271, 273, 280, 281, 292, 293, 302, 318, 332, 334, 439,
         130, 217, 115]);

    // Native LP64 numbers from Linux arch/arm64/include/uapi/asm/unistd.h and include/uapi/asm-generic/unistd.h.
    // In particular open/stat/unlink, fork, dup2, pipe, poll and select have no legacy entries on AArch64.
    private static readonly CustomScriptSyscallPolicy Arm64 = new("hvo-custom-script-linux-arm64-v1", 183, 220, 222, 226,
        [
            17, 22, 23, 24, 25, 29, 32,          // getcwd, epoll_pwait, dup, dup3, fcntl, ioctl, flock
            34, 35, 36, 37, 38,                  // mkdirat, unlinkat, symlinkat, linkat, renameat
            43, 44, 45, 46, 48, 49, 50, 52, 53,  // statfs, fstatfs, truncate, ftruncate, faccessat, chdir, fchdir, fchmod, fchmodat
            56, 57, 59, 61, 62,                  // openat, close, pipe2, getdents64, lseek
            63, 64, 65, 66, 67, 68,              // read, write, readv, writev, pread64, pwrite64
            72, 73, 78, 79, 80, 82, 83, 88,      // pselect6, ppoll, readlinkat, newfstatat, fstat, fsync, fdatasync, utimensat
            93, 94, 96, 98, 99, 101,             // exit, exit_group, set_tid_address, futex, set_robust_list, nanosleep
            113, 115, 123, 124, 128, 129, 131,   // clock_gettime, clock_nanosleep, sched_getaffinity, sched_yield, restart_syscall, kill, tgkill
            132, 133, 134, 135, 139,             // sigaltstack, rt_sigsuspend, rt_sigaction, rt_sigprocmask, rt_sigreturn
            153, 155, 157, 158, 160,             // times, getpgid, setsid, getgroups, uname
            163, 165, 166, 169,                  // getrlimit, getrusage, umask, gettimeofday
            172, 173, 174, 175, 176, 177, 178, 179, // getpid, getppid, getuid, geteuid, getgid, getegid, gettid, sysinfo
            214, 215, 216, 221, 227, 232, 233,   // brk, munmap, mremap, execve, msync, mincore, madvise
            260, 261, 278, 291, 293, 439         // wait4, prlimit64, getrandom, statx, rseq, faccessat2
        ]);

    internal static CustomScriptSyscallPolicy? ForArchitecture(Architecture architecture) => architecture switch
    {
        Architecture.X64 => X64,
        Architecture.Arm64 => Arm64,
        _ => null
    };

    internal static CustomScriptSyscallPolicy Native => ForArchitecture(RuntimeInformation.ProcessArchitecture)
        ?? throw new PlatformNotSupportedException();

    internal byte[] CreateFilter()
    {
        var instructions = new List<(ushort Code, byte True, byte False, uint Value)>();
        Load(4); // seccomp_data.arch: Linux AUDIT_ARCH_64BIT | AUDIT_ARCH_LE | EM_*.
        Jump(0xc0000000U | ElfMachine, 1, 0);
        Return(0x80000000); // SECCOMP_RET_KILL_PROCESS for any foreign ABI, including compat and big-endian.
        Load(0); // nr; x32 numbers also fall through to EPERM.
        Jump(435, 0, 1); // clone3: signal ENOSYS so libc can fall back to the filtered clone.
        Return(0x00050026);
        Jump(clone, 0, 4);
        Load(16); // low word of args[0] on both qualified little-endian ABIs
        instructions.Add((0x45, 0, 1, 0x7e020080)); // CLONE_NEW* and CLONE_NEWTIME
        Return(0x00050001);
        Return(0x7fff0000);
        foreach (var number in new[] { mmap, mprotect })
        {
            Jump(number, 0, 4);
            Load(32); // low word of args[2], the protection flags
            instructions.Add((0x45, 0, 1, 4)); // PROT_EXEC
            Return(0x00050001);
            Return(0x7fff0000);
        }
        foreach (var number in allowedSyscalls)
        {
            Jump(number, 0, 1);
            Return(0x7fff0000);
        }
        Return(0x00050001); // EPERM for every unlisted number.
        var bytes = new byte[instructions.Count * 8];
        for (var index = 0; index < instructions.Count; index++)
        {
            var item = instructions[index];
            var span = bytes.AsSpan(index * 8, 8);
            BinaryPrimitives.WriteUInt16LittleEndian(span, item.Code);
            span[2] = item.True;
            span[3] = item.False;
            BinaryPrimitives.WriteUInt32LittleEndian(span[4..], item.Value);
        }
        return bytes;

        void Load(uint offset) => instructions.Add((0x20, 0, 0, offset));
        void Jump(uint value, byte yes, byte no) => instructions.Add((0x15, yes, no, value));
        void Return(uint value) => instructions.Add((0x06, 0, 0, value));
    }
}
