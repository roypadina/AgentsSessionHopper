using System.Collections;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;
using static SessionHopper.Platform.WindowsProcessNative;

namespace SessionHopper.Platform;

/// <summary>
/// A process we started, or one we opened. Holding it keeps Windows from giving its id to another process.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsProcess(SafeProcessHandle handle, int pid) : IDisposable
{
    internal int Pid => pid;
    internal SafeProcessHandle Handle => handle;
    internal long? StartTime { get; } = GetProcessTimes(handle, out var created, out _, out _, out _) ? created : null;

    /// <summary>Null when there is no such process or it is not ours to look at.</summary>
    internal static WindowsProcess? Open(int pid, uint access)
    {
        // Windows rounds other numbers down to the next id, and would answer for a process nobody asked about.
        if (pid <= 0 || pid % 4 != 0) return null;
        var h = OpenProcess(access, 0, pid);
        if (!h.IsInvalid) return new(h, pid);
        h.Dispose();
        return null;
    }

    internal bool Wait(uint milliseconds) => WaitForSingleObject(handle, milliseconds) == WAIT_OBJECT_0;
    internal bool HasExited => Wait(0);

    internal int ExitCode => GetExitCodeProcess(handle, out var code) ? code : throw new HopperException($"no exit code of process {pid}: {LastError()}");

    public void Dispose() => handle.Dispose();
}

/// <summary>Every program we start goes through <see cref="Start"/>: one place for quoting, for what a child inherits, and for jobs.</summary>
[SupportedOSPlatform("windows")]
internal static unsafe class WindowsLaunch
{
    private static readonly Lock Gate = new();
    private static volatile bool ended;

    /// <summary>The window closes or the user signs out: from now on nothing starts. A start under way is let through first.</summary>
    internal static void NoMore() { lock (Gate) ended = true; }
    internal static bool Ended => ended;

    /// <param name="streams">Handles of ours the child gets copies of; 0 for none. Nothing else is inherited.</param>
    /// <param name="jobs">The child is in them before its first instruction. The outer one first.</param>
    internal static WindowsProcess Start(string exe, IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? env, string? folder, uint flags,
        (nint In, nint Out, nint Err) streams, SafeFileHandle[] jobs, bool evenAtTheEnd = false)
    {
        HopperException Failed(string why) => new($"cannot start {exe}: {why}");

        // Also keeps CreateProcess from looking in the current folder, and from handing a .cmd to cmd.exe.
        var program = WindowsPrograms.Which(exe, env?.FirstOrDefault(v => v.Key.Equals("PATH", StringComparison.OrdinalIgnoreCase)).Value ?? Environment.GetEnvironmentVariable("PATH"))
            ?? throw Failed("no such program");
        var line = (string.Join(' ', args.Prepend(program).Select(Quote)) + "\0").ToCharArray();   // CreateProcess may write into it

        using var input = Inheritable(streams.In);
        using var output = Inheritable(streams.Out);
        using var error = Inheritable(streams.Err);
        var handles = stackalloc nint[3];
        var count = 0;
        foreach (var h in new[] { input, output, error }) if (h != null) handles[count++] = h.DangerousGetHandle();

        nuint size = 0;
        InitializeProcThreadAttributeList(null, 2, 0, &size);   // only tells the size
        var list = NativeMemory.Alloc(size);
        try
        {
            if (!InitializeProcThreadAttributeList(list, 2, 0, &size)) throw Failed(LastError());
            try
            {
                var jobHandles = stackalloc nint[2];
                for (var i = 0; i < jobs.Length; i++) jobHandles[i] = jobs[i].DangerousGetHandle();
                if (jobs.Length > 0 && !UpdateProcThreadAttribute(list, 0, PROC_THREAD_ATTRIBUTE_JOB_LIST, jobHandles, (nuint)(jobs.Length * sizeof(nint)), 0, 0)) throw Failed(LastError());
                if (count > 0 && !UpdateProcThreadAttribute(list, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST, handles, (nuint)(count * sizeof(nint)), 0, 0)) throw Failed(LastError());
                var si = new STARTUPINFOEXW
                {
                    cb = sizeof(STARTUPINFOEXW), dwFlags = STARTF_USESTDHANDLES, lpAttributeList = (nint)list,
                    hStdInput = input?.DangerousGetHandle() ?? 0, hStdOutput = output?.DangerousGetHandle() ?? 0, hStdError = error?.DangerousGetHandle() ?? 0,
                };
                PROCESS_INFORMATION pi;
                // Right after an update a virus scanner may have the new file: busy is not missing, here too.
                for (var end = Environment.TickCount64 + 2000; ; Thread.Sleep(50))
                    lock (Gate)
                    {
                        if (ended && !evenAtTheEnd) throw Failed("this window is closing");
                        fixed (char* app = program, commandLine = line, block = Block(env), dir = folder)
                            if (CreateProcessW(app, commandLine, 0, 0, count > 0 ? 1 : 0, flags | CREATE_UNICODE_ENVIRONMENT | EXTENDED_STARTUPINFO_PRESENT, block, dir, &si, &pi))
                                break;
                        if (Marshal.GetLastPInvokeError() != ERROR_SHARING_VIOLATION || Environment.TickCount64 >= end) throw Failed(LastError());
                    }
                CloseHandle(pi.hThread);
                GC.KeepAlive(jobs);
                return new WindowsProcess(new SafeProcessHandle(pi.hProcess, true), pi.dwProcessId);
            }
            finally { DeleteProcThreadAttributeList(list); }
        }
        finally { NativeMemory.Free(list); }

        // A copy only for this start: a handle that stays inheritable would reach later children too.
        SafeFileHandle? Inheritable(nint handle)
        {
            if (handle is 0 or -1) return null;
            var self = GetCurrentProcess();
            if (DuplicateHandle(self, handle, self, out var copy, 0, 1, DUPLICATE_SAME_ACCESS)) return copy;
            var gone = Marshal.GetLastPInvokeError() == ERROR_INVALID_HANDLE;   // we were started without this stream
            copy.Dispose();
            return gone ? null : throw Failed(LastError());
        }
    }

