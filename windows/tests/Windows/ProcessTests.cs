using System.Collections;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SessionHopper.Platform;
using SessionHopper.Tests.Bench;
using static SessionHopper.Platform.WindowsProcessNative;

namespace SessionHopper.Tests;

/// <summary>
/// The Windows process layer against real processes: hidden ones, detached ones, and ones in a console window nobody sees. No Claude Code here;
/// whole sessions are the bench's work.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ProcessTests : IDisposable
{
    private static readonly IProcesses P = Os.Processes;
    private static readonly string Self = Environment.ProcessPath!;

    private readonly TestFolder t;
    private readonly string root;

    public ProcessTests()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only");
        t = new();
        root = t.Root;
    }

    public void Dispose()
    {
        if (t == null) return;
        // Whatever a test left behind: only processes that wrote their id and start time into this test's folder.
        foreach (var file in Directory.GetFiles(root, "*.log"))
            foreach (var line in Lines(Path.GetFileName(file)).Where(l => l.StartsWith("start ")))
            {
                var parts = line.Split(' ');
                using var p = WindowsProcess.Open(int.Parse(parts[1]), PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_TERMINATE | SYNCHRONIZE);
                if (p?.StartTime == long.Parse(parts[2])) { TerminateProcess(p.Handle, 1); p.Wait(3000); }
            }
        t.Dispose();
    }

    private Dictionary<string, string> Env(params (string, string)[] more)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry v in Environment.GetEnvironmentVariables()) env[(string)v.Key] = (string)v.Value!;
        foreach (var (key, value) in more) env[key] = value;
        return env;
    }

    private string[] Lines(string log)
    {
        var path = Path.Combine(root, log);
        if (!File.Exists(path)) return [];
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>What follows <paramref name="word"/> in the log of one helper; waits for it.</summary>
    private string Said(string who, string word, double seconds = 15, int nth = 1)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var found = Lines(who + ".log").Where(l => l == word || l.StartsWith(word + " ")).Skip(nth - 1).FirstOrDefault();
            if (found != null) return found.Length > word.Length ? found[(word.Length + 1)..] : "";
            if (clock.Elapsed.TotalSeconds > Patience.Of(seconds))
                Assert.Fail($"{who} did not say \"{word}\"\n" + string.Join('\n', Directory.GetFiles(root, "*.log").Select(f => $"--- {Path.GetFileName(f)}\n{string.Join('\n', Lines(Path.GetFileName(f)))}")));
            Thread.Sleep(20);
        }
    }

    private (int Pid, long Start) Process(string who) => Said(who, "start").Split(' ') is var p ? (int.Parse(p[0]), long.Parse(p[1])) : default;
    private bool Alive(string who) => Process(who) is var p && P.IsAlive(p.Pid, p.Start);
    private void Gone(string who, double seconds = 5) => Until($"{who} is gone", () => !Alive(who), seconds);

    private static void Until(string what, Func<bool> done, double seconds)
    {
        for (var clock = Stopwatch.StartNew(); !done(); Thread.Sleep(20)) if (clock.Elapsed.TotalSeconds > Patience.Of(seconds)) Assert.Fail($"after {Patience.Of(seconds)} s still waiting for: {what}");
    }

    private void Tell(string word) => File.WriteAllText(Path.Combine(root, "tell-" + word), "");

    private static readonly string[] Nasty =
    [
        "", " ", "plain", "two words", "a\"b", "\"", "\\", "ends with a slash\\", "two\\\\", "slash quote\\\"x", "\\\\server\\share\\", "\"all quoted\"", "שלום 😀", "line\nbreak", "tab\there",
        "%PATH%", "^&|<>!", "*.cs", "@file", "{a,b}", "$HOME `x` 'y'", "--flag=\"a b\\\"", "-", "~/x", "{\"json\": [1, \"\\\\\"]}",
    ];

    // MARK: hidden

    [Fact]
    public void Arguments_and_variables_arrive_unchanged()
    {
        var env = Env(("ASH_WORD", "a=b \"c\" שלום"), ("ASH_EMPTY", ""));
        using var child = P.StartHidden(Self, ["process", root, "show", .. Nasty], env, root);
        child.Input.Close();
        var got = new StreamReader(child.Output, Encoding.UTF8).ReadToEnd().Split('\0');
        Assert.Equal(0, child.Wait());
        Assert.Equal([root, "a=b \"c\" שלום", .. Nasty], got[..^1]);
    }

    [Fact]
    public void A_block_of_variables_is_sorted_and_has_no_name_twice() =>
        Assert.Equal("a=2\0B=x=y\0\0", new string(WindowsLaunch.Block(new Dictionary<string, string>(StringComparer.Ordinal) { ["B"] = "x=y", ["A"] = "1", ["a"] = "2" })).Replace("A=2", "a=2"));

    [Fact]
    public void Exit_codes()
    {
        int? Code(string how) { using var c = P.StartHidden(Self, ["process", root, "exit", how], Env(), null); return c.Wait(Patience.Span(20)); }
        Assert.Equal(0, Code("0"));
        Assert.Equal(7, Code("7"));
        Assert.Equal(unchecked((int)0xC0000005), Code("-1073741819"));
        Assert.Equal(130, Code("-1073741510"));
        Assert.Equal(259, Code("259"));   // the number GetExitCodeProcess also uses for "still running"
    }

    [Fact]
    public void Killing_a_hidden_one_ends_its_whole_tree()
    {
        using var child = P.StartHidden(Self, ["process", root, "sit", "a", "child=b"], Env(), null);
        Assert.True(Alive("b"));
        Assert.Null(child.Wait(TimeSpan.FromMilliseconds(50)));
        child.Kill();
        Assert.Equal(137, child.Wait());
        Gone("b");
        child.Kill();
    }

    [Fact]
    public void Letting_go_of_a_hidden_one_ends_what_it_left()
    {
        using (var child = P.StartHidden(Self, ["process", root, "sit", "a", "child=b", "leave"], Env(), null))
        {
            Assert.Equal(0, child.Wait(Patience.Span(20)));
            Assert.True(Alive("b"));
        }
        Gone("b");
    }

    [Fact]
    public void A_hidden_one_ends_when_we_are_killed()
    {
        using var us = P.StartHidden(Self, ["process", root, "do", "us", "hidden:sit a child=b", "forever"], Env(), null);
        Assert.True(Alive("b"));
        using (var p = WindowsProcess.Open(us.Pid, PROCESS_TERMINATE)) TerminateProcess(p!.Handle, 1);
        Gone("a");
        Gone("b");
    }

    [Fact]
    public void Terminate_reaches_a_hidden_one_and_nobody_else()
    {
        // At once after the start, when its console may not be there yet, and later.
        for (var i = 0; i < 3; i++)
        {
            using var early = P.StartHidden(Self, ["process", root, "read"], Env(), null);
            early.Terminate();
            Assert.Equal(143, early.Wait(Patience.Span(10)));
        }
        using var child = P.StartHidden(Self, ["process", root, "sit", "a"], Env(), null);
        using var other = P.StartHidden(Self, ["process", root, "sit", "b"], Env(), null);
        Said("a", "ready");
        Said("b", "ready");
        var clock = Stopwatch.StartNew();
        child.Terminate();
        Assert.Equal(143, child.Wait(Patience.Span(10)));
        TestFolder.Note($"Ctrl-Break to a hidden child, sent and over in {clock.ElapsedMilliseconds} ms");
        Assert.False(other.HasExited);
        child.Terminate();
    }

    [Fact]
    public void Terminate_of_a_hidden_one_leaves_our_own_console_alone()
    {
        var w = Open("signals", "modes", "hidden:sit a", "wait:end", "end-hidden", "modes", "say:asks", "line", "hidden:sit b", "end-hidden", "waiting", "say:waits", "ended", "say:over");
        Said("a", "ready");
        Tell("end");
        Assert.Equal("143", Said("us", "end-hidden"));
        Assert.Equal(Said("us", "modes"), Said("us", "modes", nth: 2));
        Said("us", "asks");
        w.Send("still here\r");
        Assert.Equal("still here", Said("us", "line"));
        Said("us", "waits");
        w.Send("\u0003");
        Said("us", "over");
        Assert.Equal(0, w.Program.Wait(Patience.Of(15)));
    }

    [Fact]
    public void A_program_that_would_not_answer_is_not_started_for_Ctrl_Break()
    {
        // It would do its usual work instead: a test program, say, all its tests. Then the end of the input has to do.
        var w = Open("no-answer", "hidden:read", "end-hidden", "say:over");
        Assert.Equal("0", Said("us", "end-hidden"));
    }

    [Fact]
    public void Terminate_works_without_a_console_too()
    {
        using var us = WindowsLaunch.Start(Self, ["process", root, "do", "us", "free", "hidden:sit a", "wait:end", "end-hidden", "hidden:sit b", "end-hidden", "say:over"], Env(), null, CREATE_NO_WINDOW, default, []);
        Said("a", "ready");
        Tell("end");
        Assert.Equal("143", Said("us", "end-hidden"));
        Assert.Equal("143", Said("us", "end-hidden", nth: 2));
        Said("us", "over");
    }

    [Fact]
    public void Terminate_of_a_hidden_one_still_works_while_the_window_closes()
    {
        var w = Open("signals", "hidden:sit a", "ended", "end-hidden", "say:over");
        Said("a", "ready");
        w.CloseWindow();
        Assert.Equal("143", Said("us", "end-hidden"));
        Said("us", "over");
    }

    [Fact]
    public void Much_output_on_both_streams()
    {
        using var child = P.StartHidden(Self, ["process", root, "flood", "5000000"], Env(), null);
        var errors = 0L;
        var reader = new Thread(() => errors = Count(child.Error));
        reader.Start();
        Assert.Equal(5_000_000, Count(child.Output));
        reader.Join();
        Assert.Equal(5_000_000, errors);
        Assert.Equal(0, child.Wait());

        static long Count(Stream s) { var b = new byte[70_000]; long all = 0; for (int n; (n = s.Read(b)) > 0;) all += n; return all; }
    }

    [Fact]
    public void Nothing_else_of_ours_is_inherited()
    {
        Assert.True(CreatePipe(out var read, out var write, 0, 0));
        // As a careless library would leave it: open for every child.
        var self = GetCurrentProcess();
        Assert.True(DuplicateHandle(self, write.DangerousGetHandle(), self, out var careless, 0, 1, DUPLICATE_SAME_ACCESS));
        write.Dispose();
        using var child = P.StartHidden(Self, ["process", root, "sit", "a"], Env(), null);
        P.StartDetached(Self, ["process", root, "sit", "b"], Env());
        Said("a", "ready");
        Said("b", "ready");
        careless.Dispose();
        using var stream = new FileStream(read, FileAccess.Read, 0);
        var end = new Thread(() => { try { while (stream.ReadByte() >= 0) { } } catch (IOException) { } });
        end.Start();
        Assert.True(end.Join(Patience.Span(3)), "a child still holds the other end of a pipe it was not given");
    }

    [Fact]
    public void What_cannot_be_started_says_so()
    {
        var e = Assert.Throws<HopperException>(() => P.StartHidden(Path.Combine(root, "no-such.exe"), [], Env(), null));
        Assert.StartsWith("cannot start " + Path.Combine(root, "no-such.exe"), e.Message);
        File.WriteAllText(Path.Combine(root, "broken.exe"), "not a program");
        Assert.Throws<HopperException>(() => P.StartInTerminal(Path.Combine(root, "broken.exe"), [], Env(), true));
        File.WriteAllText(Path.Combine(root, "tool.cmd"), "@echo ran > ran.txt");
        Assert.Throws<HopperException>(() => P.StartHidden(Path.Combine(root, "tool.cmd"), ["x"], Env(), root));
        Assert.False(File.Exists(Path.Combine(root, "ran.txt")));
        P.StartDetached(Path.Combine(root, "no-such.exe"), [], null);
    }

    // MARK: detached

    [Fact]
    public void A_detached_one_outlives_us_and_our_job()
    {
        var env = Env();
        var job = WindowsLaunch.Job(JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | JOB_OBJECT_LIMIT_BREAKAWAY_OK);
        using (var us = WindowsLaunch.Start(Self, ["process", root, "do", "us", "detached:sit a", "wait:ready-a"], env, null, CREATE_NO_WINDOW, default, [job]))
        {
            Said("a", "ready");
            Tell("ready-a");
            Assert.True(us.Wait((uint)Patience.Of(10_000)));
        }
        job.Dispose();
        Thread.Sleep(300);
        Assert.True(Alive("a"));
    }

    [Fact]
    public void A_detached_one_starts_also_where_no_job_can_be_left()
    {
        using var us = P.StartHidden(Self, ["process", root, "do", "us", "detached:sit a", "forever"], Env(), null);
        Said("a", "ready");
        us.Kill();
        Gone("a");
    }

    // MARK: facts

    [Fact]
    public void Alive_means_the_same_process()
    {
        var me = Environment.ProcessId;
        var start = P.StartTime(me);
        Assert.NotNull(start);
        Assert.True(P.IsAlive(me));
        Assert.True(P.IsAlive(me, start));
        Assert.False(P.IsAlive(me, start - 1));
        Assert.False(P.IsAlive(me + 1));   // the system would round this down to us
        Assert.False(P.IsAlive(0));
        Assert.False(P.IsAlive(-1));
        Assert.True(P.IsAlive(4));         // the system itself: there, but not ours to open
        Assert.False(P.IsAlive(4, 1));
        using var child = P.StartHidden(Self, ["process", root, "sit", "a"], Env(), null);
        var at = P.StartTime(child.Pid);
        Assert.True(P.IsAlive(child.Pid, at));
        child.Kill();
        // We still hold it, so the id is taken, but it does not run.
        Assert.False(P.IsAlive(child.Pid, at));
        Assert.False(P.IsAlive(child.Pid));
        Assert.Null(P.StartTime(child.Pid));
    }

    [Fact]
    public void All_processes_with_parent_and_command_line()
    {
        using var child = P.StartHidden(Self, ["process", root, "sit", "a", "two words"], Env(), null);
        Said("a", "ready");
        var clock = Stopwatch.StartNew();
        var all = P.All();
        TestContext.Current.TestOutputHelper?.WriteLine($"{all.Count} processes in {clock.ElapsedMilliseconds} ms, {all.Count(p => !p.Command.Contains('\\'))} without path");
        var fact = Assert.Single(all, p => p.Pid == child.Pid);
        Assert.Equal(Environment.ProcessId, fact.Parent);
        Assert.EndsWith("sit a \"two words\"", fact.Command);
        Assert.Contains(Path.GetFileName(Self), fact.Command);
    }

    [Fact]
    public void The_parent_is_watched_by_itself_not_by_its_id()
    {
        using var us = P.StartHidden(Self, ["process", root, "do", "us", "plain:do kid parent wait:look parent", "wait:leave"], Env(), null);
        Assert.Equal("True", Said("kid", "parent"));
        us.Kill();   // the job takes the kid too, so this only proves the first half
        Gone("kid");

        P.StartDetached(Self, ["process", root, "do", "free", "detached:do orphan parent wait:look parent", "wait:leave"], Env());
        Assert.Equal("True", Said("orphan", "parent"));
        Tell("leave");
        Gone("free");
        Tell("look");
        Assert.Equal("False", Said("orphan", "parent", nth: 2));
    }

    [Fact]
    public void Uptime_and_memory()
    {
        var a = P.Uptime();
        Thread.Sleep(200);
        Assert.InRange(P.Uptime() - a, 0.15, 5);
        Assert.InRange(a, 1, Environment.TickCount64 / 1000.0 + 5);
        Assert.True(P.Footprint() > 1 << 20);
        using var child = P.StartHidden(Self, ["process", root, "sit", "a"], Env(), null);
        Said("a", "ready");
        Assert.True(P.Footprint(child.Pid) > 1 << 20);
        Assert.Null(P.Footprint(99_999_996));
    }

    // MARK: finding programs

    private string Put(string name, string text = "x")
    {
        var path = Path.Combine(root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public void Which_follows_path_and_extensions()
    {
        Put(@"a\tool"); Put(@"a\tool.ps1"); Put(@"b\tool.exe"); Put(@"b\tool.com"); Put(@"c\tool.exe");
        var path = $@"{root}\a;;""{root}\b"";{root}\c";
        Assert.Equal($@"{root}\b\tool.COM", P.Which("tool", path), ignoreCase: true);
        Assert.Equal($@"{root}\b\tool.exe", P.Which("tool.exe", path));
        Assert.Equal($@"{root}\c\tool.exe", P.Which("tool.exe", path, f => f.StartsWith($@"{root}\b", StringComparison.OrdinalIgnoreCase)));
        Assert.Null(P.Which("tool", $@"{root}\a"));
        Assert.Null(P.Which("tool.ps1", path));
        Assert.Null(P.Which("", path));
        Assert.Equal($@"{root}\c\tool.exe", P.Which($@"{root}\c\tool", null), ignoreCase: true);
        Assert.Null(P.Which($@"{root}\c\none", null));
        Assert.EndsWith(@"\cmd.exe", P.Which("cmd", null)!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Which_never_looks_in_the_current_folder()
    {
        // The folder of the test program is the current one of the child.
        Put(@"here\ash-odd-name.exe");
        foreach (var path in new[] { ".", "", @".\", "here", @"\", "C:" })
            using (var c = P.StartHidden(Self, ["process", root, "do", "w", $"which:ash-odd-name|{path}"], Env(), Path.Combine(root, "here"))) c.Wait();
        Assert.Equal(6, Lines("w.log").Count(l => l == "which none"));
    }

    [Fact]
    public void Which_follows_npms_file_to_the_program()
    {
        var exe = Put(@"npm\node_modules\@anthropic-ai\claude-code\bin\claude.exe");
        Put(@"npm\claude"); Put(@"npm\claude.ps1");
        Put(@"npm\claude.cmd", "@ECHO off\r\n");
        Assert.Equal(exe, P.Which("claude", $@"{root}\npm"));
        Assert.Equal(exe, P.Which($@"{root}\npm\claude.cmd", null));
        Assert.Null(P.Which("claude", $@"{root}\npm", f => f == exe));

        // As npm writes it, and as pnpm does; and one that runs a script with node, which has nothing to follow.
        const string npm = "@ECHO off\r\nGOTO start\r\n:find_dp0\r\nSET dp0=%~dp0\r\nEXIT /b\r\n:start\r\nSETLOCAL\r\nCALL :find_dp0\r\n\"%dp0%\\pkg\\bin\\real.exe\"   %*\r\n";
        const string node = "@ECHO off\r\nIF EXIST \"%dp0%\\node.exe\" (\r\n  SET \"_prog=%dp0%\\node.exe\"\r\n)\r\nendLocal & goto #_undefined_# 2>NUL || \"%_prog%\"  \"%dp0%\\pkg\\cli.js\" %*\r\n";
        var real = Put(@"t\pkg\bin\real.exe");
        Put(@"t\node.exe");
        Put(@"t\one.cmd", npm); Put(@"t\two.cmd", "@\"%~dp0\\..\\t\\pkg\\bin\\real.exe\" %*\r\n"); Put(@"t\three.cmd", node); Put(@"t\four.cmd", npm.Replace("real", "gone"));
        Assert.Equal(real, P.Which("one", $@"{root}\t"));
        Assert.Equal(real, P.Which("two", $@"{root}\t"));
        Assert.Null(P.Which("three", $@"{root}\t"));
        Assert.Null(P.Which("four", $@"{root}\t"));
    }

    [Fact]
    public void The_users_shell()
    {
        var bash = Put(@"Git\bin\bash.exe");
        var git = Path.GetDirectoryName(Put(@"Git\cmd\git.exe"))!;
        Put(@"wsl\bash.exe");
        (string, string[]) Shell(params (string, string)[] vars) => P.UserShell("x \"y\"", vars.ToDictionary(v => v.Item1, v => v.Item2));

        var own = Put(@"mine\bash.exe");
        Assert.Equal(own, Shell(("CLAUDE_CODE_GIT_BASH_PATH", own), ("PATH", git)).Item1);
        Assert.Equal(bash, Shell(("CLAUDE_CODE_GIT_BASH_PATH", own + "x"), ("Path", git)).Item1);
        Assert.Equal(bash, Shell(("PATH", Path.GetDirectoryName(Put(@"Git\mingw64\bin\git.exe"))!)).Item1);
        Assert.Equal(bash, Shell(("ProgramFiles", root)).Item1);
        var (exe, args) = Shell(("PATH", $@"{root}\wsl;{Environment.SystemDirectory}"));
        Assert.Equal("powershell.exe", Path.GetFileName(exe));
        Assert.Equal(["-NoProfile", "-NonInteractive", "-Command", "x \"y\""], args);
        Assert.Equal(["-c", "x \"y\""], Shell(("ProgramFiles", root)).Item2);
    }

    [Fact]
    public void The_shells_get_the_command_as_it_was_written()
    {
        string Run(string command, Dictionary<string, string> env)
        {
            var (exe, args) = P.UserShell(command, env);
            return Shell.Run(exe, args, 30, env: env).Stdout;
        }
        var bash = Env();
        if (P.UserShell("", bash).Args[0] == "-c")
        {
            foreach (var word in new[] { "two  words", "a\"b\"", "C:\\x\\y", "\\\"q\\\"", "*", "{a,b}", "@x", "שלום", "$HOME", "ends\\" })
                Assert.Equal(word, Run($"printf %s '{word}'", bash));
            // Git Bash makes one of two backslashes when it reads its command line. Claude Code (2.1.358) hands it over the same way, with the same result.
            Assert.Equal(@"C:\x\ \\server", Run(@"printf %s 'C:\\x\\ \\\\server'", bash));
            Assert.Equal("a\nb", Run("printf %s 'a\nb'", bash));
            Assert.Equal("a b", Run("printf \"%s\" \"a b\" | cat", bash));
        }
        var none = Env(("PATH", Environment.SystemDirectory), ("ProgramFiles", root), ("ProgramFiles(x86)", root), ("CLAUDE_CODE_GIT_BASH_PATH", ""));
        Assert.Equal("a \"b\" $x C:\\y\\", Run("[Console]::Write('a \"b\" $x C:\\y\\')", none));
    }

    // MARK: in a console

    // The test folder closes it. A second close would hit a handle that belongs to another test by then.
    private PseudoConsole Open(params string[] steps) => new(t, Self, ["process", root, "do", "us", .. steps], t.Environ(), root);

    [Fact]
    public void Ctrl_Break_ends_the_supervised_one_alone()
    {
        var w = Open("signals", "modes", "start:sit claude raw", "wait:end", "terminate", "reap", "modes", "start:sit second", "wait:end2", "terminate", "reap", "say:over");
        Said("claude", "ready");
        Tell("end");
        Assert.Equal("143", Said("us", "reap"));
        Assert.Equal(Said("us", "modes"), Said("us", "modes", nth: 2));
        Assert.NotEqual(Said("us", "modes"), Said("claude", "modes"));
        Said("second", "ready");
        Tell("end2");
        Said("us", "over");
        Assert.Equal(0, w.Program.Wait(Patience.Of(15)));
    }

    [Fact]
    public void After_a_kill_the_terminal_and_the_console_are_clean()
    {
        var w = Open("signals", "modes", "print:MARK", "look", "start:sit claude raw screen page deaf child=tool window=server detached=helper", "wait:end", "terminate", "still", "kill", "reap", "modes", "look", "say:over");
        Said("claude", "ready");
        Assert.True(Alive("tool") && Alive("server") && Alive("helper"));
        Assert.NotEqual(Said("us", "modes"), Said("claude", "modes"));
        Tell("end");
        Assert.Equal("True", Said("us", "still"));   // it had the event and stayed
        Assert.Equal("137", Said("us", "reap"));
        Assert.Equal(Said("us", "modes"), Said("us", "modes", nth: 2));
        // Claude Code's commands are on consoles of their own, so both kinds count.
        Gone("tool");
        Gone("server");
        Gone("helper");
        Assert.Equal(0, w.Program.Wait(Patience.Of(15)));
        // Colour and cursor as before, and the first screen is back.
        Assert.Equal(Said("us", "look"), Said("us", "look", nth: 2));
        Assert.NotEqual(Said("us", "look"), Said("claude", "look"));
        Until("the first screen", () => w.Text.Contains("MARK"), 5);
    }

    [Fact]
    public void One_that_crashed_in_raw_mode_is_cleaned_up_after_too()
    {
        var w = Open("signals", "modes", "print:MARK", "look", "start:sit claude raw screen crash", "reap", "modes", "look", "say:over");
        Assert.Equal("-1073741819", Said("us", "reap"));
        Assert.Equal(Said("us", "modes"), Said("us", "modes", nth: 2));
        Assert.Equal(0, w.Program.Wait(Patience.Of(15)));
        Assert.Equal(Said("us", "look"), Said("us", "look", nth: 2));
        Until("the first screen", () => w.Text.Contains("MARK"), 5);
    }

    [Fact]
    public void The_supervised_one_never_outlives_us_but_what_it_started_does()
    {
        var w = Open("signals", "start:sit claude child=server", "forever");
        Said("claude", "ready");
        using (var p = WindowsProcess.Open(Process("us").Pid, PROCESS_TERMINATE)) TerminateProcess(p!.Handle, 1);
        Gone("claude");
        Assert.True(Alive("server"));
    }

    /// <summary>
    /// Node puts a program it starts into a job that may be left, inside ours that may not. Git Bash asks only the inner one and then starts its
    /// programs with the wish to leave. That start must work, and the program is still ended with the session.
    /// </summary>
    [Fact]
    public void A_job_inside_ours_can_be_left_but_ours_cannot()
    {
        var w = Open("signals", "start:sit node inner=bash,ls", "wait:end", "kill", "reap", "say:over");
        Said("node", "ready");
        Assert.True(Alive("bash") && Alive("ls"));
        Tell("end");
        Assert.Equal("137", Said("us", "reap"));
        Gone("bash");
        Gone("ls");
        Assert.Equal(0, w.Program.Wait(Patience.Of(15)));
    }

    /// <summary>The same with the real programs, where they are installed: a script run by Node, and what it starts.</summary>
    [Fact]
    public void Node_and_Git_Bash_work_under_us()
    {
        var node = P.Which("node.exe", Environment.GetEnvironmentVariable("PATH"));
        var bash = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe");
        Assert.SkipUnless(node != null && File.Exists(bash), $"node {node ?? "is not there"}, Git Bash {(File.Exists(bash) ? "is" : "is not")} there");
        Open("signals", "start:sit claude node", "forever");
        var clock = Stopwatch.StartNew();
        var said = Said("claude", "node", 30);
        TestFolder.Note($"node, Git Bash and ls under us, {clock.ElapsedMilliseconds} ms: {said}");
        Assert.StartsWith("0 ", said);
        Assert.Contains("claude.log", said);
    }

    /// <summary>
    /// The engine is ended by force while Claude Code has the keyboard in raw mode. Nobody is left to put the console back, so what the user's shell
    /// makes of it counts: the next command must work. PowerShell leaves the raw mode to the programs it starts, so one that asks for a line gets none
    /// until something like <c>cmd /c exit</c> has run.
    /// </summary>
    [Theory]
    [InlineData("cmd.exe", "/d /q /k prompt READY$G", "echo typed > \"{0}\"", "")]
    [InlineData("powershell.exe", "-NoLogo -NoProfile -NoExit -Command function prompt{'READY>'}", "'typed' | Set-Content '{0}'", "cmd /c exit")]
    public void After_a_killed_engine_the_shell_takes_the_next_command(string shell, string args, string command, string repair)
    {
        var w = new PseudoConsole(t, P.Which(shell, Environment.GetEnvironmentVariable("PATH"))!, args.Split(' '), t.Environ(), root);
        Until("the prompt", () => w.Text.Contains("READY>"), 20);
        var run = (shell == "cmd.exe" ? "" : "& ") + $"\"{Self}\" process \"{root}\" do";
        w.Type($"{run} before modes");
        Said("before", "modes");
        Thread.Sleep(500);
        w.Type($"{run} us signals \"start:sit claude raw screen\" forever");
        Said("claude", "ready");
        using (var p = WindowsProcess.Open(Process("us").Pid, PROCESS_TERMINATE)) TerminateProcess(p!.Handle, 1);
        Gone("claude");
        Thread.Sleep(1000);
        var file = Path.Combine(root, "typed.txt");
        w.Type(string.Format(command, file));
        Until("the command", () => File.Exists(file), 5);
        w.Type($"{run} after modes");
        TestFolder.Note($"{shell} after a killed engine: console before {Said("before", "modes")}, during {Said("claude", "modes")}, after {Said("after", "modes")}");
        if (repair != "")
        {
            w.Type(repair);
            Thread.Sleep(1000);
            w.Type($"{run} repaired modes");
            TestFolder.Note($"{shell}, then \"{repair}\": {Said("repaired", "modes")}");
        }
        const int typing = 0x7;   // whole lines, shown, with Ctrl-C
        Assert.Equal(typing, Convert.ToInt32(Said(repair == "" ? "after" : "repaired", "modes").Split('/')[0], 16) & typing);
    }

    [Fact]
    public void Ctrl_C_is_a_key_in_raw_mode()
    {
        var w = Open("signals", "start:sit claude raw", "forever");
        Said("claude", "ready");
        w.Send("\u0003");
        Assert.Equal("3", Said("claude", "key"));
        Assert.True(Alive("claude") && Alive("us"));
    }

    [Fact]
    public void Ctrl_C_outside_raw_mode_is_passed_on()
    {
        var w = Open("signals", "start:sit claude", "reap", "say:over");
        Said("claude", "ready");
        w.Send("\u0003");
        Assert.Equal("143", Said("us", "reap"));
        Said("us", "over");
    }

    [Fact]
    public void Not_supervised_gets_Ctrl_C_itself_and_we_stay()
    {
        var w = Open("signals", "plain:sit login", "reap", "say:over");
        Said("login", "ready");
        w.Send("\u0003");
        Assert.Equal("130", Said("us", "reap"));
        Said("us", "over");
        Assert.Equal(0, w.Program.Wait(Patience.Of(15)));
    }

    [Fact]
    public void Ctrl_C_while_we_only_wait_asks_us_to_end()
    {
        var w = Open("signals", "waiting", "say:waits", "ended", "start:sit late", "exit:77");
        Said("us", "waits");
        w.Send("\u0003");
        Assert.Equal(77, w.Program.Wait(Patience.Of(15)));
        // Nothing is closing: whether something new starts is up to the caller.
        Assert.DoesNotContain(Lines("us.log"), l => l.StartsWith("failed"));
    }

    [Fact]
    public void A_second_Ctrl_C_ends_us_at_once()
    {
        var w = Open("signals", "waiting", "say:waits", "ended", "forever");
        Said("us", "waits");
        w.Send("\u0003");
        Said("us", "ended");
        w.Send("\u0003");
        Assert.Equal(STATUS_CONTROL_C_EXIT, w.Program.Wait(Patience.Of(15)));
    }

    [Fact]
    public void A_closed_window_ends_the_child_and_leaves_us_time()
    {
        var w = Open("signals", "start:sit claude", "ended", "reap", "start:sit late", "hidden:sit later", "detached:sit latest", "say:cleaned up");
        Said("claude", "ready");
        w.CloseWindow();
        Said("us", "ended");
        Said("us", "reap");
        Assert.Contains("this window is closing", Said("us", "failed"));
        Assert.Contains("this window is closing", Said("us", "failed", nth: 2));
        Said("us", "cleaned up");
        Until("we left by ourselves", () => !Alive("us"), 4.0 / Patience.Factor);   // Windows itself ends us after 5 s
        Gone("claude");
        foreach (var late in new[] { "late", "later", "latest" }) Assert.Empty(Lines(late + ".log"));
    }

    [Fact]
    public void A_closed_window_waits_for_a_slow_clean_up()
    {
        var w = Open("signals", "start:sit claude", "ended", "reap", "pause:2500", "say:cleaned up");
        Said("claude", "ready");
        w.CloseWindow();
        Said("us", "cleaned up");
    }

    [Fact]
    public void A_redirected_stream_is_left_alone()
    {
        // Our own output goes to a file, as in `sessionhopper … > file`; the screen is there through the error stream.
        var w = Open("out:file.txt", "signals", "modes", "look", "start:sit claude raw hide", "wait:end", "kill", "reap", "modes", "look", "say:over");
        Said("claude", "ready");
        Tell("end");
        Said("us", "over");
        Assert.Equal(Said("us", "modes"), Said("us", "modes", nth: 2));
        Assert.StartsWith("none", Said("us", "modes").Split('/')[1]);
        Assert.Equal(0, w.Program.Wait(Patience.Of(15)));
        Assert.Contains("claude wrote this", File.ReadAllText(Path.Combine(root, "file.txt")));
        Assert.DoesNotContain("\e", File.ReadAllText(Path.Combine(root, "file.txt")), StringComparison.Ordinal);
        Assert.Equal(Said("us", "look"), Said("us", "look", nth: 2));
    }

    [Fact]
    public void Without_a_console_ending_means_killing()
    {
        using var us = WindowsLaunch.Start(Self, ["process", root, "do", "us", "free", "start:sit claude", "wait:end", "terminate", "reap", "say:over"], Env(), null, CREATE_NO_WINDOW, default, []);
        Said("claude", "ready");
        Tell("end");
        Assert.Equal("137", Said("us", "reap"));
        Said("us", "over");
    }

    [Fact]
    public void Lines_and_hidden_text_from_the_keyboard()
    {
        var w = Open("peek", "say:ask", "line", "line", "say:secret", "hidden-line", "say:secret2", "hidden-line", "line", "say:over");
        Assert.Equal("null", Said("us", "peek"));
        Said("us", "ask");
        w.Send("12x\u007f\r");
        Assert.Equal("12", Said("us", "line"));
        w.Send("שלום\r");
        Assert.Equal("שלום", Said("us", "line", nth: 2));
        Said("us", "secret");
        w.Send("made-up\rvalue\r\r");
        Assert.Equal("made-upvalue", Said("us", "hidden-line"));
        Said("us", "secret2");
        w.Send("other\u0004");
        Assert.Equal("other", Said("us", "hidden-line", nth: 2));
        w.Send("\u001a\r");
        Assert.Equal("null", Said("us", "line", nth: 3));
        Said("us", "over");
        Assert.Equal(0, w.Program.Wait(Patience.Of(15)));
        // Between two letters the console may set a title or a colour.
        var shown = System.Text.RegularExpressions.Regex.Replace(w.Seen, @"\e\][^\a]*\a|\e\[[^a-zA-Z]*[a-zA-Z]", "");
        Assert.Contains("12", shown);
        Assert.DoesNotContain("made", shown);
        Assert.DoesNotContain("other", shown);
    }

    [Fact]
    public void Lines_from_a_pipe()
    {
        using var us = P.StartHidden(Self, ["process", root, "do", "us", "peek", "say:asked", "line", "peek", "line", "line", "peek"], Env(), null);
        Said("us", "asked");
        us.Input.Write(Encoding.UTF8.GetBytes("one\r\ntwo\nשלוש"));
        us.Input.Close();
        Assert.Equal(0, us.Wait(Patience.Span(20)));
        Assert.Equal(["peek null", "asked", "line one", "peek two", "line שלוש", "line null", "peek q"], Lines("us.log")[1..]);
    }
}

/// <summary>The same layer with the real <c>claude.exe</c>, the fake API and fake profiles.</summary>
[SupportedOSPlatform("windows")]
public sealed class RealClaudeTests
{
    /// <summary>Starts a session under a supervisor made of the engine's own calls. A second <c>claude</c> step resumes it on the other profile.</summary>
    private static PseudoConsole Open(TestFolder t, string prompt, params string[] steps)
    {
        var spec = Session.Real(t, prompt, "", t.Profile("two")) with { Session = Guid.NewGuid().ToString() };
        return new PseudoConsole(t, TestFolder.Self, ["process", t.Root, "do", "us", "spec:" + Path.GetFileName(spec.Save(t)), "signals", "modes", "claude", .. steps], t.Environ());
    }

    private static string[] Said(TestFolder t, string word)
    {
        if (!File.Exists(t["us.log"])) return [];
        using var reader = new StreamReader(new FileStream(t["us.log"], FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return [.. reader.ReadToEnd().Split('\n').Where(l => l == word || l.StartsWith(word + " ")).Select(l => l[word.Length..].Trim())];
    }

    private static bool Hook(TestFolder t, string what, int launch) => t.Read("bench-hooks.log", what).Any(o => (string?)o["launch"] == launch.ToString());

    private static NativeProcess Tool(TestFolder t, PseudoConsole w)
    {
        t.Until("the command", () => t.Read("tools.log", "start").Count > 0, console: w);
        return t.Hold(t.Read("tools.log", "start")[0]);
    }

    /// <summary>Claude Code with a command that runs, ended, and resumed on the second profile in the same terminal.</summary>
    private static void Move(string how, string kind, string code)
    {
        using var t = new TestFolder();
        var w = Open(t, $"[[{kind} {Session.LongTool("tool")}]] go", "wait:end", how, "reap", "modes", "claude", "wait:end2", "terminate", "reap", "modes", "say:over");
        var tool = Tool(t, w);
        if (kind == "background") t.Until("the end of the turn", () => Hook(t, "Stop", 1), console: w);
        var clock = Stopwatch.StartNew();
        File.WriteAllText(t["tell-end"], "");
        t.Until("the first exit code", () => Said(t, "reap").Length == 1, console: w);
        var ms = clock.ElapsedMilliseconds;
        Assert.Equal(code, Said(t, "reap")[0]);
        t.Until("the end of the command", () => tool.HasExited, 5, w);
        t.Until("the second start", () => Hook(t, "SessionStart", 2), console: w);
        Thread.Sleep(500);
        w.Type("go on");
        t.Until("the second turn", () => Hook(t, "Stop", 2), console: w);
        Assert.Contains("go on", t.Api.Turns[^1].Body);
        File.WriteAllText(t["tell-end2"], "");
        t.Until("the end", () => Said(t, "over").Length == 1, console: w);
        Assert.Equal("0", Said(t, "reap")[1]);
        var modes = Said(t, "modes");
        Assert.Equal([modes[0], modes[0], modes[0]], modes);
        TestFolder.Note($"{how} during a {kind} command: {ms} ms, code {code}, the command is gone, resumed, console as before: {modes[0]}");
    }

    [ClaudeFact] public void Ctrl_Break_while_a_command_runs() => Move("terminate", "bash", "0");
    [ClaudeFact] public void Ctrl_Break_with_a_background_command() => Move("terminate", "background", "0");
    [ClaudeFact] public void Hard_kill_while_a_command_runs() => Move("kill", "bash", "137");
    [ClaudeFact] public void Hard_kill_with_a_background_command() => Move("kill", "background", "137");

    [ClaudeFact]
    public void Closed_window()
    {
        using var t = new TestFolder();
        var w = Open(t, "go", "ended", "reap", "claude", "pause:1500", "say:cleaned up");
        t.Until("the turn", () => Hook(t, "Stop", 1), console: w);
        w.CloseWindow();
        t.Until("our own clean-up", () => Said(t, "cleaned up").Length == 1);
        Assert.Contains("this window is closing", Assert.Single(Said(t, "failed")));
        Assert.True(Hook(t, "SessionEnd", 1));
        TestFolder.Note($"closed window: claude ended with {Said(t, "reap")[0]}");
    }

    [ClaudeFact]
    public void Supervisor_killed()
    {
        using var t = new TestFolder();
        var w = Open(t, "go", "forever");
        t.Until("the turn", () => Hook(t, "Stop", 1), console: w);
        var claude = Said(t, "claude")[0].Split(' ');
        w.Program.Kill();
        t.Until("the end of claude", () => !Os.Processes.IsAlive(int.Parse(claude[0]), long.Parse(claude[1])), 5);
    }

    /// <summary><c>claude -p</c> as the engine's one-shot runs start it. Closing its input alone would not end it here.</summary>
    [ClaudeTheory]
    [InlineData("[[slow 90]] go")]
    [InlineData("tool")]
    public void Hidden_one_is_asked_to_end(string prompt)
    {
        using var t = new TestFolder();
        var tool = prompt == "tool";
        using var child = Os.Processes.StartHidden(TestFolder.Claude!, ["--settings", Session.Settings(t), "-p", tool ? $"[[bash {Session.LongTool("tool")}]] go" : prompt], t.Environ(), t.Work);
        foreach (var s in new[] { child.Output, child.Error }) new Thread(() => { try { s.CopyTo(Stream.Null); } catch (Exception e) when (e is IOException or ObjectDisposedException) { } }) { IsBackground = true }.Start();
        child.Input.Close();
        t.Until("the turn", () => tool ? t.Read("tools.log", "start").Count > 0 : t.Api.Turns.Count == 1);
        Thread.Sleep(500);
        var clock = Stopwatch.StartNew();
        child.Terminate();
        var sent = clock.ElapsedMilliseconds;
        var code = child.Wait(Patience.Span(10));
        TestFolder.Note($"claude -p, {(tool ? "a command runs" : "an answer comes")}: Ctrl-Break sent in {sent} ms, over after {clock.ElapsedMilliseconds} ms, code {code}, SessionEnd {(t.Read("bench-hooks.log", "SessionEnd").Count > 0 ? "ran" : "did not run")}");
        Assert.Equal(0, code);
    }
}

/// <summary>As <see cref="ClaudeFactAttribute"/>, with data.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class ClaudeTheoryAttribute : TheoryAttribute
{
    public ClaudeTheoryAttribute([CallerFilePath] string? file = null, [CallerLineNumber] int line = -1) : base(file, line)
    {
        if (!OperatingSystem.IsWindows()) Skip = "Windows only";
        else if (TestFolder.Claude == null) Skip = "no claude.exe on this computer";
    }
}

/// <summary>
/// The test program is also the programs its tests start. It runs before <c>Main</c>, inside the module's start: code of this file must not run on
/// another thread there, it would wait for this one. The engine is another module, so its threads are fine.
/// </summary>
[SupportedOSPlatform("windows")]
internal static unsafe class ProcessHelper
{
    [ModuleInitializer]
    internal static void Start()
    {
        if (!OperatingSystem.IsWindows()) return;
        // Before Main: a run that was only meant to send Ctrl-Break must never get as far as running tests.
        WindowsBreak.IfAsked();
        WindowsBreak.Answers = true;
        if (Environment.GetCommandLineArgs() is not [_, "process", var root, .. var args]) return;
        Environment.Exit(Run(root, args));
    }

    private static string log = "";
    private static string folder = "";

    private static void Say(string line)
    {
        using var file = new FileStream(log, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        file.Write(Encoding.UTF8.GetBytes(line + "\n"));
    }

    private static void Hello(string root, string who)
    {
        (folder, log) = (root, Path.Combine(root, who + ".log"));
        Say($"start {Environment.ProcessId} {Os.Processes.StartTime(Environment.ProcessId)}");
    }

    private static int Run(string root, string[] args)
    {
        switch (args[0])
        {
            case "show":
                using (var o = Console.OpenStandardOutput())
                    foreach (var text in new[] { Environment.CurrentDirectory, Environment.GetEnvironmentVariable("ASH_WORD") }.Concat(args[1..])) o.Write(Encoding.UTF8.GetBytes(text + "\0"));
                return 0;
            case "exit": return int.Parse(args[1]);
            case "read":
                using (var i = Console.OpenStandardInput()) while (i.ReadByte() >= 0) { }
                return 0;
            case "flood":
                using (var o = Console.OpenStandardOutput())
                using (var e = Console.OpenStandardError())
                    for (var left = int.Parse(args[1]); left > 0; left -= 50_000) { o.Write(new byte[50_000]); e.Write(new byte[50_000]); }
                return 0;
            case "sit": return Sit(root, args[1], args[2..]);
            default: return Do(root, args[1], args[2..]);
        }
    }

    private static string Modes()
    {
        static string One(int stream) => ConsoleState.Mode(GetStdHandle(stream)) is { } m ? m.ToString("x") : "none";
        return $"{One(STD_INPUT_HANDLE)}/{One(STD_OUTPUT_HANDLE)}/{One(STD_ERROR_HANDLE)} {GetConsoleCP()} {GetConsoleOutputCP()}";
    }

    [DllImport("kernel32")] private static extern int GetConsoleScreenBufferInfo(nint screen, short* info);
    [DllImport("kernel32")] private static extern int GetConsoleCursorInfo(nint screen, int* info);

    /// <summary>Colour, and whether the cursor shows.</summary>
    private static string Look()
    {
        var info = stackalloc short[11];
        var cursor = stackalloc int[2];
        var screen = GetStdHandle(STD_ERROR_HANDLE);
        return GetConsoleScreenBufferInfo(screen, info) != 0 && GetConsoleCursorInfo(screen, cursor) != 0 ? $"{info[4]:x} {cursor[1]}" : "none";
    }

    /// <summary>Plays Claude Code, or one of its tools: does what <paramref name="how"/> says and stays.</summary>
    private static int Sit(string root, string who, string[] how)
    {
        Hello(root, who);
        nint input = GetStdHandle(STD_INPUT_HANDLE), output = GetStdHandle(STD_OUTPUT_HANDLE);
        if (how.Contains("deaf")) Os.Processes.TakeSignals(new ManualResetEventSlim().Set);
        if (how.Contains("raw")) { SetConsoleMode(input, 0x208); using var o = Console.OpenStandardOutput(); o.Write("claude wrote this\n"u8); SetConsoleMode(output, 0xf); }
        if (how.Contains("screen")) ConsoleState.Write(output, "\e[?1049h\e[?1003h\e[?1006h\e[?1004h\e[?2004h\e[?25l\e[31m");
        if (how.Contains("page")) { SetConsoleCP(437); SetConsoleOutputCP(437); }
        SafeFileHandle? inner = null;
        if (how.Contains("node"))
        {
            const string script = "const r=require('child_process').spawnSync(process.argv[1],['-c','ls'],{encoding:'utf8'});console.log(r.status,r.stdout,r.stderr)";
            var start = new ProcessStartInfo("node.exe") { ArgumentList = { "-e", script, @"C:\Program Files\Git\bin\bash.exe" }, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = root };
            using var node = System.Diagnostics.Process.Start(start)!;
            Say("node " + (node.StandardOutput.ReadToEnd() + node.StandardError.ReadToEnd()).ReplaceLineEndings(" "));
        }
        foreach (var h in how)
        {
            if (h.Split('=') is not [var kind, var name]) continue;
            if (kind == "inner")
            {
                // As libuv does it.
                var names = name.Split(',');
                using var hands = File.OpenHandle(@"\\.\NUL", FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
                var n = hands.DangerousGetHandle();
                inner = WindowsLaunch.Job(JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | JOB_OBJECT_LIMIT_BREAKAWAY_OK | JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK);
                WindowsLaunch.Start(Environment.ProcessPath!, ["process", root, "sit", names[0], "leaves=" + names[1]], null, null, CREATE_NO_WINDOW, (n, n, n), [inner]);
                name = names[0];
            }
            else if (kind == "leaves")
            {
                try { WindowsLaunch.Start(Environment.ProcessPath!, ["process", root, "sit", name], null, null, CREATE_NO_WINDOW | CREATE_BREAKAWAY_FROM_JOB, default, []); }
                catch (HopperException e) { Say("cannot leave: " + e.Message); return 1; }
            }
            else if (kind == "detached") Os.Processes.StartDetached(Environment.ProcessPath!, ["process", root, "sit", name], HopperEnvironment.Current().Vars);
            // Without the engine: as any program starts another. One stays on this console, the other has its own.
            else System.Diagnostics.Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { ArgumentList = { "process", root, "sit", name }, UseShellExecute = false, CreateNoWindow = kind == "window" });
            for (var ready = Path.Combine(root, name + ".log"); !File.Exists(ready) || !Read(ready).Contains("ready");) Thread.Sleep(20);
        }
        // Its output may be redirected; the error stream shows the same screen.
        if (how.Contains("hide")) ConsoleState.Write(GetStdHandle(STD_ERROR_HANDLE), "\e[?25l\e[31m");
        Say("modes " + Modes());
        Say("look " + Look());
        Say("ready");
        if (how.Contains("leave")) return 0;
        if (how.Contains("crash")) { using var me = WindowsProcess.Open(Environment.ProcessId, PROCESS_TERMINATE); TerminateProcess(me!.Handle, 0xC0000005); }
        if (how.Contains("raw"))
        {
            byte b;
            while (ReadFile(input, &b, 1, out var n, 0) && n > 0) Say($"key {b}");
        }
        Thread.Sleep(Patience.Span(60));
        GC.KeepAlive(inner);
        return 0;
    }

    private static string Read(string path)
    {
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return reader.ReadToEnd();
    }

    /// <summary>Plays the supervisor: one step after the other.</summary>
    private static int Do(string root, string who, string[] steps)
    {
        Hello(root, who);
        var ended = new ManualResetEventSlim();
        ITerminalSignals? signals = null;
        ITerminalChild? child = null;
        Func<bool>? parent = null;
        var env = HopperEnvironment.Current().Vars;
        var hidden = new List<IHiddenChild>();
        Spec? spec = null;
        var launches = 0;
        foreach (var step in steps)
        {
            var (word, rest) = step.Split(':', 2) is [var a, var b] ? (a, b) : (step, "");
            var args = rest.Split(' ');
            try
            {
                switch (word)
                {
                    case "say": Say(rest); break;
                    case "signals": signals = Os.Processes.TakeSignals(ended.Set); break;
                    case "waiting": signals!.Waiting = true; break;
                    case "modes": Say("modes " + Modes()); break;
                    case "look": Say("look " + Look()); break;
                    case "print": ConsoleState.Write(GetStdHandle(STD_OUTPUT_HANDLE), rest + "\r\n"); break;
                    case "no-answer": WindowsBreak.Answers = false; break;
                    case "start" or "plain":
                        child = Os.Processes.StartInTerminal(Environment.ProcessPath!, ["process", root, .. args], env, word == "start");
                        if (signals != null) signals.Child = child;
                        break;
                    case "hidden": hidden.Add(Os.Processes.StartHidden(Environment.ProcessPath!, ["process", root, .. args], env, null)); break;
                    case "end-hidden": hidden[^1].Terminate(); Say("end-hidden " + hidden[^1].Wait(Patience.Span(10))); break;
                    case "detached": Os.Processes.StartDetached(Environment.ProcessPath!, ["process", root, .. args], env); break;
                    case "wait": while (!File.Exists(Path.Combine(root, "tell-" + rest))) Thread.Sleep(20); break;
                    case "terminate": child!.Terminate(); break;
                    case "still": Thread.Sleep(500); Say("still " + (child!.Reap(false) == null)); break;
                    case "kill": child!.Kill(); break;
                    case "reap": Say("reap " + child!.Reap(true)); if (signals != null) signals.Child = null; break;
                    case "ended": ended.Wait(); Say("ended"); break;
                    case "pause": Thread.Sleep(int.Parse(rest)); break;
                    case "parent": parent ??= Os.Processes.WatchParent(); Say("parent " + parent()); break;
                    case "which": Say("which " + (Os.Processes.Which(rest.Split('|')[0], rest.Split('|')[1]) ?? "none")); break;
                    case "peek": Say("peek " + (Os.Processes.Terminal.ReadLine(false) ?? "null")); break;
                    case "line": Say("line " + (Os.Processes.Terminal.ReadLine(true) ?? "null")); break;
                    case "hidden-line": Say("hidden-line " + Os.Processes.Terminal.ReadHidden()); break;
                    case "out": SetStdHandle(STD_OUTPUT_HANDLE, File.OpenHandle(Path.Combine(root, rest), FileMode.Create, FileAccess.Write, FileShare.ReadWrite).DangerousGetHandle()); break;
                    case "free": FreeConsole(); break;
                    case "exit": return int.Parse(rest);
                    case "claude": child = Os.Processes.StartInTerminal(spec!.Claude, [.. spec.Args, launches == 0 ? "--session-id" : "--resume", spec.Session!, .. launches == 0 ? new[] { spec.Prompt! } : []], spec.Environ(++launches), true); signals!.Child = child; Say($"claude {child.Pid} {child.StartTime}"); break;
                    case "spec": spec = Spec.Load(Path.Combine(root, rest)); break;
                    case "forever": Thread.Sleep(60_000); break;
                }
            }
            catch (HopperException e) { Say("failed " + e.Message); }
        }
        return 0;
    }
}
