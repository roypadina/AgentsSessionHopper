using System.Globalization;
using System.Text;
using System.Text.Json;
using SessionHopper.Platform;
using static SessionHopper.Tests.WarmupFixture;

namespace SessionHopper.Tests;

public sealed class WarmupTests : IDisposable
{
    private readonly CultureInfo culture = CultureInfo.CurrentCulture;

    public WarmupTests() => CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
    public void Dispose() => CultureInfo.CurrentCulture = culture;

    [Fact]
    public void TestExampleDayStart0800Lead2h()
    {
        var effective = Eff(e => e.Time = 6 * 60);
        Assert.True(IsSend(Decide(effective, Facts(effective, At(6))), "planned"));
        Assert.Equal(new Warmup.Verdict.Wait(At(11, 1), "window open until 11:01, then a window reset while you work"),
            Decide(effective, Facts(effective, At(9), new Warmup.WindowState.Open(At(11, 1)), active: true)));
        Assert.True(IsSend(Decide(effective, Facts(effective, At(11, 1), active: true,
            change: f => f.State.Sends = [new(At(6), "planned", "started")])), "reset"));
        Assert.True(IsSend(Decide(effective, Facts(effective, At(16, 1), active: true,
            change: f => f.State.Sends = [new(At(6), "planned", "started")])), "reset"));
    }

    [Fact]
    public void TestAgentsUntil0730WindowEnds0740SendsAt0741()
    {
        var effective = Eff();
        Assert.Equal(new Warmup.Verdict.Wait(At(7, 41), "window open until 07:41, then planned start, 120 min before 09:00"),
            Decide(effective, Facts(effective, At(7, 31), new Warmup.WindowState.Open(At(7, 41)))));
        Assert.True(IsSend(Decide(effective, Facts(effective, At(7, 41))), "planned"));
    }

    [Fact]
    public void TestResetAt0230IsBlockedBecauseItWouldCoverThe0700Start()
    {
        var effective = Eff();
        Assert.Equal(new Warmup.Verdict.Wait(At(7), "planned send at 07:00"),
            Decide(effective, Facts(effective, At(2, 31), active: true)));
        Assert.True(IsSend(Decide(effective, Facts(effective, At(7))), "planned"));
    }

    [Fact]
    public void TestResetAt0100SendsBecauseItEndsBeforeTheStart()
    {
        var effective = Eff();
        Assert.True(IsSend(Decide(effective, Facts(effective, At(1, 1), active: true)), "reset"));
    }

    [Fact]
    public void TestEveningResetWithNobodyWorkingSendsNothing()
    {
        var effective = Eff();
        Assert.Equal(new Warmup.Verdict.Wait(At(7, day: 8), "planned send at Tue 07:00"),
            Decide(effective, Facts(effective, At(21, 41))));
    }

    [Fact]
    public void TestDayOffSendsNothing()
    {
        var effective = Eff(e => e.Days = [2, 3, 4, 5, 6]);
        Assert.Equal(new Warmup.Verdict.Wait(At(7, day: 14), "planned send at Mon 07:00"),
            Decide(effective, Facts(effective, At(7, day: 12))));
        var none = Eff(e => e.Time = null);
        Assert.Equal(new Warmup.Verdict.Skip("nothing planned"), Decide(none, Facts(none, At(7))));
    }

    [Fact]
    public void TestOnePlannedSendPerSlotEvenWithALongLead()
    {
        var effective = Eff(e => e.Lead = 270);
        var facts = Facts(effective, At(12, 1), change: f => f.State.Sends = [new(At(7), "planned", "started")]);
        Assert.False(IsSend(Decide(effective, facts), "planned"), "The 07:00 slot already sent.");
    }

