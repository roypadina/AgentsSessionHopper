using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using static SessionHopper.Platform.WindowsProcessNative;

namespace SessionHopper.Platform;

[SupportedOSPlatform("windows")]
internal sealed unsafe class WindowsProcesses : IProcesses
{
    public ITerminal Terminal { get; } = new WindowsTerminal();

    public ITerminalChild StartInTerminal(string exe, IReadOnlyList<string> args, IReadOnlyDictionary<string, string> env, bool supervised)
    {
        var before = new ConsoleState();
        // Two jobs. The inner one holds the child alone and ends with us, so that it never reads the same keyboard as the user's shell. The outer one
        // knows everything it starts and is ended by Kill only; when we are killed, servers and editors stay, as on a Mac. It lets nobody leave: Claude
        // Code starts its commands with the wish to leave its job.
        SafeFileHandle[] jobs = [];
        try
        {
            var streams = (GetStdHandle(STD_INPUT_HANDLE), GetStdHandle(STD_OUTPUT_HANDLE), GetStdHandle(STD_ERROR_HANDLE));
            if (supervised) jobs = [WindowsLaunch.Job(0), WindowsLaunch.Job(JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK)];
            return new WindowsTerminalChild(WindowsLaunch.Start(exe, args, env, null, supervised ? CREATE_NEW_PROCESS_GROUP : 0, streams, jobs), jobs, before);
        }
        catch { foreach (var job in jobs) job.Dispose(); throw; }
    }

    public IHiddenChild StartHidden(string exe, IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? env, string? folder)
    {
        var job = WindowsLaunch.Job(JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE);
        SafeFileHandle?[] pipes = new SafeFileHandle?[6];
        try
        {
            // Room for a talkative program: it does not stop at a full pipe before somebody reads.
            for (var i = 0; i < pipes.Length; i += 2)
                if (!CreatePipe(out pipes[i]!, out pipes[i + 1]!, 0, 1 << 20)) throw new HopperException($"cannot start {exe}: {LastError()}");
            var streams = (pipes[0]!.DangerousGetHandle(), pipes[3]!.DangerousGetHandle(), pipes[5]!.DangerousGetHandle());
            // A console of its own that nobody sees, so that no program it starts opens a window; a group of its own for Ctrl-Break.
            var process = WindowsLaunch.Start(exe, args, env, folder, CREATE_NO_WINDOW | CREATE_NEW_PROCESS_GROUP, streams, [job]);
            return new WindowsHiddenChild(process, job, pipes[1]!, pipes[2]!, pipes[4]!);
        }
        catch
        {
            foreach (var i in new[] { 1, 2, 4 }) pipes[i]?.Dispose();
            job.Dispose();
            throw;
        }
        // The child's ends: while we hold them its output never ends.
        finally { foreach (var i in new[] { 0, 3, 5 }) pipes[i]?.Dispose(); }
    }

