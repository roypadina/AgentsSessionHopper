using System.Globalization;
using static SessionHopper.Tests.PolicyFixtures;

namespace SessionHopper.Tests;

public sealed class LimitsTests
{
    [Fact]
    public void TestReachesAtAveragePace()
    {
        const double sample = 1_000_000;
        var five = new ProfileLimits(new LimitWindow(40, sample + 3 * 3600), new LimitWindow(10, sample + 86400), sample);
        Assert.Equal(sample + 2.25 * 3600, five.Reaches(85, sample));
        var slow = new ProfileLimits(new LimitWindow(40, sample + 3600), null, sample);
        Assert.Null(slow.Reaches(85, sample));
        var fresh = new ProfileLimits(new LimitWindow(30, sample + 5 * 3600 - 300), null, sample);
        Assert.Null(fresh.Reaches(85, sample));
        Assert.Equal(sample, five.Reaches(30, sample));
    }

    /// <summary>As if Claude Code sent milliseconds one day.</summary>
    [Fact]
    public void AResetInMillisecondsIsUnknown()
    {
        const double now = 1_800_000_000;
        var line = FileIO.JsonObject("""{"rate_limits":{"five_hour":{"used_percentage":12,"resets_at":1800003600000},"seven_day":{"used_percentage":1,"resets_at":1800500000}}}""")!;
        var limits = ProfileLimits.FromStatusLine(line, now)!;
        Assert.Equal(new LimitWindow(12, null), limits.FiveHour);
        Assert.Equal(1800500000, limits.SevenDay?.ResetsAt);
        Assert.StartsWith("5h 12%", ProfileLimits.Label(limits, now));

        var info = FileIO.JsonObject("""{"status":"rejected","resetsAt":1800003600000,"unifiedWindows":{"five_hour":{"utilization":1,"resetsAt":1800003600000}}}""")!;
        Assert.Equal(new LimitWindow(100, null), OneShot.Limits(info, now)!.FiveHour);
        var attempt = new OneShot.Attempt();
        attempt.Read(new System.Text.Json.Nodes.JsonObject { ["type"] = "rate_limit_event", ["rate_limit_info"] = info }.ToJsonString(), now);
        Assert.Null(attempt.Rejected!.Value.ResetsAt);
    }

    [Fact]
    public void TestFullestLiveWindowCounts()
    {
        var limits = new ProfileLimits(new LimitWindow(20, 2000), new LimitWindow(91, 9000), 0);
        Assert.Equal(91, limits.Percent(1000));
        Assert.Equal("7d", limits.Blocking(1000)?.Name);
        Assert.Null(limits.Percent(9500));
    }

    [Fact]
    public void TestK01AWindowStopsCountingExactlyAtResetsAt()
    {
        const double reset = 5000;
        var limits = L(98, resets: reset);
        Assert.Equal(98, limits.Percent(reset - 1));
        Assert.Null(limits.Percent(reset));
        var config = new HopperConfig { Profiles = [P("a")] };
        var before = new Policy(config, new() { ["a"] = limits }, reset - 1);
        Assert.Null(before.Pick(config.Profiles));
        Assert.Equal("a", (before with { Now = reset }).Pick(config.Profiles)?.Name);
        Assert.Equal("a", before.NextRoom(config.Profiles)?.Profile.Name);
        Assert.Equal(reset, before.NextRoom(config.Profiles)?.At);
    }

    [Fact]
    public void TestSpendLimitCountsAsAWindow()
    {
        var input = FileIO.JsonObject("""{"rate_limits":{"spend_limit":{"used_percentage":98,"resets_at":5000}}}""")!;
        var limits = ProfileLimits.FromStatusLine(input, 1000);
        Assert.Equal(98, limits?.Percent(1000));
        var config = new HopperConfig { Profiles = [P("a"), P("b"), P("c")] };
        Assert.Null(new Policy(config, new() { ["a"] = limits!, ["b"] = L(99), ["c"] = L(99) }, 1000).Pick(config.Profiles));
    }

