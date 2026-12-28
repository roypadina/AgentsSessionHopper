using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace SessionHopper.Tests.Bench;

/// <summary>
/// The way of <c>PanelWrapper.swift</c>, small: stands between an editor and <c>claude</c> in its stream mode, and moves the conversation behind
/// the editor's back. After a turn that hits a limit it moves by itself; <c>ctl</c> asks for a move between turns: <c>stdin</c> (close the input
/// and wait), <c>kill</c>, or <c>break</c>.
/// </summary>
internal sealed class PanelWrapper(string specFile)
{
    private readonly Spec spec = Spec.Load(specFile);
    private readonly object gate = new();
    private readonly Stream output = Console.OpenStandardOutput(), error = Console.OpenStandardError();
    private readonly List<(string Id, string Line)> setup = [];
    private readonly HashSet<string> swallow = [];
    private string? session, lastUser;
    private readonly List<string> held = [];
    private bool inputClosed, swallowInit, swallowEcho, moving;
    private int launch;
    private PipedProcess child = null!;

    private static void Log(string what, params (string, object?)[] more) => Journal.Write("panel.log", what, more);

    public int Run()
    {
        // Ctrl-Break for the child of this hidden console must not end us.
        Win32.CtrlHandler handler = type => { Log("event", ("type", type)); return true; };
        Win32.SetConsoleCtrlHandler(handler, true);
        Log("wrapper", ("pid", Environment.ProcessId), ("console", Win32.OnThisConsole()));
        lock (gate) Start(resume: false);
        new Thread(ReadInput) { IsBackground = true }.Start();
        while (true)
        {
            PipedProcess now;
            lock (gate) now = child;
            if (now.Process.Wait(0.05) is { } code)
            {
                now.Drained();
                bool same;
                lock (gate) same = now == child && !moving;
                // Ended by a move: the next one is on its way.
                if (!same) { Thread.Sleep(20); continue; }
                Log("ended by itself", ("code", code));
                return code;
            }
            var ctl = Path.Combine(Journal.Root, "ctl");
            if (File.Exists(ctl) && Win32.Replace(ctl, ctl + ".taken") == 0) Move(Journal.Text(ctl + ".taken").Trim(), replayTurn: false);
        }
    }

    private void Start(bool resume)
    {
        launch++;
        List<string> args = [.. spec.Args];
        if (resume) args.AddRange(["--resume", session!]);
        PipedProcess? me = null;
        var ready = new ManualResetEventSlim();
        me = child = new PipedProcess(spec.Claude, args, spec.Environ(launch), Environment.CurrentDirectory, Win32.Job(alone: true), Win32.NewGroup,
            line => { ready.Wait(); FromClaude(me!, line); }, line => Forward(error, line));
        ready.Set();
        Log("launch", ("launch", launch), ("pid", child.Process.Pid));
    }

    private static void Forward(Stream to, string line)
    {
        lock (to) { to.Write(Encoding.UTF8.GetBytes(line + "\n")); to.Flush(); }
    }

    private void FromClaude(PipedProcess from, string line)
    {
        var o = JsonNode.Parse(line) as JsonObject;
        var type = (string?)o?["type"];
        lock (gate)
        {
            // What the old one still says while it ends is not the editor's business.
            if (from != child) return;
            if (type == "control_response" && (string?)o!["response"]?["request_id"] is { } id && swallow.Remove(id)) return;
            if (type == "system" && (string?)o!["subtype"] == "init")
            {
                session = (string?)o["session_id"] ?? session;
                if (swallowInit) { swallowInit = false; return; }
            }
            if (type == "user" && swallowEcho) { swallowEcho = false; return; }
            // From a rejected request on, the turn is failing: nothing of it is shown until it is clear that nobody else can run it.
            var limited = type == "rate_limit_event" && (string?)o!["rate_limit_info"]?["status"] == "rejected";
            if (limited) Log("limit", ("line", line));
            if (limited || held.Count > 0 && type != "result") { held.Add(line); return; }
            if (type is "result") Log(type, ("launch", launch), ("line", line.Length > 1500 ? line[..1500] : line));
        }
        // On a thread of its own: this one has to go on reading, or a Claude that still writes could never end.
        if (type == "result" && held.Count > 0)
        {
            string[] failed = [.. held];
            held.Clear();
            if (launch < spec.Profiles.Length)
            {
                lock (gate) moving = true;
                new Thread(() => Move("stdin", replayTurn: true)).Start();
                return;
            }
            foreach (var l in failed) Forward(output, l);
        }
        Forward(output, line);
    }

    private void Move(string how, bool replayTurn)
    {
        PipedProcess old;
        lock (gate) { old = child; moving = true; }
        var clock = Stopwatch.StartNew();
        if (how == "stdin") old.CloseInput();
        else if (how == "break") Log("break sent", ("ok", Win32.GenerateConsoleCtrlEvent(Win32.CtrlBreak, (uint)old.Process.Pid)));
        else old.Process.Kill();
        var code = old.Process.Wait(8);
        if (code == null) { old.Process.Kill(); old.Process.Wait(5); }
        Log("end", ("by", how), ("inTime", code != null), ("code", code), ("ms", clock.ElapsedMilliseconds), ("drained", old.Drained(2000)));
        lock (gate)
        {
            moving = false;
            Start(resume: true);
            foreach (var (id, line) in setup) { swallow.Add(id); child.Send(line); }
            if (replayTurn && lastUser != null)
            {
                swallowInit = true;
                swallowEcho = spec.Args.Contains("--replay-user-messages");
                child.Send(lastUser);
            }
            if (inputClosed) child.CloseInput();
        }
        old.Dispose();
        Log("moved", ("launch", launch));
    }

    private void ReadInput()
    {
        using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        while (input.ReadLine() is { } line)
        {
            var o = JsonNode.Parse(line) as JsonObject;
            lock (gate)
            {
                if ((string?)o?["type"] == "user") lastUser = line;
                if ((string?)o?["type"] == "control_request" && (string?)o["request"]?["subtype"] is { } sub && (sub == "initialize" || sub.StartsWith("set_", StringComparison.Ordinal)))
                    setup.Add(((string)o["request_id"]!, line));
                child.Send(line);
            }
        }
        lock (gate) { inputClosed = true; child.CloseInput(); }
        Log("input closed");
    }
}
