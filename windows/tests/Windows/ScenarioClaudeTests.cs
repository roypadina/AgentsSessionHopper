using System.Diagnostics;
using System.Text.Json.Nodes;
using SessionHopper.Tests.Bench;

namespace SessionHopper.Tests;

/// <summary>What only the real Claude Code can show, with the fake API: the idle guard, odd folder names, and how long our hooks take.</summary>
public class ScenarioClaudeTests
{
    private static readonly string Real = TestFolder.Claude ?? "";
    private static string LastTurn(TestFolder t) => t.Api.Turns[^1].Body;

    [ClaudeFact]
    public void The_idle_guard_asks_and_an_answer_ends_it()
    {
        using var t = new TestFolder();
        Engine.Prepare(t);
        var e = new Engine(t, Real, ["the work"], ("SESSIONHOPPER_GUARD_IDLE", "5"), ("SESSIONHOPPER_GUARD_JITTER", "0"), ("SESSIONHOPPER_GUARD_SPACING", "0"), ("SESSIONHOPPER_GUARD_POLL", "0.2"));
        e.UntilHooks("Stop", 1);
        var clock = Stopwatch.StartNew();
        e.UntilHooks("Stop", 2);
        TestFolder.Note($"the guard's turn was over {clock.Elapsed.TotalSeconds:0.0} s after the first one (idle time 5 s)");
        Assert.Contains("[sessionhopper] guard (automatic)", LastTurn(t));
        Assert.Equal("wake", Assert.Single(e.Events("guard_nudge")).Detail);
        Assert.Equal((0, "guard: done (all of it), checks sent: 1"), e.Run("guard", "done", "all of it", "--session", e.Id));
        Thread.Sleep(9000);
        Assert.Equal(2, t.Api.Turns.Count);

        // A new request arms it again, also on the other profile, where the waiter began with the start of the session.
        e.Type("more work");
        e.UntilHooks("Stop", 3);
        e.Switch("two");
        e.UntilOn("two");
        e.UntilHooks("Stop", 4);
        Assert.Contains("[sessionhopper] guard (automatic)", LastTurn(t));
        Assert.Equal("two", e.Record!.Profile);
        Assert.Equal(["wake", "wake"], e.Events("guard_nudge").Select(n => n.Detail));
        Assert.Equal(0, e.Quit());
        Assert.Empty(e.Left());
        t.Until("the end of the waiters", () => t.Running().All(p => p.Name != "sessionhopper.exe"), 5);
    }

    /// <summary>The program and every folder have a space and characters that shells read in their own way; Claude Code itself runs our command.</summary>
    [ClaudeFact]
    public void Claude_in_folders_with_odd_names()
    {
        using var t = new TestFolder(ScenarioPlaceTests.Odd);
        ScenarioPlaceTests.OwnProgram(t);
        Engine.Prepare(t);
        // As an agent would do it, in the words our hook gives it.
        var e = new Engine(t, Real, ["[[bash \"$SESSIONHOPPER_BIN\" guard done one && sessionhopper guard status && sessionhopper switch two]] go"]);
        e.UntilOn("default");
        e.UntilHooks("Stop", 1);
        Assert.Contains("guard: done (one)", LastTurn(t));
        Assert.Contains("moves to two when this turn ends", LastTurn(t));
        e.UntilOn("two");
        // It was told to wind down, so it is asked to go on.
        e.UntilHooks("Stop", 2);
        Assert.Contains("Before it you were asked to wind down", LastTurn(t));
        e.Type("after the move");
        e.UntilHooks("Stop", 3);
        Assert.Contains("after the move", LastTurn(t));
        // The status line ran too, and its numbers are those of the fake API.
        e.Until("the usage", () => LimitStore.Read("two", e.Env.Paths)?.FiveHour?.UsedPercentage == 42);
        Assert.Equal(0, e.Quit());
        Assert.Empty(e.Left());
    }