    [Fact]
    public void TestRelativeResetTime()
    {
        (double Minutes, string? Text)[] cases = [(5, "5M"), (99, "99M"), (100, "~2H"), (119, "~2H"), (150, "~3H"),
            (204, "~3H"), (0, null), (-3, null)];
        foreach (var (minutes, text) in cases)
            Assert.Equal(text, ProfileLimits.Relative(1000 + minutes * 60, 1000));

        Assert.Equal($"reset at {ProfileLimits.Clock(6400, 1000)} (90M)", ProfileLimits.ResetAt(6400, 1000));
        Assert.Equal($"reset at {ProfileLimits.Clock(900, 1000)}", ProfileLimits.ResetAt(900, 1000));
    }

    [Fact]
    public void TestLabelShowsResetAndStaleAge()
    {
        var limits = new ProfileLimits(new LimitWindow(86, 100_000), null, 1000);
        string Reset(double now) => ProfileLimits.ResetAt(100_000, now);
        Assert.Equal($"5h 86% · {Reset(1100)}", ProfileLimits.Label(limits, 1100));
        Assert.Equal($"5h 86% · {Reset(3700)} · sampled 45 min ago", ProfileLimits.Label(limits, 3700));
        Assert.Equal($"5h 86% · {Reset(11800)} · sampled 3 h ago", ProfileLimits.Label(limits, 11800));
        Assert.Equal("reset since last seen · sampled 27 h ago", ProfileLimits.Label(limits, 100_500));
        Assert.Equal("unknown", ProfileLimits.Label(null, 0));
    }

    [Fact]
    public void TestLimitsFromStatusLine()
    {
        var input = FileIO.JsonObject("""
            {"session_id":"s1","rate_limits":{"five_hour":{"used_percentage":23.5,"resets_at":1738425600},"spend_limit":{"used_percentage":99}}}
            """)!;
        var limits = ProfileLimits.FromStatusLine(input, 5);
        Assert.Equal(new LimitWindow(23.5, 1738425600), limits?.FiveHour);
        Assert.Null(limits?.SevenDay);
        Assert.Equal("s1", limits?.Session);
        Assert.Null(ProfileLimits.FromStatusLine(FileIO.JsonObject("""{"model":{"id":"x"}}""")!, 5));
        Assert.Equal(50, ProfileLimits.FromStatusLine(
            FileIO.JsonObject("""{"rate_limits":{"spend_limit":{"used_percentage":50}}}""")!, 5)?.Percent(5));
    }
}


