using System.Text.Json.Nodes;
using SessionHopper.Tests.Bench;

namespace SessionHopper.Tests;

/// <summary>Ends the real Claude Code and resumes the conversation in the same console, on another profile.</summary>
public class MoveTests
{
    private const string Prompt = "first prompt with \"quotes\" and שלום and a back\\slash\\";

    /// <summary>Every text of a request, unescaped.</summary>
    private static string Texts(JsonNode? n) => n switch
    {
        JsonObject o => string.Join('\n', o.Select(p => Texts(p.Value))),
        JsonArray a => string.Join('\n', a.Select(Texts)),
        null => "",
        _ => n.ToString(),
    };

    /// <summary>A server that does not end when its input is closed: shows who cleans up.</summary>
    private static string Mcp(TestFolder t)
    {
        var path = t["mcp.json"];
        File.WriteAllText(path, new JsonObject
        {
            ["mcpServers"] = new JsonObject { ["bench"] = new JsonObject { ["command"] = TestFolder.Self, ["args"] = new JsonArray("bench", "mcp") } },
        }.ToJsonString());
        return path;
    }

    [ClaudeFact]
    public void Ctrl_Break_when_idle_and_resume_on_another_profile()
    {
        using var t = new TestFolder();
        var two = t.Profile("two");
        File.WriteAllText(Path.Combine(t.DefaultProfile, "CLAUDE.md"), "Rule: BASE-RULE-7391\n");
        File.WriteAllText(Path.Combine(two, "CLAUDE.md"), $"@{t.DefaultProfile.Replace('\\', '/')}/CLAUDE.md\n");
        var spec = Session.Real(t, Prompt, "", two);
        var s = new Session(t, spec with { Args = [.. spec.Args, "--mcp-config", Mcp(t)] });
        s.UntilHook("Stop", 1);
        s.Until("the MCP server", () => t.Read("tools.log", "mcp").Count == 1);
        s.Until("the status line", () => s.Console.Text.Contains("BENCH-STATUS-LINE"));
        var server = t.Hold(t.Read("tools.log", "mcp")[0]);

        s.Order("break");
        s.UntilHook("SessionStart", 2);
        var end = s.Super("end", 1)!;
        Assert.True((bool)end["inTime"]!);
        Assert.Equal(0, (int)s.Super("ended", 1)!["code"]!);
        Assert.NotNull(s.Hook("SessionEnd", 1));
        // Claude Code gives the console back itself.
        Assert.Equal((string?)s.Super("supervisor")!["modes"], (string?)s.Super("ended", 1)!["modesAfter"]);
        Assert.NotEqual((string?)s.Super("supervisor")!["modes"], (string?)end["modes"]);
        Assert.True(server.HasExited);
        TestFolder.Note($"ended in {end["ms"]} ms, console modes {end["modes"]} during, {s.Super("ended", 1)!["modesAfter"]} after, reason {s.Hook("SessionEnd", 1)!["reason"]}");

        s.Until("the prompt of the resumed session", () => s.Console.Text.Contains("ANSWER-1") && s.Console.Text.Contains("BENCH-STATUS-LINE"));
        Thread.Sleep(800);
        s.Console.Type("second prompt");
        s.UntilHook("Stop", 2);
        Assert.Equal("resume", (string?)s.Hook("SessionStart", 2)!["source"]);
        Assert.Equal((string?)s.Hook("Stop", 1)!["session"], (string?)s.Hook("Stop", 2)!["session"]);
        Assert.Contains("MOVED-LINE", s.Console.Seen);
        var turns = t.Api.Turns;
        Assert.Equal(2, turns.Count);
        foreach (var turn in turns)
        {
            var text = Texts(JsonNode.Parse(turn.Body));
            Assert.Contains(Prompt, text);
            Assert.Contains("BASE-RULE-7391", text);
        }
        Assert.Contains("ANSWER-1", Texts(JsonNode.Parse(turns[1].Body)));
    }

    [ClaudeFact]
    public void Ctrl_Break_during_an_answer() => DuringAnAnswer("break");

    [ClaudeFact]
    public void Hard_kill_during_an_answer() => DuringAnAnswer("kill");

    private static void DuringAnAnswer(string how)
    {
        using var t = new TestFolder();
        var s = new Session(t, Session.Real(t, "[[slow 60]] go", "", t.Profile("two")));
        s.Until("the start of the answer", () => t.Api.Turns.Count == 1);
        Thread.Sleep(500);
        s.Order(how);
        s.UntilHook("SessionStart", 2);
        Assert.True((bool)s.Super("end", 1)!["inTime"]!);
        Assert.Equal(how == "break", s.Hook("SessionEnd", 1) != null);
        Assert.Null(s.Hook("Stop", 1));
        TestFolder.Note($"{how}: ended in {s.Super("end", 1)!["ms"]} ms, code {s.Super("ended", 1)!["code"]}, modes after {s.Super("ended", 1)!["modesAfter"]}");
        Thread.Sleep(1200);
        s.Console.Type("go on");
        s.UntilHook("Stop", 2);
        Assert.Contains("[[slow 60]] go", t.Api.Turns[^1].Body);
    }

