using System.Text;
using static SessionHopper.Tests.PolicyFixtures;

namespace SessionHopper.Tests;

public sealed class ConfigTests
{
    [Fact]
    public void TestConfigOrder()
    {
        var config = new HopperConfig { Profiles = [P("a"), P("b"), P("c")] };
        Assert.Equal(["c", "a", "b"], config.Order(["c"], only: false).Select(profile => profile.Name));
        Assert.Equal(["c", "b"], config.Order(["c", "b"], only: true).Select(profile => profile.Name));
        Assert.Throws<HopperException>(() => config.Order(["zz"], only: false));
    }

    [Fact]
    public void TestTheNtfyTokenStaysWithItsServer()
    {
        using var sandbox = new ValuesSandbox();
        var paths = sandbox.Env.Paths;
        void Server(string? server)
        {
            var c = HopperConfig.Load(paths);
            (c.Alerts.NtfyServer, c.Alerts.NtfyTopic) = (server, "t");
            c.Save(paths);
        }
        AlertSettings Now() => HopperConfig.Load(paths).Alerts;
        Server("https://one.example");
        Assert.True(Now().NtfyTokenFits, "a token stored by an older version goes where it went");
        // Settings saves while the user types.
        foreach (var server in new[] { "https://two", "https://two.example" })
        {
            Server(server);
            Assert.False(Now().NtfyTokenFits, server);
        }
        Server("https://one.example");
        Assert.True(Now().NtfyTokenFits, "back at its own server");
        Server(null);
        Assert.Null(Now().NtfyTokenServer);
    }

    [Fact]
    public void TestConfigDefaultsAndValidation()
    {
        var config = HopperConfig.Decode("""{"autoMove":true}"""u8.ToArray());
        Assert.Equal(85, config.SuggestThreshold);
        Assert.Equal(97, config.HardThreshold);
        Assert.True(config.ParkBeforePaid);
        Assert.True(config.AutoMove);
        Assert.False(new HopperConfig().AutoMove);
        Assert.False(new HopperConfig().MoveNowAtHard);
        using var sandbox = new ValuesSandbox();
        Assert.Throws<HopperException>(() => (config with { SuggestThreshold = 98 }).Save(sandbox.Env.Paths));
    }

    [Fact]
    public void TestOwnThresholdsMustBeOrdered()
    {
        var config = new HopperConfig { Profiles = [P("a") with { SuggestThreshold = 95, HardThreshold = 90 }] };
        using var sandbox = new ValuesSandbox();
        Assert.Throws<HopperException>(() => config.Save(sandbox.Env.Paths));
    }

    [Fact]
    public void TestOldConfigDecodesWithoutLabelAndLabelRoundTrips()
    {
        var old = HopperConfig.Decode("""{"profiles":[{"name":"primary","dir":"/x","exportConfigDir":true}]}"""u8.ToArray());
        Assert.Null(old.Profiles[0].Label);
        Assert.Equal("primary", old.Display("primary"));
        var config = old with { Profiles = [old.Profiles[0] with { Label = "Work" }] };
        var back = VectorTests.Decode<HopperConfig>(VectorTests.Encode(config))!;
        Assert.Equal("Work", back.Display("primary"));
        Assert.Equal("primary", back.Profiles[0].Name);
        Assert.Equal("gone", back.Display("gone"));
    }

    [Fact]
    public void TestLabelClashesWithAnotherProfilesNameOrLabel()
    {
        var config = HopperConfig.Decode("""
            {"profiles":[{"name":"a","dir":"/a","exportConfigDir":true,"label":"Work"},
                         {"name":"b","dir":"/b","exportConfigDir":true}]}
            """u8.ToArray());
        Assert.True(config.LabelClashes("B", "a"));
        Assert.True(config.LabelClashes("work", "b"));
        Assert.False(config.LabelClashes("Work", "a"));
        Assert.False(config.LabelClashes("Home", "b"));
        Assert.False(config.LabelClashes("", "b"));
    }

    [Fact]
    public void TestPauseEnds()
    {
        const double now = 1_800_000_000;
        var limits = new ProfileLimits(new LimitWindow(50, now + 1000), new LimitWindow(10, now + 90000), now);
        Assert.Equal(now + 1800, Profile.PauseEnd("30m", null, now));
        Assert.Equal(now + 7200, Profile.PauseEnd("2h", null, now));
        Assert.Equal(now + 1000, Profile.PauseEnd("5h-reset", limits, now));
        Assert.Equal(now + 90000, Profile.PauseEnd("weekly-reset", limits, now));
        Assert.Null(Profile.PauseEnd("5h-reset", null, now));
        Assert.Equal(Profile.PausedForever, Profile.PauseEnd("forever", null, now));
        Assert.Null(Profile.PauseEnd("soon", null, now));
    }
}

public sealed class ConfigFileTests
{
    [Fact]
    public void TestConfigRoundTripAndValidation()
    {
        var config = new HopperConfig { WeeklyBlockThreshold = 85 };
        Assert.Equal(85, VectorTests.Decode<HopperConfig>(VectorTests.Encode(config))!.WeeklyBlockThreshold);
        Assert.Equal(100, HopperConfig.Decode("{}"u8.ToArray()).WeeklyBlockThreshold);

        using var sandbox = new ValuesSandbox();
        Assert.Throws<HopperException>(() => (config with { WeeklyBlockThreshold = 0 }).Save(sandbox.Env.Paths));
        Assert.Throws<HopperException>(() => (config with { WeeklyBlockThreshold = 101 }).Save(sandbox.Env.Paths));
        (config with { WeeklyBlockThreshold = 90 }).Save(sandbox.Env.Paths);
    }

