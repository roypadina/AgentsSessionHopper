using System.Text.Json.Nodes;
using SessionHopper.Tests.Bench;

namespace SessionHopper.Tests;

/// <summary>Whole sessions under the real engine, with the real Claude Code where nothing else is said.</summary>
public class SessionTests
{
    private static readonly string Real = TestFolder.Claude ?? "";

    /// <summary>Every text of a request, unescaped.</summary>
    private static string Texts(JsonNode? n) => n switch
    {
        JsonObject o => string.Join('\n', o.Select(p => Texts(p.Value))),
        JsonArray a => string.Join('\n', a.Select(Texts)),
        null => "",
        _ => n.ToString(),
    };
    private static string LastTurn(TestFolder t) => Texts(JsonNode.Parse(t.Api.Turns[^1].Body));

    [ClaudeFact]
    public void A_move_waits_for_the_end_of_the_turn_and_the_talk_goes_on()
    {
        using var t = new TestFolder();
        Engine.Prepare(t);
        var e = new Engine(t, Real, ["[[slow 5]] first \"prompt\" שלום"]);
        e.Until("the answer to begin", () => t.Api.Turns.Count == 1);
        e.Switch("two");
        Thread.Sleep(1500);
        Assert.Equal("default", e.Record!.Profile);
        Assert.Empty(e.Events("switch"));
        e.UntilOn("two");
        Assert.Equal(1, e.Hooks("Stop"));
        Assert.Equal(1, e.Hooks("SessionEnd"));
        Stage.Shown(e.Console, "moving to two");
        e.Type("second prompt");
        e.UntilHooks("Stop", 2);
        Assert.Contains("[[slow 5]] first \"prompt\" שלום", LastTurn(t));
        Assert.Contains("second prompt", LastTurn(t));

        // And back to the profile without a variable of its own.
        e.Switch("default");
        e.Until("the way back", () => e.Events("switch").Count == 2);
        e.UntilOn("default");
        e.Type("third prompt");
        e.UntilHooks("Stop", 3);
        Assert.Contains("second prompt", LastTurn(t));
        var id = e.Id;
        Assert.Equal(0, e.Quit());
        Stage.Shown(e.Console, "session summary");
        Stage.Shown(e.Console, $"sessionhopper --resume {id}");
        Assert.Empty(e.Left());

        var again = new Engine(t, Real, ["-P", "two", "--resume", id]);
        again.UntilOn("two");
        again.Type("fourth prompt");
        again.UntilHooks("Stop", 4);
        Assert.Contains("third prompt", LastTurn(t));
        Assert.Contains("is open in another process", again.Run("--resume", id).Text);
    }

    [ClaudeFact] public void Move_now_while_a_command_runs() => Now();
    /// <summary>No time to end by itself: Claude Code is ended by force, and its command with it.</summary>
    [ClaudeFact] public void Move_now_by_force_while_a_command_runs() => Now(("SESSIONHOPPER_KILL_GRACE", "0"));

    private static void Now(params (string, string)[] more)
    {
        using var t = new TestFolder();
        Engine.Prepare(t);
        var e = new Engine(t, Real, [$"[[bash {Session.LongTool("tool")}]] go"], more);
        e.Until("the command", () => t.Read("tools.log", "start").Count == 1);
        var tool = t.Hold(t.Read("tools.log", "start")[0]);
        e.Switch("two", "--now");
        e.UntilOn("two");
        e.UntilHooks("Stop", 1);
        Assert.True(tool.HasExited);
        Assert.Equal(more.Length == 0 ? 1 : 0, e.Hooks("SessionEnd"));
        Assert.Contains("[sessionhopper] This conversation was moved", LastTurn(t));
        // The keyboard works as before.
        e.Type("typed after the move");
        e.UntilHooks("Stop", 2);
        Assert.Contains("typed after the move", LastTurn(t));
        Assert.Equal(0, e.Quit());
        Assert.Empty(e.Left());
    }

    [ClaudeFact]
    public void A_limit_stop_goes_on_with_the_next_profile()
    {
        using var t = new TestFolder();
        Engine.Prepare(t, c => c.AutoMove = true);
        t.Api.PerToken[Engine.TokenOne] = "limit";
        var e = new Engine(t, Real, ["the work"]);
        e.UntilOn("two");
        e.UntilHooks("Stop", 1);
        Assert.Contains("the work", LastTurn(t));
        Assert.Contains("stopped on a usage limit", LastTurn(t));
        Assert.Equal("limit_stop", Assert.Single(e.Events("switch")).Trigger);
        Assert.Single(e.Events("limit"));
    }

