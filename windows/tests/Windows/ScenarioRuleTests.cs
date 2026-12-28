using SessionHopper.Tests.Bench;

namespace SessionHopper.Tests;

/// <summary>Hold, limit stops, failed starts, background jobs and Esc: O, L, F, J, E and M of the Mac's suite. F-01 is in <see cref="SessionTests"/>.</summary>
public class ScenarioHoldTests
{
    [WindowsFact]
    public void O01_held_is_a_suggestion_only_and_hold_off_queues_the_move()
    {
        using var s = new Stage(Stage.Idle + "wait-file held\nusage 90\nmark u90\n" + Stage.Second, c => c.AutoMove = true);
        var e = s.Start();
        s.Marked(e, "idle");
        Assert.Equal((0, "Held: this session stays on its profile; no park, no automatic move. Past 100% Claude Code may bill extra usage if your plan allows it."),
            e.Run("hold", "on", "--session", e.Id));
        s.Write("held");
        s.Marked(e, "u90");
        e.Until("the suggestion", () => File.Exists(e.Files.Suggest));
        Stage.Quiet();
        Assert.DoesNotContain("pending", Stage.Files(e));
        Assert.Empty(e.Events("queued"));
        Assert.Equal((0, "Hold removed."), e.Run("hold", "off", "--session", e.Id));
        s.Marked(e, "l2");
        Assert.Equal("auto", Assert.Single(e.Events("queued")).Trigger);
        Assert.Equal("auto", Assert.Single(e.Events("switch")).Trigger);
        Assert.Equal("two", s.Profile(e, 2));
        s.End(e);
    }

    [WindowsFact]
    public void O02_held_and_a_move_of_the_user_goes_and_stays_held()
    {
        using var s = new Stage(Stage.Idle + "launch 2\nboot\nusage 90\nmark u90-2", c => c.AutoMove = true);
        var e = s.Start(null, ("SESSIONHOPPER_USER_TARGET_GRACE", "0"));
        s.Marked(e, "idle");
        e.Run("hold", "on", "--session", e.Id);
        e.Switch("two");
        s.Marked(e, "u90-2");
        Stage.Quiet();
        Assert.Equal(2, s.Launches(e));
        Assert.Contains("hold", Stage.Files(e));
        Assert.DoesNotContain("pending", Stage.Files(e));
        s.End(e);
    }

    /// <summary>The guard with a Claude Code that cannot be woken: it asks by a restart on the same profile, once. The other way is in <see cref="ScenarioClaudeTests"/>.</summary>
    [WindowsFact]
    public void The_idle_guard_asks_an_older_claude_by_a_restart()
    {
        using var s = new Stage(Stage.Idle + "launch 2\nboot\nsubmit-owed\nstop\nmark l2");
        s.Write("claude-version", "2.0.0 (Claude Code)");
        var e = s.Start(null, ("SESSIONHOPPER_GUARD_IDLE", "2"), ("SESSIONHOPPER_GUARD_JITTER", "0"), ("SESSIONHOPPER_GUARD_SPACING", "0"));
        s.Marked(e, "l2");
        s.Resumed(e, 2, "default", "[sessionhopper] guard (automatic)");
        Assert.Equal("relaunch", Assert.Single(e.Events("guard_nudge")).Detail);
        Stage.Shown(e.Console, "idle guard: Claude Code is older than");
        Assert.Equal(0, e.Run("guard", "done", "--session", e.Id).Code);
        Stage.Quiet(4);
        Assert.Equal(2, s.Launches(e));
        s.End(e);
    }

    private const string BusyThenUsage = Stage.Mid + "wait-file usage-go 20\nusage 90\nmark usaged\nwait-file finish 20\nstop\nmark ended\n" + Stage.Second;

