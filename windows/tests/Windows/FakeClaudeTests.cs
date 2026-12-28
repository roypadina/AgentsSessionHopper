using System.Text.Json.Nodes;
using SessionHopper.Tests.Bench;

namespace SessionHopper.Tests;

/// <summary>
/// The fake Claude Code has to behave as the real one does in <see cref="MoveTests"/> and <see cref="CloseTests"/>: the tests of the engine
/// believe it.
/// </summary>
public class FakeClaudeTests
{
    private static Session Start(TestFolder t, string scenario, bool waiter = false)
    {
        File.WriteAllText(t["scenario"], scenario);
        var e = t.Environ();
        e["FAKE_CLAUDE_DIR"] = t.Root;
        return new Session(t, new Spec { Claude = TestFolder.FakeClaude, Profiles = ["", t.Profile("two")], Args = ["--settings", Session.Settings(t, waiter)], Prompt = "a \"first\" prompt\\" }, e);
    }

    private static string[] Lines(TestFolder t, string file) => File.Exists(t[file]) ? File.ReadAllLines(t[file]) : [];

    [WindowsFact]
    public void Ends_on_Ctrl_Break_and_resumes()
    {
        using var t = new TestFolder();
        var s = Start(t, "boot\nprompt שלום\nusage 96\nstop\nmark ready\nprint turn over");
        s.Until("the first turn", () => File.Exists(t["ready"]) && s.Console.Text.Contains("turn over"));
        s.Order("break");
        s.Until("the second turn", () => s.Hook("Stop", 2) != null);
        Assert.Equal(0, (int)s.Super("ended", 1)!["code"]!);
        Assert.Equal("208", ((string)s.Super("end", 1)!["modes"]!).Split('/')[0]);
        Assert.Equal((string?)s.Super("supervisor")!["modes"], (string?)s.Super("ended", 1)!["modesAfter"]);
        // The settings' own commands ran, without a shell, and got what the real ones get.
        Assert.Equal("other", (string?)s.Hook("SessionEnd", 1)!["reason"]);
        Assert.Equal("resume", (string?)s.Hook("SessionStart", 2)!["source"]);
        Assert.Equal("שלום", (string?)s.Hook("UserPromptSubmit", 1)!["input"]!["prompt"]);
        Assert.Contains("BENCH-STATUS-LINE", Lines(t, "statusline-out"));
        Assert.Equal(96, (double)t.Read("status.log")[0]["input"]!["rate_limits"]!["five_hour"]!["used_percentage"]!);
        // The launches, as the engine's tests read them.
        var session = (string)s.Super("supervisor")!["session"]!;
        var launches = Lines(t, "launches");
        Assert.StartsWith("<unset> ", launches[0]);
        Assert.StartsWith(Path.Combine(t.Home, ".claude-two") + " ", launches[1]);
        Assert.Equal("a \"first\" prompt\\", File.ReadAllText(t[$"argv-{session[..8]}-1"]).TrimEnd('\0').Split('\0')[^1]);
        Assert.Equal(4, File.ReadAllLines((string)s.Hook("Stop", 2)!["input"]!["transcript_path"]!).Length);
        Assert.Equal((string?)s.Hook("Stop", 1)!["input"]!["transcript_path"]!.ToString().Split("projects")[^1], s.Hook("Stop", 2)!["input"]!["transcript_path"]!.ToString().Split("projects")[^1]);
    }

    [WindowsFact]
    public void A_hard_kill_leaves_raw_mode_and_whatever_shares_the_console()
    {
        using var t = new TestFolder();
        var s = Start(t, "launch 1\nboot\nchild 60\nmark ready\nlaunch 2\nboot");
        s.Until("the first launch", () => File.Exists(t["ready"]));
        var child = t.Hold(new JsonObject { ["pid"] = int.Parse(Lines(t, "children")[0]) });
        s.Order("kill");
        s.UntilHook("SessionStart", 2);
        Assert.Null(s.Hook("SessionEnd", 1));
        Assert.NotEqual((string?)s.Super("supervisor")!["modes"], (string?)s.Super("ended", 1)!["modesAfter"]);
        Assert.Equal(2, (int)s.Super("end", 1)!["onConsole"]!);
        Assert.False(child.HasExited);
    }

    [WindowsFact]
    public void Can_refuse_to_end()
    {
        using var t = new TestFolder();
        var s = Start(t, "launch 1\nboot\nignore-end\nmark ready\nlaunch 2\nboot");
        s.Until("the first launch", () => File.Exists(t["ready"]));
        s.Order("break");
        s.UntilHook("SessionStart", 2);
        Assert.False((bool)s.Super("end", 1)!["inTime"]!);
        Assert.NotEmpty(Directory.GetFiles(t.Root, "end-ignored-*"));
    }

    [WindowsFact]
    public void Ends_when_the_window_closes_and_on_two_Ctrl_C()
    {
        using var t = new TestFolder();
        var s = Start(t, "boot\nmark ready");
        s.Until("the launch", () => File.Exists(t["ready"]));
        s.Console.CloseWindow();
        t.Until("the supervisor's end", () => s.Console.Program.HasExited, 10);
        Assert.True((bool)s.Super("closed")!["childGone"]!);
        Assert.NotNull(s.Hook("SessionEnd", 1));

        using var u = new TestFolder();
        var k = Start(u, "boot\nmark ready");
        k.Until("the launch", () => File.Exists(u["ready"]));
        k.Console.Send("\u0003");
        Thread.Sleep(200);
        k.Console.Send("\u0003");
        k.Until("the supervisor's end", () => k.Console.Program.HasExited, 10);
        Assert.Equal(0, k.Console.Program.ExitCode);
        Assert.Null(k.Super("event"));
    }

    [WindowsFact]
    public void A_waiting_hook_starts_a_turn_and_ends_with_it()
    {
        using var t = new TestFolder();
        var s = Start(t, "boot\nprompt go\nstop", waiter: true);
        s.Until("the waiter", () => s.Tool("waiter") != null);
        File.WriteAllText(t["wake"], "");
        s.Until("the turn it starts", () => File.Exists(t["wake-turn-1"]) && t.Read("tools.log", "start").Count == 2);
        Assert.Contains("WOKEN-BY-THE-WAITER", File.ReadAllText(t["wake-1.txt"]));
        Assert.Contains("WOKEN-BY-THE-WAITER", (string?)s.Hook("UserPromptSubmit", 1)!["input"]!["prompt"]);
        var waiter = t.Hold(s.Tool("waiter")!);
        s.Order("park");
        s.Until("the wait", () => s.Super("parked") != null);
        Assert.True(waiter.HasExited);
    }
}
