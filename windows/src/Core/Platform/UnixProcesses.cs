using System.Collections;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;
using static SessionHopper.Platform.UnixNative;

namespace SessionHopper.Platform;

[UnsupportedOSPlatform("windows")]
internal sealed unsafe class UnixProcesses : IProcesses
{
    public ITerminal Terminal { get; } = new UnixTerminal();

    // Same group whether supervised or not: the child keeps the terminal, as in Swift (`Spawn.run`).
    public ITerminalChild StartInTerminal(string exe, IReadOnlyList<string> args, IReadOnlyDictionary<string, string> env, bool supervised) =>
        new UnixTerminalChild(Spawn(exe, args, env, null, 0, a => { for (var fd = 0; fd < 3; fd++) posix_spawn_file_actions_addinherit_np(a, fd); }));

    public IHiddenChild StartHidden(string exe, IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? env, string? folder)
    {
        var p = stackalloc int[6];
        for (var i = 0; i < 6; i += 2) if (pipe(p + i) != 0) { for (var j = 0; j < i; j++) close(p[j]); throw new HopperException($"cannot start {exe}: {Error()}"); }
        int input = p[1], output = p[2], error = p[4], childIn = p[0], childOut = p[3], childErr = p[5];
        try
        {
            // A group of its own, as Foundation's Process gives it: Ctrl-C in our terminal reaches us, not it.
            var pid = Spawn(exe, args, env, folder, POSIX_SPAWN_SETPGROUP, a =>
            {
                posix_spawn_file_actions_adddup2(a, childIn, 0);
                posix_spawn_file_actions_adddup2(a, childOut, 1);
                posix_spawn_file_actions_adddup2(a, childErr, 2);
            });
            return new UnixHiddenChild(pid, input, output, error);
        }
        catch { close(input); close(output); close(error); throw; }
        finally { close(childIn); close(childOut); close(childErr); }
    }

    public void StartDetached(string exe, IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? env)
    {
        try
        {
            var child = new UnixChild(Spawn(exe, args, env, null, POSIX_SPAWN_SETSID, a => { for (var fd = 0; fd < 3; fd++) posix_spawn_file_actions_addopen(a, fd, "/dev/null", O_RDWR, 0); }));
            // Collected when it ends before us, so a supervisor that lives for days keeps no dead ones.
            new Thread(() => child.Reap(block: true), 128 * 1024) { IsBackground = true }.Start();
        }
        catch (HopperException) { }
    }

    private delegate void Actions(void** actions);

    private static int Spawn(string exe, IReadOnlyList<string> args, IEnumerable<KeyValuePair<string, string>>? env, string? folder, short flags, Actions streams)
    {
        void* attr, actions;
        posix_spawnattr_init(&attr);
        posix_spawn_file_actions_init(&actions);
        var argv = Strings([exe, .. args]);
        var envp = Strings([.. (env ?? Inherited()).Select(e => $"{e.Key}={e.Value}")]);
        try
        {
            // Signals we ignore are the system's own again in the child, as if a shell had started it.
            uint none = 0, defaults = 0;
            foreach (var s in (int[])[SIGINT, SIGQUIT, SIGTERM, SIGHUP, SIGPIPE]) defaults |= 1u << (s - 1);
            posix_spawnattr_setsigdefault(&attr, &defaults);
            posix_spawnattr_setsigmask(&attr, &none);
            posix_spawnattr_setpgroup(&attr, 0);
            // Nothing but the three streams reaches the child: a pipe of another child in it would never end.
            posix_spawnattr_setflags(&attr, (short)(POSIX_SPAWN_SETSIGDEF | POSIX_SPAWN_SETSIGMASK | POSIX_SPAWN_CLOEXEC_DEFAULT | flags));
            streams(&actions);
            if (folder != null) posix_spawn_file_actions_addchdir_np(&actions, folder);
            var rc = posix_spawnp(out var pid, exe, &actions, &attr, argv, envp);
            return rc == 0 ? pid : throw new HopperException($"cannot start {exe}: {Marshal.GetPInvokeErrorMessage(rc)}");
        }
        finally
        {
            Free(argv);
            Free(envp);
            posix_spawnattr_destroy(&attr);
            posix_spawn_file_actions_destroy(&actions);
        }
    }

    private static IEnumerable<KeyValuePair<string, string>> Inherited() =>
        Environment.GetEnvironmentVariables().Cast<DictionaryEntry>().Select(e => KeyValuePair.Create((string)e.Key, (string?)e.Value ?? ""));

