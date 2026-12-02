/* Freestanding, bounded qualification payload. No libc, heap, fork, namespace creation or live I/O. */
#include <asm/unistd.h>

#if defined(__x86_64__)
static long call(long n, long a, long b, long c, long d, long e, long f) {
    register long r10 __asm__("r10") = d, r8 __asm__("r8") = e, r9 __asm__("r9") = f;
    long result;
    __asm__ volatile("syscall" : "=a"(result) : "a"(n), "D"(a), "S"(b), "d"(c), "r"(r10), "r"(r8), "r"(r9) : "rcx", "r11", "memory");
    return result;
}
#ifndef PRELOAD
__asm__(".global _start\n_start:\nmov %rsp,%rdi\ncall entry\nud2");
#endif
#elif defined(__aarch64__)
static long call(long n, long a, long b, long c, long d, long e, long f) {
    register long x8 __asm__("x8") = n, x0 __asm__("x0") = a, x1 __asm__("x1") = b,
        x2 __asm__("x2") = c, x3 __asm__("x3") = d, x4 __asm__("x4") = e, x5 __asm__("x5") = f;
    __asm__ volatile("svc 0" : "+r"(x0) : "r"(x8), "r"(x1), "r"(x2), "r"(x3), "r"(x4), "r"(x5) : "memory");
    return x0;
}
#ifndef PRELOAD
__asm__(".global _start\n_start:\nmov x0,sp\nbl entry\nbrk 0");
#endif
#else
#error Unsupported sandbox probe architecture
#endif
#ifdef PRELOAD
__attribute__((constructor)) static void preload(void) { call(__NR_exit_group, 42, 0, 0, 0, 0, 0); }
#else
void entry(long *stack) {
    char **argv = (char **)(stack + 1);
    int result = 0;
    const char name[] = "bounded-probe";
    char mode = stack[0] > 1 ? argv[1][0] : 'x';
    if (mode == 'm') {
        /* Multiple anonymous files must all be refused, before even one byte can escape ScratchBytes. */
        for (int i = 0; i < 4; i++) if (call(__NR_memfd_create, (long)name, 0, 0, 0, 0, 0) != -1) result = 11;
    } else if (mode == 'n') {
        if (call(__NR_unshare, 0x10000000, 0, 0, 0, 0, 0) >= 0) result = 12;
        if (call(__NR_mount, (long)"none", (long)"/work", (long)"cgroup2", 0, 0, 0) != -1) result = 13;
    } else if (mode == 's') {
        if (call(__NR_socket, 1, 1, 0, 0, 0, 0) != -1) result = 14;
        if (call(__NR_socket, 2, 1, 0, 0, 0, 0) != -1) result = 15;
    } else if (mode == 'e') {
        if (call(__NR_mmap, 0, 4096, 7, 0x22, -1, 0) != -1) result = 16;
        if (call(__NR_mprotect, 0, 4096, 5, 0, 0, 0) != -1) result = 18;
        if (call(__NR_execveat, -1, (long)"", 0, 0, 0, 0) != -1) result = 19;
    } else if (mode == 'k') {
        /* Inert arguments: EPERM must precede argument validation or any kernel operation. */
        if (call(__NR_ptrace, -1, -1, 0, 0, 0, 0) != -1) result = 20;
        if (call(__NR_personality, 0xffffffffUL, 0, 0, 0, 0, 0) != -1) result = 21;
        if (call(__NR_bpf, -1, 0, 0, 0, 0, 0) != -1) result = 22;
        if (call(__NR_io_uring_setup, 0, 0, 0, 0, 0, 0) != -1) result = 23;
    } else result = 17;
    if (!result) call(__NR_write, 1, (long)"ok", 2, 0, 0, 0);
    call(__NR_exit_group, result, 0, 0, 0, 0, 0);
}
#endif
