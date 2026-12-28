using System.Diagnostics;
using System.Text.Json.Nodes;
using SessionHopper.Platform;
using SessionHopper.Tests.Bench;

namespace SessionHopper.Tests;

/// <summary>
/// The window goes, or somebody presses Ctrl-C or Ctrl-Break, at each point of a session. Closed when idle and while a command runs, and Ctrl-C while
/// parked, are in <see cref="SessionTests"/>.
/// </summary>
public class ScenarioWindowTests
{
    /// <summary>Ctrl-Break as a terminal sends it: key down and up of the key named Cancel, with Ctrl.</summary>
    internal const string Break = "\u001b[3;70;0;1;8;1_\u001b[3;70;0;0;8;1_";

    private const string SlowIdle = "launch 1\nboot\nprompt go\nstop\nslow-exit 1.5\nmark idle\n" + Stage.Second;

    private static void Gone(Stage s, Engine e, string what, double seconds = 6)
    {
        var id = e.Id;
        var clock = Stopwatch.StartNew();
        e.Console.CloseWindow();
        s.T.Until("the engine's end", () => e.Console.Program.HasExited, seconds);
        TestFolder.Note($"window closed {what}: the engine was gone after {clock.ElapsedMilliseconds} ms, code {e.Console.Program.ExitCode}");
        Stage.Quiet(1);
        Assert.Empty(e.Left());
        Assert.DoesNotContain(s.T.Running(), p => p.Name.StartsWith("claude", StringComparison.OrdinalIgnoreCase) || p.Name.StartsWith("sessionhopper", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, s.Launches(e));
        Assert.Empty(e.Events("switch"));
        // It can be taken up again, and goes nowhere by itself.
        s.Limits("default", 5);
        s.Write("scenario", "boot\nmark again");
        var next = s.Start(["--resume", id]);
        s.Marked(next, "again");
        Stage.Quiet(1);
        Assert.Equal("default", next.Record!.Profile);
        s.End(next);
    }

    [WindowsFact]
    public void Closed_while_the_old_one_ends_for_a_move()
    {
        using var s = new Stage(SlowIdle);
        var e = s.Start();
        s.Marked(e, "idle");
        e.Switch("two", "--now");
        s.Marked(e, $"term-seen-{e.Id[..8]}-1");
        Gone(s, e, "while the old one ends");
    }

    [WindowsFact]
    public void Closed_while_the_sign_in_is_asked_for()
    {
        using var s = new Stage(Stage.Idle + Stage.Second);
        var e = s.Start();
        s.Marked(e, "idle");
        var asked = (s.Read("auths") ?? "").Length;
        s.Write("auth-delay", "3");
        FileIO.Encode(new PendingMove("two", "now", "app"), e.Files.Ctl);
        e.Until("the question", () => (s.Read("auths") ?? "").Length > asked);
        Gone(s, e, "while the sign-in is asked for");
    }

    [WindowsFact]
    public void Closed_while_parked()
    {
        using var s = new Stage($"{Stage.Mid}usage 98\n" + Stage.Second, c => c.MoveNowAtHard = true);
        var e = s.Start(["--only", "default"]);
        s.Marked(e, "mid");
        e.Until("the wait", () => File.Exists(e.Files.Waiting));
        Gone(s, e, "while parked");
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void One_Ctrl_C_belongs_to_claude(bool busy)
    {
        using var s = new Stage((busy ? Stage.Mid : Stage.Idle) + "wait-file on 30\nmark still\n");
        var e = s.Start();
        s.Marked(e, busy ? "mid" : "idle");
        e.Console.Send("\u0003");
        Stage.Quiet(1);
        s.Write("on");
        s.Marked(e, "still");
        Assert.False(e.Console.Program.HasExited);
        s.End(e);
    }

    /// <summary>From the keyboard it reaches Claude Code as well, whatever its group: it ends as without us, and we say how to go on.</summary>
    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Ctrl_Break_ends_claude_and_we_leave_cleanly(bool busy)
    {
        using var s = new Stage(busy ? Stage.Mid : Stage.Idle);
        var e = s.Start();
        s.Marked(e, busy ? "mid" : "idle");
        var id = e.Id;
        e.Console.Send(Break);
        e.Until("the end", () => e.Console.Program.HasExited, 8);
        Assert.Equal(0, e.Console.Program.ExitCode);
        Assert.Contains("SessionEnd", s.Hooks(e, 1));
        Stage.Shown(e.Console, $"sessionhopper --resume {id}");
        Assert.Empty(e.Left());
    }

    /// <summary>Keys that come while one Claude Code ends and the next one starts must not end the move, or the session with it.</summary>
    [WindowsTheory]
    [InlineData("\u0003")]
    [InlineData("\u0003\u0003")]
    [InlineData(Break)]
    public void Keys_during_a_move_do_not_lose_the_session(string keys)
    {
        using var s = new Stage(SlowIdle);
        var e = s.Start();
        s.Marked(e, "idle");
        e.Switch("two", "--now");
        s.Marked(e, $"term-seen-{e.Id[..8]}-1");
        e.Console.Send(keys);
        s.Marked(e, "l2");
        s.Silent(e, 2, "two");
        Stage.Quiet(1);
        Assert.False(e.Console.Program.HasExited);
        s.End(e);
    }

    [WindowsFact]
    public void Ctrl_Break_ends_the_wait()
    {
        using var s = new Stage($"{Stage.Mid}usage 98\n" + Stage.Second, c => c.MoveNowAtHard = true);
        var e = s.Start(["--only", "default"]);
        s.Marked(e, "mid");
        e.Until("the wait", () => File.Exists(e.Files.Waiting));
        e.Console.Send(Break);
        e.Until("the end", () => e.Console.Program.HasExited, 5);
        Assert.Equal(130, e.Console.Program.ExitCode);
        Assert.Empty(e.Left());
    }

    /// <summary>The engine is ended by force in the middle of a move. What it left does not move the session later, and does not count as alive.</summary>
    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Killed_during_a_move_or_while_parked(bool parked)
    {
        using var s = new Stage(parked ? $"{Stage.Mid}usage 98\n" : SlowIdle, c => c.MoveNowAtHard = parked);
        var e = s.Start(["--only", "default"]);
        s.Marked(e, parked ? "mid" : "idle");
        var (id, record) = (e.Id, e.Record!);
        if (parked) e.Until("the wait", () => File.Exists(e.Files.Waiting));
        else
        {
            e.Switch("two", "--now");
            s.Marked(e, $"term-seen-{id[..8]}-1");
            e.Switch("two");
        }
        e.Console.Program.Kill();
        s.T.Until("the end of claude", () => !s.T.Running().Any(p => p.Name.StartsWith("claude", StringComparison.OrdinalIgnoreCase)), 5);
        Assert.NotEmpty(e.Left());
        // Its id belongs to another program by now.
        FileIO.Encode(record with { Pid = Environment.ProcessId, Child = Environment.ProcessId }, e.Files.Record);
        var (code, text) = e.Run("switch", "two", "--session", id);
        Assert.Equal((1, $"[sessionhopper] no live session {id} (see: sessionhopper status)"), (code, text));
        Assert.Empty(JsonNode.Parse(e.Run("status", "--json").Text)!["sessions"]!.AsArray());
        s.Limits("default", 5);
        s.Write("scenario", "boot\nmark again");
        var next = s.Start(["--resume", id]);
        s.Marked(next, "again");
        Stage.Quiet(1);
        Assert.Equal("default", next.Record!.Profile);
        s.End(next);
    }
}

/// <summary>Files another program holds open, folders with odd names, and a PATH that offers a batch file first.</summary>
public class ScenarioPlaceTests
{
    /// <summary>
    /// A backup or a virus scanner has every file of the session open and lets nobody write or delete meanwhile. A short time costs nothing; after a
    /// long one the move is late, and no more.
    /// </summary>
    [WindowsTheory]
    [InlineData(1.0, false)]
    [InlineData(6.0, false)]
    [InlineData(6.0, true)]
    public void Held_files_only_delay_a_move(double seconds, bool now)
    {
        using var s = new Stage(Stage.Idle + Stage.Second);
        var e = s.Start();
        s.Marked(e, "idle");
        var id = e.Id;
        // Queued first: while everything is held nobody could even ask for it.
        FileIO.Encode(new PendingMove("two", now ? "now" : "confirm", "cli"), now ? e.Files.Ctl : e.Files.Pending);
        List<string> files = [.. Directory.GetFiles(e.Env.Paths.SessionsDir, id + ".*"), e.Env.Paths.Config, e.Env.Paths.Events];
        var held = new List<FileStream>();
        foreach (var f in files.Where(File.Exists))
            try { held.Add(new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.Read)); } catch (IOException) { }
        var clock = Stopwatch.StartNew();
        s.T.Until("the time to let go", () => clock.Elapsed.TotalSeconds > seconds, seconds + 5);
        held.ForEach(h => h.Dispose());
        s.Marked(e, "l2");
        TestFolder.Note($"{held.Count} files held for {seconds} s{(now ? ", move now" : "")}: second start {clock.Elapsed.TotalSeconds - seconds:0.0} s after they were let go");
        s.Silent(e, 2, "two");
        Stage.Quiet(1);
        Assert.Equal(2, s.Launches(e));
        Assert.False(e.Console.Program.HasExited);
        s.End(e);
    }

    /// <summary>Held by somebody at the end: the engine must not hang, and the next start is not in the way.</summary>
    [WindowsFact]
    public void Held_files_do_not_keep_the_program_from_ending()
    {
        using var s = new Stage(Stage.Idle);
        var e = s.Start();
        s.Marked(e, "idle");
        var id = e.Id;
        using (new FileStream(e.Files.Record, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var clock = Stopwatch.StartNew();
            Assert.Equal(0, e.Quit());
            TestFolder.Note($"with its record held open the engine left after {clock.Elapsed.TotalSeconds:0.0} s");
        }
        s.Write("scenario", "boot\nmark again");
        var next = s.Start(["--resume", id]);
        s.Marked(next, "again");
        s.End(next);
    }

    internal const string Odd = "R&D (50% ^ off) !x! O'Neil שלום ";

    /// <summary>The program, the user's folder, the profiles and the project, all in folders with such names.</summary>
    internal static void OwnProgram(TestFolder t)
    {
        t.Program = Path.Combine(Directory.CreateDirectory(t["app"]).FullName, "sessionhopper.exe");
        foreach (var f in Directory.GetFiles(Path.GetDirectoryName(Engine.Built)!)) File.Copy(f, t["app\\" + Path.GetFileName(f)]);
    }

    [WindowsFact]
    public void Names_with_odd_characters()
    {
        using var s = new Stage($"launch 1\nboot\nusage 12\nprompt go\nstop\nmark idle\nlaunch 2\nboot\nusage 7\nmark l2", mark: Odd);
        OwnProgram(s.T);
        var e = s.Start(["say \"%PATH%\" & ^ !x! שלום"]);
        s.Marked(e, "idle");
        Assert.Equal("say \"%PATH%\" & ^ !x! שלום", s.Argv(e, 1)[^1]);
        Assert.Equal(12, LimitStore.Read("default", s.Env.Paths)!.FiveHour!.UsedPercentage);
        Assert.Contains("on profile default", s.Said(e, 1, "SessionStart")[0]);
        e.Switch("two");
        s.Marked(e, "l2");
        s.Silent(e, 2, "two");
        Assert.Equal(Path.Combine(s.T.Home, ".claude-two"), s.Vars(e, 2)["CLAUDE_CONFIG_DIR"]);
        Assert.Equal(7, LimitStore.Read("two", s.Env.Paths)!.FiveHour!.UsedPercentage);
        s.End(e);
        // And from another start, found by its folder.
        s.Write("scenario", "boot\nmark again");
        Assert.Contains("Resumable sessions in", e.Run("sessions").Text);
        var next = s.Start(["-c"]);
        s.Marked(next, "again");
        Assert.Equal(e.Id, next.Id);
        s.End(next);
    }

    /// <summary>
    /// The commands our texts give the agent, run as they stand there: in Git Bash, and in PowerShell, which Claude Code uses on a PC without Git Bash.
    /// </summary>
    [WindowsTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_commands_we_tell_the_agent_work(bool bash)
    {
        using var s = new Stage("boot\nmark up", mark: Odd);
        OwnProgram(s.T);
        var e = s.Start();
        s.Marked(e, "up");
        var vars = new Dictionary<string, string>(Engine.Settings(s.T, TestFolder.FakeClaude, []).Item2, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in s.Vars(e, 1)) if (name.StartsWith("SESSIONHOPPER_", StringComparison.Ordinal)) vars[name] = value;
        vars["PATH"] = Path.GetDirectoryName(s.T.Program) + ";" + vars["PATH"];
        var said = (string)JsonNode.Parse(s.Said(e, 1, "SessionStart")[0])!["hookSpecificOutput"]!["additionalContext"]!;
        var commands = (said + IdleGuard.Text(1, 20)).Split('`').Where((_, i) => i % 2 == 1).Where(c => c.Contains("essionhopper", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Equal(4, commands.Count);
        foreach (var command in commands)
        {
            var (exe, args) = bash ? Os.Processes.UserShell(command, vars) : (Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"), ["-NoProfile", "-Command", command]);
            using var p = new PipedProcess(exe, args, vars, s.T.Work, s.T.Job);
            p.CloseInput();
            var code = p.Process.Wait(Patience.Of(30));
            p.Drained();
            Assert.True(code == 0, $"{command}\n{string.Join('\n', p.Output.Concat(p.Error))}");
        }
        Assert.Equal(GuardState.Phase.Done, GuardStore.Read(e.Files).State);
        s.End(e);
    }

    /// <summary>npm puts a <c>claude.cmd</c> into PATH. A batch file is never started: the program behind it is, or the next one in PATH.</summary>
    [WindowsTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_batch_file_before_the_program_in_PATH(bool npm)
    {
        using var s = new Stage(Stage.Idle + Stage.Second);
        string Copy(string folder)
        {
            Directory.CreateDirectory(folder);
            foreach (var f in Directory.GetFiles(Path.GetDirectoryName(TestFolder.FakeClaude)!)) File.Copy(f, Path.Combine(folder, Path.GetFileName(f)));
            return folder;
        }
        var first = Directory.CreateDirectory(s.T["npm"]).FullName;
        File.WriteAllText(Path.Combine(first, "claude.cmd"), $"@echo off\r\necho started > \"{s.T["batch"]}\"\r\nnode \"%~dp0cli.js\" %*\r\n");
        File.WriteAllText(Path.Combine(first, "claude"), "#!/bin/sh\necho no\n");
        var expected = npm ? Copy(Path.Combine(first, "node_modules", "@anthropic-ai", "claude-code", "bin")) : Copy(s.T["second"]);
        var path = $"{first};{(npm ? "" : expected + ";")}{s.T.Environ()["PATH"]}";
        var e = s.Start(["a \"quoted\" & %PATH%"], ("SESSIONHOPPER_CLAUDE_BIN", ""), ("PATH", path));
        s.Marked(e, "idle");
        Assert.Equal("a \"quoted\" & %PATH%", s.Argv(e, 1)[^1]);
        var claude = s.T.Hold(new JsonObject { ["pid"] = e.Record!.Child });
        e.Switch("two");
        s.Marked(e, "l2");
        Assert.True(claude.HasExited);
        s.End(e);
        Assert.False(File.Exists(s.T["batch"]));
    }
}

/// <summary>Cases of a test that needs Windows.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class WindowsTheoryAttribute : TheoryAttribute
{
    public WindowsTheoryAttribute([System.Runtime.CompilerServices.CallerFilePath] string? file = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = -1) : base(file, line)
    {
        if (!OperatingSystem.IsWindows()) Skip = "Windows only";
    }
}
