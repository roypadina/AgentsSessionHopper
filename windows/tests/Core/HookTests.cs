using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace SessionHopper.Tests;

public sealed class HookTests : IDisposable
{
    private readonly ReadingSandbox box = new();
    private const string Id = "11111111-1111-4111-8111-111111111111";
    private HopperEnvironment Env => box.Env(new() { ["SESSIONHOPPER_SESSION_ID"] = Id, ["SESSIONHOPPER_PROFILE"] = "work" });
    private SessionFiles Files => Env.Paths.Session(Id);

    [Fact]
    public void CancelDropsAPendingMoveAndCountsAsNotNow()
    {
        FileIO.Encode(Record(), Files.Record);
        Assert.Null(Control.CancelMove(Id, Env));
        FileIO.Encode(new PendingMove("backup", "confirm", "cli"), Files.Pending);
        FileIO.Touch(Files.Warned);
        Assert.Equal("backup", Control.CancelMove(Id[..8], Env)?.To);
        Assert.False(FileIO.Exists(Files.Pending));
        Assert.False(FileIO.Exists(Files.Warned));
        Assert.True(FileIO.Decode<Suggestion>(Files.Suggest)?.Dismissed);
        Assert.Throws<HopperException>(() => Control.CancelMove("nope", Env));
    }

    [Fact]
    public void TurnStateFollowsPromptAndStop()
    {
        Hook("UserPromptSubmit");
        Assert.True(FileIO.Exists(Files.Busy));
        Hook("Stop", ""","background_tasks":[{"id":"b9","type":"shell","status":"running","command":"npm   test"},{"id":"x","status":"completed"}]""");
        Assert.False(FileIO.Exists(Files.Busy));
        Assert.Equal("shell b9 - npm test\n", FileIO.ReadString(Files.Jobs));
        Hook("Stop", ""","background_tasks":[]""");
        Assert.False(FileIO.Exists(Files.Jobs));
    }

    [Fact(Skip = "knownBug T-03: Swift PostToolUse only delivers notices.")]
    public void T03_MainThreadToolActivityAfterStopMarksTheTurnBusy()
    {
        Hook("UserPromptSubmit");
        Hook("Stop");
        Assert.False(FileIO.Exists(Files.Busy));
        Hook("PostToolUse");
        var mainBusy = FileIO.Exists(Files.Busy);
        FileIO.Remove(Files.Busy);
        Hook("PostToolUse", ",\"agent_id\":\"sub\"");
        Assert.True(mainBusy);
        Assert.False(FileIO.Exists(Files.Busy));
    }

    [Theory]
    [InlineData('/', '/', '"', false)]
    [InlineData('\\', '\\', '"', false)]
    [InlineData('\\', '/', '\'', false)]
    [InlineData('/', '\\', '\'', true)]
    public void APluginsMonitorIsNoBackgroundWork(char actualSlash, char declaredSlash, char quote, bool dotDot)
    {
        var folder = "Sample App.app/resources/plugin";
        var manifestCommand = quote + "${CLAUDE_PLUGIN_ROOT}" + declaredSlash + "bin" + declaredSlash + "watch" + quote + " listen";
        box.Write(folder + "/monitors/monitors.json",
            new JsonArray(new JsonObject { ["name"] = "watch", ["command"] = manifestCommand }).ToJsonString());
        var native = Path.Combine(box.Root, folder);
        Directory.CreateDirectory(Path.Combine(native, "bin"));
        if (dotDot)
        {
            Directory.CreateDirectory(Path.Combine(native, "extra"));
            native = Path.Combine(native, "extra", "..");
        }
        var script = Path.Combine(native, "bin", "watch").Replace('\\', actualSlash).Replace('/', actualSlash);
        JsonObject Monitor(string args) => new()
        {
            ["id"] = "m1", ["type"] = "monitor", ["status"] = "running", ["description"] = "events",
            ["command"] = quote + script + quote + " " + args,
        };

        Assert.True(HookHandler.IsPluginMonitor(Monitor("listen")));
        Assert.False(HookHandler.IsPluginMonitor(Monitor("watch-build")));
        foreach (var name in new[] { "Stop", "SubagentStop" })
        {
            var agent = name == "SubagentStop" ? ",\"agent_id\":\"a1\"" : "";
            Hook(name, agent + ",\"background_tasks\":" + new JsonArray(Monitor("listen")).ToJsonString());
            Assert.False(FileIO.HasContent(Files.Jobs));
            Hook(name, agent + ",\"background_tasks\":" + new JsonArray(Monitor("watch-build"), Monitor("listen")).ToJsonString());
            Assert.Equal("monitor m1 - events\n", FileIO.ReadString(Files.Jobs));
        }
    }

