using System.Diagnostics;
using System.Text.Json.Nodes;

namespace SessionHopper.Tests.Bench;

/// <summary>
/// The smallest supervisor that moves a session, straight on Windows. It shows what Windows and Claude Code do; the tests of the real one use
/// the same bench. The test tells it what to do through the file <c>ctl</c>: <c>break</c>, <c>kill</c> (Claude alone) or <c>killtree</c> (with all
/// it started) ends Claude and resumes it on the next profile, <c>park</c> ends it and waits for Ctrl-C.
/// </summary>
internal sealed class Supervisor(string specFile)
{
    private readonly Spec spec = Spec.Load(specFile);
    private readonly ManualResetEventSlim stopped = new();
    private volatile NativeProcess? child;
    private volatile bool parked, closing;
    private nint tree;

    private static nint In => Win32.GetStdHandle(-10);
    private static nint Out => Win32.GetStdHandle(-11);

    private static (uint In, uint Out) Modes()
    {
        Win32.GetConsoleMode(In, out var a);
        Win32.GetConsoleMode(Out, out var b);
        return (a, b);
    }

    private static string Show((uint In, uint Out) m) => $"{m.In:x}/{m.Out:x}";
    private static void Log(string what, params (string, object?)[] more) => Journal.Write("super.log", what, more);

    public int Run()
    {
        Win32.CtrlHandler handler = Event;
        // Not the "ignore Ctrl-C" switch: Claude would inherit that.
        Win32.SetConsoleCtrlHandler(handler, true);
        var session = spec.Session ?? Guid.NewGuid().ToString();
        var before = Modes();
        var record = Path.Combine(Journal.Root, "session-record");
        File.WriteAllText(record, session);
        Log("supervisor", ("pid", Environment.ProcessId), ("session", session), ("modes", Show(before)));
        try
        {
            for (var n = 1; ; n++)
            {
                List<string> args = [.. spec.Args, n == 1 && spec.Session == null ? "--session-id" : "--resume", session];
                if (n == 1 && spec.Prompt != null) args.Add(spec.Prompt);
                var clock = Stopwatch.StartNew();
                // Two jobs: when we are killed Claude alone ends with us; the outer one still knows everything Claude started.
                tree = Win32.Job(ends: false);
                using var p = Win32.Start(spec.Claude, args, spec.Environ(n), Environment.CurrentDirectory, spec.Group ? Win32.NewGroup : 0, job: Win32.Job(alone: true), outer: tree);
                child = p;
                Log("launch", ("launch", n), ("pid", p.Pid));
                string? order = null;
                while (!p.HasExited && (order = Take()) == null) Thread.Sleep(30);
                if (order != null) End(p, order, n);
                child = null;
                Log("ended", ("launch", n), ("code", p.ExitCode), ("order", order), ("modesAfter", Show(Modes())));
                Restore(before);
                // The handler still has work to do; Windows ends us when it returns.
                if (closing) Thread.Sleep(Timeout.Infinite);
                if (order == null) return p.ExitCode ?? 1;
                if (order != "park") { Console.Write("MOVED-LINE\r\n"); continue; }
                parked = true;
                Console.Write("PARKED-LINE\r\n");
                Log("parked");
                stopped.Wait();
                Log("wait ended");
                return 130;
            }
        }
        finally
        {
            File.Delete(record);
            GC.KeepAlive(handler);
        }
    }

    private static string? Take()
    {
        var ctl = Path.Combine(Journal.Root, "ctl");
        var taken = ctl + ".taken";
        if (!File.Exists(ctl) || Win32.Replace(ctl, taken) != 0) return null;
        return Journal.Text(taken).Trim();
    }

    private void End(NativeProcess p, string order, int n)
    {
        var during = Modes();
        var clock = Stopwatch.StartNew();
        if (order == "kill") p.Kill();
        else if (order == "killtree") Win32.TerminateJobObject(tree, 1);
        else if (!Win32.GenerateConsoleCtrlEvent(Win32.CtrlBreak, (uint)p.Pid)) throw Win32.Failed("Ctrl-Break");
        var inTime = p.Wait(10) != null;
        if (!inTime) { p.Kill(); p.Wait(5); }
        Log("end", ("launch", n), ("by", order), ("inTime", inTime), ("ms", clock.ElapsedMilliseconds), ("modes", Show(during)), ("onConsole", Win32.OnThisConsole().Length));
    }