    [Fact]
    public void TestEachGuardAlone()
    {
        var effective = Eff();
        var now = At(7);
        Assert.Equal(new Warmup.Verdict.Skip("API-key profile, no 5-hour window"),
            Warmup.Decide(effective, Facts(effective, now), gateway: true));
        Assert.Equal(new Warmup.Verdict.Skip("off"), Decide(Eff(e => e.Enabled = false), Facts(effective, now)));
        Assert.Equal(new Warmup.Verdict.Skip("profile paused"), Decide(effective, Facts(effective, now, change: f => f.Paused = true)));
        Assert.Equal(new Warmup.Verdict.Skip("weekly limit 97%"), Decide(effective, Facts(effective, now, change: f => { f.Weekly = 97; f.Park = 97; })));
        Assert.True(IsSend(Decide(effective, Facts(effective, now, change: f => { f.Weekly = 96; f.Park = 97; })), "planned"));
        Assert.Equal(new Warmup.Verdict.Skip("window open until 11:00"),
            Decide(effective, Facts(effective, now, new Warmup.WindowState.Open(now + 4 * Hour))));
        Assert.Equal(new Warmup.Verdict.Skip("a session on it is busy; its next request opens the window"),
            Decide(effective, Facts(effective, now, change: f => f.BusyHere = true)));
        var four = Enumerable.Range(1, 4).Select(n => new WarmupState.Send(now - n * Hour, "reset", "started")).ToList();
        Assert.Equal(new Warmup.Verdict.Skip("4 sends in the last 24 h"),
            Decide(effective, Facts(effective, now, change: f => f.State.Sends = four)));
        Assert.Equal(new Warmup.Verdict.Wait(now + 300, "retry after a failed send"),
            Decide(effective, Facts(effective, now, change: f => f.State.BackoffUntil = now + 300)));
        Assert.Equal(new Warmup.Verdict.Skip("not logged in until 08:00"),
            Decide(effective, Facts(effective, now, change: f => { f.State.DisabledUntil = now + Hour; f.State.DisabledWhy = "not logged in"; })));
        Assert.Equal(new Warmup.Verdict.Skip("auto-paused: x"),
            Decide(effective, Facts(effective, now, change: f => f.State.AutoPaused = "x")));
    }

    [Fact]
    public void TestNoLiveWeeklySampleSendsNothing()
    {
        var effective = Eff();
        Assert.Equal(new Warmup.Verdict.Skip("no weekly usage sample yet"),
            Decide(effective, Facts(effective, At(7, 1), change: f => f.Weekly = null)));
        Assert.Equal(new Warmup.Verdict.Skip("no weekly usage sample yet"),
            Decide(effective, Facts(effective, At(11, 1), active: true, change: f => f.Weekly = null)));
    }

    [Fact]
    public void TestFailedSendCountsTowardTheCapOnlyWhenItReachedAnthropic()
    {
        var state = new WarmupState.Profile
        {
            Sends = [new(At(6), "planned", "failed"), new(At(7), "reset", "failed", At(12))],
        };
        Assert.Equal(1, state.SendsWithin(86400, At(8)));
    }

    [Fact]
    public void TestStatusLineSampleWithoutFiveHourIsUnknownNotClosed()
    {
        var now = At(10);
        var state = new WarmupState.Profile();
        var statusLine = new ProfileLimits(null, new LimitWindow(40, now + 86400), now - 600, session: "abc");
        var window = Warmup.GetWindowState(statusLine, state, now, 60);
        Assert.Equal(new Warmup.WindowState.Unknown(now - 600 + 5 * Hour + 60), window);
        var effective = Eff();
        Assert.False(IsSend(Decide(effective, Facts(effective, now, window, active: true)), "reset"));
        Assert.Equal(new Warmup.WindowState.Closed(), Warmup.GetWindowState(statusLine, state, now + 5 * Hour, 60));
        var probe = new ProfileLimits(null, new LimitWindow(40, now + 86400), now - 60);
        Assert.Equal(new Warmup.WindowState.Closed(), Warmup.GetWindowState(probe, state, now, 60));
        var sent = new WarmupState.Profile { Sends = [new(now - Hour, "planned", "started", now + 4 * Hour)] };
        Assert.Equal(new Warmup.WindowState.Open(now + 4 * Hour + 60), Warmup.GetWindowState(statusLine, sent, now, 60));
        Assert.Equal(new Warmup.WindowState.Closed(), Warmup.GetWindowState(null, state, now, 60));
    }

    [Fact]
    public void TestFixedSlotsFollowDaysAndDST()
    {
        var effective = Eff(e => e.Days = [6]);
        var now = At(5, day: 27, month: 3);
        var slots = Warmup.Slots(effective, new Dictionary<int, Warmup.Learned>(), now, Cal).Local;
        Assert.Equal([At(7, day: 27, month: 3)], slots.Select(slot => slot.P));
        Assert.Equal(At(9, day: 27, month: 3), slots.FirstOrDefault()?.S);
    }