    [WindowsFact]
    public void Q14_hold_drops_a_move_of_the_engine()
    {
        using var s = new Stage(BusyThenUsage, c => c.AutoMove = true);
        var e = s.Start();
        s.Marked(e, "mid");
        s.Write("usage-go");
        e.Until("the engine's move", () => File.Exists(e.Files.Pending));
        Assert.Equal(0, e.Run("hold", "on", "--session", e.Id).Code);
        Assert.DoesNotContain("pending", Stage.Files(e));
        s.Write("finish");
        s.Marked(e, "ended");
        Stage.Quiet();
        Assert.Equal(1, s.Launches(e));
        s.End(e);
    }

    [WindowsFact]
    public void Q14_hold_keeps_a_move_of_the_user()
    {
        using var s = new Stage(BusyThenUsage, c => c.AutoMove = true);
        var e = s.Start();
        s.Marked(e, "mid");
        e.Switch("two");
        Assert.Equal(0, e.Run("hold", "on", "--session", e.Id).Code);
        Assert.Contains("pending", Stage.Files(e));
        s.Write("usage-go");
        s.Write("finish");
        s.Marked(e, "l2");
        Assert.Equal("two", s.Profile(e, 2));
        s.End(e);
    }
}

public class ScenarioLimitTests
{
    /// <summary>No marks: several sessions play it at once. Two has 98% and may use extra usage; default stops on a limit that its usage number does not explain.</summary>
    private static Stage PingPong()
    {
        var turns = string.Concat(new[] { 1, 3, 5 }.Select(n => $"launch {n}\nboot\nprompt go\nusage 17\nfail rate_limit\n"));
        var s = new Stage(turns + "launch 2\nboot\nusage 98\nsubmit-owed\nlaunch 4\nboot\nusage 98", c =>
        {
            c.AutoMove = c.MoveNowAtHard = true;
            c.Profile("two")!.ExtraUsage = true;
        });
        s.Limits("two", 98);
        return s;
    }

    [WindowsFact]
    public void L01_no_ping_pong_after_a_limit_stop()
    {
        using var s = PingPong();
        var e = s.Start();
        s.Resumed(e, 2, "two", Stage.Limit);
        Stage.Quiet(3);
        Assert.Equal(2, s.Launches(e));
        Assert.Equal(["two"], e.Events("switch").Select(x => x.To));
        Assert.Single(e.Events("limit"));
        Assert.True(e.Events("extra").Count <= 1);
        s.End(e);
    }

    [WindowsFact]
    public void M04_every_session_leaves_once_at_a_limit_and_none_comes_back()
    {
        using var s = PingPong();
        var all = Enumerable.Range(0, 3).Select(_ => s.Start()).ToList();
        foreach (var e in all) s.Resumed(e, 2, "two", Stage.Limit);
        Stage.Quiet(3);
        Assert.All(all, e => Assert.Equal(2, s.Launches(e)));
        Assert.Equal(["two", "two", "two"], all[0].Events("switch").Select(x => x.To));
        all.ForEach(e => s.End(e));
    }

    /// <summary>
    /// The Mac's known bug L-07 is kept: without automatic moves nothing goes on by itself, and nothing is lost either. (When the engine sees the
    /// 100% before the stop, it has parked the session already, and that one does go on.)
    /// </summary>
    [WindowsFact]
    public void L07_a_limit_stop_without_automatic_moves_asks_and_waits()
    {
        using var s = new Stage($"launch 1\nboot\nprompt go\nfail rate_limit\nwait-gone ~limited\nusage 100 {Stage.In(12)}\nmark failed\nlaunch 2\nboot\nsubmit-owed\nmark l2");
        var e = s.Start(["--only", "default"], ("SESSIONHOPPER_RESET_SLACK", "0"));
        s.Marked(e, "failed");
        e.Until("the question", () => File.Exists(e.Files.Suggest));
        Assert.Equal("limit", FileIO.Decode<Suggestion>(e.Files.Suggest)!.Reason);
        Stage.Quiet(12);
        Assert.Equal(1, s.Launches(e));
        Assert.Contains("suggest", Stage.Files(e));
        e.Switch("two");
        s.Marked(e, "l2");
        s.Resumed(e, 2, "two", Stage.Limit);
        s.End(e);
    }