    // The Swift relative-path case that names a remote UNC host is covered with a local absolute path here.
    [Fact]
    public void AMonitorWithARelativePathIsWork()
    {
        foreach (var command in new[] { "tail -f ../../logs/x.log", "cd /a/b/../.. && ls", "cat /tmp/x/../y", "tail -f /" })
        {
            var task = new JsonObject
            {
                ["id"] = "m1", ["type"] = "monitor", ["status"] = "running", ["description"] = "log", ["command"] = command,
            };
            Hook("Stop", ",\"background_tasks\":" + new JsonArray(task).ToJsonString());
            Assert.Equal("monitor m1 - log\n", FileIO.ReadString(Files.Jobs));
        }
    }

    [Fact]
    public void RateLimitStopFailure()
    {
        Hook("UserPromptSubmit");
        Hook("StopFailure", ",\"error\":\"rate_limit\",\"error_details\":\"429 Too Many Requests\"");
        Assert.False(FileIO.Exists(Files.Busy));
        Assert.True(FileIO.Exists(Files.Interrupted));
        Assert.Equal("429 Too Many Requests", FileIO.ReadString(Files.Limited));
    }

    [Fact]
    public void LimitSuggestionNamesTheLimit() => Assert.Equal(
        "[sessionhopper] work hit its usage limit (Fable limit reached). backup has room.",
        HookHandler.SuggestionText(new Suggestion("work", "backup", 60, "limit", detail: "Fable limit reached")));

    [Fact]
    public void LoginFailureIsRecorded()
    {
        Hook("UserPromptSubmit");
        Hook("StopFailure", ",\"error\":\"authentication_failed\"");
        Assert.Equal("authentication_failed", FileIO.ReadString(Files.LoginFailed));
        Assert.False(FileIO.Exists(Files.Limited));
        Assert.True(FileIO.Exists(Files.Interrupted));
    }

    [Fact]
    public void OtherFailureIsNotALimit()
    {
        Hook("StopFailure", ",\"error\":\"overloaded\"");
        Assert.False(FileIO.Exists(Files.Limited));
        Hook("StopFailure", ",\"error_type\":\"rate_limit\"");
        Assert.False(FileIO.Exists(Files.Limited));
    }

    [Fact]
    public void PendingMoveNoticeOnce()
    {
        Assert.Null(Hook("UserPromptSubmit"));
        FileIO.Encode(new PendingMove("backup", "confirm", "cli"), Files.Pending);
        var output = FileIO.JsonObject(Hook("PostToolUse")!);
        Assert.Equal(HookHandler.AgentNotice, FileIO.Str(FileIO.Obj(output, "hookSpecificOutput"), "additionalContext"));
        Assert.Contains("moves to backup", FileIO.Str(output, "systemMessage")!, StringComparison.Ordinal);
        Assert.Null(Hook("PostToolUse"));
    }

    [Fact]
    public void W03_SubagentToolHookKeepsTheNotice()
    {
        Pending("backup", "confirm");
        Assert.Null(Hook("PostToolUse", ",\"agent_id\":\"sub\",\"agent_type\":\"general-purpose\""));
        Assert.False(FileIO.Exists(Files.Warned));
        Assert.Equal(HookHandler.AgentNotice, Context(Hook("PostToolUse")));
    }