    /// <summary>
    /// One hook, from the start of the program to its end, 50 times one after another: first as any program would start it, then as Claude Code wrote it
    /// down for each turn. Run it alone; ASH_PUBLISH of <c>pc-tests.sh</c> takes another build.
    /// </summary>
    [ClaudeFact]
    public void The_time_a_hook_takes()
    {
        using var t = new TestFolder();
        Engine.Prepare(t);
        var e = new Engine(t, Real, ["one"]);
        e.UntilOn("default");
        e.UntilHooks("Stop", 1);
        var vars = new Dictionary<string, string>(Engine.Settings(t, Real, []).Item2, StringComparer.OrdinalIgnoreCase) { ["SESSIONHOPPER_SESSION_ID"] = e.Id, ["SESSIONHOPPER_PROFILE"] = "default" };
        double Once(string name)
        {
            var clock = Stopwatch.StartNew();
            using var p = new PipedProcess(t.Program, ["hook"], vars, t.Work, t.Job);
            p.Send($$"""{"hook_event_name":"{{name}}","session_id":"{{e.Id}}"}""");
            p.CloseInput();
            Assert.Equal(0, p.Process.Wait(Patience.Of(20)));
            p.Drained();
            return clock.Elapsed.TotalMilliseconds;
        }
        void Say(string what, IEnumerable<double> times)
        {
            var all = times.Order().ToArray();
            TestFolder.Note($"{what}: median {all[all.Length / 2]:0} ms, slowest {all[^1]:0} ms, {all.Length} calls");
        }
        Say("first call", [Once("PostToolUse")]);
        var times = Enumerable.Range(0, 50).Select(_ => Once("PostToolUse")).ToArray();
        Say("one hook", times);
        for (var i = 2; i <= 6; i++)
        {
            e.Type("turn " + i);
            e.UntilHooks("Stop", i);
        }
        // Claude Code's own record of its Stop hooks. Ours is the one with "hook" as its only argument.
        var file = Directory.GetFiles(Path.Combine(t.DefaultProfile, "projects"), e.Id + ".jsonl", SearchOption.AllDirectories).Single();
        e.Until("the last summary", () => Journal.Read(file).Count(l => (string?)l["subtype"] == "stop_hook_summary") >= 6);
        var infos = Journal.Read(file).Where(l => (string?)l["subtype"] == "stop_hook_summary").SelectMany(l => l["hookInfos"]?.AsArray().OfType<JsonObject>() ?? []).ToList();
        TestFolder.Note("a record: " + infos.FirstOrDefault()?.ToJsonString());
        var ours = infos.Where(i => i["command"]?.ToString().Contains("sessionhopper", StringComparison.Ordinal) == true && i["durationMs"] != null).Select(i => (double)i["durationMs"]!).ToList();
        if (ours.Count > 0) Say("Stop hook as Claude Code measured it", ours);
        Assert.True(times.Order().ElementAt(25) < 1000);
        Assert.Equal(0, e.Quit());
    }
}

/// <summary>The VS Code panel: the test is the extension, our program stands where its setting puts it, in front of the real Claude Code.</summary>
public class ScenarioPanelTests
{
    private static readonly string[] flags =
    [
        "--output-format", "stream-json", "--verbose", "--input-format", "stream-json", "--permission-prompt-tool", "stdio",
        "--setting-sources=user,project,local", "--permission-mode", "default", "--include-partial-messages", "--replay-user-messages",
    ];

    private sealed class Panel
    {
        private readonly TestFolder t;
        private readonly Dictionary<string, string> vars;
        public HopperEnvironment Env { get; }
        public PipedProcess Program { get; }