    private static byte** Strings(IReadOnlyList<string> list)
    {
        var p = (byte**)NativeMemory.AllocZeroed((nuint)(list.Count + 1), (nuint)sizeof(byte*));
        for (var i = 0; i < list.Count; i++) p[i] = (byte*)Marshal.StringToCoTaskMemUTF8(list[i]);
        return p;
    }

    private static void Free(byte** list)
    {
        for (var p = list; *p != null; p++) Marshal.FreeCoTaskMem((nint)(*p));
        NativeMemory.Free(list);
    }

    public bool IsAlive(int pid, long? started = null)
    {
        // Signal 0 checks liveness only; EPERM means alive but owned by someone else.
        if (pid <= 0 || (kill(pid, 0) != 0 && Errno != EPERM)) return false;
        return started == null || StartTime(pid) == started;
    }

    public long? StartTime(int pid) => Info(pid) is { } i ? (long)(i.StartSeconds * 1_000_000 + i.StartMicroseconds) : null;

    public double? StartedAt(int pid) => StartTime(pid) / 1e6;

    private static BsdInfo? Info(int pid)
    {
        BsdInfo i;
        return pid > 0 && proc_pidinfo(pid, PROC_PIDTBSDINFO, 0, &i, sizeof(BsdInfo)) == sizeof(BsdInfo) ? i : null;
    }

    // `ps`, as Swift asks it: reading the arguments of another process directly would read its variables too.
    public IReadOnlyList<ProcessFact> All()
    {
        using var ps = StartHidden("/bin/ps", ["-axo", "pid=,ppid=,command="], null, null);
        ps.Input.Close();
        var text = new StreamReader(ps.Output).ReadToEnd();
        ps.Wait();
        var list = new List<ProcessFact>();
        foreach (var line in text.Split('\n'))
        {
            var parts = line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 3 && int.TryParse(parts[0], out var pid) && int.TryParse(parts[1], out var parent)) list.Add(new(pid, parent, parts[2]));
        }
        return list;
    }

    // Unix gives an orphan another parent, so asking again is enough.
    public int Parent => getppid();
    public Func<bool> WatchParent() { var parent = getppid(); return () => getppid() == parent; }

    /// <summary>Darwin's CLOCK_UPTIME_RAW does not run during sleep (Swift: ProcessInfo.systemUptime).</summary>
    public double Uptime()
    {
        if (OperatingSystem.IsMacOS() && ClockGetTimeNsec(8) is > 0 and var ns) return ns / 1e9;
        return Environment.TickCount64 / 1000.0;
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "clock_gettime_nsec_np")]
    private static extern ulong ClockGetTimeNsec(int clock);

    public ulong? Footprint(int? pid = null)
    {
        Usage u;
        return proc_pid_rusage(pid ?? Environment.ProcessId, 2, &u) == 0 ? u.Footprint : null;
    }

    public string? Which(string name, string? path, Func<string, bool>? skip = null)
    {
        if (name.Contains('/')) return Runnable(name) ? name : null;
        return (path ?? "/usr/bin:/bin").Split(':', StringSplitOptions.RemoveEmptyEntries).Select(dir => $"{dir}/{name}").FirstOrDefault(p => Runnable(p) && skip?.Invoke(p) != true);
    }

    private static bool Runnable(string path) => access(path, X_OK) == 0 && !Directory.Exists(path);

    public (string Exe, string[] Args) UserShell(string command, IReadOnlyDictionary<string, string> env) => ("/bin/sh", ["-c", command]);

    public ITerminalSignals TakeSignals(Action ending) => new UnixSignals(ending);
}

/// <summary>A child of ours, collected exactly once. No signal goes to it after that: its id may belong to somebody else by then.</summary>
internal class UnixChild(int pid)
{
    private readonly Lock _lock = new();
    private int? _code;

    public int Pid => pid;

    public int? Reap(bool block)
    {
        for (; ; )
        {
            lock (_lock)
            {
                if (_code != null) return _code;
                var r = waitpid(pid, out var status, WNOHANG);
                if (r == pid) return _code = (status & 0x7f) == 0 ? (status >> 8) & 0xff : 128 + (status & 0x7f);
                if (r < 0 && Errno != EINTR) return _code = 1;   // nobody's child any more
            }
            if (!block) return null;
            // Not a blocking wait: it would hold the lock, and a signal could not get through to the child.
            Thread.Sleep(10);
        }
    }