public sealed class LimitResetsTests
{
    internal static readonly double Now = new DateTimeOffset(2026, 12, 14, 7, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();

    internal static string Day(double time)
    {
        var culture = CultureInfo.CurrentCulture;
        return DateTimeOffset.UnixEpoch.AddSeconds(time).ToLocalTime().ToString(
            culture.DateTimeFormat.MonthDayPattern.Replace("MMMM", "MMM", StringComparison.Ordinal), culture);
    }

    [Fact]
    public void TestNoCacheOrOldBodyOrGatewayIsNoResets()
    {
        Assert.Empty(LimitResets.Parse("""{"five_hour":{},"cedar_ember":null}"""u8.ToArray()));
        Assert.Empty(LimitResets.Parse("not json"u8.ToArray()));
        using var sandbox = new ValuesSandbox();
        Assert.Empty(LimitResets.Read(P("api", Gateway.Anthropic), sandbox.Env.Home, Now));
    }

    [Fact]
    public void TestSummaryDropsExpiredAndFlagsPaused()
    {
        var paused = new LimitResets.Grant("r", 2, Now + 86400, false);
        var expired = new LimitResets.Grant("old", 1, Now - 1, true);
        Assert.Equal($"2 limit resets · use by {Day(Now + 86400)} · not usable now", LimitResets.Summary([expired, paused], Now));
        Assert.Null(LimitResets.Summary([expired], Now));
    }

    [Fact]
    public void TestHintOnlyWhileAResetIsUsableNow()
    {
        var usable = new LimitResets.Grant("r", 1, Now + 86400, true);
        var paused = new LimitResets.Grant("p", 1, Now + 86400, false);
        var expired = new LimitResets.Grant("e", 1, Now - 1, true);
        Assert.Equal("Run /limit-reset in Claude Code on this profile", LimitResets.Hint([paused, usable], Now));
        Assert.Null(LimitResets.Hint([paused, expired], Now));
        Assert.Null(LimitResets.Hint([], Now));
    }
}

public sealed class LimitResetsFileTests
{
    [Fact]
    public void TestReadsTheProfilesCacheFileAndKeepsGrantsWithResetsLeft()
    {
        using var sandbox = new ValuesSandbox();
        var home = sandbox.Env.Home;
        var profile = new Profile("second", Path.Combine(home, ".claude-second"), true);
        var file = LimitResets.File(profile.Dir, home);
        Assert.Equal(".claude-second.usage.json", Path.GetFileName(file));

        var now = LimitResetsTests.Now;
        const string body = """
            {"five_hour":{"utilization":12},"cedar_ember":{"next_grant_id":"g-6mo","grants":[
            {"id":"g","label":"New model launch: one Fable reset","resets_left":0,"usable_now":false,"ends_at":"2027-03-09T07:59:00+00:00"},
            {"id":"g-6mo","label":"One more Fable reset at 6 months' tenure","resets_left":1,"usable_now":true,"paused":false,"ends_at":"2027-03-09T07:59:00+00:00"}]}}
            """;
        var cache = new System.Text.Json.Nodes.JsonObject { ["fetched_at"] = now, ["body"] = body };
        FileIO.Write(cache.ToJsonString(), file);
        var grants = LimitResets.Read(profile, home, now + 60);
        var grant = Assert.Single(grants);
        Assert.Equal(1, grant.Left);
        Assert.Empty(LimitResets.Read(profile, home, now + LimitResets.MaxAge));
        Assert.True(grant.UsableNow);
        Assert.Equal($"1 limit reset · use by {LimitResetsTests.Day(grant.ExpiresAt!.Value)}", LimitResets.Summary(grants, now));
    }

    [Fact]
    public void TestNoCacheOrOldBodyOrGatewayIsNoResets()
    {
        using var sandbox = new ValuesSandbox();
        Assert.Empty(LimitResets.Read(P("missing"), sandbox.Env.Home, LimitResetsTests.Now));
    }
}

public sealed class LimitsFileTests
{
    [Fact]
    public void TestSpentStoreRoundTrip()
    {
        using var sandbox = new ValuesSandbox();
        var paths = sandbox.Env.Paths;
        ExtraStore.MarkSpent("a", 500, paths);
        Assert.Equal(500, ExtraStore.SpentUntil("a", paths, 100));
        Assert.Null(ExtraStore.SpentUntil("a", paths, 600));
        ExtraStore.Clear("a", paths);
        Assert.Null(ExtraStore.SpentUntil("a", paths, 100));
    }

    [Fact]
    public void TestModelOnlyLimitMarksTheModelNotTheProfile()
    {
        using var sandbox = new ValuesSandbox();
        var paths = sandbox.Env.Paths;
        const double now = 1_800_000_000;
        var attempt = new OneShot.Attempt { Rejected = ("seven_day_opus", now + 5000) };
        var failure = new OneShot.Failure.Limit(now + 5000, true);
        OneShot.MarkFull(P("b"), failure, attempt, paths, now, "fable");
        Assert.Null(LimitStore.Read("b", paths));
        Assert.True(ModelLimits.IsFull("b", "fable", paths, now));
        Assert.True(ModelLimits.IsFull("b", "seven_day_opus", paths, now));
        Assert.False(ModelLimits.IsFull("b", "fable", paths, now + 6000));

        attempt.Rejected = ("seven_day", now + 5000);
        OneShot.MarkFull(P("b"), failure, attempt, paths, now, "fable");
        Assert.Equal(100, LimitStore.Read("b", paths)?.SevenDay?.UsedPercentage);
        attempt.Rejected = ("seven_day_sonnet", now + 5000);
        OneShot.MarkFull(P("c"), failure, attempt, paths, now);
        Assert.True(ModelLimits.IsFull("c", ModelLimits.DefaultModel, paths, now));
        Assert.Null(Profile.PauseEnd("infm", null, now));
        Assert.Equal("fable", OneShot.ModelArg(["-p", "--model", "fable"]));
        Assert.Equal("opus", OneShot.ModelArg(["--model=opus"]));
    }

