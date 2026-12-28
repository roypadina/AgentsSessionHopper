using System.Text.Json.Nodes;
using SessionHopper.Tests.Bench;

namespace SessionHopper.Tests;

/// <summary>What becomes of a command Claude Code runs, when Claude Code ends in one of the ways a session can end.</summary>
public class ToolTests
{
    private static (Session S, NativeProcess Tool) Start(TestFolder t, string kind)
    {
        var s = new Session(t, Session.Real(t, $"[[{kind} {Session.LongTool("tool")}]] go", "", t.Profile("two")));
        s.Until("the tool", () => s.Tool("tool") != null);
        if (kind == "background") s.UntilHook("Stop", 1);
        var tool = s.Tool("tool")!;
        TestFolder.Note($"{kind}: {tool["chain"]}");
        Assert.DoesNotContain((int)s.Super("supervisor")!["pid"]!, ((JsonArray)tool["console"]!).Select(p => (int)p!));
        return (s, t.Hold(tool));
    }

    private static string State(TestFolder t, NativeProcess tool) =>
        $"tool {(tool.HasExited ? "gone" : "still runs")}, events it got: {string.Join(' ', t.Read("tools.log", "event").Select(e => e["type"]))}; "
        + $"left: {string.Join(", ", t.Running().Select(p => p.Name))}";

    private static void Move(string kind, string how, bool toolStays = false)
    {
        using var t = new TestFolder();
        var (s, tool) = Start(t, kind);
        s.Order(how);
        s.UntilHook("SessionStart", 2);
        Assert.True((bool)s.Super("end", 1)!["inTime"]!);
        Thread.Sleep(1000);
        TestFolder.Note($"{how}: ended in {s.Super("end", 1)!["ms"]} ms, code {s.Super("ended", 1)!["code"]}; {State(t, tool)}");
        Assert.Equal(toolStays, !tool.HasExited);
        // Commands have a hidden console of their own: nobody is left who could write over the resumed session.
        Assert.Equal(1, (int)s.Super("end", 1)!["onConsole"]!);
        s.Console.Type("go on");
        s.UntilHook("Stop", 2);
        Assert.Contains("go on", t.Api.Turns[^1].Body);
    }

    [ClaudeFact] public void Ctrl_Break_while_a_command_runs() => Move("bash", "break");
    [ClaudeFact] public void Hard_kill_while_a_command_runs() => Move("bash", "kill", toolStays: true);
    [ClaudeFact] public void Ctrl_Break_with_a_background_command() => Move("background", "break");
    [ClaudeFact] public void Hard_kill_with_a_background_command() => Move("background", "kill", toolStays: true);

    /// <summary>What a graceful end does anyway: Claude Code ends its commands, also those in the background.</summary>
    [ClaudeFact] public void Hard_kill_of_the_whole_job_takes_the_commands_along() => Move("background", "killtree");

    [ClaudeFact] public void Supervisor_killed_while_a_command_runs() => SupervisorKilled("bash");
    [ClaudeFact] public void Supervisor_killed_with_a_background_command() => SupervisorKilled("background");

    private static void SupervisorKilled(string kind)
    {
        using var t = new TestFolder();
        var (s, tool) = Start(t, kind);
        var claude = t.Hold(s.Super("launch")!);
        s.Console.Program.Kill();
        // Nobody may stay behind who reads the same keyboard as the user's shell.
        s.Until("the end of claude", () => claude.HasExited, 5);
        Thread.Sleep(1000);
        TestFolder.Note($"supervisor killed: {State(t, tool)}");
        Assert.False(tool.HasExited);
    }
}