        public Panel(TestFolder t, params string[] more)
        {
            this.t = t;
            (Env, vars) = Engine.Settings(t, TestFolder.Claude!, []);
            // A second panel of the same test finds the profiles there.
            if (!File.Exists(Env.Paths.Config)) Engine.Prepare(t, c => c.AutoMove = true);
            Program = new PipedProcess(t.Program, [TestFolder.Claude!, .. flags, .. more], vars, t.Work, t.Job);
            t.Owns(Program);
            Program.Send("""{"type":"control_request","request_id":"init-1","request":{"subtype":"initialize","hooks":{}}}""");
            Until("the answer to initialize", () => Lines("control_response").Count == 1);
            Program.Send("""{"type":"control_request","request_id":"mode-1","request":{"subtype":"set_permission_mode","mode":"default"}}""");
        }

        public List<JsonObject> Lines(string type) => [.. Program.Output.Select(l => (JsonObject)JsonNode.Parse(l)!).Where(o => (string?)o["type"] == type)];
        public string[] Results => [.. Lines("result").Select(r => (string?)r["result"] ?? "")];
        /// <summary>What Claude Code repeats when it takes a message up.</summary>
        public string[] Echoes => [.. Lines("user").Select(u => u["message"]!["content"]).Select(c => c is JsonArray a ? string.Concat(a.Select(b => b!["text"]?.ToString())) : c?.ToString() ?? "")];
        public List<HopperEvent> Events(string type) => [.. EventLog.Read(Env.Paths).Where(e => e.Type == type)];
        public SessionRecord? Record => Sessions.Live(Env.Paths).FirstOrDefault()?.Record;

        /// <summary>Named, as the extension does it: Claude Code reports on a message by its name.</summary>
        public void Ask(string text) => Program.Send(new JsonObject
        {
            ["type"] = "user", ["uuid"] = Guid.NewGuid().ToString(), ["session_id"] = "", ["parent_tool_use_id"] = null,
            ["message"] = new JsonObject { ["role"] = "user", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) },
        }.ToJsonString());

        public void Until(string what, Func<bool> done, double seconds = 30)
        {
            static string Short(string s) => s.Length > 300 ? s[..300] : s;
            var clock = Stopwatch.StartNew();
            while (!done())
            {
                if (clock.Elapsed.TotalSeconds > Patience.Of(seconds))
                    Assert.Fail($"after {Patience.Of(seconds)} s still waiting for: {what}\n{t.Report()}\n--- output\n{string.Join('\n', Program.Output.Where(l => !l.Contains("stream_event")).TakeLast(15).Select(Short))}\n--- error\n{string.Join('\n', Program.Error.TakeLast(10).Select(Short))}");
                Thread.Sleep(40);
            }
        }

        public (int Code, string Text) Run(params string[] args)
        {
            using var p = new PipedProcess(t.Program, args, vars, t.Work, t.Job);
            p.CloseInput();
            var code = p.Process.Wait(Patience.Of(30)) ?? throw new TimeoutException(string.Join(' ', args));
            p.Drained();
            return (code, string.Join('\n', p.Output.Concat(p.Error)));
        }