    protected void Signal(int sig) { lock (_lock) { if (_code == null) kill(pid, sig); } }
    protected void SignalGroup(int sig) { lock (_lock) { if (_code == null) kill(-pid, sig); } }
}

internal sealed class UnixTerminalChild(int pid) : UnixChild(pid), ITerminalChild
{
    public long? StartTime { get; } = Os.Processes.StartTime(pid);
    public void Terminate() => Signal(SIGTERM);
    public void Kill() => Signal(SIGKILL);
    internal void Forward(int sig) => Signal(sig);
}

internal sealed class UnixHiddenChild(int pid, int input, int output, int error) : UnixChild(pid), IHiddenChild
{
    public Stream Input { get; } = new FileStream(new SafeFileHandle(input, true), FileAccess.Write, 0);
    public Stream Output { get; } = new FileStream(new SafeFileHandle(output, true), FileAccess.Read, 0);
    public Stream Error { get; } = new FileStream(new SafeFileHandle(error, true), FileAccess.Read, 0);
    public bool HasExited => Reap(block: false) != null;

    public int? Wait(TimeSpan? timeout = null)
    {
        if (timeout == null) return Reap(block: true);
        for (var end = Environment.TickCount64 + (long)timeout.Value.TotalMilliseconds; ; Thread.Sleep(10))
        {
            if (Reap(block: false) is { } code) return code;
            if (Environment.TickCount64 >= end) return null;
        }
    }

    public void Terminate() => Signal(SIGTERM);
    public void Kill() => SignalGroup(SIGKILL);

    // shortcut: a Mac has no way to end it when we are killed ourselves, and Swift does not either.
    public void Dispose() { Input.Dispose(); Output.Dispose(); Error.Dispose(); }
}

/// <summary>
/// The signals are ignored and watched with a kernel queue, as Swift's dispatch sources do. So none of them ends this process or
/// interrupts its loop, and .NET's signal code stays out of it.
/// </summary>
internal sealed unsafe class UnixSignals : ITerminalSignals
{
    private static readonly int[] Taken = [SIGINT, SIGQUIT, SIGTERM, SIGHUP];
    private readonly SigAction[] _before = new SigAction[Taken.Length];
    private readonly Lock _lock = new();
    private readonly Action _ending;
    private readonly int _queue;
    private readonly Thread _thread;
    private UnixTerminalChild? _child;
    private int _asked;
    private volatile bool _waiting;

    internal UnixSignals(Action ending)
    {
        _ending = ending;
        _queue = kqueue();
        for (var i = 0; i < Taken.Length; i++) _before[i] = Set(Taken[i], new SigAction { Handler = SIG_IGN });
        var watch = stackalloc KEvent[4];
        watch[0] = new() { Ident = SIGTERM, Filter = EVFILT_SIGNAL, Flags = EV_ADD | EV_CLEAR };
        watch[1] = new() { Ident = SIGHUP, Filter = EVFILT_SIGNAL, Flags = EV_ADD | EV_CLEAR };
        watch[2] = new() { Ident = 1, Filter = EVFILT_USER, Flags = EV_ADD | EV_CLEAR };
        watch[3] = new() { Ident = SIGINT, Filter = EVFILT_SIGNAL, Flags = EV_ADD | EV_CLEAR };
        if (_queue < 0 || kevent(_queue, watch, 4, null, 0, null) != 0) throw new HopperException($"cannot watch signals: {Error()}");
        _thread = new Thread(Watch) { IsBackground = true, Name = "signals" };
        _thread.Start();
    }

    private static SigAction Set(int sig, SigAction now) { SigAction was; sigaction(sig, &now, &was); return was; }

    private void Watch()
    {
        KEvent e;
        for (; ; )
        {
            if (kevent(_queue, null, 0, &e, 1, null) < 1) { if (Errno == EINTR) continue; return; }
            if (e.Filter == EVFILT_USER) return;
            if (e.Ident == SIGINT)
            {
                if (!_waiting) continue;
                Interrupted = true;
                Set(SIGINT, new SigAction { Handler = SIG_DFL });   // a second one ends us at once
            }
            bool first;
            lock (_lock) { first = _asked == 0; _asked = (int)e.Ident; _child?.Forward(_asked); }
            if (first) _ending();
        }
    }

    public bool Waiting
    {
        get => _waiting;
        set { _waiting = value; Set(SIGINT, new SigAction { Handler = SIG_IGN }); }
    }

    public bool Interrupted { get; private set; }