    /// <summary>The screen first, while the console still understands the codes; then the modes.</summary>
    private static void Restore((uint In, uint Out) before)
    {
        Console.Write("\u001b[?1049l\u001b[?1000l\u001b[?1002l\u001b[?1003l\u001b[?1006l\u001b[?2004l\u001b[?1004l\u001b[<u\u001b[?25h\u001b[0m\r\n");
        Win32.SetConsoleMode(In, before.In);
        Win32.SetConsoleMode(Out, before.Out);
        Log("restored", ("modes", Show(Modes())));
    }

    private bool Event(uint type)
    {
        Log("event", ("type", type), ("modes", Show(Modes())));
        if (type == Win32.CtrlClose)
        {
            closing = true;
            var clock = Stopwatch.StartNew();
            var gone = child is not { } p || p.Wait(4) != null;
            File.Delete(Path.Combine(Journal.Root, "session-record"));
            Log("closed", ("childGone", gone), ("ms", clock.ElapsedMilliseconds), ("code", child?.ExitCode));
            while (clock.Elapsed.TotalSeconds < spec.Linger) { Log("still here", ("ms", clock.ElapsedMilliseconds)); Thread.Sleep(100); }
            return true;
        }
        if (parked) stopped.Set();
        // A key never gets here while Claude reads keys itself. When it does, Claude's own group did not get it.
        else if (type == Win32.CtrlC && spec.Group && spec.PassOn && child is { } p) Win32.GenerateConsoleCtrlEvent(Win32.CtrlBreak, (uint)p.Pid);
        return true;
    }
}

/// <summary>A supervised session, as its test sees it.</summary>
internal sealed class Session
{
    private readonly TestFolder t;
    public PseudoConsole Console { get; }

    public Session(TestFolder t, Spec spec, Dictionary<string, string>? env = null)
    {
        this.t = t;
        Console = new PseudoConsole(t, TestFolder.Self, ["bench", "super", spec.Save(t)], env ?? t.Environ());
    }

    /// <summary>
    /// Settings as a file: hooks without a shell, our status line by name through PATH. <paramref name="waiter"/>: also a hook that
    /// stays in the background and wakes Claude Code when the file <c>wake</c> appears.
    /// </summary>
    public static string Settings(TestFolder t, bool waiter = false)
    {
        var hooks = new JsonObject();
        foreach (var e in new[] { "SessionStart", "UserPromptSubmit", "Stop", "StopFailure", "SessionEnd" })
        {
            var list = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = TestFolder.Self, ["args"] = new JsonArray("bench", "hook"), ["timeout"] = 10 });
            if (waiter && e == "Stop")
                list.Add(new JsonObject { ["type"] = "command", ["command"] = TestFolder.Self, ["args"] = new JsonArray("bench", "waiter"), ["asyncRewake"] = true, ["timeout"] = 600 });
            hooks[e] = new JsonArray(new JsonObject { ["hooks"] = list });
        }
        var path = t["session settings.json"];
        File.WriteAllText(path, new JsonObject
        {
            ["hooks"] = hooks,
            ["statusLine"] = new JsonObject { ["type"] = "command", ["command"] = Path.GetFileNameWithoutExtension(TestFolder.Self) + " bench statusline" },
        }.ToJsonString());
        return path;
    }

    /// <summary>The real program with the test's settings, hooks and an MCP server.</summary>
    public static Spec Real(TestFolder t, string? prompt, params string[] profiles) => new()
    {
        Claude = TestFolder.Claude!, Profiles = profiles.Length == 0 ? [""] : profiles, Prompt = prompt, Args = ["--settings", Settings(t)],
    };

    public void Order(string what)
    {
        File.WriteAllText(t["ctl.new"], what);
        File.Move(t["ctl.new"], t["ctl"], true);
    }

    public JsonObject? Super(string what, int launch = 0) => t.Read("super.log", what).LastOrDefault(o => launch == 0 || (int?)o["launch"] == launch);
    public JsonObject? Hook(string what, int launch) => t.Read("bench-hooks.log", what).LastOrDefault(o => (string?)o["launch"] == launch.ToString());
    public JsonObject? Tool(string name) => t.Read("tools.log", "start").LastOrDefault(o => (string?)o["name"] == name);

    public void Until(string what, Func<bool> done, double seconds = 25) => t.Until(what, done, seconds, Console);
    public void UntilHook(string what, int launch, double seconds = 25) => Until($"hook {what} of launch {launch}", () => Hook(what, launch) != null, seconds);

    /// <summary>The command of a tool that runs for a long time, as Claude Code has to be asked for it.</summary>
    public static string LongTool(string name, int seconds = 120) => $"'{TestFolder.Self.Replace('\\', '/')}' bench sleep {name} {seconds}";
}
