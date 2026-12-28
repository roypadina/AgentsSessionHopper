using System.Diagnostics;
using SessionHopper.Tests.Bench;

namespace SessionHopper.Tests;

/// <summary>
/// Moves the user asks for: Q, T, H and X of the Mac's suite. T-02, T-04 and T-05 are in <see cref="SessionTests"/>, with the real Claude Code.
/// </summary>
public class ScenarioMoveTests
{
    [WindowsFact]
    public void Q01_a_confirmed_move_of_an_idle_session_goes_at_once()
    {
        using var s = new Stage(Stage.Idle + Stage.Second);
        var e = s.Start();
        s.Marked(e, "idle");
        var (code, text) = e.Run("switch", "two", "--session", e.Id);
        Assert.Equal(0, code);
        Assert.Equal($"Session {e.Id[..8]} moves to two when this turn ends and no background work is left.", text);
        var clock = Stopwatch.StartNew();
        s.Silent(e, 2, "two");
        TestFolder.Note($"from the end of the command to the second start: {clock.ElapsedMilliseconds} ms");
        s.Marked(e, "l2");
        var move = Assert.Single(e.Events("switch"));
        Assert.Equal(("default", "two", "confirm", "cli"), (move.From, move.To, move.Trigger, move.Source));
        Assert.Equal(["SessionStart", "UserPromptSubmit", "Stop", "SessionEnd"], s.Hooks(e, 1));
        Stage.Shown(e.Console, "moving to two (usage unknown), resuming the same conversation");
        s.End(e);
    }

    [WindowsFact]
    public void Q06_a_cancel_before_the_turn_ends_means_no_move()
    {
        using var s = new Stage(Stage.Mid + "wait-file queued\nemit PostToolUse\nmark notified\nwait-file finish\nstop\nmark ended\n" + Stage.Second);
        var e = s.Start();
        s.Marked(e, "mid");
        e.Switch("two");
        s.Write("queued");
        s.Marked(e, "notified");
        Assert.Contains("[sessionhopper] The user asked to continue this conversation on another of their Claude accounts.", Assert.Single(s.Said(e, 1, "PostToolUse")));
        Assert.Contains("warned", Stage.Files(e));
        var (code, text) = e.Run("switch", "--cancel", "--session", e.Id);
        Assert.Equal((0, $"Cancelled: session {e.Id[..8]} won't move to two at turn end."), (code, text));
        Assert.DoesNotContain("pending", Stage.Files(e));
        Assert.DoesNotContain("warned", Stage.Files(e));
        // Dismissed, until the engine sees that there is nothing to suggest at all and takes it away.
        Assert.NotEqual(false, FileIO.Decode<Suggestion>(e.Files.Suggest)?.Dismissed);
        s.Write("finish");
        s.Marked(e, "ended");
        Stage.Quiet();
        Assert.Equal(1, s.Launches(e));
        Assert.Equal("user", Assert.Single(e.Events("cancelled")).Detail);
        s.End(e);
    }

    [WindowsFact]
    public void T01_no_move_while_a_turn_has_just_started()
    {
        using var s = new Stage("launch 1\nboot\ntx user\ntx reply\nemit UserPromptSubmit\nmark busy1\nwait-file finish 20\nstop\n" + Stage.Second);
        var e = s.Start();
        s.Marked(e, "busy1");
        e.Switch("two");
        Stage.Quiet();
        Assert.Equal(1, s.Launches(e));
        Assert.Equal("turn", (string?)s.Status(e)["waitingOn"]);
        s.Write("finish");
        s.Launched(e, 2);
        Assert.Contains("Stop", s.Hooks(e, 1));
        Assert.Equal("two", s.Profile(e, 2));
        s.End(e);
    }

    [WindowsFact]
    public void H01_now_on_an_idle_session_resumes_silently()
    {
        using var s = new Stage(Stage.Idle + Stage.Second);
        var e = s.Start();
        s.Marked(e, "idle");
        var (code, text) = e.Run("switch", "two", "--now", "--session", e.Id);
        Assert.Equal((0, $"Moving session {e.Id[..8]} to two now; Claude Code restarts there within a second."), (code, text));
        s.Marked(e, "l2");
        s.Silent(e, 2, "two");
        s.End(e);
    }