    /// <summary>A signal that came before this child existed is passed on to it now.</summary>
    public ITerminalChild? Child
    {
        get => _child;
        set { lock (_lock) { _child = (UnixTerminalChild?)value; if (_asked != 0) _child?.Forward(_asked); } }
    }

    public void Dispose()
    {
        var stop = new KEvent { Ident = 1, Filter = EVFILT_USER, FFlags = NOTE_TRIGGER };
        kevent(_queue, &stop, 1, null, 0, null);
        if (Thread.CurrentThread != _thread) _thread.Join();
        for (var i = 0; i < Taken.Length; i++) Set(Taken[i], _before[i]);
        close(_queue);
    }
}

internal sealed unsafe class UnixTerminal : ITerminal
{
    private readonly List<byte> _typed = [];
    private bool _ended;

    public bool InputIsTerminal => isatty(0) == 1;
    public bool OutputIsTerminal => isatty(1) == 1;
    public bool ErrorIsTerminal => isatty(2) == 1;

    public void WriteError(string coloured, string plain) => Console.Error.Write(coloured);

    /// <summary>At the end of the input: null when it may block, and "q" when it may not, because null says "nothing yet" there (Swift: <c>LaunchMenu.readLine</c>).</summary>
    public string? ReadLine(bool block)
    {
        // Not Console.In: it takes over the terminal's settings and the signals.
        var buf = stackalloc byte[4096];
        for (; ; )
        {
            var nl = _typed.IndexOf((byte)'\n');
            if (nl >= 0 || (_ended && _typed.Count > 0))
            {
                var line = Encoding.UTF8.GetString([.. _typed.Take(nl < 0 ? _typed.Count : nl)]);
                _typed.RemoveRange(0, nl < 0 ? _typed.Count : nl + 1);
                return line.TrimEnd('\r');
            }
            if (_ended) return block ? null : "q";
            if (!block)
            {
                var p = new PollFd { Fd = 0, Events = POLLIN };
                if (poll(&p, 1, 0) <= 0) return null;
            }
            var n = read(0, buf, 4096);
            if (n > 0) _typed.AddRange(new ReadOnlySpan<byte>(buf, (int)n));
            else if (n == 0 || Errno != EINTR) _ended = true;
        }
    }

    /// <summary>Every line until an empty one or the end, put together, as Swift reads a pasted token.</summary>
    public string ReadHidden()
    {
        Termios was;
        if (!InputIsTerminal || tcgetattr(0, &was) != 0) return Lines();
        var quiet = was;
        quiet.LocalFlags &= ~ECHO;
        // Ctrl-C must not leave a terminal that shows nothing.
        using var signals = new HiddenSignals(was);
        tcsetattr(0, TCSAFLUSH, &quiet);
        try { return Lines(); }
        finally { tcsetattr(0, TCSAFLUSH, &was); Console.Out.WriteLine(); }

        string Lines()
        {
            var text = new StringBuilder();
            while (ReadLine(block: true) is { } line && !string.IsNullOrWhiteSpace(line)) text.Append(line);
            return text.ToString();
        }
    }

    private sealed class HiddenSignals : IDisposable
    {
        private readonly int _queue = kqueue();
        private readonly SigAction _before;

        internal HiddenSignals(Termios was)
        {
            SigAction ignore = new() { Handler = SIG_IGN }, before;
            sigaction(SIGINT, &ignore, &before);
            _before = before;
            var watch = stackalloc KEvent[2];
            watch[0] = new() { Ident = SIGINT, Filter = EVFILT_SIGNAL, Flags = EV_ADD | EV_CLEAR };
            watch[1] = new() { Ident = 1, Filter = EVFILT_USER, Flags = EV_ADD | EV_CLEAR };
            kevent(_queue, watch, 2, null, 0, null);
            var queue = _queue;
            new Thread(() =>
            {
                KEvent e;
                while (kevent(queue, null, 0, &e, 1, null) < 1) if (Errno != EINTR) return;
                if (e.Filter != EVFILT_SIGNAL) { close(queue); return; }
                var t = was;
                tcsetattr(0, TCSAFLUSH, &t);
                _exit(130);
            }) { IsBackground = true }.Start();
        }

        public void Dispose()
        {
            var before = _before;
            sigaction(SIGINT, &before, null);
            var stop = new KEvent { Ident = 1, Filter = EVFILT_USER, FFlags = NOTE_TRIGGER };
            kevent(_queue, &stop, 1, null, 0, null);
        }
    }
}