    private static HopperEnvironment Full(TestFolder t, double seconds)
    {
        var env = Engine.Prepare(t);
        var now = FileIO.Now();
        LimitStore.Write(new ProfileLimits(new LimitWindow(99, Math.Floor(now) + seconds), null, now), "default", env.Paths);
        return env;
    }

    [ClaudeFact]
    public void Parked_it_waits_for_the_reset_and_starts_by_itself()
    {
        using var t = new TestFolder();
        Full(t, 9);
        var e = new Engine(t, Real, ["--only", "default", "go"], ("SESSIONHOPPER_NO_MENU", "1"), ("SESSIONHOPPER_RESET_SLACK", "0"));
        e.Until("the wait", () => File.Exists(e.Files.Waiting));
        Assert.Empty(t.Api.Turns);
        Stage.Shown(e.Console, "waiting for a reset");
        e.UntilOn("default");
        e.UntilHooks("Stop", 1);
        Stage.Shown(e.Console, "has room again");
        Assert.Equal(0, e.Quit());
    }

    [ClaudeFact]
    public void The_menu_of_a_full_launch_starts_what_was_chosen()
    {
        using var t = new TestFolder();
        Full(t, 3600);
        var e = new Engine(t, Real, ["--only", "default", "go"]);
        e.Until("the menu", () => e.Console.Text.Contains("start on default anyway"));
        e.Console.Type("1");
        e.UntilHooks("Stop", 1);
        Assert.True(File.Exists(e.Files.Hold));
        Assert.Equal(0, e.Quit());
        Assert.Empty(e.Left());
    }

    [WindowsFact]
    public void Ctrl_C_ends_the_wait_and_cleans_up()
    {
        using var t = new TestFolder();
        Full(t, 3600);
        var e = new Engine(t, TestFolder.FakeClaude, ["--only", "default"], ("SESSIONHOPPER_NO_MENU", "1"));
        e.Until("the wait", () => File.Exists(e.Files.Waiting));
        e.Console.Send("\u0003");
        e.Until("the end", () => e.Console.Program.HasExited, 5);
        Assert.Equal(130, e.Console.Program.ExitCode);
        Assert.Empty(e.Left());
    }

    [ClaudeFact]
    public void A_move_of_one_session_does_not_touch_the_other()
    {
        using var t = new TestFolder();
        Engine.Prepare(t);
        var a = new Engine(t, Real, ["prompt of a"]);
        a.UntilOn("default");
        a.UntilHooks("Stop", 1);
        var b = new Engine(t, Real, ["prompt of b"]);
        b.UntilOn("default");
        b.UntilHooks("Stop", 2);
        var child = b.Record!.Child;
        a.Switch("two");
        a.UntilOn("two");
        a.Type("more for a");
        a.UntilHooks("Stop", 3);
        Assert.Contains("prompt of a", LastTurn(t));
        Assert.DoesNotContain("prompt of b", LastTurn(t));
        Assert.Equal(child, b.Record!.Child);
        Assert.Equal("default", b.Record!.Profile);
        Assert.Equal(0, a.Quit());
        Assert.False(b.Console.Program.HasExited);
        b.Type("more for b");
        b.UntilHooks("Stop", 4);
        Assert.Contains("prompt of b", LastTurn(t));
    }

    [ClaudeFact] public void Window_closed_when_idle() => Closed("go", (t, e) => e.Hooks("Stop") == 1);
    [ClaudeFact] public void Window_closed_while_a_command_runs() => Closed($"[[bash {Session.LongTool("tool")}]] go", (t, e) => t.Read("tools.log", "start").Count == 1);

