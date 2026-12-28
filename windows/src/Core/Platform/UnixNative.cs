using System.Runtime.InteropServices;

namespace SessionHopper.Platform;

/// <summary>
/// The system calls behind the Unix layer. Numbers and struct layouts are the Mac's: the parity run is the only user of this layer.
/// .NET's own <c>Process</c> and signal handling are not used here. They change the terminal's settings and the process group of a
/// child, and they would take the signals away that this engine forwards.
/// </summary>
internal static unsafe partial class UnixNative
{
    internal const int SIGHUP = 1, SIGINT = 2, SIGQUIT = 3, SIGKILL = 9, SIGPIPE = 13, SIGTERM = 15;
    internal const int EPERM = 1, ENOENT = 2, EINTR = 4, ENOTDIR = 20, EWOULDBLOCK = 35;
    internal const int O_WRONLY = 1, O_RDWR = 2, O_APPEND = 8, O_CREAT = 0x200, O_EXCL = 0x800, O_CLOEXEC = 0x1000000;
    internal const int LOCK_EX = 2, LOCK_NB = 4, LOCK_UN = 8;
    internal const int WNOHANG = 1, X_OK = 1, F_OK = 0, POLLIN = 1;
    internal const short POSIX_SPAWN_SETPGROUP = 2, POSIX_SPAWN_SETSIGDEF = 4, POSIX_SPAWN_SETSIGMASK = 8, POSIX_SPAWN_SETSID = 0x400, POSIX_SPAWN_CLOEXEC_DEFAULT = 0x4000;
    private const string C = "libSystem.dylib";

    /// <summary>What the last call that failed said, in the system's words.</summary>
    internal static string Error() => Marshal.GetPInvokeErrorMessage(Marshal.GetLastPInvokeError());
    internal static int Errno => Marshal.GetLastPInvokeError();

    [LibraryImport(C, SetLastError = true)] internal static partial int kill(int pid, int sig);
    [LibraryImport(C)] internal static partial int getppid();
    [LibraryImport(C, SetLastError = true)] internal static partial int waitpid(int pid, out int status, int options);
    [LibraryImport(C)] internal static partial void _exit(int code);
    [LibraryImport(C)] internal static partial int isatty(int fd);

