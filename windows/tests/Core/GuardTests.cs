using static SessionHopper.IdleGuard;

namespace SessionHopper.Tests;

// test_IG27_promptOriginTable belongs to Transcripts.
// testPromptsBecomeCandidatesOnlyWhenTheyCouldBeANewRequest,
// testPromptDropsAPendingWakeAndUnscopedSessionsWriteNothing and
// testClearStartsUnarmedAndKeepsGuardOff belong to HookHandler.
// testWaiterExitsAtOnceWhenItIsNotOurs, testWaiterClaimsTheWakeOnceAndReportsItsText
// and testNewestWaiterWinsAndAMovedLaunchEndsIt belong to GuardWaiter.
// test_IG26_settingsJSONAddsTheWaiterOnlyWhenAsked belongs to LaunchPlan.
public sealed class GuardTests
{
    [Fact]
    public void TestConfigDefaultsAndOldFileDecode()
    {
        var config = HopperConfig.Decode("""{"suggestThreshold":80}"""u8.ToArray());
        Assert.True(config.IdleGuard);
        Assert.Equal(20, config.GuardIdleMinutes);
        Assert.Equal(80, config.SuggestThreshold);
    }

    [Fact]
    public void TestWrongTypedGuardKeysKeepTheirDefaultsAndTheRestOfTheFile()
    {
        var config = HopperConfig.Decode("""{"suggestThreshold":70,"idleGuard":"yes","guardIdleMinutes":"soon"}"""u8.ToArray());
        Assert.True(config.IdleGuard);
        Assert.Equal(20, config.GuardIdleMinutes);
        Assert.Equal(70, config.SuggestThreshold);
    }

    [Fact]
    public void TestGuardFilesSurviveARelaunchButWakeFilesDoNot()
    {
        using var sandbox = new ValuesSandbox();
        var files = sandbox.Env.Paths.Session("s");
        Assert.Contains(files.Guard, files.All);
        Assert.DoesNotContain(files.Guard, files.TurnFiles);
        Assert.Contains(files.Wake, files.TurnFiles);
        Assert.Contains(files.Woke, files.TurnFiles);
        Assert.Contains(files.Waiter, files.TurnFiles);
    }

    [Fact]
    public void TestIG18SleepIsNotIdleAndResetsTheBase()
    {
        var clock = new Clock();
        Assert.Equal(0, clock.Idle(100, 1000, true));
        Assert.Equal(60, clock.Idle(160, 1060, false));
        Assert.Equal(0, clock.Idle(160, 8260, false));
        Assert.Equal(40, clock.Idle(200, 8300, false));
        Assert.Equal(0, clock.Idle(210, 8310, true));
        var stamp = new Stamp();
        Assert.Null(stamp.Age(false, 100));
        Assert.Equal(0, stamp.Age(true, 100));
        Assert.Equal(4, stamp.Age(true, 104));
        Assert.Null(stamp.Age(false, 105));
        Assert.Equal(0, stamp.Age(true, 105));
    }

    [Fact]
    public void TestIG27DecideRuleTable()
    {
        var normal = new Facts { Idle = 2000, WaiterAlive = true, CanRelaunch = true };
        Assert.Equal(IdleGuard.Decision.Wake, Decide(normal));
        Assert.Equal(IdleGuard.Decision.Wait, Decide(normal with { Enabled = false }));
        foreach (var phase in new[] { GuardState.Phase.Unarmed, GuardState.Phase.Done, GuardState.Phase.Wait, GuardState.Phase.Gaveup })
            Assert.Equal(IdleGuard.Decision.Wait, Decide(normal with { Phase = phase }));
        Assert.Equal(IdleGuard.Decision.Wait, Decide(normal with { Busy = true }));
        Assert.Equal(IdleGuard.Decision.Wait, Decide(normal with { JobsOrCrons = true }));
        Assert.Equal(IdleGuard.Decision.Wait, Decide(normal with { MoveMachinery = true }));
        Assert.Equal(IdleGuard.Decision.Wait, Decide(normal with { Held = true }));
        Assert.Equal(IdleGuard.Decision.Wait, Decide(normal with { UserStopped = true }));
        Assert.Equal(IdleGuard.Decision.Wait, Decide(normal with { CostBlocked = true }));
        Assert.Equal(IdleGuard.Decision.Wait, Decide(normal with { Idle = 1199 }));
        Assert.Equal(IdleGuard.Decision.GiveUp, Decide(normal with { Nudges = 3 }));
        Assert.Equal(IdleGuard.Decision.Wait, Decide(normal with { Nudges = 3, Busy = true }));
        Assert.Equal(IdleGuard.Decision.Wait, Decide(normal with { SpacingOK = false }));
        Assert.Equal(IdleGuard.Decision.Wait, Decide(normal with { Woke = true }));
        Assert.Equal(IdleGuard.Decision.Wait, Decide(normal with { Woke = true, WaiterAlive = false }));
        Assert.Equal(IdleGuard.Decision.Wait, Decide(normal with { WakeAge = 5 }));
        Assert.Equal(IdleGuard.Decision.Relaunch, Decide(normal with { WakeAge = 31 }));
        Assert.Equal(IdleGuard.Decision.Relaunch, Decide(normal with { WakeAge = 31, Idle = 0 }));
        Assert.Equal(IdleGuard.Decision.DropWake, Decide(normal with { WakeAge = 31, CanRelaunch = false }));
        Assert.Equal(IdleGuard.Decision.GiveUp, Decide(normal with { WakeAge = 31, CanRelaunch = false, Nudges = 3 }));
        Assert.Equal(IdleGuard.Decision.Wait, Decide(normal with { WakeAge = 31, SpacingOK = false }));
        Assert.Equal(IdleGuard.Decision.Wait, Decide(normal with { Woke = true, WokeAge = 100 }));
        Assert.Equal(IdleGuard.Decision.GiveUp, Decide(normal with { Woke = true, WokeAge = 2000 }));
        Assert.Equal(IdleGuard.Decision.Relaunch, Decide(normal with { WaiterAlive = false }));
        Assert.Equal(IdleGuard.Decision.Wait, Decide(normal with { WaiterAlive = false, CanRelaunch = false }));
    }