    [Fact]
    public void TestLearnMedianLearningAndOff()
    {
        var now = At(5);
        var mondays = new[] { 30, 23, 16, 9, 2 }.Select(day => At(8, 40 + day % 7, day, 11))
            .Append(At(9, 20, day: 26, month: 10));
        var extra = new[] { At(3, 30, day: 30, month: 11), At(15, day: 23, month: 11) };
        var learned = Warmup.Learn(mondays.Concat(extra).ToArray(), At(0, day: 20, month: 10), now, Cal);
        var monday = Assert.IsType<Warmup.Learned.Usual>(learned[2]);
        Assert.Equal(6, monday.K);
        Assert.Equal(6, monday.M);
        Assert.Equal(9 * 60 + 20, monday.Hi);
        Assert.Equal(8 * 60 + 42, monday.Minute);
        Assert.IsType<Warmup.Learned.Off>(learned[1]);

        var fresh = Warmup.Learn([], now - 3 * 86400, now, Cal);
        Assert.Equal(new Warmup.Learned.Learning(0), fresh[2]);
        Assert.Equal(new Warmup.Learned.Learning(0), Warmup.Learn([], null, now, Cal)[2]);

        var effective = Eff(e => { e.Mode = "smart"; e.Time = null; });
        Assert.Equal(At(6, 42), Warmup.Slots(effective, learned, now, Cal).Local.Find(slot => slot.S > now)?.P);
        effective.Time = 7 * 60;
        Assert.Equal(At(7), Warmup.Slots(effective, fresh, now, Cal).Local.Find(slot => slot.P > now)?.P);
        effective.Time = null;
        Assert.Empty(Warmup.Slots(effective, fresh, now, Cal).Local);
        Assert.Equal("Mon 08:42 (6 of 6, 08:42-09:20)", Warmup.Describe(learned, null)[1]);
    }

    [Fact]
    public void TestTwoUnusedMorningsPausePlannedSends()
    {
        var state = new WarmupState.Profile
        {
            Sends = [new(At(7, day: 5), "planned", "started"), new(At(7, day: 6), "planned", "started")],
        };
        Assert.True(Warmup.Vacation(state, At(22, day: 4), Cal));
        Assert.False(Warmup.Vacation(state, At(9, day: 5), Cal));
        var effective = Eff();
        Assert.Equal(new Warmup.Verdict.Skip("planned sends paused: two unused mornings (resumes at your next prompt)"),
            Decide(effective, Facts(effective, At(7), change: f => { f.State = state; f.Vacation = true; })));
    }

    [Fact]
    public void TestScheduledDeliverySendsNoPlannedPingButKeepsClearOfItsSlot()
    {
        var effective = Eff(e => { e.Delivery = "scheduled"; e.ScheduledTime = 6 * 60; });
        Assert.Equal(new Warmup.Verdict.Skip("nothing planned"), Decide(effective, Facts(effective, At(7))));
        Assert.Equal(new Warmup.Verdict.Skip("nothing planned"), Decide(effective, Facts(effective, At(2, 31), active: true)));
        Assert.True(IsSend(Decide(effective, Facts(effective, At(0, 59), active: true)), "reset"));
        var noFollow = effective with { FollowResetsWhenScheduled = false };
        Assert.False(IsSend(Decide(noFollow, Facts(noFollow, At(0, 59), active: true)), "reset"));
    }

    [Fact]
    public void TestBothDeliveryUsesTheEarlierSlot()
    {
        var effective = Eff(e => { e.Delivery = "both"; e.ScheduledTime = 5 * 60; });
        Assert.True(IsSend(Decide(effective, Facts(effective, At(7))), "planned"));
        Assert.False(IsSend(Decide(effective, Facts(effective, At(0, 30), active: true)), "reset"));
    }

    [Fact]
    public void TestScheduledCheck()
    {
        var job = At(6);
        var now = At(9);
        Assert.Equal("scheduled 06:00: matched (window began 06:00)",
            Warmup.ScheduledCheck([job], new ProfileLimits(new LimitWindow(3, At(11)), null, At(8)), now, Cal));
        Assert.Equal("scheduled 06:00: window began 07:30, not at the scheduled time",
            Warmup.ScheduledCheck([job], new ProfileLimits(new LimitWindow(3, At(12, 30)), null, At(8)), now, Cal));
        Assert.Equal("scheduled 06:00: not seen yet (no usage sample since)",
            Warmup.ScheduledCheck([job], new ProfileLimits(new LimitWindow(3, At(5)), null, At(4)), now, Cal));
    }

