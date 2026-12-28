using SessionHopper.Platform;
using static SessionHopper.Tests.PolicyFixtures;

namespace SessionHopper.Tests;

public sealed class PauseTests
{
    private const double Now = 1_800_000_000;

    [Fact]
    public void TestPausedProfileIsNeverPicked()
    {
        var a = P("a") with { PausedUntil = Now + 600 };
        var config = new HopperConfig { Profiles = [a, P("b"), P("c")] };
        Assert.Equal("b", new Policy(config, [], Now).Pick(config.Profiles)?.Name);
        var ended = config with { Profiles = [a with { PausedUntil = Now - 1 }, .. config.Profiles[1..]] };
        Assert.Equal("a", new Policy(ended, [], Now).Pick(config.Profiles)?.Name);
    }

    [Fact]
    public void TestSessionsLeaveAPausedProfile()
    {
        var a = P("a") with { PausedUntil = Profile.PausedForever };
        var config = new HopperConfig { Profiles = [a, P("b"), P("c")] };
        var policy = new Policy(config, [], Now);
        Assert.Equal(new Decision.Suggest("b", 100), policy.Evaluate(a, config.Profiles, false));
        Assert.Equal(new Decision.Suggest("b", 100), policy.Evaluate(a, config.Profiles, true));
        policy = policy with { Config = config with { AutoMove = true, MoveNowAtHard = true } };
        Assert.Equal(new Decision.Suggest("b", 100), policy.Evaluate(a, config.Profiles, true));
        Assert.Equal(new Decision.AutoMove("b", 100), policy.Evaluate(a, config.Profiles, false));
        Assert.False(policy.IsUrgent(new Decision.AutoMove("b", 100), a));

        var all = config with { Profiles = config.Profiles.Select(profile => profile with { PausedUntil = Now + 60 }).ToList() };
        var noRoom = new Policy(all, [], Now);
        Assert.Equal(new Decision.Park(100), noRoom.Evaluate(all.Profiles[0], all.Profiles, false));
        Assert.Equal(Now + 60, noRoom.NextRoom(all.Profiles)?.At);
    }

    [Fact]
    public void TestHeldSessionOnAPausedAPIKeyProfileIsNeverAsked()
    {
        Policy Make(double? until) => new(new HopperConfig
        {
            Profiles = [P("a"), P("b") with { Priority = 10 }, P("c") with { Priority = 10 }, P("api", Gateway.Anthropic) with { PausedUntil = until }],
            AutoMove = true,
        }, [], Now);
        var paused = Make(Profile.PausedForever);
        var order = paused.Config.Profiles;
        Assert.Equal(new Decision.None(), paused.Evaluate(order[3], order, true));
        Assert.Equal(new Decision.None(), paused.Evaluate(order[3], order[1..], true));
        Assert.Equal(new Decision.AutoMove("a", 100), paused.Evaluate(order[3], order, false));
        var open = Make(null);
        Assert.Equal(new Decision.Suggest("a", 0), open.Evaluate(open.Config.Profiles[3], open.Config.Profiles, true));
    }
}

public sealed class SessionTests
{
    private static Suggestion Suggest(string? to, string reason = "threshold", bool dismissed = false) =>
        new("api", to, 0, reason, dismissed);

    [Fact]
    public void TestP01PlanKeepsReplacesWithdrawsAndNeverTouchesLimitStops()
    {
        var plan = Suggest("plan");
        Assert.Equal(new Suggestion.Plan.Write(plan), Suggestion.PlanFor(null, plan));
        Assert.Equal(new Suggestion.Plan.Keep(), Suggestion.PlanFor(null, null));
        Assert.Equal(new Suggestion.Plan.Keep(), Suggestion.PlanFor(plan, plan));
        Assert.Equal(new Suggestion.Plan.Keep(), Suggestion.PlanFor(Suggest("plan", dismissed: true), plan));
        Assert.Equal(new Suggestion.Plan.Write(Suggest("other")), Suggestion.PlanFor(Suggest("plan", dismissed: true), Suggest("other")));
        Assert.Equal(new Suggestion.Plan.Write(Suggest("plan", Suggestion.Better)), Suggestion.PlanFor(plan, Suggest("plan", Suggestion.Better)));
        Assert.Equal(new Suggestion.Plan.Keep(), Suggestion.PlanFor(Suggest(null, dismissed: true), plan));
        foreach (var reason in new[] { "threshold", "paused", Suggestion.Better })
        {
            Assert.Equal(new Suggestion.Plan.Remove(), Suggestion.PlanFor(Suggest("plan", reason), null));
            Assert.Equal(new Suggestion.Plan.Remove(), Suggestion.PlanFor(Suggest("plan", reason, dismissed: true), null));
        }
        foreach (var reason in new[] { "limit", "login" })
        {
            Assert.Equal(new Suggestion.Plan.Keep(), Suggestion.PlanFor(Suggest("plan", reason), null));
            Assert.Equal(new Suggestion.Plan.Keep(), Suggestion.PlanFor(Suggest("plan", reason), Suggest("x")));
        }
    }

