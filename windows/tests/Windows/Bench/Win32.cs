using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace SessionHopper.Tests.Bench;

/// <summary>The Windows calls the bench is made of. On purpose none of the engine's own code: the bench judges that.</summary>
internal static unsafe class Win32
{
    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public int cb; public nint reserved, desktop, title; public int x, y, w, h, cols, rows, fill, flags; public short show, cbReserved; public nint reserved2;
        public nint input, output, error, attributes;
    }

    [StructLayout(LayoutKind.Sequential)] private struct ProcessInformation { public nint process, thread; public int pid, tid; }
    [StructLayout(LayoutKind.Sequential)] private struct SecurityAttributes { public int length; public nint descriptor; public int inherit; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public long processTime, jobTime; public uint flags; public nuint minSet, maxSet; public uint active; public nuint affinity; public uint priority, scheduling;
        public fixed ulong io[6]; public nuint processMemory, jobMemory, peakProcess, peakJob;
    }
    [StructLayout(LayoutKind.Sequential)] private struct BasicInformation { public nint exit, peb, affinity, priority, pid, parent; }

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(string app, StringBuilder line, nint pa, nint ta, bool inherit, uint flags, nint env, string? dir, ref StartupInfoEx si, out ProcessInformation pi);
    [DllImport("kernel32", SetLastError = true)] private static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nint size);
    [DllImport("kernel32", SetLastError = true)] private static extern bool UpdateProcThreadAttribute(nint list, uint flags, nint attribute, nint value, nint size, nint prev, nint ret);
    [DllImport("kernel32")] private static extern void DeleteProcThreadAttributeList(nint list);
    [DllImport("kernel32", SetLastError = true)] private static extern int CreatePseudoConsole(uint size, nint input, nint output, uint flags, out nint pty);
    [DllImport("kernel32")] internal static extern void ClosePseudoConsole(nint pty);
    [DllImport("kernel32", SetLastError = true)] private static extern bool CreatePipe(out nint read, out nint write, ref SecurityAttributes sa, int size);
    [DllImport("kernel32", SetLastError = true)] private static extern bool SetHandleInformation(nint h, uint mask, uint flags);
    [DllImport("kernel32", SetLastError = true)] internal static extern bool CloseHandle(nint h);
    [DllImport("kernel32", SetLastError = true)] internal static extern uint WaitForSingleObject(nint h, uint ms);
    [DllImport("kernel32", SetLastError = true)] private static extern bool GetExitCodeProcess(nint h, out uint code);
    [DllImport("kernel32", SetLastError = true)] internal static extern bool TerminateProcess(nint h, uint code);
    [DllImport("kernel32", SetLastError = true)] private static extern nint OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageNameW(nint h, int flags, char* name, ref int size);
    [DllImport("ntdll")] private static extern int NtQueryInformationProcess(nint h, int what, out BasicInformation info, int size, out int used);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] private static extern nint CreateJobObjectW(nint sa, string? name);
    [DllImport("kernel32", SetLastError = true)] private static extern bool SetInformationJobObject(nint job, int what, ExtendedLimits* info, int size);
    [DllImport("kernel32", SetLastError = true)] private static extern bool QueryInformationJobObject(nint job, int what, void* info, int size, out int used);
    [DllImport("kernel32", SetLastError = true)] internal static extern bool TerminateJobObject(nint job, uint code);

    internal delegate bool CtrlHandler(uint type);
    [DllImport("kernel32", SetLastError = true)] internal static extern bool SetConsoleCtrlHandler(CtrlHandler? handler, bool add);
    [DllImport("kernel32", SetLastError = true)] internal static extern bool GenerateConsoleCtrlEvent(uint type, uint group);
    [DllImport("kernel32", SetLastError = true)] internal static extern uint GetConsoleProcessList(int* pids, int count);
    [DllImport("kernel32")] internal static extern nint GetStdHandle(int which);
    [DllImport("kernel32", SetLastError = true)] internal static extern bool GetConsoleMode(nint h, out uint mode);
    [DllImport("kernel32", SetLastError = true)] internal static extern bool SetConsoleMode(nint h, uint mode);
    [DllImport("kernel32")] internal static extern nint GetConsoleWindow();

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint CreateFileW(string name, uint access, uint share, nint sa, uint disposition, uint flags, nint template);
    [DllImport("kernel32", SetLastError = true)] private static extern bool WriteFile(nint h, byte* data, int count, out int written, nint overlapped);
    [DllImport("kernel32", SetLastError = true)] private static extern bool SetFileInformationByHandle(nint h, int what, byte* info, int size);

    internal const uint NewGroup = 0x200, NoWindow = 0x08000000, Detached = 8;
    internal const int CtrlC = 0, CtrlBreak = 1, CtrlClose = 2;

    internal static Win32Exception Failed(string what) => new(Marshal.GetLastPInvokeError(), $"{what}: {Marshal.GetLastPInvokeErrorMessage()}");

    /// <summary>
    /// Starts a program: in <paramref name="pty"/>, or with <paramref name="streams"/> as its three streams, or on our own console. It is
    /// in <paramref name="job"/>, inside <paramref name="outer"/>, from its first moment. An environment always has to be given: ours may hold the user's own.
    /// </summary>
    internal static NativeProcess Start(string exe, IEnumerable<string> args, IReadOnlyDictionary<string, string> env, string folder,
                                        uint flags = 0, nint pty = 0, nint job = 0, nint outer = 0, (nint In, nint Out, nint Err)? streams = null)
    {
        SafeEnvironment.Check(env);
        var line = new StringBuilder(Quote(exe));
        foreach (var a in args) line.Append(' ').Append(Quote(a));
        var block = Marshal.StringToHGlobalUni(string.Concat(env.OrderBy(v => v.Key, StringComparer.OrdinalIgnoreCase).Select(v => $"{v.Key}={v.Value}\0")) + "\0");
        nint size = 0;
        InitializeProcThreadAttributeList(0, 3, 0, ref size);
        var list = Marshal.AllocHGlobal(size);
        try
        {
            if (!InitializeProcThreadAttributeList(list, 3, 0, ref size)) throw Failed("attributes");
            var si = new StartupInfoEx { cb = sizeof(StartupInfoEx), attributes = list };
            var jobs = stackalloc nint[2] { outer == 0 ? job : outer, job };
            var handles = stackalloc nint[3];
            if (pty != 0)
            {
                if (!UpdateProcThreadAttribute(list, 0, 0x20016, pty, sizeof(nint), 0, 0)) throw Failed("pseudo console");
                // Without this the child gets our own redirected streams instead of the console's.
                si.flags = 0x100;
            }
            if (job != 0 && !UpdateProcThreadAttribute(list, 0, 0x2000D, (nint)jobs, (outer == 0 ? 1 : 2) * sizeof(nint), 0, 0)) throw Failed("job");
            if (streams is { } s)
            {
                (handles[0], handles[1], handles[2]) = s;
                if (!UpdateProcThreadAttribute(list, 0, 0x20002, (nint)handles, 3 * sizeof(nint), 0, 0)) throw Failed("handles");
                (si.flags, si.input, si.output, si.error) = (0x100, s.In, s.Out, s.Err);
            }
            if (!CreateProcessW(exe, line, 0, 0, streams != null, flags | 0x00080000 | 0x400, block, folder, ref si, out var pi)) throw Failed("cannot start " + exe);
            CloseHandle(pi.thread);
            return new NativeProcess(pi.process, pi.pid);
        }
        finally
        {
            DeleteProcThreadAttributeList(list);
            Marshal.FreeHGlobal(list);
            Marshal.FreeHGlobal(block);
        }
    }

    /// <summary>The rules every C program reads its command line by.</summary>
    internal static string Quote(string a)
    {
        if (a.Length > 0 && !a.Any(c => c is ' ' or '\t' or '"' or '\n')) return a;
        var s = new StringBuilder("\"");
        var slashes = 0;
        foreach (var c in a)
        {
            if (c == '\\') { slashes++; continue; }
            s.Append('\\', c == '"' ? 2 * slashes + 1 : slashes).Append(c);
            slashes = 0;
        }
        return s.Append('\\', 2 * slashes).Append('"').ToString();
    }

    internal static nint PseudoConsoleOf(short cols, short rows, nint input, nint output)
    {
        var hr = CreatePseudoConsole((uint)(ushort)cols | (uint)rows << 16, input, output, 0, out var pty);
        return hr == 0 ? pty : throw new Win32Exception(hr, "cannot make a pseudo console");
    }

    /// <summary>A pipe. The end named by <paramref name="childReads"/> may be handed to a child, the other one may not.</summary>
    internal static (nint Read, nint Write) Pipe(bool? childReads)
    {
        var sa = new SecurityAttributes { length = sizeof(SecurityAttributes), inherit = childReads == null ? 0 : 1 };
        if (!CreatePipe(out var r, out var w, ref sa, 0)) throw Failed("pipe");
        if (childReads is { } reads) SetHandleInformation(reads ? w : r, 1, 0);
        return (r, w);
    }

    /// <summary>
    /// A job that ends its processes when its last handle goes, unless not <paramref name="ends"/>. <paramref name="alone"/>: only the process
    /// put into it; what that one starts is not in this job, but in the one around it.
    /// </summary>
    internal static nint Job(bool alone = false, bool ends = true)
    {
        var job = CreateJobObjectW(0, null);
        var limits = new ExtendedLimits { flags = (ends ? 0x2000u : 0) | (alone ? 0x1000u : 0) };
        if (job == 0 || !SetInformationJobObject(job, 9, &limits, sizeof(ExtendedLimits))) throw Failed("job");
        return job;
    }

    internal static int[] PidsIn(nint job)
    {
        const int max = 500;
        var info = stackalloc byte[8 + max * sizeof(nint)];
        if (!QueryInformationJobObject(job, 3, info, 8 + max * sizeof(nint), out _)) throw Failed("processes of the job");
        var n = ((int*)info)[1];
        return [.. Enumerable.Range(0, n).Select(i => (int)((nint*)(info + 8))[i])];
    }

    internal static int[] OnThisConsole()
    {
        var pids = stackalloc int[256];
        var n = (int)GetConsoleProcessList(pids, 256);
        return [.. new ReadOnlySpan<int>(pids, Math.Min(n, 256))];
    }

    /// <summary>File name of the program behind an id, and the id of its parent. Empty and 0 when it is gone.</summary>
    internal static (string Name, int Parent) Facts(int pid)
    {
        var h = OpenProcess(0x1000, false, pid);
        if (h == 0) return ("", 0);
        try
        {
            var name = stackalloc char[1024];
            var size = 1024;
            var known = QueryFullProcessImageNameW(h, 0, name, ref size);
            _ = NtQueryInformationProcess(h, 0, out var info, sizeof(BasicInformation), out _);
            return (known ? Path.GetFileName(new string(name, 0, size)) : "", (int)info.parent);
        }
        finally { CloseHandle(h); }
    }

    /// <summary>A process somebody else started. Null: it is gone. Take hold of it early: Windows gives a free id to the next process at once.</summary>
    internal static NativeProcess? Hold(int pid)
    {
        var h = OpenProcess(0x100000 | 0x1000, false, pid);
        return h == 0 ? null : new NativeProcess(h, pid);
    }

    internal static int? ExitCode(nint process) => WaitForSingleObject(process, 0) != 0 ? null : GetExitCodeProcess(process, out var c) ? unchecked((int)c) : -1;

    /// <summary>
    /// Adds to a file that others add to as well. With the append right alone Windows puts every write at the end in one step; .NET's
    /// append mode remembers a position instead, and two writers overwrite each other.
    /// </summary>
    internal static void Append(string path, byte[] bytes)
    {
        var h = CreateFileW(path, 0x4 | 0x100000, 7, 0, 4, 0x80, 0);
        if (h == -1) throw Failed("open " + path);
        try
        {
            fixed (byte* p = bytes)
                if (!WriteFile(h, p, bytes.Length, out var n, 0) || n != bytes.Length) throw Failed("append " + path);
        }
        finally { CloseHandle(h); }
    }

    /// <summary>
    /// The rename that also replaces a file somebody is reading, when that reader allows deletion. Answers 0 or the system's error number.
    /// </summary>
    internal static int Replace(string from, string to)
    {
        var h = CreateFileW(from, 0x10000, 7, 0, 3, 0x80, 0);
        if (h == -1) return Marshal.GetLastPInvokeError();
        try
        {
            var name = Encoding.Unicode.GetBytes(Path.GetFullPath(to));
            var info = new byte[20 + name.Length + 2];
            BitConverter.TryWriteBytes(info, 3);
            BitConverter.TryWriteBytes(info.AsSpan(16), name.Length);
            name.CopyTo(info, 20);
            fixed (byte* p = info) return SetFileInformationByHandle(h, 22, p, info.Length) ? 0 : Marshal.GetLastPInvokeError();
        }
        finally { CloseHandle(h); }
    }
}

/// <summary>A started process. Holds on to it, so its id cannot be given to another one meanwhile.</summary>
internal sealed class NativeProcess(nint handle, int pid) : IDisposable
{
    public int Pid => pid;
    public int? ExitCode => Win32.ExitCode(handle);
    public bool HasExited => ExitCode != null;
    public int? Wait(double seconds) => Win32.WaitForSingleObject(handle, (uint)(seconds * 1000)) == 0 ? ExitCode : null;
    public void Kill() => Win32.TerminateProcess(handle, 1);
    public void Dispose() => Win32.CloseHandle(handle);
}