    [Fact]
    public void TestJitterIsAQuarterOfTheIdleTimeAtMostTwoMinutes()
    {
        Assert.Equal(30, JitterMax(120));
        Assert.Equal(120, JitterMax(1200));
        Assert.Equal(120, JitterMax(14400));
        foreach (var id in new[] { "a", "b", "11111111-1111-1111-1111-111111111111" })
        {
            var jitter = Jitter(id, JitterMax(120));
            Assert.True(jitter >= 0 && jitter < 30);
            Assert.Equal(jitter, Jitter(id, 30));
        }
        Assert.Equal(0, Jitter("a", 0));
    }

    [Fact]
    public void TestIG33TheThreeChecksDifferAndKeepTheirContract()
    {
        var texts = Enumerable.Range(1, 3).Select(check => Text(check, 20)).ToArray();
        Assert.Equal(3, texts.Distinct(StringComparer.Ordinal).Count());
        foreach (var text in texts)
        {
            Assert.StartsWith("[sessionhopper] guard", text);
            Assert.Contains("guard done", text);
            Assert.Contains("guard wait", text);
            Assert.Contains("not from the user", text);
            Assert.Contains("not an error", text);
            Assert.Contains("middle of a request, ignore it", text);
            Assert.Contains($"When all the work is finished, run `{Words.QuotedCommand} guard done", text);
            Assert.Contains("only when the user must answer or act, never for a pause you chose yourself", text);
            Assert.Contains($"do not act on it: run `{Words.QuotedCommand} guard wait", text);
            var ask = text.IndexOf("asked the user a question or needs their approval", StringComparison.Ordinal);
            var resume = text.IndexOf("continue", StringComparison.Ordinal);
            Assert.True(ask >= 0 && ask < resume);
        }
        Assert.Contains("20 min", texts[0]);
        Assert.Contains("last check", texts[2]);
    }
}

public sealed class GuardFileTests
{
    [Fact]
    public void TestSaveRefusesIdleMinutesBelowTheFloor()
    {
        using var sandbox = new ValuesSandbox();
        var paths = sandbox.Env.Paths;
        Assert.Throws<HopperException>(() => new HopperConfig { GuardIdleMinutes = 1.5 }.Save(paths));
        new HopperConfig { GuardIdleMinutes = 2, IdleGuard = false }.Save(paths);
        var back = HopperConfig.Load(paths);
        Assert.Equal(2, back.GuardIdleMinutes);
        Assert.False(back.IdleGuard);
    }

    [Fact]
    public void TestStoreUpdatesUnderLockAndSurvivesGarbage()
    {
        using var sandbox = new ValuesSandbox();
        var paths = sandbox.Env.Paths;
        var files = paths.Session("s");
        Assert.Equal(GuardState.Phase.Unarmed, GuardStore.Read(files).State);
        Parallel.For(0, 20, _ => GuardStore.Update(files, paths, (ref GuardState state) => state.Nudges++));
        Assert.Equal(20, GuardStore.Read(files).Nudges);
        FileIO.Write("not json", files.Guard);
        Assert.Equal(new GuardState(), GuardStore.Read(files));
    }

    [Fact]
    public void FirstClaimHoldsOffTheNextSession()
    {
        using var sandbox = new ValuesSandbox();
        var paths = sandbox.Env.Paths;
        Assert.True(GuardStore.ClaimSpacing(paths, 60, FileIO.Now()));
        Assert.False(GuardStore.ClaimSpacing(paths, 60, FileIO.Now()));
        Assert.True(GuardStore.ClaimSpacing(paths, 60, FileIO.Now() + 61));
    }

    [Fact]
    public void TestIG33SessionContextKeepsTheSameContract()
    {
        using var sandbox = new ValuesSandbox();
        var env = sandbox.Env;
        env.Vars["SESSIONHOPPER_PROFILE"] = "a";
        env.Vars[ScopeVar] = "1";
        var context = HookHandler.SessionContext(env);
        Assert.Contains("only when the user must answer or act, never for a pause you chose yourself", context);
        Assert.Contains("When all the work is finished, run", context);
    }
}