    [Fact]
    public void TestVerification()
    {
        var now = At(7, 41);
        var record = new WarmupState.Send(now, "planned", "failed");
        string Result(OneShot.Attempt attempt) => Warmup.Verify(attempt, record, now, Cal).Record.Result;
        Assert.Equal("started", Result(Attempt(Event("allowed", At(12, 40)), Ok)));
        Assert.Equal("open", Result(Attempt(Event("allowed", At(9)), Ok)));
        Assert.Equal("rejected", Result(Attempt(Event("rejected", At(12, 40)))));
        Assert.Equal("no-window", Result(Attempt(Event("allowed", null), Ok)));
        Assert.Equal("login", Result(new OneShot.Attempt { Exit = 1, Stderr = "Not logged in · Please run /login" }));
        Assert.Equal("failed", Result(new OneShot.Attempt()));
        string Over(string status, bool usingOverage) => Event(status, At(12, 40),
            $",\"overageStatus\":\"allowed\",\"isUsingOverage\":{(usingOverage ? "true" : "false")}");
        Assert.Equal("overage", Result(Attempt(Over("rejected", false), Ok)));
        Assert.Equal("overage", Result(Attempt(Over("allowed", true), Ok)));
        Assert.Equal("started", Result(Attempt(Over("allowed_warning", false), Ok)));
    }

    [Fact]
    public void TestSelfCheckPausesAfterTwoMismatches()
    {
        var state = new WarmupState.Profile { Sends = [new(At(6), "planned", "started", At(11))] };
        ProfileLimits Sample(double sampled, double reset) => new(new LimitWindow(5, reset), null, sampled, session: "s");
        Assert.Null(Warmup.SelfCheck(ref state, Sample(At(6, 5), At(13))));
        Assert.Null(Warmup.SelfCheck(ref state, Sample(At(11, 30), At(16))));
        Assert.Null(state.Sends[0].Checked);
        Assert.Null(Warmup.SelfCheck(ref state, Sample(At(8), At(11, 1))));
        Assert.True(state.Sends[0].Checked);
        state.Sends.Add(new(At(12), "reset", "started", At(17)));
        Assert.Null(Warmup.SelfCheck(ref state, Sample(At(13), At(18))));
        Assert.Equal(1, state.Mismatches);
        state.Sends.Add(new(At(18), "reset", "started", At(23)));
        Assert.NotNull(Warmup.SelfCheck(ref state, Sample(At(19), At(21))));
        Assert.NotNull(state.AutoPaused);

        var probe = new WarmupState.Profile { Sends = [new(At(6), "planned", "started", At(11))] };
        Warmup.SelfCheck(ref probe, new ProfileLimits(new LimitWindow(5, At(13)), null, At(8)));
        Assert.Null(probe.Sends[0].Checked);
    }

    [Fact]
    public void TestOldConfigLoadsAndOverridesResolveFieldByField()
    {
        var (config, updated) = OldConfig();
        Assert.Equal(new WarmupSettings(), config.Warmup);
        Assert.False(config.WarmupFor(config.Profiles[0]).Enabled);
        Assert.False(config.WarmupOn);
        var effective = updated.WarmupFor(updated.Profiles[0]);
        Assert.Equal([60, 390], new int?[] { effective.Lead, effective.Time });
        Assert.True(effective.Enabled);
        Assert.Equal("both", effective.Delivery);
        Assert.Equal(4, effective.MaxPerDay);
        Assert.False(updated.WarmupFor(new Profile("or", "gateway", true, Gateway.OpenRouter)).Enabled);
        Assert.Equal([1, 2, 6], Warmup.ParseDays("sun,Mon,fri"));
        Assert.Null(Warmup.ParseDays("all"));
        Assert.Throws<HopperException>(() => Warmup.ParseDays("someday"));
    }
}

