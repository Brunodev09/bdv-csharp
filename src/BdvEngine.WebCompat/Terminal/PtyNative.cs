using System.Runtime.InteropServices;

namespace BdvEngine.Terminal;

// [lx-term] libc calls behind Pty (macOS + Linux). No fork() from .NET: the child starts through posix_spawn with
// POSIX_SPAWN_SETSID and file actions that open the pty slave as fd 0/1/2 (the first tty a session leader opens becomes its
// controlling terminal on both XNU and Linux).
//
// Variadic functions (ioctl, fcntl): Apple's arm64 ABI passes variadic arguments on the stack while a P/Invoke passes every
// argument as a named one (registers x0–x7 first). The *_apple entry points pad the register arguments with six dummies so
// the real third argument lands in the first stack slot, where the callee's va_arg reads it. x86-64 and Linux arm64 pass
// variadic arguments like named ones: the plain declarations are right there.
internal static unsafe class PtyNative
{
    private const string Libc = "libc";

    internal static readonly bool IsMac = OperatingSystem.IsMacOS();
    internal static readonly bool IsLinux = OperatingSystem.IsLinux();
    private static readonly bool AppleArm = IsMac && RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

    // fcntl.h / ioctl numbers
    internal static int O_RDWR => 2;
    internal static int O_NOCTTY => IsMac ? 0x20000 : 0x100;
    internal static int O_CLOEXEC => IsMac ? 0x1000000 : 0x80000;
    internal const int F_SETFD = 2, FD_CLOEXEC = 1;
    internal static nuint TIOCSWINSZ => IsMac ? 0x80087467u : 0x5414u;
    internal static nuint TIOCGWINSZ => IsMac ? 0x40087468u : 0x5413u;
    // spawn.h
    internal const short POSIX_SPAWN_SETSIGDEF = 0x04, POSIX_SPAWN_SETSIGMASK = 0x08;
    internal static short POSIX_SPAWN_SETSID => IsMac ? (short)0x0400 : (short)0x80;
    internal const short POSIX_SPAWN_CLOEXEC_DEFAULT_MAC = 0x4000;
    // signals (same numbers on macOS and Linux for these)
    internal const int SIGHUP = 1, SIGINT = 2, SIGKILL = 9, SIGTERM = 15, SIGWINCH = 28;
    internal static int SIGCONT => IsMac ? 19 : 18;   // (differs: 19 on macOS, 18 on Linux)
    internal const int WNOHANG = 1;
    internal const int EINTR = 4, EAGAIN_MAC = 35, EAGAIN_LINUX = 11, EIO = 5, ECHILD = 10;
    internal const short POLLIN = 0x1, POLLERR = 0x8, POLLHUP = 0x10, POLLNVAL = 0x20;

    [StructLayout(LayoutKind.Sequential)]
    internal struct PollFd
    {
        public int fd; public short events; public short revents;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct WinSize
    {
        public ushort ws_row, ws_col, ws_xpixel, ws_ypixel;
    }

    [DllImport(Libc, SetLastError = true)] internal static extern int posix_openpt(int flags);
    [DllImport(Libc, SetLastError = true)] internal static extern int grantpt(int fd);
    [DllImport(Libc, SetLastError = true)] internal static extern int unlockpt(int fd);
    [DllImport(Libc, SetLastError = true)] internal static extern int ptsname_r(int fd, byte* buf, nuint len);
    // open(2) is variadic but reads its mode only with O_CREAT: never passed here, so the two named arguments are exact
    [DllImport(Libc, SetLastError = true, EntryPoint = "open")] internal static extern int open2(byte* path, int flags);
    [DllImport(Libc, SetLastError = true)] internal static extern int close(int fd);
    [DllImport(Libc, SetLastError = true)] internal static extern nint read(int fd, byte* buf, nuint count);
    [DllImport(Libc, SetLastError = true)] internal static extern nint write(int fd, byte* buf, nuint count);
    [DllImport(Libc, SetLastError = true)] internal static extern int pipe(int* fds);
    [DllImport(Libc, SetLastError = true)] internal static extern int poll(PollFd* fds, nuint nfds, int timeout);
    [DllImport(Libc, SetLastError = true)] internal static extern int waitpid(int pid, int* status, int options);
    [DllImport(Libc, SetLastError = true)] internal static extern int kill(int pid, int sig);
    [DllImport(Libc, SetLastError = true)] internal static extern int getpgid(int pid);
    [DllImport(Libc, SetLastError = true)] internal static extern int tcgetpgrp(int fd);