    [Fact]
    public void TestL08ALowerSampleOfTheSameWindowKeepsTheHigherOne()
    {
        using var sandbox = new ValuesSandbox();
        var paths = sandbox.Env.Paths;
        const double reset = 5000;

        void Sample(double percent, double resetsAt, string session) =>
            LimitStore.Report(L(percent, resets: resetsAt) with { Session = session, SampledAt = 1000 }, "work", paths);

        Sample(96, reset, "busy");
        Assert.Equal(96, LimitStore.Read("work", paths)?.FiveHour?.UsedPercentage);
        Sample(10, reset, "idle");
        Assert.Equal(96, LimitStore.Read("work", paths)?.FiveHour?.UsedPercentage);
        Sample(10, reset + 18_000, "idle");
        Assert.Equal(10, LimitStore.Read("work", paths)?.FiveHour?.UsedPercentage);
    }

    [Fact]
    public void TestParallelReportsKeepTheHighest()
    {
        using var sandbox = new ValuesSandbox();
        var paths = sandbox.Env.Paths;
        Parallel.For(0, 40, index =>
        {
            var session = "sample-" + index.ToString(CultureInfo.InvariantCulture);
            LimitStore.Report(L(index + 1, resets: 5000) with { Session = session, SampledAt = 1000 }, "work", paths);
        });
        Assert.Equal(40, LimitStore.Read("work", paths)?.FiveHour?.UsedPercentage);
        Assert.Equal(40, FileIO.Decode<Dictionary<string, ProfileLimits>>(paths.SeenLimits("work"))?.Count);
    }

    [Fact]
    public void TestAnIdleSessionsOldNumbersDoNotReplaceNewerOnes()
    {
        using var sandbox = new ValuesSandbox();
        var paths = sandbox.Env.Paths;
        const double reset = 5000;
        LimitStore.Report(L(100, 33, reset) with { Session = "busy", SampledAt = 1000 }, "work", paths);
        var old = new ProfileLimits(new LimitWindow(40, reset - 7200), new LimitWindow(7, reset), 1000, session: "idle");
        LimitStore.Report(old, "work", paths);
        var stored = LimitStore.Read("work", paths);
        Assert.Equal(new LimitWindow(100, reset), stored?.FiveHour);
        Assert.Equal(33, stored?.SevenDay?.UsedPercentage);
        LimitStore.Report(L(week: 35, resets: reset) with { Session = "idle2", SampledAt = 1000 }, "work", paths);
        stored = LimitStore.Read("work", paths);
        Assert.Equal(35, stored?.SevenDay?.UsedPercentage);
        Assert.Equal(100, stored?.FiveHour?.UsedPercentage);
    }

    [Fact]
    public void TestAnUnchangedRedrawWritesNothing()
    {
        using var sandbox = new ValuesSandbox();
        var paths = sandbox.Env.Paths;
        var report = L(40, resets: 5000) with { Session = "a", SampledAt = 1000 };
        Assert.True(LimitStore.Report(report, "work", paths));
        LimitStore.Write(L(5, resets: 5000) with { SampledAt = 1 }, "work", paths);
        var seen = FileIO.Read(paths.SeenLimits("work"));
        Assert.False(LimitStore.Report(report with { SampledAt = 1100 }, "work", paths));
        var stored = LimitStore.Read("work", paths);
        Assert.Equal(5, stored?.FiveHour?.UsedPercentage);
        Assert.Equal(1, stored?.SampledAt);
        Assert.Equal(seen, FileIO.Read(paths.SeenLimits("work")));
    }