    /// <param name="limits">
    /// KILL_ON_JOB_CLOSE: its processes end when its last handle goes, so also when we are killed. SILENT_BREAKAWAY_OK: only the process put into it;
    /// what that one starts is outside. 0: nothing ends by itself, and nobody can leave.
    /// </param>
    internal static SafeFileHandle Job(uint limits)
    {
        var job = CreateJobObjectW(0, 0);
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION { LimitFlags = limits };
        if (!job.IsInvalid && SetInformationJobObject(job, JobObjectExtendedLimitInformation, &info, sizeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION))) return job;
        var why = LastError();
        job.Dispose();
        throw new HopperException($"cannot make a job: {why}");
    }

    /// <summary>One argument, by the rules every C program reads its command line with (<c>CommandLineToArgvW</c>).</summary>
    internal static string Quote(string arg)
    {
        if (arg.Length > 0 && arg.AsSpan().IndexOfAny(" \t\n\v\"") < 0) return arg;
        var text = new StringBuilder("\"");
        var slashes = 0;
        foreach (var c in arg)
        {
            if (c == '\\') { slashes++; continue; }
            // Backslashes count double in front of a quote only.
            text.Append('\\', c == '"' ? 2 * slashes + 1 : slashes).Append(c);
            slashes = 0;
        }
        return text.Append('\\', 2 * slashes).Append('"').ToString();
    }

    /// <summary>The variables as Windows wants them: sorted, no name twice whatever its case. Null: the child gets ours.</summary>
    internal static char[]? Block(IReadOnlyDictionary<string, string>? env)
    {
        if (env == null) return null;
        var all = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in env) all[key] = value;
        var text = new StringBuilder();
        foreach (var (key, value) in all) text.Append(key).Append('=').Append(value).Append('\0');
        if (text.Length == 0) text.Append('\0');
        return text.Append('\0').ToString().ToCharArray();
    }
}