    // `open` is variadic. On Apple silicon such arguments go on the stack, on Intel into the third register: give the mode in both places.
    [LibraryImport(C, SetLastError = true, StringMarshalling = StringMarshalling.Utf8)] private static partial int open(string path, int flags, int mode, int r3, int r4, int r5, int r6, int r7, int stacked);
    internal static int open(string path, int flags, int mode) => open(path, flags, mode, 0, 0, 0, 0, 0, mode);
    [LibraryImport(C, SetLastError = true)] internal static partial int close(int fd);
    [LibraryImport(C, SetLastError = true)] internal static partial nint read(int fd, byte* buf, nint n);
    [LibraryImport(C, SetLastError = true)] internal static partial nint write(int fd, byte* buf, nint n);
    [LibraryImport(C, SetLastError = true)] internal static partial int pipe(int* fds);
    [LibraryImport(C, SetLastError = true)] internal static partial int flock(int fd, int operation);
    [LibraryImport(C, SetLastError = true, StringMarshalling = StringMarshalling.Utf8)] internal static partial int unlink(string path);
    [LibraryImport(C, SetLastError = true, StringMarshalling = StringMarshalling.Utf8)] internal static partial int rename(string from, string to);
    [LibraryImport(C, SetLastError = true, StringMarshalling = StringMarshalling.Utf8)] internal static partial int symlink(string target, string at);
    [LibraryImport(C, SetLastError = true, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint readlink(string path, byte* buf, nint n);
    [LibraryImport(C, SetLastError = true, StringMarshalling = StringMarshalling.Utf8)] internal static partial int access(string path, int mode);
    [LibraryImport(C, SetLastError = true, StringMarshalling = StringMarshalling.Utf8)] private static partial byte* realpath(string path, byte* resolved);

    /// <summary>The path with every link followed, or null when it does not exist.</summary>
    internal static string? RealPath(string path)
    {
        var buf = stackalloc byte[1024];
        return realpath(path, buf) == null ? null : Marshal.PtrToStringUTF8((nint)buf);
    }

    [LibraryImport(C, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int posix_spawnp(out int pid, string file, void** actions, void** attr, byte** argv, byte** envp);
    [LibraryImport(C)] internal static partial int posix_spawnattr_init(void** attr);
    [LibraryImport(C)] internal static partial int posix_spawnattr_destroy(void** attr);
    [LibraryImport(C)] internal static partial int posix_spawnattr_setsigdefault(void** attr, uint* set);
    [LibraryImport(C)] internal static partial int posix_spawnattr_setsigmask(void** attr, uint* set);
    [LibraryImport(C)] internal static partial int posix_spawnattr_setflags(void** attr, short flags);
    [LibraryImport(C)] internal static partial int posix_spawnattr_setpgroup(void** attr, int group);
    [LibraryImport(C)] internal static partial int posix_spawn_file_actions_init(void** actions);
    [LibraryImport(C)] internal static partial int posix_spawn_file_actions_destroy(void** actions);
    [LibraryImport(C)] internal static partial int posix_spawn_file_actions_adddup2(void** actions, int fd, int to);
    [LibraryImport(C)] internal static partial int posix_spawn_file_actions_addinherit_np(void** actions, int fd);
    [LibraryImport(C, StringMarshalling = StringMarshalling.Utf8)] internal static partial int posix_spawn_file_actions_addopen(void** actions, int fd, string path, int flags, ushort mode);
    [LibraryImport(C, StringMarshalling = StringMarshalling.Utf8)] internal static partial int posix_spawn_file_actions_addchdir_np(void** actions, string path);

    [StructLayout(LayoutKind.Sequential)] internal struct SigAction { internal nint Handler; internal uint Mask; internal int Flags; }
    internal const nint SIG_DFL = 0, SIG_IGN = 1;
    [LibraryImport(C, SetLastError = true)] internal static partial int sigaction(int sig, SigAction* now, SigAction* was);

    [StructLayout(LayoutKind.Sequential)] internal struct KEvent { internal nuint Ident; internal short Filter; internal ushort Flags; internal uint FFlags; internal nint Data; internal nint UData; }
    internal const short EVFILT_SIGNAL = -6, EVFILT_USER = -10;
    internal const ushort EV_ADD = 1, EV_CLEAR = 0x20;
    internal const uint NOTE_TRIGGER = 0x1000000;
    [LibraryImport(C, SetLastError = true)] internal static partial int kqueue();
    [LibraryImport(C, SetLastError = true)] internal static partial int kevent(int kq, KEvent* changes, int nchanges, KEvent* events, int nevents, void* timeout);

    [StructLayout(LayoutKind.Sequential)] internal struct PollFd { internal int Fd; internal short Events; internal short REvents; }
    [LibraryImport(C, SetLastError = true)] internal static partial int poll(PollFd* fds, uint n, int timeout);

    /// <summary><c>struct termios</c>: four longs, 20 control characters, two speeds.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 72)] internal struct Termios { [FieldOffset(24)] internal ulong LocalFlags; }
    internal const ulong ECHO = 8;
    internal const int TCSAFLUSH = 2;
    [LibraryImport(C, SetLastError = true)] internal static partial int tcgetattr(int fd, Termios* t);
    [LibraryImport(C, SetLastError = true)] internal static partial int tcsetattr(int fd, int when, Termios* t);

    /// <summary><c>struct proc_bsdinfo</c>, the parts used here.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 136)] internal struct BsdInfo { [FieldOffset(16)] internal uint Parent; [FieldOffset(120)] internal ulong StartSeconds; [FieldOffset(128)] internal ulong StartMicroseconds; }
    internal const int PROC_PIDTBSDINFO = 3;
    [LibraryImport(C, SetLastError = true)] internal static partial int proc_pidinfo(int pid, int flavor, ulong arg, BsdInfo* buffer, int size);

    /// <summary><c>struct rusage_info_v2</c>: the footprint is the number Activity Monitor shows.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 160)] internal struct Usage { [FieldOffset(72)] internal ulong Footprint; }
    [LibraryImport(C, SetLastError = true)] internal static partial int proc_pid_rusage(int pid, int flavor, Usage* buffer);
}