    private static void Closed(string prompt, Func<TestFolder, Engine, bool> ready)
    {
        using var t = new TestFolder();
        Engine.Prepare(t);
        var e = new Engine(t, Real, [prompt]);
        e.Until("the right moment", () => ready(t, e));
        // A move that waits must not start anything while the window goes.
        if (prompt != "go") e.Switch("two");
        var claude = t.Hold(new JsonObject { ["pid"] = e.Record!.Child });
        var id = e.Id;
        Thread.Sleep(300);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        e.Console.CloseWindow();
        t.Until("the engine's end", () => e.Console.Program.HasExited, 10);
        TestFolder.Note($"the engine was gone after {clock.ElapsedMilliseconds} ms, code {e.Console.Program.ExitCode}");
        Assert.True(claude.HasExited);
        Assert.Empty(e.Left());
        Assert.Empty(e.Events("switch"));
        Assert.DoesNotContain(t.Running(), p => p.Name.StartsWith("claude", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, e.Hooks("SessionEnd"));
    }

    [WindowsFact]
    public void A_start_that_ends_at_once_goes_back()
    {
        using var t = new TestFolder();
        Engine.Prepare(t);
        File.WriteAllText(t["scenario"], "launch 1\nboot\nprompt go\nstop\nmark ready\nlaunch 2\nerror broken\nexit 1\nlaunch 3\nboot\nmark back");
        var e = new Engine(t, TestFolder.FakeClaude, ["go"]);
        e.Until("the first turn", () => File.Exists(t["ready"]));
        e.Switch("two");
        e.Until("the third start", () => File.Exists(t["back"]));
        e.UntilOn("default");
        Assert.Equal("exit 1", Assert.Single(e.Events("relaunch_failed")).Detail);
        Stage.Shown(e.Console, "two: Claude Code exited at once (exit 1); trying another account");
    }

    [ClaudeFact]
    public void After_clear_a_move_takes_the_new_conversation()
    {
        using var t = new TestFolder();
        Engine.Prepare(t);
        var e = new Engine(t, Real, ["the old talk"]);
        e.UntilHooks("Stop", 1);
        e.Type("/clear");
        e.Until("the new conversation", () => File.Exists(e.Files.Current));
        var fresh = File.ReadAllText(e.Files.Current);
        Assert.NotEqual(e.Id, fresh);
        e.Type("[[slow 4]] the new talk");
        e.Until("its answer to begin", () => t.Api.Turns.Count == 2);
        e.Switch("two");
        Thread.Sleep(1000);
        Assert.Empty(e.Events("switch"));
        e.UntilOn("two");
        Assert.Equal(fresh, e.Record!.Resume);
        e.Type("go on");
        e.UntilHooks("Stop", 3);
        Assert.Contains("the new talk", LastTurn(t));
        Assert.DoesNotContain("the old talk", LastTurn(t));
    }

    /// <summary>The user goes back to an older conversation with /resume. The turn there is waited for, and the move goes on with that one.</summary>
    [ClaudeFact]
    public void After_resume_a_move_takes_that_conversation()
    {
        using var t = new TestFolder();
        Engine.Prepare(t);
        var first = new Engine(t, Real, ["the older talk"]);
        first.UntilHooks("Stop", 1);
        var older = first.Id;
        Assert.Equal(0, first.Quit());
        var e = new Engine(t, Real, ["the newer talk"]);
        e.UntilHooks("Stop", 2);
        e.Type("/resume " + older);
        e.Until("the older conversation", () => File.Exists(e.Files.Current));
        Assert.Equal(older, File.ReadAllText(e.Files.Current));
        e.Until("its name in the record", () => e.Record?.Resume == older);
        var (code, text) = e.Run("--resume", older);
        Assert.True(code == 1 && text.Contains("open in another process"), text);
        e.Type("[[slow 4]] go on there");
        e.Until("its answer to begin", () => t.Api.Turns.Count == 3);
        e.Switch("two");
        Thread.Sleep(1000);
        Assert.Empty(e.Events("switch"));
        e.UntilOn("two");
        Assert.Equal(older, e.Record!.Resume);
        e.Type("and here");
        e.UntilHooks("Stop", 4);
        Assert.Contains("the older talk", LastTurn(t));
        Assert.DoesNotContain("the newer talk", LastTurn(t));
        Assert.Equal(0, e.Quit());
        Assert.Empty(e.Left());
    }

    /// <summary>Two windows at the same moment: one opens the conversation, the other says why not and takes nothing away.</summary>
    [WindowsFact]
    public void A_conversation_is_open_in_one_window_only()
    {
        using var t = new TestFolder();
        Engine.Prepare(t);
        File.WriteAllText(t["scenario"], "boot\nprompt go\nstop\nmark ready");
        var id = Guid.NewGuid().ToString();
        Engine Window() => new(t, TestFolder.FakeClaude, ["--session-id", id]);
        Engine[] both = [Window(), Window()];
        t.Until("one refusal", () => both.Count(e => e.Console.Program.HasExited) == 1);
        var (stays, refused) = both[0].Console.Program.HasExited ? (both[1], both[0]) : (both[0], both[1]);
        stays.Until("the first turn", () => File.Exists(t["ready"]));
        Assert.Equal(1, refused.Console.Program.ExitCode);
        Stage.Shown(refused.Console, "open in another process");
        Assert.True(File.Exists(stays.Files.Record));
        stays.Console.Program.Kill();
        t.Until("the end of claude", () => !t.Running().Any(p => p.Name.StartsWith("claude", StringComparison.OrdinalIgnoreCase)), 5);
        // Its lock went with it.
        File.Delete(t["ready"]);
        var again = new Engine(t, TestFolder.FakeClaude, ["--resume", id]);
        again.Until("the next start", () => File.Exists(t["ready"]));
        Assert.Equal(id, again.Id);
        Assert.Equal(0, again.Quit());
        Assert.Empty(again.Left());
    }

    /// <summary>/exit tells the engine that the user leaves, so that a move on its way does not open the session again.</summary>
    [ClaudeFact]
    public void Exit_is_told_apart_from_an_end_by_us()
    {
        using var t = new TestFolder();
        Engine.Prepare(t);
        var e = new Engine(t, Real, ["go"]);
        e.UntilHooks("Stop", 1);
        e.Switch("two");
        e.UntilOn("two");
        Assert.Equal("other", (string?)t.Read("bench-hooks.log", "SessionEnd")[0]["reason"]);
        var seen = false;
        var files = e.Files;
        using var stop = new CancellationTokenSource();
        var watch = new Thread(() => { while (!stop.IsCancellationRequested) seen |= File.Exists(files.Leaving); });
        watch.Start();
        e.Type("/exit");
        e.Until("the end", () => e.Console.Program.HasExited, 15);
        stop.Cancel();
        watch.Join();
        Assert.Equal("prompt_input_exit", (string?)t.Read("bench-hooks.log", "SessionEnd")[^1]["reason"]);
        Assert.True(seen);
        Assert.Empty(e.Left());
    }

    /// <summary>
    /// A Stop hook of the user takes 6 s and then sends Claude Code on. Ours was through long before. The move waits for the end of the turn that
    /// follows, and for the hook that looks at that one too.
    /// </summary>
    [ClaudeFact] public void A_turn_that_a_stop_hook_keeps_going_is_not_cut() => Blocked("exit");
    [ClaudeFact] public void The_same_with_a_hook_that_answers_in_JSON() => Blocked("json");

    private static void Blocked(string how)
    {
        using var t = new TestFolder();
        Engine.Prepare(t, null, "blocker", how, "6");
        File.WriteAllText(t["block"], "");
        var e = new Engine(t, Real, ["go"]);
        e.UntilHooks("Stop", 1);
        e.Until("our own hook", () => !File.Exists(e.Files.Busy));
        e.Switch("two");
        e.UntilHooks("Stop", 2);
        Assert.Empty(e.Events("switch"));
        Assert.Contains("GO-ON-SAID-THE-HOOK", LastTurn(t));
        Thread.Sleep(3500);
        Assert.Empty(e.Events("switch"));
        e.UntilOn("two");
        Assert.Equal(2, t.Read("tools.log", "blocker").Count);
        // It ended by itself, so nothing is asked of it after the move.
        Thread.Sleep(1500);
        Assert.Equal(2, t.Api.Turns.Count);
    }

    /// <summary>The engine is ended by force: Claude Code ends with it, and what it left does not stand in the way of the next start.</summary>
    [ClaudeFact]
    public void After_a_killed_engine_the_session_can_be_resumed()
    {
        using var t = new TestFolder();
        Engine.Prepare(t);
        var e = new Engine(t, Real, ["the first talk"]);
        e.UntilOn("default");
        e.UntilHooks("Stop", 1);
        var claude = t.Hold(new JsonObject { ["pid"] = e.Record!.Child });
        var id = e.Id;
        e.Console.Program.Kill();
        t.Until("the end of claude", () => claude.HasExited, 5);
        Assert.NotEmpty(e.Left());
        // Another program got its id since.
        FileIO.Encode(e.Record! with { Pid = Environment.ProcessId }, e.Files.Record);
        FileIO.Encode(new PendingMove("two", "confirm", "cli"), e.Files.Pending);
        var again = new Engine(t, Real, ["--resume", id]);
        again.UntilOn("default");
        again.Type("the second talk");
        again.UntilHooks("Stop", 2);
        Assert.Contains("the first talk", LastTurn(t));
        Assert.Empty(again.Events("switch"));
        Assert.Equal(0, again.Quit());
        Assert.Empty(again.Left());
    }

    [WindowsFact]
    public void A_profile_that_keeps_its_own_history_is_refused()
    {
        using var t = new TestFolder();
        Engine.Prepare(t, c => c.Profiles.Add(new Profile("apart", t.Profile("apart", shared: false), true)));
        File.WriteAllText(t["scenario"], "launch 1\nboot\nprompt go\nstop\nmark ready");
        var e = new Engine(t, TestFolder.FakeClaude, ["go"]);
        e.Until("the first turn", () => File.Exists(t["ready"]));
        var (code, text) = e.Run("switch", "apart", "--session", e.Id);
        Assert.Equal(1, code);
        Assert.Contains("sessionhopper doctor", text);
        // One that was queued all the same, by an older program.
        FileIO.Encode(new PendingMove("apart", "confirm", "app"), e.Files.Pending);
        e.Until("its refusal", () => e.Events("cancelled").Count == 1);
        Assert.Contains("does not share", e.Events("cancelled")[0].Detail);
        Assert.Equal("default", e.Record!.Profile);
        Assert.False(e.Console.Program.HasExited);
    }
}