    [Fact]
    public void TestAnEqualValueFromANewReplyRefreshesTheSampleTime()
    {
        using var sandbox = new ValuesSandbox();
        var paths = sandbox.Env.Paths;
        LimitStore.Report(L(39, resets: 5000) with { Session = "a", SampledAt = 1000 }, "work", paths);
        LimitStore.Write(L(40, resets: 5000) with { SampledAt = 1 }, "work", paths);
        Assert.True(LimitStore.Report(L(40, resets: 5000) with { Session = "a", SampledAt = 1100 }, "work", paths));
        Assert.True(LimitStore.Read("work", paths)?.SampledAt > 1);
    }

    [Fact]
    public void TestALimitResetSeenByOneSessionIsTaken()
    {
        using var sandbox = new ValuesSandbox();
        var paths = sandbox.Env.Paths;
        LimitStore.Report(L(95, resets: 5000) with { Session = "a", SampledAt = 1000 }, "work", paths);
        LimitStore.Report(L(5, resets: 5000) with { Session = "a", SampledAt = 1100 }, "work", paths);
        Assert.Equal(5, LimitStore.Read("work", paths)?.FiveHour?.UsedPercentage);
    }

    [Fact]
    public void TestResetTimesAMinuteApartAreOneWindow()
    {
        using var sandbox = new ValuesSandbox();
        var paths = sandbox.Env.Paths;
        LimitStore.Report(L(90, resets: 5000) with { Session = "a", SampledAt = 1000 }, "work", paths);
        LimitStore.Report(L(10, resets: 5059) with { Session = "b", SampledAt = 1000 }, "work", paths);
        Assert.Equal(90, LimitStore.Read("work", paths)?.FiveHour?.UsedPercentage);
        LimitStore.Report(L(10, resets: 5061) with { Session = "c", SampledAt = 1000 }, "work", paths);
        Assert.Equal(10, LimitStore.Read("work", paths)?.FiveHour?.UsedPercentage);
    }

    [Fact]
    public void TestAGuessedResetGivesWayToARealSample()
    {
        using var sandbox = new ValuesSandbox();
        var paths = sandbox.Env.Paths;
        OneShot.MarkFull(P("work"), new OneShot.Failure.Limit(null, false), new OneShot.Attempt { Exit = 1 }, paths, 1000);
        Assert.Equal(100, LimitStore.Read("work", paths)?.FiveHour?.UsedPercentage);
        LimitStore.Report(L(20, resets: 2200) with { Session = "a", SampledAt = 1000 }, "work", paths);
        Assert.Equal(20, LimitStore.Read("work", paths)?.FiveHour?.UsedPercentage);
    }

    [Fact]
    public void TestTheLastSpendReportWins()
    {
        using var sandbox = new ValuesSandbox();
        var paths = sandbox.Env.Paths;
        var full = new ProfileLimits(null, null, 1000, new LimitWindow(100, 5000), "a");
        var higherCap = new ProfileLimits(null, null, 1100, new LimitWindow(30, 5000), "b");
        LimitStore.Report(full, "work", paths);
        LimitStore.Report(higherCap, "work", paths);
        Assert.Equal(30, LimitStore.Read("work", paths)?.SpendLimit?.UsedPercentage);
        Assert.False(LimitStore.Report(full with { SampledAt = 1200 }, "work", paths));
        Assert.Equal(30, LimitStore.Read("work", paths)?.SpendLimit?.UsedPercentage);
    }

    [Fact]
    public void ReportsSeparateASampleFromARedraw()
    {
        using var sandbox = new ValuesSandbox();
        var paths = sandbox.Env.Paths;
        var first = L(96, 10, 2000) with { SampledAt = 1000, Session = "s" };
        Assert.True(LimitStore.Report(first, "a", paths));
        Assert.False(LimitStore.Report(first with { SampledAt = 1050 }, "a", paths));

        var older = L(80, 20, 2000) with { SampledAt = 1100, Session = "other" };
        Assert.True(LimitStore.Report(older, "a", paths));
        var stored = LimitStore.Read("a", paths);
        Assert.Equal(first.FiveHour, stored?.FiveHour);
        Assert.Equal(older.SevenDay, stored?.SevenDay);
        Assert.Equal("other", stored?.Session);
    }
}