    [WindowsFact]
    public void L15_a_limit_stop_with_nowhere_to_go_asks_once()
    {
        using var s = new Stage("launch 1\nboot\nprompt go\nusage 50\nfail rate_limit\nmark failed", c => { c.AutoMove = true; c.Profile("two")!.ExtraUsage = false; });
        s.Limits("two", 99);
        var e = s.Start();
        s.Marked(e, "failed");
        Stage.Quiet(3);
        Assert.Equal(1, s.Launches(e));
        Assert.Single(e.Events("limit"));
        Assert.Single(e.Events("suggest"));
        s.End(e);
    }

    [WindowsFact]
    public void H05_parked_in_a_turn_it_goes_on_after_the_reset_with_the_cut_work()
    {
        using var s = new Stage($"{Stage.Mid}usage 98 {Stage.In(12)}\nlaunch 2\nboot\nsubmit-owed\nmark l2", c => c.MoveNowAtHard = true);
        var e = s.Start(["--only", "default"], ("SESSIONHOPPER_RESET_SLACK", "0"));
        s.Marked(e, "mid");
        Stage.Shown(e.Console, "waiting for a reset: continues on default");
        s.Marked(e, "l2");
        Assert.Single(e.Events("park"));
        s.Resumed(e, 2, "default", Stage.Cut);
        Stage.Shown(e.Console, "default has room again, resuming");
        s.End(e);
    }

    [WindowsFact]
    public void L17_parked_after_a_limit_stop_it_still_waits_for_the_reset()
    {
        using var s = new Stage($"launch 1\nboot\nprompt go\nusage 100 {Stage.In(12)}\nfail rate_limit\nmark failed\nlaunch 2\nboot\nstop\nmark resumed", c => c.AutoMove = true);
        File.WriteAllText(Path.Combine(s.T.Home, ".claude-two", "logged-out"), "");
        var e = s.Start(null, ("SESSIONHOPPER_RESET_SLACK", "0"));
        s.Marked(e, "failed");
        Stage.Shown(e.Console, "two: not logged in (sessionhopper login two), skipping it");
        Stage.Shown(e.Console, "waiting for a reset: continues on default");
        s.Marked(e, "resumed");
        Assert.Equal("default", s.Profile(e, 2));
        s.End(e);
    }
}

public class ScenarioFailureTests
{
    [WindowsFact]
    public void F02_a_move_to_a_signed_out_profile_keeps_the_session()
    {
        using var s = new Stage(Stage.Idle + Stage.Second);
        File.WriteAllText(Path.Combine(s.T.Home, ".claude-two", "logged-out"), "");
        var e = s.Start();
        s.Marked(e, "idle");
        var (code, text) = e.Run("switch", "two", "--session", e.Id);
        Assert.Equal((1, "[sessionhopper] two: not logged in (sessionhopper login two)"), (code, text));
        var asked = s.Read("auths");
        Assert.Equal(1, e.Run("switch", "default", "--session", e.Id).Code);
        Assert.Equal(asked, s.Read("auths"));
        // Queued by somebody who did not look: found out before anything is ended.
        FileIO.Encode(new PendingMove("two", "confirm", "app"), e.Files.Pending);
        e.Until("the refusal", () => e.Events("cancelled").Count == 1);
        Stage.Quiet(1);
        Assert.Equal(1, s.Launches(e));
        Assert.DoesNotContain("SessionEnd", s.Hooks(e, 1));
        Assert.Empty(e.Events("park"));
        s.End(e);
    }

    [WindowsFact]
    public void F05_a_start_that_never_reports_is_tried_once_more_and_no_more()
    {
        using var s = new Stage(Stage.Idle + "launch 2\nmark l2\nlaunch 3\nmark l3");
        var e = s.Start(null, ("SESSIONHOPPER_START_WATCHDOG", "4"));
        s.Marked(e, "idle");
        e.Switch("two");
        s.Marked(e, "l3");
        Assert.Equal("no_session_start", e.Events("stalled")[0].Detail);
        e.Until("the second one reported too", () => e.Events("stalled").Count == 2);
        Assert.NotNull(s.Status(e)["stalledSince"]);
        Stage.Quiet();
        Assert.Equal(3, s.Launches(e));
        Assert.Equal("two", s.Profile(e, 3));
        Assert.Single(e.Events("switch"));
        Stage.Shown(e.Console, "Claude Code did not start within 4 s, starting it once more");
        s.End(e);
    }