public sealed class WarmupLaterTests
{
    [Fact]
    public void TestOldConfigRejectsAnInvalidWarmupModeOnSave()
    {
        using var box = new RunTestFolder();
        var (_, updated) = OldConfig();
        updated.Warmup.Mode = "sometimes";
        Assert.Throws<HopperException>(() => updated.Save(box.Env.Paths));
    }

    [Fact]
    public void TestHookRecordsActivityAndStartsOnlyWhileOn()
    {
        using var box = new RunTestFolder();
        const string session = "22222222-2222-2222-2222-222222222222";
        var env = box.Env;
        env.Vars["SESSIONHOPPER_SESSION_ID"] = session;
        env.Vars["SESSIONHOPPER_PROFILE"] = "wu-a";
        var config = new HopperConfig { Profiles = [new("wu-a", Path.Combine(env.Home, "first"), true)] };
        config.Save(env.Paths);
        var prompt = Encoding.UTF8.GetBytes($$"""{"hook_event_name":"UserPromptSubmit","session_id":"{{session}}"}""");
        HookHandler.Handle(prompt, env, installedProfile: null);
        Assert.False(FileIO.Exists(env.Paths.WarmupActivity));
        config.Warmup.Enabled = true;
        config.Save(env.Paths);
        HookHandler.Handle(prompt, env, installedProfile: null);
        Assert.Single(Warmup.Starts(env.Paths));
        HookHandler.Handle(prompt, env, installedProfile: null);
        Assert.Single(Warmup.Starts(env.Paths));
        File.SetLastWriteTimeUtc(env.Paths.WarmupActivity, DateTime.UtcNow.AddHours(-4));
        HookHandler.Handle(prompt, env, installedProfile: null);
        Assert.Equal(2, Warmup.Starts(env.Paths).Count);
        Warmup.Forget(env.Paths);
        Assert.Empty(Warmup.Starts(env.Paths));

        config.Profiles.Add(new Profile("wu-or", Path.Combine(env.Home, "gateway"), true, Gateway.OpenRouter));
        config.Save(env.Paths);
        env.Vars["SESSIONHOPPER_PROFILE"] = "wu-or";
        HookHandler.Handle(prompt, env, installedProfile: null);
        Assert.False(FileIO.Exists(env.Paths.WarmupActivity));
        Assert.Empty(Warmup.Starts(env.Paths));
    }

    [Fact]
    public void TestTickSendsOnlyToDueClaudeProfilesRespectsCapAndPreview()
    {
        using var stub = new Stub();
        var now = FileIO.Now();
        var local = TimeZoneInfo.ConvertTime(DateTimeOffset.UnixEpoch.AddSeconds(now), Cal);
        stub.Config(config =>
        {
            config.Profiles = [stub.Profile("wu-a"), stub.Profile("wu-b"), stub.Profile("wu-or", Gateway.OpenRouter)];
            config.Warmup = new WarmupSettings { Enabled = true, Mode = "fixed", Time = Warmup.Hhmm(local.Hour * 60 + local.Minute) };
            config.Profiles[1].Warmup = new WarmupSettings { Enabled = false };
        });
        stub.Reset = Math.Floor(now / 600) * 600 + Warmup.Window;
        var week = new LimitWindow(30, 4102444800);
        stub.Limits(new ProfileLimits(null, week, now - 7200));
        var first = stub.Tick(now);
        var launch = Assert.Single(stub.Launches);
        Assert.Equal(["--model", "haiku"], launch.Args.Skip(1).Take(2));
        Assert.StartsWith(stub.Profile("wu-a").Dir, launch.Env!["CLAUDE_CONFIG_DIR"], StringComparison.Ordinal);
        var last = EventLog.Read(stub.Env.Paths).LastOrDefault();
        Assert.Equal("warmup", last?.Type);
        Assert.Equal("planned", last?.Trigger);
        Assert.Equal("started", WarmupState.Load(stub.Env.Paths).Profiles.GetValueOrDefault("wu-a")?.Sends.LastOrDefault()?.Result);
        stub.Tick(now + 60);
        Assert.Single(stub.Launches);
        var refused = stub.Tick(now + 120, "wu-a");
        Assert.Contains("refused, its window is open", Assert.IsType<string>(refused.Lines.FirstOrDefault()), StringComparison.Ordinal);
        Assert.Single(stub.Launches);

        stub.Reset = now + 2 * Hour;
        var manual = stub.Tick(now + 180, "wu-b");
        Assert.Equal([$"wu-b: already open until {Warmup.Clock(now + 2 * Hour, now, Cal)}"], manual.Lines);
        Assert.Equal(2, stub.Launches.Count);

        stub.Config(config => config.Warmup.DryRun = true);
        FileIO.Remove(stub.Env.Paths.WarmupState);
        stub.Limits(new ProfileLimits(null, week, now));
        var preview = stub.Tick(now);
        Assert.Contains("preview: would send", Assert.IsType<string>(preview.Lines.FirstOrDefault()), StringComparison.Ordinal);
        stub.Tick(now + 60);
        Assert.Equal(2, stub.Launches.Count);
        Assert.Single(EventLog.Read(stub.Env.Paths), entry => entry.Detail?.StartsWith("preview", StringComparison.Ordinal) == true);

        stub.Config(config => config.Warmup.DryRun = false);
        stub.Reset = Math.Floor(now / 600) * 600 + Warmup.Window;
        var context = Warmup.Context.Load(stub.Env, now + 120, Cal);
        Assert.Equal(new Warmup.WindowState.Closed(), context.Facts(context.Config.Profiles[0]).Window);
        stub.Tick(now + 120, "wu-a");
        Assert.Equal(3, stub.Launches.Count);

        stub.Config(config => config.Warmup.MaxPerDay = 1);
        stub.Limits(new ProfileLimits(null, week, now));
        var state = WarmupState.Load(stub.Env.Paths);
        state.Profiles["wu-a"].Sends = [new(now - Hour, "reset", "started", now - 60)];
        state.Save(stub.Env.Paths);
        FileIO.Touch(stub.Env.Paths.WarmupActivity);
        stub.Tick(now + 180);
        Assert.Equal(3, stub.Launches.Count);
    }