    [ClaudeFact]
    public void Hard_kill_leaves_the_console_in_raw_mode()
    {
        using var t = new TestFolder();
        var s = new Session(t, Session.Real(t, "go", "", t.Profile("two")));
        s.UntilHook("Stop", 1);
        s.Order("kill");
        s.UntilHook("SessionStart", 2);
        var start = (string?)s.Super("supervisor")!["modes"];
        Assert.NotEqual(start, (string?)s.Super("ended", 1)!["modesAfter"]);
        Assert.Equal(start, (string?)s.Super("restored")!["modes"]);
        TestFolder.Note($"ended in {s.Super("end", 1)!["ms"]} ms, modes left {s.Super("ended", 1)!["modesAfter"]}");
        Thread.Sleep(1200);
        s.Console.Type("second prompt");
        s.UntilHook("Stop", 2);
    }

    [ClaudeFact]
    public void Two_sessions_at_once_do_not_touch_each_other()
    {
        using var t = new TestFolder();
        using var u = new TestFolder();
        var a = new Session(t, Session.Real(t, "go", "", t.Profile("two")));
        var b = new Session(u, Session.Real(u, "[[slow 6]] go", "", u.Profile("two")));
        a.UntilHook("Stop", 1);
        a.Order("break");
        a.UntilHook("SessionStart", 2);
        b.UntilHook("Stop", 1);
        Assert.Null(b.Super("event"));
        Assert.Null(b.Super("end"));
    }

    [ClaudeFact]
    public void The_default_profile_needs_no_variable()
    {
        using var t = new TestFolder();
        var s = new Session(t, Session.Real(t, "go", ""));
        s.UntilHook("Stop", 1);
        var session = (string)s.Super("supervisor")!["session"]!;
        s.Until("the transcript", () => Directory.GetFiles(Path.Combine(t.DefaultProfile, "projects"), session + ".jsonl", SearchOption.AllDirectories).Length == 1);
        var file = Directory.GetFiles(Path.Combine(t.DefaultProfile, "projects"), session + ".jsonl", SearchOption.AllDirectories)[0];
        Assert.Equal(file, (string?)s.Hook("Stop", 1)!["input"]!["transcript_path"], ignoreCase: true);
        Assert.Equal(string.Concat(t.Work.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')), Path.GetFileName(Path.GetDirectoryName(file)));
        Assert.DoesNotContain("\r\n", File.ReadAllText(file));
        s.Order("break");
        s.UntilHook("SessionStart", 2);
        Assert.Equal("resume", (string?)s.Hook("SessionStart", 2)!["source"]);
    }

    private static Session Waiting(TestFolder t) =>
        new(t, Session.Real(t, "go", "", t.Profile("two")) with { Args = ["--settings", Session.Settings(t, waiter: true), "--mcp-config", Mcp(t)] });

    /// <summary>The idle guard: a background hook that ends with code 2 starts a turn. And what becomes of it when Claude Code ends.</summary>
    [ClaudeFact]
    public void A_waiting_hook_wakes_the_session_and_ends_with_it()
    {
        using var t = new TestFolder();
        var s = Waiting(t);
        s.UntilHook("Stop", 1);
        s.Until("the waiter", () => s.Tool("waiter") != null);
        File.WriteAllText(t["wake"], "");
        s.Until("a turn started by the waiter", () => t.Api.Turns.Count == 2);
        Assert.Contains("WOKEN-BY-THE-WAITER", t.Api.Turns[1].Body);
        s.Until("the next waiter", () => t.Read("tools.log", "start").Count == 2);
        var waiter = t.Hold(s.Tool("waiter")!);
        TestFolder.Note($"the waiter shares the console with {((JsonArray)s.Tool("waiter")!["console"]!).Count - 1} others");
        s.Order("break");
        s.UntilHook("SessionStart", 2);
        Thread.Sleep(500);
        Assert.True(waiter.HasExited);
        Assert.Empty(t.Read("tools.log", "event"));
    }

    [ClaudeFact] public void Hooks_and_servers_after_a_hard_kill() => Orphans(s => s.Order("kill"));
    [ClaudeFact] public void Hooks_and_servers_after_the_supervisor_was_killed() => Orphans(s => s.Console.Program.Kill());

    private static void Orphans(Action<Session> end)
    {
        using var t = new TestFolder();
        var s = Waiting(t);
        s.Until("the waiter and the server", () => s.Tool("waiter") != null && t.Read("tools.log", "mcp").Count == 1);
        var claude = t.Hold(s.Super("launch", 1)!);
        var waiter = t.Hold(s.Tool("waiter")!);
        var server = t.Hold(t.Read("tools.log", "mcp")[0]);
        end(s);
        s.Until("the end of claude", () => claude.HasExited, 5);
        Thread.Sleep(1000);
        Assert.True(waiter.HasExited);
        Assert.True(server.HasExited);
    }
}