    /// <summary>A copy of the program that can be taken away, while its first run keeps it open as every running program is.</summary>
    private static string OwnClaude(Stage s)
    {
        var folder = Directory.CreateDirectory(s.T["own claude"]).FullName;
        foreach (var f in Directory.GetFiles(Path.GetDirectoryName(TestFolder.FakeClaude)!)) File.Copy(f, Path.Combine(folder, Path.GetFileName(f)));
        return Path.Combine(folder, "claude.exe");
    }

    [WindowsFact]
    public void F09_a_claude_that_is_gone_keeps_the_session()
    {
        using var s = new Stage(Stage.Idle + Stage.Second);
        var claude = OwnClaude(s);
        var e = new Engine(s.T, claude, [], ("SESSIONHOPPER_POLL", "0.05"));
        s.Marked(e, "idle");
        File.Move(claude, claude + ".old");
        e.Run("switch", "two", "--now", "--session", e.Id);
        e.Until("the refusal", () => e.Events("cancelled").Count == 1);
        Assert.Equal("claude not found on PATH", e.Events("cancelled")[0].Detail);
        Stage.Quiet(1);
        Assert.False(e.Console.Program.HasExited);
        Assert.DoesNotContain("SessionEnd", s.Hooks(e, 1));
        // Back again, as after an update: the move works.
        File.Move(claude + ".old", claude);
        e.Switch("two", "--now");
        s.Marked(e, "l2");
        s.End(e);
    }

    [WindowsFact]
    public void F09_a_claude_that_cannot_be_started_says_how_to_go_on()
    {
        using var s = new Stage(Stage.Idle);
        var claude = OwnClaude(s);
        var e = new Engine(s.T, claude, [], ("SESSIONHOPPER_POLL", "0.05"));
        s.Marked(e, "idle");
        File.Move(claude, claude + ".old");
        File.WriteAllText(claude, "half an update");
        var id = e.Id;
        e.Run("switch", "two", "--now", "--session", id);
        e.Until("the end", () => e.Console.Program.HasExited);
        Assert.Equal(127, e.Console.Program.ExitCode);
        Stage.Shown(e.Console, $"sessionhopper --resume {id}");
        Stage.Shown(e.Console, "cannot start");
        Assert.Empty(e.Left());
    }