    [Fact]
    public void W05_ParkAndPauseNoticesGoToTheUserOnly()
    {
        Pending(PendingMove.Park, "park", "engine");
        var park = Hook("PostToolUse");
        Assert.Contains("past its limit threshold", Message(park)!, StringComparison.Ordinal);
        Assert.Null(Context(park));
        FileIO.Remove(Files.Warned);
        Pending(PendingMove.Park, "paused", "engine");
        var paused = Hook("PostToolUse");
        Assert.Contains("account is paused", Message(paused)!, StringComparison.Ordinal);
        Assert.Null(Context(paused));
    }

    [Fact]
    public void W07_UserLineNamesTheTargetOrTheNextProfile()
    {
        Pending("backup", "confirm");
        Assert.Contains("moves to backup when this turn ends", Message(Hook("PostToolUse"))!, StringComparison.Ordinal);
        FileIO.Remove(Files.Warned);
        Pending(PendingMove.Anywhere, "confirm");
        Assert.Contains("moves to the next profile with room when this turn ends", Message(Hook("PostToolUse"))!, StringComparison.Ordinal);
    }

    [Fact(Skip = "knownBug Q-07: Swift does not issue a retraction after cancellation or hold.")]
    public void Q07_ACancelledOrDroppedMoveIsRetracted()
    {
        FileIO.Encode(Record(), Files.Record);
        Pending("backup", "confirm");
        Assert.NotNull(Context(Hook("PostToolUse")));
        Assert.NotNull(Control.CancelMove(Id, Env));
        var afterCancel = Hook("PostToolUse");
        var again = Hook("PostToolUse");
        Pending("backup", "auto", "engine");
        Assert.NotNull(Context(Hook("PostToolUse")));
        Control.SetHold(Id, on: true, Env);
        Assert.False(FileIO.Exists(Files.Pending));
        var afterHold = Hook("PostToolUse");
        foreach (var result in new[] { afterCancel, afterHold })
        {
            var context = Context(result);
            Assert.NotNull(context);
            Assert.Contains("normal", context, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Null(again);
    }

    [Fact(Skip = "knownBug Q-08: Swift can retain the warning marker when a move is replaced or dropped.")]
    public void Q08_ANewMoveIsAnnouncedAgainAfterADrop()
    {
        FileIO.Encode(Record(), Files.Record);
        Pending("backup", "auto", "engine");
        Assert.NotNull(Context(Hook("PostToolUse")));
        Control.SetHold(Id, on: true, Env);
        Assert.False(FileIO.Exists(Files.Pending));
        Pending("spare", "confirm");
        var afterHold = Hook("PostToolUse");
        FileIO.Remove(Files.Warned);
        FileIO.Remove(Files.Pending);
        Pending("backup", "confirm");
        Assert.NotNull(Context(Hook("PostToolUse")));
        Pending("spare", "confirm");
        var replaced = Hook("PostToolUse");
        foreach (var result in new[] { afterHold, replaced })
        {
            Assert.Equal(HookHandler.AgentNotice, Context(result));
            Assert.Contains("moves to spare", Message(result)!, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void SuggestionShownToUserOnce()
    {
        FileIO.Encode(new Suggestion("work", "backup", 88, "threshold"), Files.Suggest);
        var output = FileIO.JsonObject(Hook("UserPromptSubmit")!);
        Assert.Contains("work is near its usage limit (88%). backup has room.", FileIO.Str(output, "systemMessage")!, StringComparison.Ordinal);
        Assert.Null(FileIO.Obj(FileIO.JsonObject(Hook("UserPromptSubmit") ?? ""), "hookSpecificOutput"));
        Assert.Null(Hook("PostToolUse"));
    }

    [Fact]
    public void OtherConversationIgnoredAndClearFollowed()
    {
        const string other = "22222222-2222-4222-8222-222222222222";
        const string copy = "33333333-3333-4333-8333-333333333333";
        Hook("UserPromptSubmit", id: other);
        Assert.False(FileIO.Exists(Files.Busy));
        Hook("SessionStart", ",\"source\":\"clear\"", id: other);
        Assert.Equal(other, FileIO.ReadString(Files.Current));
        Hook("UserPromptSubmit", id: other);
        Assert.True(FileIO.Exists(Files.Busy));
        Hook("SessionStart", ",\"source\":\"fork\"", id: copy);
        Assert.Equal(copy, FileIO.ReadString(Files.Current));
    }

    [Fact]
    public void InstalledHookLogsLimitOnlyWhenUnsupervised()
    {
        var plain = box.Env();
        Hook("StopFailure", ",\"error\":\"rate_limit\"", installed: "work", env: plain);
        var @event = Assert.Single(EventLog.Read(plain.Paths));
        Assert.Equal("limit", @event.Type);
        Assert.Equal("work", @event.From);
        Hook("UserPromptSubmit", installed: "work", env: plain);
        Assert.False(FileIO.Exists(Files.Busy));
        Hook("UserPromptSubmit", installed: "work");
        Assert.False(FileIO.Exists(Files.Busy));
        Hook("StopFailure", ",\"error\":\"rate_limit\"", installed: "work");
        Assert.Single(EventLog.Read(plain.Paths));
    }

    [Fact]
    public void GarbageInputIsHarmless()
    {
        Assert.Null(HookHandler.Handle("not json"u8.ToArray(), Env, null));
        Assert.Null(HookHandler.Handle("{}"u8.ToArray(), Env, null));
    }

    [Fact]
    public void HookAndWaiterFailQuietlyWhenStateIsUnreadable()
    {
        box.Write("state", "this file cannot contain session data");
        // Every step stands alone, as in Swift: files that cannot be written do not cost the agent its context.
        Assert.NotNull(Hook("SessionStart", ",\"source\":\"clear\""));
        Assert.Equal(0, Waiter());
    }

    [Fact]
    public void StopRecordsScheduledTasks()
    {
        Hook("Stop", ""","session_crons":[{"id":"c1","schedule":"*/5 * * * *","recurring":true,"prompt":"check   tests"}]""");
        Assert.Equal("*/5 * * * * (recurring) - check tests\n", FileIO.ReadString(Files.Crons));
        Hook("Stop", ""","session_crons":[]""");
        Assert.False(FileIO.Exists(Files.Crons));
    }

    [Fact]
    public void J03_SubagentStopRefreshesTheJobList()
    {
        Hook("Stop", ""","background_tasks":[{"id":"old","type":"shell","status":"running","command":"sleep 99"}]""");
        Assert.Equal("shell old - sleep 99\n", FileIO.ReadString(Files.Jobs));
        Hook("UserPromptSubmit");
        Assert.True(FileIO.Exists(Files.Busy));
        Hook("SubagentStop", ""","agent_id":"me","background_tasks":[]""");
        Assert.False(FileIO.HasContent(Files.Jobs));
        Hook("SubagentStop", ""","agent_id":"me","background_tasks":[{"id":"n1","type":"shell","status":"running","command":"npm test"}]""");
        Assert.Equal("shell n1 - npm test\n", FileIO.ReadString(Files.Jobs));
        Assert.True(FileIO.Exists(Files.Busy));
        Assert.Contains("SubagentStop", LaunchPlan.HookEvents);
    }

    [Fact]
    public void J09_OnlyRunningAndPendingTasksCountAsJobs()
    {
        var tasks = new JsonArray([.. new[] { "running", "pending", "completed", "failed", "killed", "mystery" }
            .Select(status => new JsonObject { ["id"] = status, ["type"] = "shell", ["status"] = status, ["command"] = "c" })]);
        tasks.Add(new JsonObject { ["id"] = "nostatus", ["type"] = "shell", ["command"] = "c" });
        Hook("Stop", ",\"background_tasks\":" + tasks.ToJsonString());
        Assert.Equal("shell running - c\nshell pending - c\nshell nostatus - c\n", FileIO.ReadString(Files.Jobs));
    }

    [Theory(Skip = "knownBug J-10: Swift job descriptions omit fields specific to workflows, monitors and MCP jobs.")]
    [InlineData("""{"id":"w1","type":"workflow","name":"deploy-flow"}""", "deploy-flow")]
    [InlineData("""{"id":"m1","type":"monitor","name":"watch-ci"}""", "watch-ci")]
    [InlineData("""{"id":"t1","type":"mcp","server":"sample-server","tool":"list_items"}""", "sample-server", "list_items")]
    public void J10_JobLinesCarryADescriptionForEveryTaskType(string json, string first, string? second = null)
    {
        var line = HookHandler.Describe(FileIO.JsonObject(json)!);
        Assert.Contains(first, line, StringComparison.Ordinal);
        if (second is not null) Assert.Contains(second, line, StringComparison.Ordinal);
    }

    [Fact]
    public void SC04_SubagentStopRefreshesTheScheduledTaskList()
    {
        Hook("Stop", ""","session_crons":[{"id":"c0","schedule":"0 * * * *","recurring":true,"prompt":"old"}]""");
        Assert.NotNull(FileIO.ReadString(Files.Crons));
        Hook("SubagentStop", ""","agent_id":"me","session_crons":[]""");
        Assert.False(FileIO.Exists(Files.Crons));
        Hook("SubagentStop", ""","agent_id":"me","session_crons":[{"id":"c1","schedule":"*/5 * * * *","recurring":true,"prompt":"ping"}]""");
        Assert.Equal("*/5 * * * * (recurring) - ping\n", FileIO.ReadString(Files.Crons));
    }

    [Fact]
    public void R07_JobDescriptionIsCapped()
    {
        var task = new JsonObject { ["type"] = "shell", ["id"] = "b9", ["command"] = string.Concat(Enumerable.Repeat("x ", 300)) };
        var line = HookHandler.Describe(task);
        const string prefix = "shell b9 - ";
        Assert.StartsWith(prefix, line, StringComparison.Ordinal);
        Assert.InRange(new StringInfo(line[prefix.Length..^1]).LengthInTextElements, 101, 160);
    }

    [Fact]
    public void SupervisedSessionIsToldAtStart()
    {
        box.Write("state/config.json", """
            {"profiles":[{"name":"default","dir":"/sample/a","exportConfigDir":true},{"name":"work","dir":"/sample/b","exportConfigDir":true}],"sessionRules":"Use delegate for Fable."}
            """);
        var output = Hook("SessionStart", ",\"source\":\"resume\"");
        Assert.NotNull(output);
        Assert.Contains("on profile work (profiles in order: default, work)", output, StringComparison.Ordinal);
        Assert.Contains("\"hookEventName\":\"SessionStart\"", output, StringComparison.Ordinal);
        Assert.Null(Hook("SessionStart", env: box.Env()));
        Assert.Contains("Use delegate for Fable.", HookHandler.SessionContext(Env)!, StringComparison.Ordinal);
    }

    [Fact]
    public void HookRecordsActivityAndStartsOnlyWhileOn()
    {
        var env = Env;
        var config = new HopperConfig
        {
            Profiles = [new Profile("work", Path.Combine(box.Home, "studio"), exportConfigDir: true)],
        };
        config.Save(env.Paths);
        Hook("UserPromptSubmit");
        Assert.False(FileIO.Exists(env.Paths.WarmupActivity));
        config.Warmup.Enabled = true;
        config.Save(env.Paths);
        Hook("UserPromptSubmit");
        Assert.Single(Warmup.Starts(env.Paths));
        Hook("UserPromptSubmit");
        Assert.Single(Warmup.Starts(env.Paths));
        File.SetLastWriteTimeUtc(env.Paths.WarmupActivity, DateTime.UtcNow.AddHours(-4));
        Hook("UserPromptSubmit");
        Assert.Equal(2, Warmup.Starts(env.Paths).Count);
        Warmup.Forget(env.Paths);
        Assert.Empty(Warmup.Starts(env.Paths));
        config.Profiles.Add(new Profile("gateway", Path.Combine(box.Home, "gateway"), exportConfigDir: true) { Kind = Gateway.OpenRouter });
        config.Save(env.Paths);
        env.Vars["SESSIONHOPPER_PROFILE"] = "gateway";
        Hook("UserPromptSubmit", env: env);
        Assert.False(FileIO.Exists(env.Paths.WarmupActivity));
        Assert.Empty(Warmup.Starts(env.Paths));
    }

    [Fact]
    public void PromptsBecomeCandidatesOnlyWhenTheyCouldBeANewRequest()
    {
        var guarded = GuardEnv();
        PrepareLive();
        FileIO.Encode(new GuardState { State = GuardState.Phase.Done, Note = "n" }, Files.Guard);
        void Prompt(string text, string id, string extra = "") =>
            Hook("UserPromptSubmit", ",\"prompt_id\":\"" + id + "\",\"prompt\":" + JsonValue.Create(text)!.ToJsonString() + extra, env: guarded);
        Prompt("[sessionhopper] continue", "p1");
        Prompt("<task-notification>\n<summary>x</summary>", "p1");
        Prompt("typed by a subagent", "p2", ",\"agent_id\":\"a1\"");
        Assert.Null(GuardStore.Read(Files).CandidatePrompt);
        Prompt("fix the tests", "p1");
        var state = GuardStore.Read(Files);
        Assert.Equal("p1", state.CandidatePrompt?.PromptId);
        Assert.Equal(GuardState.Phase.Done, state.State);
        Assert.Equal("n", state.Note);
        Prompt("again", "p3");
        Assert.Equal("p3", GuardStore.Read(Files).CandidatePrompt?.PromptId);
    }

    [Fact]
    public void PromptDropsAPendingWakeAndUnscopedSessionsWriteNothing()
    {
        var guarded = GuardEnv();
        PrepareLive();
        FileIO.Write("text", Files.Wake);
        FileIO.Write("text", Files.Woke);
        Hook("UserPromptSubmit", ",\"prompt\":\"hi\",\"prompt_id\":\"x\"", env: guarded);
        Assert.False(FileIO.Exists(Files.Wake) || FileIO.Exists(Files.Woke));
        Hook("UserPromptSubmit", ",\"prompt\":\"hi\",\"prompt_id\":\"y\"");
        Assert.Equal("x", GuardStore.Read(Files).CandidatePrompt?.PromptId);
        Assert.DoesNotContain("guard done", HookHandler.SessionContext(Env)!, StringComparison.Ordinal);
        var context = HookHandler.SessionContext(guarded)!;
        Assert.Contains("guard done", context, StringComparison.Ordinal);
        Assert.Contains("only when the user must answer or act, never for a pause you chose yourself", context, StringComparison.Ordinal);
        Assert.Contains("When all the work is finished, run", context, StringComparison.Ordinal);
    }

    [Fact]
    public void ClearStartsUnarmedAndKeepsGuardOff()
    {
        var guarded = GuardEnv();
        PrepareLive();
        FileIO.Encode(new GuardState { State = GuardState.Phase.Armed, Off = true, Nudges = 2, Note = "x" }, Files.Guard);
        Hook("SessionStart", ",\"source\":\"resume\"", env: guarded);
        Assert.Equal(GuardState.Phase.Armed, GuardStore.Read(Files).State);
        Hook("SessionStart", ",\"source\":\"clear\"", env: guarded);
        var state = GuardStore.Read(Files);
        Assert.Equal(GuardState.Phase.Unarmed, state.State);
        Assert.True(state.Off);
        Assert.Equal(0, state.Nudges);
        Assert.Null(state.Note);
    }

    [Fact]
    public void WaiterExitsAtOnceWhenItIsNotOurs()
    {
        Assert.Equal(0, Waiter(env: Env));
        Assert.Equal(0, Waiter());
        Assert.False(FileIO.Exists(Files.Waiter));
        PrepareLive();
        Assert.Equal(0, Waiter(extra: ",\"agent_id\":\"a1\""));
        var old = GuardEnv();
        old.Vars["SESSIONHOPPER_LAUNCH"] = "old";
        Assert.Equal(0, Waiter(env: old));
        Assert.Equal(0, Waiter(id: "other"));
        PrepareLive(pid: 2_000_000_000);
        Assert.Equal(0, Waiter());
    }

    [Fact]
    public async Task WaiterClaimsTheWakeOnceAndReportsItsText()
    {
        PrepareLive();
        FileIO.Write("", Files.Busy);
        FileIO.Write("TEXT", Files.Wake);
        var waiter = Task.Run(() => Waiter());
        try
        {
            Assert.True(SpinWait.SpinUntil(() => FileIO.Exists(Files.Waiter), TimeSpan.FromSeconds(5)));
            await Task.Delay(300, TestContext.Current.CancellationToken);
            Assert.False(waiter.IsCompleted);
            Assert.True(FileIO.Exists(Files.Wake));
            FileIO.Remove(Files.Busy);
            Assert.Equal(2, await waiter.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.False(FileIO.Exists(Files.Wake));
            Assert.Equal("TEXT", FileIO.ReadString(Files.Woke));
        }
        finally { FileIO.Remove(Files.Launch); }
    }

    [Fact]
    public async Task NewestWaiterWinsAndAMovedLaunchEndsIt()
    {
        PrepareLive();
        var first = Task.Run(() => Waiter());
        try
        {
            Assert.True(SpinWait.SpinUntil(() => FileIO.Exists(Files.Waiter), TimeSpan.FromSeconds(5)));
            FileIO.Write("1 tok", Files.Waiter);
            Assert.Equal(0, await first.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            var second = Task.Run(() => Waiter());
            var mark = FormattableString.Invariant($"{Environment.ProcessId} tok");
            Assert.True(SpinWait.SpinUntil(() => FileIO.ReadString(Files.Waiter) == mark, TimeSpan.FromSeconds(5)));
            await Task.Delay(200, TestContext.Current.CancellationToken);
            Assert.False(second.IsCompleted);
            FileIO.Write("other", Files.Launch);
            Assert.Equal(0, await second.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        }
        finally { FileIO.Remove(Files.Launch); }
    }

    private string? Hook(string name, string extra = "", string? installed = null, HopperEnvironment? env = null, string id = Id) =>
        HookHandler.Handle(Input(name, id, extra), env ?? Env, installed);

    private int Waiter(string id = Id, string extra = "", HopperEnvironment? env = null) =>
        HookHandler.GuardWait(Input("Stop", id, extra), env ?? GuardEnv());

    private static byte[] Input(string name, string id, string extra) =>
        Encoding.UTF8.GetBytes($"{{\"hook_event_name\":\"{name}\",\"session_id\":\"{id}\"{extra}}}");

    private HopperEnvironment GuardEnv()
    {
        var env = Env;
        env.Vars[IdleGuard.ScopeVar] = "1";
        env.Vars["SESSIONHOPPER_LAUNCH"] = "tok";
        env.Vars["SESSIONHOPPER_GUARD_POLL"] = "0.05";
        return env;
    }

    private SessionRecord Record(int? pid = null) => new(Id, Id, pid ?? Environment.ProcessId, Environment.ProcessId, "work", box.Root, "t");

    private void Pending(string target, string trigger, string source = "cli") =>
        FileIO.Encode(new PendingMove(target, trigger, source), Files.Pending);

    private static string? Context(string? output) =>
        FileIO.Str(FileIO.Obj(FileIO.JsonObject(output ?? ""), "hookSpecificOutput"), "additionalContext");

    private static string? Message(string? output) => FileIO.Str(FileIO.JsonObject(output ?? ""), "systemMessage");

    private void PrepareLive(int? pid = null)
    {
        FileIO.Encode(Record(pid), Files.Record);
        FileIO.Write("tok", Files.Launch);
    }

    public void Dispose() => box.Dispose();
}