    [Fact]
    public void TestManualSendRefusedOnAWeeklyFullAccount()
    {
        using var stub = new Stub();
        var now = FileIO.Now();
        stub.Config(config => config.Profiles = [stub.Profile("wu-a")]);
        stub.Limits(new ProfileLimits(null, new LimitWindow(98, now + 86400), now));
        Assert.Equal(["wu-a: refused, weekly limit 98%"], stub.Tick(now, "wu-a").Lines);
        Assert.Empty(stub.Launches);
    }

    [Fact]
    public void TestExpiredWeeklySampleCountsAsResetAndAllowsAPlannedSend()
    {
        using var stub = new Stub();
        var now = At(7, 5);
        stub.Config(config =>
        {
            config.Profiles = [stub.Profile("wu-a")];
            config.Warmup = new WarmupSettings { Enabled = true, Mode = "fixed", Time = "07:05" };
        });
        stub.Limits(new ProfileLimits(null, new LimitWindow(99, now - 60), now - 8 * 86400));
        var context = Warmup.Context.Load(stub.Env, now, Cal);
        var profile = context.Config.Profiles[0];
        Assert.Equal(0, context.Facts(profile).Weekly);
        Assert.True(IsSend(context.Verdict(profile), "planned"));
    }

    [Fact]
    public void TestManualSendRefusedWhileOffForAWhile()
    {
        using var stub = new Stub();
        var now = FileIO.Now();
        stub.Config(config => config.Profiles = [stub.Profile("wu-a")]);
        var state = new WarmupState();
        state.Profiles["wu-a"] = new WarmupState.Profile { DisabledUntil = now + 3600, DisabledWhy = "not logged in" };
        state.Save(stub.Env.Paths);
        Assert.Equal([$"wu-a: refused, not logged in until {Warmup.Clock(now + 3600, now, Cal)}"], stub.Tick(now, "wu-a").Lines);
        Assert.Empty(stub.Launches);
    }

    [Fact]
    public void TestProbeGate()
    {
        using var stub = new Stub();
        var now = At(2, 31);
        stub.Config(config =>
        {
            config.Profiles = [stub.Profile("wu-a")];
            config.Warmup = new WarmupSettings { Enabled = true, Mode = "fixed", Time = "07:00" };
        });
        var profiles = HopperConfig.Load(stub.Env.Paths).Profiles;
        Assert.Empty(Warmup.GateProbes(profiles, stub.Env, now, Cal));
        Assert.Single(Warmup.GateProbes(profiles, stub.Env, At(14), Cal));
        stub.Limits(new ProfileLimits(new LimitWindow(1, now + 3600), null, now));
        Assert.Single(Warmup.GateProbes(profiles, stub.Env, now, Cal));
    }