    /// <summary>Claude Code was just updated, and a virus scanner has the new file for a moment: Windows then refuses to start it.</summary>
    [WindowsFact]
    public void F09_a_claude_that_is_busy_for_a_moment_starts_a_little_later()
    {
        using var s = new Stage(Stage.Idle + Stage.Second);
        var claude = OwnClaude(s);
        var e = new Engine(s.T, claude, [], ("SESSIONHOPPER_POLL", "0.05"));
        s.Marked(e, "idle");
        using (new FileStream(claude, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            FileIO.Encode(new PendingMove("two", "now", "app"), e.Files.Ctl);
            Stage.Quiet(1.5);
        }
        s.Marked(e, "l2");
        s.Silent(e, 2, "two");
        s.End(e);
    }

    [WindowsFact]
    public void M01_switch_all_moves_each_session_at_its_own_moment()
    {
        using var s = new Stage("", more: ["spare"]);
        s.Limits("spare", 99);
        s.Write("scenario-A", Stage.Idle.Replace("mark idle", "mark idle-A") + "launch 2\nboot\nmark l2-A");
        s.Write("scenario-B", Stage.Mid.Replace("mark mid", "mark busy-B") + "wait-file finish-B 30\nstop\nlaunch 2\nboot\nmark l2-B");
        s.Write("scenario-C", "boot\nmark up-C");
        var a = s.Start(null, ("ROLE", "A"));
        s.Marked(a, "idle-A");
        var b = s.Start(null, ("ROLE", "B"));
        s.Marked(b, "busy-B");
        var c = s.Start(["--only", "spare"], ("ROLE", "C"), ("SESSIONHOPPER_NO_MENU", "1"));
        c.Until("C's wait", () => File.Exists(c.Files.Waiting));
        Assert.NotNull(s.Status(c)["waitingUntil"]);
        Assert.Equal((0, "3 session(s) move to two when their turn ends."), a.Run("switch", "two", "--all"));
        s.Marked(a, "l2-A");
        s.Silent(a, 2, "two");
        Assert.Equal(1, s.Launches(b));
        s.Write("finish-B");
        s.Marked(b, "l2-B");
        Assert.Contains("Stop", s.Hooks(b, 1));
        Assert.Equal("two", s.Profile(b, 2));
        s.Marked(c, "up-C");
        Assert.Equal("two", s.Profile(c, 1));
        foreach (var e in new[] { a, b, c }) s.End(e);
    }

    [WindowsFact]
    public void J01_a_job_that_never_ends_cannot_hold_a_move_for_ever()
    {
        using var s = new Stage("""
            launch 1
            boot
            prompt go
            tx reply
            emit Stop {"background_tasks":[{"id":"t1","type":"teammate","status":"running","description":"reviewer"}]}
            mark stopped
            launch 2
            boot
            submit-owed
            mark l2
            """);
        var e = s.Start(null, ("SESSIONHOPPER_JOB_WAIT", "4"));
        s.Marked(e, "stopped");
        e.Switch("two");
        Stage.Quiet(1.5);
        Assert.Equal(1, s.Launches(e));
        Assert.Equal("jobs", (string?)s.Status(e)["waitingOn"]);
        s.Marked(e, "l2");
        s.Resumed(e, 2, "two", "teammate t1 - reviewer");
        s.End(e);
    }

    [WindowsFact]
    public void J02_a_finished_job_stops_holding_the_move()
    {
        using var s = new Stage("""
            launch 1
            boot
            prompt go
            tx reply
            emit Stop {"background_tasks":[{"id":"a1","type":"subagent","status":"running","description":"alpha-task"}]}
            emit SubagentStop {"agent_id":"a1","background_tasks":[]}
            mark stopped
            launch 2
            boot
            mark l2
            """);
        var e = s.Start(null, ("SESSIONHOPPER_JOB_WAIT", "60"), ("SESSIONHOPPER_STOP_SETTLE", "0.3"));
        s.Marked(e, "stopped");
        e.Switch("two");
        s.Marked(e, "l2", 5);
        s.Silent(e, 2, "two");
        s.End(e);
    }

    [WindowsFact]
    public void E01_after_Esc_a_move_still_goes()
    {
        using var s = new Stage(Stage.Mid + "tx interrupt\nmark interrupted\n" + Stage.Second);
        var e = s.Start(null, ("SESSIONHOPPER_BUSY_STALE", "0.5"));
        s.Marked(e, "interrupted");
        e.Until("the end of the turn", () => !File.Exists(e.Files.Busy), 5);
        Assert.False((bool)s.Status(e)["busy"]!);
        e.Switch("two");
        s.Marked(e, "l2", 5);
        s.Silent(e, 2, "two");
        s.End(e);
    }

    [WindowsFact]
    public void E02_Esc_in_a_turn_with_a_queued_move_lets_it_go()
    {
        using var s = new Stage(Stage.Mid + "wait-file queued\nemit PostToolUse\ntx interrupt\nmark interrupted\n" + Stage.Second);
        var e = s.Start(null, ("SESSIONHOPPER_BUSY_STALE", "0.5"));
        s.Marked(e, "mid");
        e.Switch("two");
        s.Write("queued");
        s.Marked(e, "interrupted");
        Assert.Contains("[sessionhopper] The user asked to continue", Assert.Single(s.Said(e, 1, "PostToolUse")));
        s.Marked(e, "l2", 5);
        s.Silent(e, 2, "two");
        s.End(e);
    }
}