    /// <summary>The Mac's known bug H-02 is kept: with nowhere to go the turn is cut and the session waits. Its work is asked for again when it goes on.</summary>
    [WindowsFact]
    public void H02_now_with_nowhere_to_go_parks_and_loses_nothing()
    {
        using var s = new Stage(Stage.Mid + "launch 2\nboot\nsubmit-owed\nmark l2");
        s.Limits("two", 99);
        s.Limits("default", 98, Stage.In(20));
        var e = s.Start(["--hold", "default"], ("SESSIONHOPPER_RESET_SLACK", "0"));
        s.Marked(e, "mid");
        e.Run("hold", "off", "--session", e.Id);
        e.Run("switch", "--now", "--session", e.Id);
        e.Until("the wait", () => File.Exists(e.Files.Waiting) || s.Launches(e) > 1);
        Stage.Shown(e.Console, "parked: no other profile has room");
        s.Marked(e, "l2");
        s.Resumed(e, 2, "default", Stage.Cut);
        s.End(e);
    }

    [WindowsFact]
    public void H08_now_wins_over_a_queued_move_to_another_profile()
    {
        using var s = new Stage(Stage.Mid + "launch 2\nboot\nsubmit-owed\nmark l2", more: ["spare"]);
        var e = s.Start();
        s.Marked(e, "mid");
        e.Switch("spare");
        Assert.Contains("pending", Stage.Files(e));
        e.Switch("two", "--now");
        s.Marked(e, "l2");
        s.Resumed(e, 2, "two", Stage.Cut);
        Stage.Quiet();
        Assert.Equal(2, s.Launches(e));
        s.End(e);
    }

    [WindowsFact]
    public void X01_the_last_of_two_switches_wins()
    {
        using var s = new Stage(Stage.Mid + "wait-file go\nstop\n" + Stage.Second, more: ["spare"]);
        var e = s.Start();
        s.Marked(e, "mid");
        e.Switch("two");
        e.Switch("spare");
        s.Write("go");
        s.Launched(e, 2);
        Stage.Quiet();
        Assert.Equal(2, s.Launches(e));
        Assert.Equal("spare", s.Profile(e, 2));
        Assert.Equal("spare", Assert.Single(e.Events("switch")).To);
        Assert.Equal(["replaced"], e.Events("cancelled").Select(c => c.Detail));
        s.End(e);
    }

    /// <summary>A session whose first launch takes a second to end, at the moment when it is told to.</summary>
    private static (Stage, Engine) InFlight()
    {
        var s = new Stage("launch 1\nboot\nprompt go\nstop\nslow-exit 1.5\nmark idle\n" + Stage.Second + "launch 3\nboot\nmark l3", more: ["spare"]);
        var e = s.Start();
        s.Marked(e, "idle");
        e.Switch("two");
        s.Marked(e, $"term-seen-{e.Id[..8]}-1");
        return (s, e);
    }

    [WindowsFact]
    public void X02_a_switch_during_a_move_is_not_dropped()
    {
        var (s, e) = InFlight();
        using var _ = s;
        e.Switch("spare");
        s.Marked(e, "l3");
        Assert.Equal("two", s.Profile(e, 2));
        s.Silent(e, 3, "spare");
        s.End(e);
    }

    [WindowsFact]
    public void X03_a_cancel_during_a_move_does_not_claim_success()
    {
        var (s, e) = InFlight();
        using var _ = s;
        var (_, text) = e.Run("switch", "--cancel", "--session", e.Id);
        s.Marked(e, "l2");
        Assert.Equal($"Session {e.Id[..8]} has no pending move.", text);
        s.End(e);
    }

    [WindowsFact]
    public void X04_many_hooks_at_once_with_a_queued_move()
    {
        using var s = new Stage(Stage.Mid + "wait-file go 30\nstop\n" + Stage.Second);
        var e = s.Start();
        s.Marked(e, "mid");
        e.Switch("two");
        var vars = new Dictionary<string, string>(Engine.Settings(s.T, TestFolder.FakeClaude, []).Item2, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in s.Vars(e, 1)) if (name.StartsWith("SESSIONHOPPER_", StringComparison.Ordinal)) vars[name] = value;
        var hooks = Enumerable.Range(0, 20).AsParallel().WithDegreeOfParallelism(20).Select(_ =>
        {
            using var p = new PipedProcess(s.T.Program, ["hook"], vars, s.T.Work, s.T.Job);
            p.Send($$"""{"hook_event_name":"PostToolUse","session_id":"{{e.Id}}"}""");
            p.CloseInput();
            var code = p.Process.Wait(Patience.Of(20));
            p.Drained();
            return (Code: code, Out: string.Concat(p.Output), Error: string.Concat(p.Error));
        }).ToArray();
        Assert.All(hooks, h => Assert.Equal((0, ""), (h.Code, h.Error)));
        Assert.Contains(hooks, h => h.Out.Contains("[sessionhopper] The user asked to continue"));
        TestFolder.Note($"{hooks.Count(h => h.Out != "")} of 20 hooks at once gave the notice");
        Assert.Contains("warned", Stage.Files(e));
        s.Write("go");
        s.Marked(e, "l2");
        s.End(e);
    }
}