    public void StartDetached(string exe, IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? env)
    {
        try
        {
            // A hidden console of its own instead of none: without one, each console program the helper starts would open a window.
            const uint flags = CREATE_NO_WINDOW | CREATE_NEW_PROCESS_GROUP;
            using var nul = File.OpenHandle(@"\\.\NUL", FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            var h = nul.DangerousGetHandle();
            // A job may forbid leaving it. Then the helper lives as long as that job, which is better than not at all.
            try { WindowsLaunch.Start(exe, args, env, null, flags | CREATE_BREAKAWAY_FROM_JOB, (h, h, h), []).Dispose(); }
            catch (HopperException) { WindowsLaunch.Start(exe, args, env, null, flags, (h, h, h), []).Dispose(); }
        }
        catch (Exception e) when (e is HopperException or IOException or UnauthorizedAccessException) { }
    }

    public bool IsAlive(int pid, long? started = null)
    {
        using var process = WindowsProcess.Open(pid, PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE);
        // One we may not open is there, but it is not one of ours: without a start time to compare the id has to do.
        if (process == null) return started == null && Snapshot().Any(p => p.Pid == pid && pid != 0);
        return !process.HasExited && (started == null || process.StartTime == started);
    }

    public long? StartTime(int pid)
    {
        using var process = WindowsProcess.Open(pid, PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE);
        return process is { HasExited: false } ? process.StartTime : null;
    }

    public double? StartedAt(int pid) => StartTime(pid) is { } time ? (DateTime.FromFileTimeUtc(time) - DateTime.UnixEpoch).TotalSeconds : null;

    public IReadOnlyList<ProcessFact> All() => [.. Snapshot().Where(p => p.Pid != 0).Select(p => new ProcessFact(p.Pid, p.Parent, CommandLine(p.Pid) ?? p.Name))];

    /// <summary>Ids, who started them, and file names. The parent may be long gone, and its id somebody else's.</summary>
    internal static List<(int Pid, int Parent, string Name)> Snapshot()
    {
        var list = new List<(int, int, string)>();
        using var snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snapshot.IsInvalid) return list;
        var entry = new PROCESSENTRY32W { dwSize = (uint)sizeof(PROCESSENTRY32W) };
        for (var more = Process32FirstW(snapshot, &entry); more; more = Process32NextW(snapshot, &entry))
            list.Add((entry.th32ProcessID, entry.th32ParentProcessID, new string(entry.szExeFile)));
        return list;
    }

    /// <summary>
    /// Asked from the system. Reading it in the other process's memory would put its variables, tokens among them, within our reach.
    /// </summary>
    private static string? CommandLine(int pid)
    {
        using var process = WindowsProcess.Open(pid, PROCESS_QUERY_LIMITED_INFORMATION);
        if (process == null) return null;
        const int processCommandLineInformation = 60, tooSmall = unchecked((int)0xC0000004);
        var buffer = new byte[1024];
        while (true)
        {
            fixed (byte* p = buffer)
            {
                var status = NtQueryInformationProcess(process.Handle, processCommandLineInformation, p, buffer.Length, out var needed);
                if (status == tooSmall && needed > buffer.Length) { buffer = new byte[needed]; continue; }
                // A UNICODE_STRING: length in bytes, then the address of the text, which is in the same buffer.
                if (status == 0 && *(ushort*)p is > 0 and var bytes) return new string(*(char**)(p + sizeof(nint)), 0, bytes / sizeof(char));
            }
            break;
        }
        var name = stackalloc char[1024];
        var length = 1024;
        return QueryFullProcessImageNameW(process.Handle, 0, name, ref length) ? new string(name, 0, length) : null;
    }

    public int Parent { get { var me = Environment.ProcessId; return Snapshot().FirstOrDefault(p => p.Pid == me).Parent; } }

    public Func<bool> WatchParent()
    {
        var me = Environment.ProcessId;
        var process = WindowsProcess.Open(Parent, PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE);
        // Younger than we are: the parent is gone and its id was given to this one.
        if (process == null || process.StartTime > StartTime(me)) { process?.Dispose(); return () => false; }
        return () => !process.HasExited;
    }

    public double Uptime() => QueryUnbiasedInterruptTime(out var time) ? time / 1e7 : throw new HopperException("no uptime");

    public ulong? Footprint(int? pid = null)
    {
        using var process = pid is { } id ? WindowsProcess.Open(id, PROCESS_QUERY_LIMITED_INFORMATION) : null;
        if (pid != null && process == null) return null;
        var counters = new PROCESS_MEMORY_COUNTERS_EX { cb = (uint)sizeof(PROCESS_MEMORY_COUNTERS_EX) };
        return K32GetProcessMemoryInfo(process?.Handle.DangerousGetHandle() ?? GetCurrentProcess(), &counters, sizeof(PROCESS_MEMORY_COUNTERS_EX))
            ? counters.PrivateUsage : null;
    }

    public string? Which(string name, string? path, Func<string, bool>? skip = null) => WindowsPrograms.Which(name, path, skip);
    public (string Exe, string[] Args) UserShell(string command, IReadOnlyDictionary<string, string> env) => WindowsPrograms.UserShell(command, env);
    public ITerminalSignals TakeSignals(Action ending) => new WindowsSignals(ending);
}