    [DllImport(Libc, EntryPoint = "ioctl", SetLastError = true)] private static extern int ioctl_std(int fd, nuint req, void* arg);
    [DllImport(Libc, EntryPoint = "ioctl", SetLastError = true)] private static extern int ioctl_apple(int fd, nuint req, nint p2, nint p3, nint p4, nint p5, nint p6, nint p7, void* arg);
    [DllImport(Libc, EntryPoint = "fcntl", SetLastError = true)] private static extern int fcntl_std(int fd, int cmd, nint arg);
    [DllImport(Libc, EntryPoint = "fcntl", SetLastError = true)] private static extern int fcntl_apple(int fd, int cmd, nint p2, nint p3, nint p4, nint p5, nint p6, nint p7, nint arg);

    internal static int Ioctl(int fd, nuint req, void* arg) => AppleArm ? ioctl_apple(fd, req, 0, 0, 0, 0, 0, 0, arg) : ioctl_std(fd, req, arg);
    internal static int Fcntl(int fd, int cmd, nint arg) => AppleArm ? fcntl_apple(fd, cmd, 0, 0, 0, 0, 0, 0, arg) : fcntl_std(fd, cmd, arg);

    // spawn.h: posix_spawnattr_t / posix_spawn_file_actions_t are pointers on macOS and structs (336 / 80 bytes) in glibc —
    // callers pass a 512-byte zeroed block either way
    [DllImport(Libc)] internal static extern int posix_spawn(int* pid, byte* path, void* fileActions, void* attr, byte** argv, byte** envp);
    [DllImport(Libc)] internal static extern int posix_spawn_file_actions_init(void* fa);
    [DllImport(Libc)] internal static extern int posix_spawn_file_actions_destroy(void* fa);
    [DllImport(Libc)] internal static extern int posix_spawn_file_actions_addopen(void* fa, int fd, byte* path, int oflag, int mode);
    [DllImport(Libc)] internal static extern int posix_spawn_file_actions_adddup2(void* fa, int fd, int newfd);
    [DllImport(Libc)] internal static extern int posix_spawn_file_actions_addchdir_np(void* fa, byte* path);
    [DllImport(Libc)] internal static extern int posix_spawnattr_init(void* attr);
    [DllImport(Libc)] internal static extern int posix_spawnattr_destroy(void* attr);
    [DllImport(Libc)] internal static extern int posix_spawnattr_setflags(void* attr, short flags);
    [DllImport(Libc)] internal static extern int posix_spawnattr_setsigdefault(void* attr, void* sigset);
    [DllImport(Libc)] internal static extern int posix_spawnattr_setsigmask(void* attr, void* sigset);
    [DllImport(Libc, EntryPoint = "sigfillset")] private static extern int sigfillset_glibc(void* set);
    [DllImport(Libc, EntryPoint = "sigemptyset")] private static extern int sigemptyset_glibc(void* set);
    [DllImport(Libc, EntryPoint = "sigdelset")] private static extern int sigdelset_glibc(void* set, int sig);

    /// <summary>sigset_t helpers: macOS's sigset_t is a 32-bit mask (sigfillset / sigemptyset are macros there); glibc's is
    /// 128 bytes and its sigfillset leaves out the library's internal signals.</summary>
    internal static void SigFill(byte* set)
    {
        if (IsMac)
            *(uint*)set = 0xFFFFFFFFu;
        else
            sigfillset_glibc(set);
    }
    internal static void SigEmpty(byte* set)
    {
        if (IsMac)
            *(uint*)set = 0;
        else
            sigemptyset_glibc(set);
    }
    internal static void SigDel(byte* set, int sig)
    {
        if (IsMac)
            *(uint*)set &= ~(1u << (sig - 1));
        else
            sigdelset_glibc(set, sig);
    }

    internal static int Errno => Marshal.GetLastPInvokeError();
    internal static bool IsAgain(int e) => e == (IsMac ? EAGAIN_MAC : EAGAIN_LINUX);

    internal static string ErrText(int e) => Marshal.GetPInvokeErrorMessage(e) + $" (errno {e})";

    /// <summary>A NUL-terminated UTF-8 copy (caller frees with <see cref="Free"/>).</summary>
    internal static byte* Utf8z(string s)
    {
        int n = System.Text.Encoding.UTF8.GetByteCount(s);
        var p = (byte*)NativeMemory.Alloc((nuint)n + 1);
        System.Text.Encoding.UTF8.GetBytes(s, new Span<byte>(p, n));
        p[n] = 0;
        return p;
    }
    internal static void Free(void* p)
    {
        if (p != null)
            NativeMemory.Free(p);
    }
}