    [Fact]
    public void TestSessionRulesReachTheSession()
    {
        using var sandbox = new ValuesSandbox();
        var env = sandbox.Env;
        env.Vars["SESSIONHOPPER_PROFILE"] = "a";
        new HopperConfig { Profiles = [P("a")], SessionRules = "Use delegate for Fable." }.Save(env.Paths);
        Assert.Contains("Use delegate for Fable.", HookHandler.SessionContext(env));
    }

    /// <summary>Swift reads these as empty and the next change writes over them.</summary>
    [Theory]
    [InlineData("{\"profiles\":[]\n\"autoMove\":true}", "(line 2)")]
    [InlineData("""{"profiles":[{"name":"a","exportConfigDir":true}]}""", "('dir' is missing)")]
    [InlineData("""{"profiles":[{"name":"a","dir":"/a","exportConfigDir":true,"priority":1.5}]}""", "(at priority)")]
    [InlineData("""{"alerts":{"ntfyTopic":"t"}}""", "('rules' is missing)")]
    [InlineData("null", "")]
    [InlineData("[]", "")]
    [InlineData(" \n", "")]
    [InlineData("\0\0\0\0", "")]
    public void ABrokenConfigIsAnErrorAndStays(string text, string where)
    {
        using var sandbox = new ValuesSandbox();
        var paths = sandbox.Env.Paths;
        new HopperConfig { Profiles = [P("a")] }.Save(paths);
        Assert.Single(HopperConfig.Load(paths).Profiles);
        var before = Encoding.UTF8.GetBytes(text);
        FileIO.Write(before, paths.Config);
        var e = Assert.Throws<HopperException>(() => HopperConfig.Load(paths));
        Assert.Contains(paths.Config, e.Message);
        Assert.True(e.Message.Contains(where), e.Message);
        Assert.Contains("rename it", e.Message);
        Assert.Contains(paths.Config, Assert.Throws<HopperException>(() => new HopperConfig { Profiles = [P("b")] }.Save(paths)).Message);
        Assert.Equal(before, FileIO.Read(paths.Config));
        // What runs already goes on with what it read before.
        Assert.Equal("a", HopperConfig.Known(paths)!.Profiles.Single().Name);
    }

    [Fact]
    public void NoFileAndAnEmptyOneAreAnEmptyConfig()
    {
        using var sandbox = new ValuesSandbox();
        var paths = sandbox.Env.Paths;
        Assert.Empty(HopperConfig.Load(paths).Profiles);
        FileIO.Write([], paths.Config);
        Assert.Empty(HopperConfig.Load(paths).Profiles);
        new HopperConfig { Profiles = [P("a")] }.Save(paths);
        Assert.Single(HopperConfig.Load(paths).Profiles);
    }

    /// <summary><c>&gt;</c> and <c>Out-File</c> of Windows PowerShell 5.1.</summary>
    [Theory]
    [InlineData("utf-8")]
    [InlineData("utf-16")]
    [InlineData("utf-16BE")]
    public void AConfigSavedByPowerShellKeepsItsProfiles(string name)
    {
        using var sandbox = new ValuesSandbox();
        var paths = sandbox.Env.Paths;
        var encoding = Encoding.GetEncoding(name);
        FileIO.Write([.. encoding.GetPreamble(), .. encoding.GetBytes("""{"profiles":[{"name":"שלום","dir":"/a","exportConfigDir":true}]}""")], paths.Config);
        var config = HopperConfig.Load(paths);
        config.GuardIdleMinutes = 30;
        config.Save(paths);
        Assert.Equal("שלום", HopperConfig.Load(paths).Profiles.Single().Name);
    }

    [Fact]
    public void HooksAlertsAndTheStatusLineDoNothingWithABrokenConfig()
    {
        using var sandbox = new ValuesSandbox();
        var env = sandbox.Env;
        FileIO.Write("{ not json", env.Paths.Config);
        env.Vars["SESSIONHOPPER_PROFILE"] = "a";
        env.Vars["SESSIONHOPPER_SESSION_ID"] = "s";
        var files = env.Paths.Session("s");
        Assert.Null(HookHandler.Handle("""{"hook_event_name":"SessionStart","source":"startup"}"""u8.ToArray(), env, null));
        Assert.True(FileIO.Exists(files.Started));
        FileIO.Encode(new PendingMove("b", "now", "cli"), files.Pending);
        // The notice about the move still comes.
        Assert.Contains("moves to b", HookHandler.Handle("""{"hook_event_name":"UserPromptSubmit","prompt":"x"}"""u8.ToArray(), env, null));
        Assert.True(FileIO.Exists(files.Busy));
        var limits = """{"rate_limits":{"five_hour":{"used_percentage":12,"resets_at":AT}}}""".Replace("AT", FormattableString.Invariant($"{(long)FileIO.Now() + 3600}"));
        Assert.Equal("a · 5h 12%\n", StatusLineBridge.Run(Encoding.UTF8.GetBytes(limits), env, null));
        var e = new HopperEvent("switch", "s", "/", "a", "b", "auto", "engine");
        EventLog.Append(e, env.Paths);
        Alerts.Event(e, env);
        Assert.Single(EventLog.Read(env.Paths));
        Assert.Equal("{ not json", FileIO.ReadString(env.Paths.Config));
    }
}