    private sealed class Stub : IDisposable
    {
        private readonly RunTestFolder box = new();
        private readonly Terminator stop;
        internal HopperEnvironment Env { get; }
        internal List<FakeRunProcesses.Launch> Launches { get; } = [];
        internal double Reset { get; set; }

        internal Stub()
        {
            Env = box.Env;
            stop = new Terminator(new FakeRunProcesses(launch =>
            {
                Launches.Add(launch);
                return new FakeRunChild((input, output, _) =>
                {
                    input.CopyTo(Stream.Null);
                    output.Write(Encoding.UTF8.GetBytes(Event("allowed", Reset, weekly: true) + "\n" + Ok + "\n"));
                    return 0;
                });
            }), handleSignals: false);
        }

        internal Profile Profile(string name, string? kind = null)
        {
            var dir = Path.Combine(Env.Home, "profile-" + name);
            Directory.CreateDirectory(dir);
            return new Profile(name, dir, true, kind);
        }

        internal void Config(Action<HopperConfig> edit)
        {
            var config = HopperConfig.Load(Env.Paths);
            edit(config);
            config.Save(Env.Paths);
        }

        internal void Limits(ProfileLimits limits) => FileIO.Encode(limits, Env.Paths.Limits("wu-a"));
        internal Warmup.TickResult Tick(double now, string? force = null) =>
            Warmup.Tick(Env, stop, now, force, source: force is null ? "engine" : "cli", cal: Cal);

        public void Dispose()
        {
            stop.Dispose();
            box.Dispose();
        }
    }
}

[CollectionDefinition("Wake environment", DisableParallelization = true)]
public sealed class WakeEnvironmentCollection;

[Collection("Wake environment")]
public sealed class WakeHookLaterTests
{
    [Fact]
    public async Task TestOnWakeRunsTheCommandWithTheWakeEvent()
    {
        using var box = new RunTestFolder();
        var paths = box.Env.Paths;
        var output = Path.Combine(box.Root, "wake.log");
        EventLog.Wake(paths);
        var config = new HopperConfig
        {
            OnWake = IsPowerShell()
                ? $"[IO.File]::WriteAllText({PowerShellQuote(output)}, $env:SESSIONHOPPER_EVENT + [char]10)"
                : $"printf '%s\\n' \"$SESSIONHOPPER_EVENT\" > {FileIO.ShellQuote(output)}",
        };
        config.Save(paths);
        Assert.Equal(config.OnWake, HopperConfig.Load(paths).OnWake);
        EventLog.Wake(paths);
        Assert.Equal("wake\n", await ReadWakeFile(output, "wake\n"));
    }

    [Fact]
    public async Task TestOnWakeDropsTheSessionTheAppWasOpenedFrom()
    {
        using var box = new RunTestFolder();
        var paths = box.Env.Paths;
        var output = Path.Combine(box.Root, "wake-env.log");
        var temp = output + ".tmp";
        var variables = new Dictionary<string, string> { ["ZMX_SESSION"] = "S1-P1-G1", ["GHOSTEX_GLOBAL_SESSION_REF"] = "S1:P1:G1", ["HOME"] = box.Env.Home };
        var previous = variables.Keys.ToDictionary(key => key, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var (key, value) in variables) Environment.SetEnvironmentVariable(key, value);
            var config = new HopperConfig
            {
                OnWake = IsPowerShell()
                    ? $"[IO.File]::WriteAllLines({PowerShellQuote(temp)}, [string[]](Get-ChildItem Env: | ForEach-Object {{ $_.Name + '=' + $_.Value }})); [IO.File]::Move({PowerShellQuote(temp)}, {PowerShellQuote(output)})"
                    : $"env > {FileIO.ShellQuote(temp)} && mv {FileIO.ShellQuote(temp)} {FileIO.ShellQuote(output)}",
            };
            config.Save(paths);
            EventLog.Wake(paths);
            var text = Assert.IsType<string>(await ReadWakeFile(output));
            Assert.Contains("SESSIONHOPPER_EVENT=wake", text, StringComparison.Ordinal);
            Assert.Contains("HOME=", text, StringComparison.Ordinal);
            Assert.DoesNotContain("ZMX_SESSION", text, StringComparison.Ordinal);
            Assert.DoesNotContain("GHOSTEX_", text, StringComparison.Ordinal);
        }
        finally
        {
            foreach (var (key, value) in previous) Environment.SetEnvironmentVariable(key, value);
        }
    }

    private static bool IsPowerShell()
    {
        var env = EventLog.WakeVariables.Select(key => (Key: key, Value: Environment.GetEnvironmentVariable(key)))
            .Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value!, HopperEnvironment.VariableComparer);
        var (exe, _) = Os.Processes.UserShell("", env);
        return Path.GetFileNameWithoutExtension(exe) is "powershell" or "pwsh";
    }

    private static string PowerShellQuote(string path) => "'" + path.Replace("'", "''") + "'";

    private static async Task<string?> ReadWakeFile(string path, string? expected = null)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        string? text;
        while ((text = FileIO.ReadString(path)) is null || (expected is not null && text != expected))
        {
            if (DateTime.UtcNow >= deadline) break;
            await Task.Delay(50);
        }
        return text;
    }
}