    [Fact]
    public void TestP02GoingBackUpIsBetterAndOnlyWhileTheTargetHasRoom()
    {
        var plan = P("plan");
        var api = P("api", Gateway.Anthropic);
        var fallback = P("fallback");
        var config = new HopperConfig { Profiles = [plan, api] };
        var low = new Policy(config, new() { ["plan"] = L(20) }, 1000);
        Assert.Equal("plan", Assert.IsType<Decision.Suggest>(low.Evaluate(api, config.Profiles, false)).To);
        Assert.True(low.IsBetter("plan", api, config.Profiles));
        Assert.Equal("pay per use", low.SlotKind(api));
        Assert.Equal(new Decision.None(), new Policy(config, new() { ["plan"] = L(92) }, 1000).Evaluate(api, config.Profiles, false));

        var peers = config with { Profiles = [plan, fallback] };
        var near = new Policy(peers, new() { ["plan"] = L(90), ["fallback"] = L(10) }, 1000);
        Assert.Equal("fallback", Assert.IsType<Decision.Suggest>(near.Evaluate(plan, peers.Profiles, false)).To);
        Assert.False(near.IsBetter("fallback", plan, peers.Profiles));
        Assert.Equal("fallback", near.SlotKind(plan));
    }

    [Fact(SkipExceptions = [typeof(NotImplementedException)])]
    public void TestP03BetterWordsNameBothProfilesAndNoUsageFigure()
    {
        var suggestion = Suggest("plan", Suggestion.Better) with { Detail = "pay per use" };
        var text = HookHandler.SuggestionText(suggestion);
        Assert.Equal("[sessionhopper] plan has room again. This session runs on api (pay per use).", text);
        Assert.DoesNotContain("%", text);
        Assert.DoesNotContain("near its usage limit", text);
        Assert.Contains("(fallback)", HookHandler.SuggestionText(suggestion with { Detail = null }));
        Assert.Contains("near its usage limit (90%)", HookHandler.SuggestionText(new Suggestion("plan", "fallback", 90, "threshold")));
    }
}

// Q-07 and Q-08 also exercise the hook notices and supervisor, which belong to other packages.
public sealed class SessionFileTests
{
    [Fact]
    public void LiveRequiresTheRecordedStartTimeAndReadsLegacyRecords()
    {
        using var sandbox = new ValuesSandbox();
        var paths = sandbox.Env.Paths;
        var pid = Environment.ProcessId;
        var started = Os.Processes.StartTime(pid);
        Assert.NotNull(started);
        var record = new SessionRecord("actual", "resumed", pid, 0, "a", sandbox.Env.Home, "2027-01-15T02:00:00Z", started);
        FileIO.Encode(record, paths.Session(record.Session).Record);
        var stale = record with { Session = "stale", PidStart = started.Value + 1 };
        FileIO.Encode(stale, paths.Session(stale.Session).Record);
        var old = record with { Session = "legacy", Resume = "legacy", Started = "2027-01-15T01:00:00Z", PidStart = null };
        FileIO.Encode(old, paths.Session(old.Session).Record);

        Assert.Equal(["legacy", "actual"], Sessions.Live(paths).Select(session => session.Id));
        Assert.Equal(record, Sessions.Find("resumed", paths)?.Record);
        Assert.Equal(record, Sessions.Find("act", paths)?.Record);
        Assert.Null(Sessions.Find("stale", paths));
    }

    [Fact]
    public void TestQ13KnownBugAnAmbiguousPrefixSelectsTheFirstSession()
    {
        using var sandbox = new ValuesSandbox();
        var paths = sandbox.Env.Paths;
        var first = new SessionRecord("aaaa-one", "aaaa-one", Environment.ProcessId, 0, "work", sandbox.Env.Home, "t0");
        var second = first with { Session = "aaaa-two", Resume = "aaaa-two", Started = "t1" };
        FileIO.Encode(first, paths.Session(first.Session).Record);
        FileIO.Encode(second, paths.Session(second.Session).Record);
        Assert.Equal(first.Session, Sessions.Find(first.Session, paths)?.Id);
        Assert.Equal(second.Session, Sessions.Find(second.Session, paths)?.Id);
        Assert.Equal(first.Session, Sessions.Find("aaaa", paths)?.Id);
        Assert.Equal(first.Session, Sessions.Find("", paths)?.Id);
    }

    [Fact]
    public void TestO10KnownBugHoldLeavesAnEngineQueuedLimitStop()
    {
        using var sandbox = new ValuesSandbox();
        var env = sandbox.Env;
        var record = new SessionRecord("s", "s", Environment.ProcessId, 0, "a", env.Home, "t0");
        var files = env.Paths.Session(record.Session);
        FileIO.Encode(record, files.Record);
        FileIO.Encode(new PendingMove("b", "limit_stop", "engine"), files.Pending);
        Assert.True(FileIO.Exists(files.Pending));
        Control.SetHold(record.Session, true, env);
        Assert.True(FileIO.Exists(files.Pending));
    }

    [Fact]
    public void HoldCancelsAutomaticMovesAndUserCanDismissTheQuestion()
    {
        using var sandbox = new ValuesSandbox();
        var env = sandbox.Env;
        var record = new SessionRecord("s", "s", Environment.ProcessId, 0, "a", env.Home, "2027-01-15T01:00:00Z");
        var files = env.Paths.Session(record.Session);
        FileIO.Encode(record, files.Record);
        FileIO.Encode(new PendingMove("b", "auto", "engine"), files.Pending);
        FileIO.Touch(files.Warned);
        Control.SetHold(record.Session, true, env);
        var session = Assert.Single(Sessions.Live(env.Paths));
        Assert.True(session.Held);
        Assert.Null(session.Pending);
        Assert.False(FileIO.Exists(files.Warned));

        FileIO.Encode(new Suggestion("a", "b", 90, "threshold"), files.Suggest);
        Control.Dismiss(record.Session, env);
        Assert.True(Sessions.Find(record.Session, env.Paths)?.Suggestion?.Dismissed);
        Control.SetHold(record.Session, false, env);
        Assert.False(Sessions.Find(record.Session, env.Paths)?.Held);
    }
}
