using System.Diagnostics;
using System.Text.Json.Nodes;
using SessionHopper.Tests.Bench;

namespace SessionHopper.Tests;

/// <summary>
/// The VS Code panel without VS Code: the test is the extension, <see cref="PanelWrapper"/> stands in the middle, the real Claude Code speaks its
/// stream mode. The flags and the first request are those the extension sends (2.1.325).
/// </summary>
public class PanelTests
{
    private static readonly string[] flags =
    [
        "--output-format", "stream-json", "--verbose", "--input-format", "stream-json", "--permission-prompt-tool", "stdio",
        "--setting-sources=user,project,local", "--permission-mode", "default", "--include-partial-messages", "--replay-user-messages",
    ];

    private const string Initialize = """{"type":"control_request","request_id":"init-1","request":{"subtype":"initialize","hooks":{}}}""";
    private const string SetMode = """{"type":"control_request","request_id":"mode-1","request":{"subtype":"set_permission_mode","mode":"default"}}""";

    private static string User(string text) =>
        new JsonObject { ["type"] = "user", ["session_id"] = "", ["parent_tool_use_id"] = null, ["message"] = new JsonObject { ["role"] = "user", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) } }.ToJsonString();

    private sealed class Panel
    {
        private readonly TestFolder t;
        public PipedProcess Program { get; }

        public Panel(TestFolder t, string[] profiles, string[]? more = null, string[]? tokens = null)
        {
            this.t = t;
            var spec = new Spec { Claude = TestFolder.Claude!, Profiles = profiles, Args = [.. flags, "--settings", Session.Settings(t), .. more ?? []], Tokens = tokens ?? [] };
            Program = new PipedProcess(TestFolder.Self, ["bench", "panel", spec.Save(t)], t.Environ(), t.Work, t.Job);
            t.Owns(Program);
            Program.Send(Initialize);
            Until("the answer to initialize", () => Lines("control_response").Count == 1);
            Program.Send(SetMode);
        }

        public List<JsonObject> Lines(string type) => [.. Program.Output.Select(l => (JsonObject)JsonNode.Parse(l)!).Where(o => (string?)o["type"] == type)];
        public List<JsonObject> Log(string what) => t.Read("panel.log", what);

        public void Until(string what, Func<bool> done, double seconds = 25)
        {
            var clock = Stopwatch.StartNew();
            while (!done())
            {
                if (clock.Elapsed.TotalSeconds > Patience.Of(seconds))
                    Assert.Fail($"after {Patience.Of(seconds)} s still waiting for: {what}\n{t.Report()}\n--- panel\n{string.Join('\n', t.Read("panel.log").Select(o => Short(o.ToJsonString())))}\n--- output\n{string.Join('\n', Program.Output.TakeLast(15).Select(Short))}\n--- error\n{string.Join('\n', Program.Error.TakeLast(10).Select(Short))}");
                Thread.Sleep(40);
            }
        }

        private static string Short(string s) => s.Length > 400 ? s[..400] : s;

        /// <summary>One turn; its result.</summary>
        public JsonObject Turn(string text)
        {
            var before = Lines("result").Count;
            Program.Send(User(text));
            Until("the result of " + text, () => Lines("result").Count > before, 40);
            return Lines("result")[^1];
        }
    }

    /// <summary>Not a case the wrapper needs today: it moves between turns. It shows which end works while Claude Code is at work.</summary>
    private static void In_a_turn(string how, string prompt, bool ends)
    {
        using var t = new TestFolder();
        var p = new Panel(t, ["", t.Profile("two")]);
        p.Program.Send(User(prompt));
        p.Until("the turn", () => t.Api.Turns.Count >= 1 && (!prompt.Contains("sleep") || t.Read("tools.log", "start").Count == 1));
        if (prompt.Contains("background")) p.Until("the end of the turn", () => p.Lines("result").Count > 0);
        Thread.Sleep(500);
        var tool = t.Read("tools.log", "start").Select(t.Hold).FirstOrDefault();
        File.WriteAllText(t["ctl"], how);
        p.Until("the move", () => p.Log("moved").Count == 1);
        var end = p.Log("end")[0];
        Thread.Sleep(500);
        TestFolder.Note($"{how} during {prompt.Split(' ')[0]}: {((bool)end["inTime"]! ? "ended" : "did not end")} in {end["ms"]} ms, code {end["code"]}{(tool == null ? "" : tool.HasExited ? ", tool gone" : ", tool still runs")}");
        Assert.Equal(ends, (bool)end["inTime"]!);
    }

    [ClaudeFact] public void Closing_the_input_does_not_end_an_answer() => In_a_turn("stdin", "[[slow 40]] go", false);
    [ClaudeFact] public void Ctrl_Break_ends_an_answer() => In_a_turn("break", "[[slow 40]] go", true);
    [ClaudeFact] public void Ctrl_Break_ends_a_running_command() => In_a_turn("break", $"[[bash {Session.LongTool("tool")}]] go", true);
    [ClaudeFact] public void Closing_the_input_does_not_end_a_background_command() => In_a_turn("stdin", $"[[background {Session.LongTool("tool")}]] go", false);
    [ClaudeFact] public void Ctrl_Break_ends_a_background_command() => In_a_turn("break", $"[[background {Session.LongTool("tool")}]] go", true);

    private static void Between_turns(string how)
    {
        using var t = new TestFolder();
        var p = new Panel(t, ["", t.Profile("two")]);
        Assert.Equal("ANSWER-1", (string?)p.Turn("first")["result"]);
        var responses = p.Lines("control_response").Count;
        File.WriteAllText(t["ctl"], how);
        p.Until("the move", () => p.Log("moved").Count == 1);
        Assert.Equal("ANSWER-2", (string?)p.Turn("second")["result"]);
        var end = p.Log("end")[0];
        TestFolder.Note($"{how}: ended in {end["ms"]} ms, code {end["code"]}, in time {end["inTime"]}, SessionEnd {(t.Read("bench-hooks.log", "SessionEnd").Count > 0 ? "ran" : "did not run")}, output read to its end {end["drained"]}, wrapper got {p.Log("event").Count} events");
        Assert.True((bool)end["inTime"]!);
        // The same conversation, and the editor saw none of the replay.
        Assert.Contains("first", t.Api.Turns[^1].Body);
        Assert.Single(p.Lines("result").Select(r => (string?)r["session_id"]).Distinct());
        Assert.Equal(responses, p.Lines("control_response").Count);
    }

    [ClaudeFact] public void Moves_between_turns_by_closing_the_input() => Between_turns("stdin");
    [ClaudeFact] public void Moves_between_turns_by_a_hard_kill() => Between_turns("kill");
    [ClaudeFact] public void Moves_between_turns_by_Ctrl_Break_on_the_hidden_console() => Between_turns("break");

    [ClaudeFact]
    public void A_turn_that_hits_a_limit_runs_again_on_the_next_account()
    {
        using var t = new TestFolder();
        t.Api.PerToken["fake-oauth-one"] = "limit";
        var p = new Panel(t, ["", t.Profile("two")], tokens: ["fake-oauth-one", "fake-oauth-two"]);
        var result = p.Turn("LIMITED-WORK-55");
        TestFolder.Note($"limit: {(string?)p.Log("limit")[0]["line"]}; claude ended with code {p.Log("end")[0]["code"]} after {p.Log("end")[0]["ms"]} ms");
        Assert.Equal("ANSWER-1", (string?)result["result"]);
        Assert.False((bool)result["is_error"]!);
        // The editor saw one turn: one echo of its message, one result.
        Assert.Single(p.Lines("result"));
        TestFolder.Note($"the editor saw: {string.Join(' ', p.Program.Output.Select(l => (JsonObject)JsonNode.Parse(l)!).Where(o => (string?)o["type"] != "stream_event").Select(o => $"{o["type"]}{(o["subtype"] == null ? "" : "/" + o["subtype"])}"))}");
        TestFolder.Note($"the message is {t.Api.Turns[^1].Body.Split("LIMITED-WORK-55").Length - 1} times in the request that worked");
    }

    [ClaudeFact]
    public void Ends_when_the_editor_closes_the_input()
    {
        using var t = new TestFolder();
        var p = new Panel(t, [""]);
        p.Turn("first");
        var clock = Stopwatch.StartNew();
        p.Program.CloseInput();
        var code = p.Program.Process.Wait(Patience.Of(10));
        TestFolder.Note($"input closed when idle: ended after {clock.ElapsedMilliseconds} ms, code {code}, SessionEnd {(t.Read("bench-hooks.log", "SessionEnd").Count > 0 ? "ran" : "did not run")}");
        Assert.Equal(0, code);
    }

    [ClaudeFact]
    public void Large_output_on_both_streams()
    {
        using var t = new TestFolder();
        var p = new Panel(t, ["", t.Profile("two")], ["--debug-to-stderr"]);
        var clock = Stopwatch.StartNew();
        var result = p.Turn("[[big 3000]]");
        Assert.EndsWith("END-OF-BIG", (string?)result["result"]);
        TestFolder.Note($"{p.Program.Output.Sum(l => (long)l.Length) / 1024} KB output, {p.Program.Error.Sum(l => (long)l.Length) / 1024} KB error in {clock.ElapsedMilliseconds} ms");
        File.WriteAllText(t["ctl"], "stdin");
        p.Until("the move", () => p.Log("moved").Count == 1);
        Assert.Equal("ANSWER-2", (string?)p.Turn("second")["result"]);
    }

    [ClaudeFact]
    public void The_wrapper_is_killed_while_a_command_runs()
    {
        using var t = new TestFolder();
        var p = new Panel(t, [""]);
        p.Program.Send(User($"[[bash {Session.LongTool("tool")}]] go"));
        p.Until("the tool", () => t.Read("tools.log", "start").Count == 1);
        var (claude, tool) = (t.Hold(p.Log("launch")[^1]), t.Hold(t.Read("tools.log", "start")[0]));
        p.Program.Process.Kill();
        t.Until("the end of claude", () => claude.HasExited, 5);
        Thread.Sleep(1000);
        Assert.False(tool.HasExited);
    }
}