internal static class WarmupFixture
{
    internal static readonly TimeZoneInfo Cal = TimeZoneInfo.FindSystemTimeZoneById("Asia/Jerusalem");
    internal const double Hour = 3600;
    internal const string Ok = """{"type":"result","subtype":"success","is_error":false,"result":"ok"}""";

    internal static double At(int hour, int minute = 0, int day = 7, int month = 12)
    {
        var time = new DateTime(2026, month, day, hour, minute, 0);
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(time, Cal)).ToUnixTimeSeconds();
    }

    internal static WarmupEffective Eff(Action<WarmupEffective>? change = null)
    {
        var effective = new WarmupEffective { Enabled = true, Mode = "fixed", Time = 7 * 60 };
        change?.Invoke(effective);
        return effective;
    }

    internal static Warmup.Facts Facts(WarmupEffective effective, double now, Warmup.WindowState? window = null, bool active = false,
        Action<Warmup.Facts>? change = null)
    {
        var (local, cloud) = Warmup.Slots(effective, new Dictionary<int, Warmup.Learned>(), now, Cal);
        var facts = new Warmup.Facts(now)
        {
            Weekly = 10, Window = window ?? new Warmup.WindowState.Closed(), Active = active,
            Local = local, Cloud = cloud, ClockZone = Cal,
        };
        change?.Invoke(facts);
        return facts;
    }

    internal static Warmup.Verdict Decide(WarmupEffective effective, Warmup.Facts facts) => Warmup.Decide(effective, facts);
    internal static bool IsSend(Warmup.Verdict verdict, string trigger) => verdict is Warmup.Verdict.Send send && send.Trigger == trigger;

    internal static OneShot.Attempt Attempt(params string[] lines)
    {
        var attempt = new OneShot.Attempt();
        foreach (var line in lines) attempt.Read(line, 0);
        return attempt;
    }

    internal static string Event(string status, double? reset, string extra = "", bool weekly = false)
    {
        var five = reset is double at
            ? FormattableString.Invariant($"\"five_hour\":{{\"utilization\":0,\"resetsAt\":{(long)at}}}") : null;
        var week = weekly || reset is null ? "\"seven_day\":{\"utilization\":0.3,\"resetsAt\":4102444800}" : null;
        var windows = string.Join(",", new[] { five, week }.OfType<string>());
        return $"{{\"type\":\"rate_limit_event\",\"rate_limit_info\":{{\"status\":\"{status}\"{extra},\"unifiedWindows\":{{{windows}}}}}}}";
    }

    internal static (HopperConfig Original, HopperConfig Updated) OldConfig()
    {
        var config = JsonSerializer.Deserialize("""{"profiles":[{"name":"a","dir":"first","exportConfigDir":true}],"suggestThreshold":80}""",
            CoreJson.Compact.HopperConfig)!;
        return (config, config with
        {
            Warmup = config.Warmup with { Enabled = true, LeadMinutes = 90, Time = "06:30" },
            Profiles = [config.Profiles[0] with { Warmup = new WarmupSettings { LeadMinutes = 60, Delivery = "both" } }],
        });
    }
}
