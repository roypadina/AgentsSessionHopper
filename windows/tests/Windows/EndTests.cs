using System.Diagnostics;
using System.Text.Json.Nodes;
using SessionHopper.Tests.Bench;

namespace SessionHopper.Tests;

/// <summary>The window is closed, or Ctrl-C comes, in every state a session can be in.</summary>
public class CloseTests
{
    private static void Close(string prompt, Func<TestFolder, Session, bool> ready, double linger = 0)
    {
        using var t = new TestFolder();
        var s = new Session(t, Session.Real(t, prompt) with { Linger = linger });
        s.Until("the right moment", () => ready(t, s));
        Thread.Sleep(300);
        var claude = t.Hold(s.Super("launch")!);
        s.Console.CloseWindow();
        t.Until("the supervisor's end", () => s.Console.Program.HasExited, 20);
        var closed = s.Super("closed")!;
        Assert.True((bool)closed["childGone"]!);
        Assert.True(claude.HasExited);
        Assert.False(File.Exists(t["session-record"]));
        TestFolder.Note($"claude gone {closed["ms"]} ms after the close event, code {closed["code"]}, SessionEnd hook: {(s.Hook("SessionEnd", 1) != null ? "ran, reason " + s.Hook("SessionEnd", 1)!["reason"] : "did not run")}; "
            + $"left: {string.Join(", ", t.Running().Select(p => p.Name))}");
        if (linger > 0) TestFolder.Note($"Windows ended the supervisor after {t.Read("super.log", "still here")[^1]["ms"]} ms");
    }

    [ClaudeFact] public void Window_closed_when_idle() => Close("go", (_, s) => s.Hook("Stop", 1) != null);
    [ClaudeFact] public void Window_closed_during_an_answer() => Close("[[slow 60]] go", (t, _) => t.Api.Turns.Count == 1);
    [ClaudeFact] public void Window_closed_while_a_command_runs() => Close($"[[bash {Session.LongTool("tool")}]] go", (_, s) => s.Tool("tool") != null);
    [ClaudeFact] public void How_long_a_supervisor_may_take() => Close("go", (_, s) => s.Hook("Stop", 1) != null, linger: 15);
}

public class CtrlCTests
{
    private const string CtrlC = "\u0003";

    [ClaudeFact]
    public void Twice_in_a_session_ends_Claude_as_always()
    {
        using var t = new TestFolder();
        var s = new Session(t, Session.Real(t, "go"));
        s.UntilHook("Stop", 1);
        Thread.Sleep(500);
        s.Console.Send(CtrlC);
        Thread.Sleep(400);
        s.Console.Send(CtrlC);
        s.Until("the supervisor's end", () => s.Console.Program.HasExited, 10);
        Assert.Equal(0, s.Console.Program.ExitCode);
        // In raw mode Ctrl-C is a key: no event.
        Assert.Null(s.Super("event"));
    }

    private static (long Ms, Session S) Print(TestFolder t, Spec spec, double seconds, bool ends = true)
    {
        var s = new Session(t, spec with { Args = [.. spec.Args, "-p"], Prompt = "[[slow 90]] go" });
        s.Until("the turn", () => t.Api.Turns.Count == 1);
        Thread.Sleep(500);
        var clock = Stopwatch.StartNew();
        s.Console.Send(CtrlC);
        while (!s.Console.Program.HasExited && clock.Elapsed.TotalSeconds < seconds) Thread.Sleep(10);
        Assert.Equal(ends, s.Console.Program.HasExited);
        return (clock.ElapsedMilliseconds, s);
    }

    [ClaudeFact]
    public void One_shot_run_in_our_own_group_ends_by_itself()
    {
        using var t = new TestFolder();
        var (ms, s) = Print(t, Session.Real(t, null) with { Group = false }, 8);
        TestFolder.Note($"claude -p in the shared group: ended {ms} ms after Ctrl-C, code {s.Super("ended")!["code"]}, supervisor saw event {s.Super("event")?["type"]} at modes {s.Super("event")?["modes"]}, SessionEnd {(s.Hook("SessionEnd", 1) != null ? "ran" : "did not run")}");
    }

    [ClaudeFact]
    public void One_shot_run_in_its_own_group_needs_our_Ctrl_Break()
    {
        using var t = new TestFolder();
        var (ms, s) = Print(t, Session.Real(t, null), 8);
        Assert.Equal(0, (int)s.Super("event")!["type"]!);
        TestFolder.Note($"claude -p in its own group, Ctrl-C passed on as Ctrl-Break: ended after {ms} ms, code {s.Super("ended")!["code"]}, SessionEnd {(s.Hook("SessionEnd", 1) != null ? "ran" : "did not run")}");
    }

    /// <summary>Why the supervisor has to pass it on: Windows switches Ctrl-C off in a new process group.</summary>
    [ClaudeFact]
    public void One_shot_run_in_its_own_group_does_not_hear_Ctrl_C()
    {
        using var t = new TestFolder();
        Print(t, Session.Real(t, null) with { PassOn = false }, 4, ends: false);
    }

    [ClaudeFact]
    public void While_parked_it_ends_the_wait()
    {
        using var t = new TestFolder();
        var s = new Session(t, Session.Real(t, "go"));
        s.UntilHook("Stop", 1);
        s.Order("park");
        s.Until("the wait", () => s.Super("parked") != null);
        Thread.Sleep(300);
        s.Console.Send(CtrlC);
        s.Until("the supervisor's end", () => s.Console.Program.HasExited, 5);
        Assert.Equal(130, s.Console.Program.ExitCode);
    }
}