        /// <summary>As the extension ends it.</summary>
        public void Close()
        {
            var clock = Stopwatch.StartNew();
            Program.CloseInput();
            Assert.Equal(0, Program.Process.Wait(Patience.Of(6)));
            TestFolder.Note($"input closed: ended after {clock.ElapsedMilliseconds} ms");
            Assert.False(Directory.Exists(Env.Paths.SessionsDir) && Directory.EnumerateFiles(Env.Paths.SessionsDir).Any());
            t.Until("the end of all programs", () => t.Running().Length == 0, 5);
        }
    }

    [ClaudeFact]
    public void A_limit_runs_the_turn_again_on_the_next_profile()
    {
        using var t = new TestFolder();
        t.Api.PerToken[Engine.TokenOne] = "limit";
        var p = new Panel(t);
        p.Ask("LIMITED-WORK");
        p.Until("the result", () => p.Results.Length == 1);
        Assert.Equal(["ANSWER-1"], p.Results);
        Assert.Equal(["LIMITED-WORK"], p.Echoes);
        var move = Assert.Single(p.Events("switch"));
        Assert.Equal(("default", "two", "limit", "vscode"), (move.From, move.To, move.Trigger, move.Source));
        Assert.Equal("two", p.Record!.Profile);
        p.Ask("more");
        p.Until("the second result", () => p.Results.Length == 2);
        Assert.Contains("LIMITED-WORK", t.Api.Turns[^1].Body);
        Assert.Contains(p.Program.Error, l => l.Contains("moved this conversation from default to two (limit)"));
        p.Close();
    }

    [ClaudeFact]
    public void A_prompt_sent_during_a_turn_that_hits_a_limit_is_not_lost()
    {
        using var t = new TestFolder();
        t.Api.PerToken[Engine.TokenOne] = "limit";
        var p = new Panel(t);
        p.Ask("FIRST-ONE");
        p.Ask("SECOND-ONE");
        p.Until("both", () => t.Api.Turns.Count > 0 && t.Api.Turns[^1].Body is var b && b.Contains("FIRST-ONE") && b.Contains("SECOND-ONE") && p.Results.Length > 0 && !File.Exists(p.Env.Paths.Session(p.Record!.Session).Busy));
        Thread.Sleep(1000);
        TestFolder.Note($"results {string.Join(' ', p.Results)}; the editor saw {string.Join(' ', p.Echoes)}");
        Assert.Equal(["FIRST-ONE", "SECOND-ONE"], p.Echoes.Distinct());
        Assert.All(p.Lines("result"), r => Assert.False((bool)r["is_error"]!));
        Assert.Equal("two", p.Record!.Profile);
        p.Close();
    }

    /// <summary>The user's own hook refuses a message sent during a turn: Claude Code neither repeats it nor names it in a result.</summary>
    [ClaudeFact]
    public void A_prompt_that_a_hook_refused_is_not_sent_again()
    {
        using var t = new TestFolder();
        var log = t["asked.txt"];
        var hook = t["refuse.cmd"];
        File.WriteAllText(hook, $"@findstr REFUSE-THIS >> \"{log}\" && (echo no 1>&2 & exit /b 2)\r\n@exit /b 0\r\n");
        var p = new Panel(t);
        foreach (var file in new[] { Path.Combine(t.DefaultProfile, "settings.json"), Path.Combine(t.Home, ".claude-two", "settings.json") })
        {
            var settings = (JsonObject)JsonNode.Parse(File.ReadAllText(file))!;
            settings["hooks"]!["UserPromptSubmit"]!.AsArray().Add(new JsonObject { ["hooks"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = "cmd.exe", ["args"] = new JsonArray("/d", "/c", hook) }) });
            File.WriteAllText(file, settings.ToJsonString());
        }
        // It reads its settings again a moment after they changed.
        Thread.Sleep(3000);
        p.Ask("[[bash sleep 3]] FIRST-ONE");
        p.Until("the command", () => t.Api.Turns.Count == 1);
        Thread.Sleep(500);
        p.Ask("REFUSE-THIS");
        p.Until("the result", () => p.Results.Length == 1);
        Assert.Single(File.ReadAllLines(log));
        Assert.DoesNotContain("REFUSE-THIS", p.Echoes);
        Thread.Sleep(6000);
        Assert.Equal(0, p.Run("switch", "two", "--session", p.Record!.Session).Code);
        p.Until("the move", () => p.Record?.Profile == "two");
        p.Ask("AFTER-IT");
        p.Until("the next answer", () => p.Results.Length == 2);
        Assert.Single(File.ReadAllLines(log));
        p.Close();
    }

    [ClaudeFact]
    public void A_prompt_during_a_turn_and_moves_between_turns()
    {
        using var t = new TestFolder();
        var p = new Panel(t);
        p.Ask("[[slow 4]] FIRST-ONE");
        p.Until("the first turn", () => t.Api.Turns.Count == 1 && p.Record != null);
        var id = p.Record!.Session;
        Assert.Equal(0, p.Run("switch", "two", "--session", id).Code);
        p.Ask("SECOND-ONE");
        Thread.Sleep(2500);
        Assert.Empty(p.Events("switch"));
        p.Until("both answers and the move", () => p.Echoes.Contains("SECOND-ONE") && p.Record?.Profile == "two", 40);
        Assert.Contains("SECOND-ONE", t.Api.Turns[^1].Body);
        TestFolder.Note($"results {string.Join(' ', p.Results)}; turns {t.Api.Turns.Count}");
        var responses = p.Lines("control_response").Count;
        p.Ask("THIRD-ONE");
        p.Until("the third", () => t.Api.Turns[^1].Body.Contains("THIRD-ONE") && p.Results.Length > 0 && !File.Exists(p.Env.Paths.Session(id).Busy));
        Assert.Contains("FIRST-ONE", t.Api.Turns[^1].Body);
        Assert.Contains("SECOND-ONE", t.Api.Turns[^1].Body);

        // And back to the profile without a variable of its own.
        Assert.Equal(0, p.Run("switch", "default", "--now", "--session", id).Code);
        p.Until("the way back", () => p.Record?.Profile == "default");
        p.Ask("FOURTH-ONE");
        p.Until("the fourth", () => t.Api.Turns[^1].Body.Contains("FOURTH-ONE"));
        p.Until("its end", () => !File.Exists(p.Env.Paths.Session(id).Busy));
        Assert.Contains("THIRD-ONE", t.Api.Turns[^1].Body);
        Assert.Single(p.Lines("result").Select(r => (string?)r["session_id"]).Distinct());
        Assert.Equal(responses, p.Lines("control_response").Count);
        p.Close();
    }

    /// <summary>A window is loaded again in the middle of a turn: the new panel waits for the end of the old one. One on an open conversation says where it is.</summary>
    [ClaudeFact]
    public void A_panel_waits_for_one_that_ends_and_not_for_one_that_stays()
    {
        using var t = new TestFolder();
        var p = new Panel(t);
        p.Ask("one");
        p.Until("the record", () => p.Results.Length == 1 && p.Record != null);
        var id = p.Record!.Session;
        p.Ask("[[slow 40]] two");
        p.Until("the turn", () => t.Api.Turns.Count == 2);
        p.Program.CloseInput();
        var clock = Stopwatch.StartNew();
        var next = new Panel(t, "--resume", id);
        Assert.NotNull(p.Program.Process.Wait(0));
        TestFolder.Note($"a panel closed in a turn: the next one was up after {clock.ElapsedMilliseconds} ms");
        next.Until("its record", () => next.Record?.Session == id);

        clock.Restart();
        var (code, text) = next.Run([TestFolder.Claude!, .. flags, "--resume", id]);
        TestFolder.Note($"refused after {clock.ElapsedMilliseconds} ms: {text}");
        Assert.Equal(1, code);
        Assert.Contains($"folder {next.Env.Tilde(t.Work)}, profile default). Go on there, or end it there and open it here again.", text);
        Assert.InRange(clock.ElapsedMilliseconds, 0, 8000);
        next.Close();
    }

    /// <summary>The extension also asks the program for its version and the sign-in. That goes through as it is, with its exit code.</summary>
    [ClaudeFact]
    public void Other_calls_pass_through()
    {
        using var t = new TestFolder();
        var p = new Panel(t);
        var (code, text) = p.Run(TestFolder.Claude!, "--version");
        Assert.Equal(0, code);
        Assert.Matches(@"^\d+\.\d+\.\d+ \(Claude Code\)\z", text);
        Assert.Equal(1, p.Run(TestFolder.Claude!, "mcp", "get", "no-such-server").Code);
        p.Close();
    }
}
