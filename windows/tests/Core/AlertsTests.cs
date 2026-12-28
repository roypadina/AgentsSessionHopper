namespace SessionHopper.Tests;

public sealed class AlertsTests
{
    [Fact]
    public void TestDefaultsAndAllOverridesEveryProfile()
    {
        var settings = new AlertSettings();
        Assert.Equal(new AlertSettings.Effective(true, false, true), settings.GetEffective("a", AlertKind.NoRoom));
        Assert.Equal(new AlertSettings.Effective(false, false, true), settings.GetEffective("a", AlertKind.Switched));
        settings.Set("a", AlertKind.Switched, ntfy: true);
        settings.Set(AlertSettings.EveryProfile, AlertKind.Switched, mac: true);
        Assert.True(settings.GetEffective("b", AlertKind.Switched).Mac);
        Assert.True(settings.GetEffective("a", AlertKind.Switched).Ntfy);
        settings.Set("a", AlertKind.Switched, mac: false);
        Assert.False(settings.GetEffective("a", AlertKind.Switched).Mac);
        settings.Set(AlertSettings.EveryProfile, AlertKind.Switched, mac: true);
        Assert.True(settings.GetEffective("a", AlertKind.Switched).Mac);
    }

    [Fact]
    public void TestFallbackTopicURLSplits()
    {
        Assert.Equal(("https://ntfy.example.com", "ntfy"), Alerts.SplitTopicURL("https://ntfy.example.com/ntfy"));
        Assert.Equal(("https://host:8443/push", "my-topic"), Alerts.SplitTopicURL("https://host:8443/push/my-topic"));
        Assert.Null(Alerts.SplitTopicURL("https://ntfy.sh/"));
    }

    [Theory]
    [InlineData("switch", 4)]
    [InlineData("no-room", 4)]
    [InlineData("usage-warning", 3)]
    [InlineData("usage-critical", 4)]
    [InlineData("paid", 4)]
    [InlineData("warmup", 3)]
    [InlineData("guard", 4)]
    [InlineData("memory", 4)]
    [InlineData("test", 3)]
    public void TestNtfyPayloadAndPriority(string kind, int priority)
    {
        const string id = "sample-event";
        var record = new AlertRecord(id, "sample-time", kind, "sample", "Sample title", "Sample body", true, true);
        var payload = Alerts.NtfyPayload(record, "sample-host", "sample/ntfy.log");
        Assert.Equal("Sample title", FileIO.Str(payload, "title"));
        Assert.Equal(priority, FileIO.Num(payload, "priority"));
        Assert.Equal(["agents-session-hopper", kind], FileIO.Arr(payload, "tags")!.Select(tag => tag!.GetValue<string>()));
        Assert.Equal($"Sample body\n\nsender: agents-session-hopper@sample-host\nflow: {kind}\nevent: {id}\nlog: sample/ntfy.log", FileIO.Str(payload, "message"));
        Assert.False(payload.ContainsKey("topic"));
    }

    [Fact]
    public void TestTopicValidation()
    {
        Assert.True(Alerts.ValidTopic("my-alerts_1"));
        Assert.False(Alerts.ValidTopic("a/b"));
        Assert.False(Alerts.ValidTopic(""));
    }
}

public sealed class AlertsLaterTests : IDisposable
{
    private const double Now = 1_800_000_000;
    private readonly AlertTestFolder box = new();
    private HopperEnvironment Env => box.Env;

    public void Dispose() => box.Dispose();

    private void Setup(Action<HopperConfig>? change = null)
    {
        var config = new HopperConfig { Profiles = [box.Profile("a"), box.Profile("b"), box.Profile("c")] };
        change?.Invoke(config);
        FileIO.Encode(config, Env.Paths.Config);
    }

    private static HopperEvent Move(string from, string to, string source = "engine", string trigger = "limit_stop") =>
        new("switch", session: Guid.NewGuid().ToString(), from: from, to: to, trigger: trigger, source: source);

    private void EnableSwitch(HopperConfig c) => c.Alerts.Set(AlertSettings.EveryProfile, AlertKind.Switched, mac: true);

    private void Sample(string profile, double pct, double? reset) =>
        LimitStore.Write(new ProfileLimits(new LimitWindow(pct, reset), null, Now), profile, Env.Paths);

    [Fact]
    public void TestManySessionsMovingOffOneProfileGiveOneAlert()
    {
        Setup(EnableSwitch);
        Sample("a", 100, Now + 7200);
        for (var i = 0; i < 5; i++) Alerts.Event(Move("a", "b"), Env, Now);
        Alerts.Event(Move("a", "c"), Env, Now + 60);
        var alert = Assert.Single(Alerts.Read(Env.Paths));
        Assert.Equal("switch", alert.Kind);
        Assert.Equal("a", alert.Profile);
        Assert.Contains("b", alert.Title);
        Assert.Equal("b", alert.To);
        Assert.True(alert.Mac);
        Assert.False(alert.Ntfy);

        Alerts.Event(Move("b", "c"), Env, Now + 120);
        Alerts.Event(Move("a", "b"), Env, Now + 7300);
        Assert.Equal(["a", "b", "a"], Alerts.Read(Env.Paths).Select(a => a.Profile));
    }

    [Fact]
    public void ALineCutInsideALetterFailsAlone()
    {
        SessionHopper.Platform.Os.Files.Append(Env.Paths.Alerts, [.. "{\"id\":\""u8, 0xD7, (byte)'\n']);
        Alerts.Append(new AlertRecord("x", "t", "switch", "a", "title", "body", true, false), Env.Paths);
        Assert.Equal("x", Assert.Single(Alerts.Read(Env.Paths)).Id);
    }

    [Fact]
    public void TestMoveOffAPausedProfileSaysPaused()
    {
        Setup(EnableSwitch);
        Alerts.Event(Move("a", "b", trigger: "paused"), Env, Now);
        Assert.StartsWith("a is paused. Sessions continue on b.", Alerts.Read(Env.Paths).FirstOrDefault()?.Body ?? "");
    }

    [Fact]
    public void TestCooldownEndIsNotCalledAResetTime()
    {
        Setup(EnableSwitch);
        Alerts.Event(Move("a", "b"), Env, Now);
        var plain = Alerts.Read(Env.Paths)[0].Body;
        Assert.Contains($"stay quiet until {ProfileLimits.Clock(Now + Alerts.Cooldown, Now)}.", plain);
        Assert.DoesNotContain("reset at", plain);
        Sample("b", 100, Now + 7200);
        Alerts.Event(Move("b", "c"), Env, Now);
        Assert.Contains($"stay quiet until {ProfileLimits.ResetAt(Now + 7200, Now)}.", Alerts.Read(Env.Paths)[1].Body);
    }

    [Fact]
    public void TestMovingOntoAnAPIKeyAlertsEvenWhenAskedFor()
    {
        Setup(c => c.Profiles.Add(box.Profile("api") with { Kind = Gateway.Anthropic, Label = "paid-key" }));
        for (var i = 0; i < 3; i++) Alerts.Event(Move("a", "api", source: "cli", trigger: "now"), Env, Now);
        Alerts.Event(Move("a", "b", source: "cli", trigger: "now"), Env, Now);
        var alert = Assert.Single(Alerts.Read(Env.Paths));
        Assert.Equal("paid", alert.Kind);
        Assert.Equal("api", alert.Profile);
        Assert.Contains("paid-key", alert.Title);
        Alerts.Event(Move("b", "api"), Env, Now + Alerts.PaidQuiet + 1);
        Assert.Equal(["paid", "paid"], Alerts.Read(Env.Paths).Select(a => a.Kind));
        Sample("c", 100, Now + 7200);
        var config = HopperConfig.Load(Env.Paths);
        EnableSwitch(config);
        FileIO.Encode(config, Env.Paths.Config);
        Alerts.Event(Move("c", "api"), Env, Now + 2 * Alerts.PaidQuiet + 2);
        Assert.Equal(["paid", "paid", "paid"], Alerts.Read(Env.Paths).Select(a => a.Kind));
        Assert.Equal([AlertKind.Paid], AlertKind.Kinds(true));
        Assert.Contains(AlertKind.Paid, AlertKind.Kinds(false));
        Assert.Equal(Enum.GetValues<AlertKind>(), AlertKind.Kinds(null));
    }

    [Fact]
    public void TestMovesTheUserAskedForAreNotAlerts()
    {
        Setup(EnableSwitch);
        Alerts.Event(Move("a", "b", source: "cli", trigger: "now"), Env, Now);
        Alerts.Event(Move("a", "b", source: "menu", trigger: "confirm"), Env, Now);
        Assert.Empty(Alerts.Read(Env.Paths));
    }

    [Fact]
    public void TestPerProfileRuleSwitchesOneProfileOff()
    {
        Setup(c =>
        {
            EnableSwitch(c);
            c.Alerts.Set("a", AlertKind.Switched, mac: false);
        });
        Alerts.Event(Move("a", "b"), Env, Now);
        Alerts.Event(Move("b", "c"), Env, Now);
        Assert.Equal("b", Assert.Single(Alerts.Read(Env.Paths)).Profile);
    }

    [Fact]
    public void TestNoRoomOnceUntilAProfileFreesUp()
    {
        Setup();
        foreach (var p in new[] { "a", "b", "c" }) Sample(p, 99, Now + (p == "b" ? 1800 : 9000));
        for (var i = 0; i < 3; i++)
            Alerts.Event(new HopperEvent("park", session: "s", from: "a", trigger: "launch", source: "engine"), Env, Now);
        Assert.Equal("no-room", Assert.Single(Alerts.Read(Env.Paths)).Kind);
        Alerts.Event(new HopperEvent("park", session: "s", from: "c"), Env, Now + 1900);
        Assert.Equal(2, Alerts.Read(Env.Paths).Count);
    }

    [Fact]
    public void TestUsageOncePerWindowAndLevel()
    {
        Setup(c =>
        {
            c.Alerts.Set(AlertSettings.EveryProfile, AlertKind.UsageWarning, mac: true, activeOnly: false);
            c.Alerts.Set(AlertSettings.EveryProfile, AlertKind.UsageCritical, mac: true, activeOnly: false);
        });
        void Usage(double pct, double reset)
        {
            Sample("a", pct, reset);
            Alerts.Usage("a", Env, Now);
        }
        Usage(86, Now + 3600);
        Usage(88, Now + 3601);
        Usage(98, Now + 3600);
        Usage(99, Now + 3600);
        Assert.Equal(["usage-warning", "usage-critical"], Alerts.Read(Env.Paths).Select(a => a.Kind));
        Usage(98, Now + 3600 + 18000);
        Assert.Equal(["usage-warning", "usage-critical", "usage-critical"], Alerts.Read(Env.Paths).Select(a => a.Kind));
    }

    [Fact]
    public void TestUsageAlertsWaitForASessionHereWhenActiveOnly()
    {
        Setup(c => c.Alerts.Set(AlertSettings.EveryProfile, AlertKind.UsageCritical, mac: true));
        Sample("a", 99, Now + 3600);
        Alerts.Usage("a", Env, Now);
        Assert.Empty(Alerts.Read(Env.Paths));
        FileIO.Encode(new SessionRecord("s1", "s1", Environment.ProcessId, 0, "a", box.Root, "x"), Env.Paths.Session("s1").Record);
        Alerts.Usage("a", Env, Now);
        Assert.Equal("usage-critical", Assert.Single(Alerts.Read(Env.Paths)).Kind);
    }

    [Fact]
    public void TestUsageWithoutAResetTimeComesBackAfterTheCooldown()
    {
        Setup(c => c.Alerts.Set(AlertSettings.EveryProfile, AlertKind.UsageCritical, mac: true, activeOnly: false));
        Sample("a", 99, null);
        Alerts.Usage("a", Env, Now);
        Alerts.Usage("a", Env, Now + 60);
        Assert.Single(Alerts.Read(Env.Paths));
        Alerts.Usage("a", Env, Now + 3700);
        Assert.Equal(2, Alerts.Read(Env.Paths).Count);
    }

    [Fact]
    public void TestPanelMoveTheUserAskedForIsNotAnAlert()
    {
        Setup(EnableSwitch);
        Alerts.Event(Move("a", "b", source: "vscode", trigger: "now"), Env, Now);
        Assert.Empty(Alerts.Read(Env.Paths));
        Alerts.Event(Move("a", "b", source: "vscode", trigger: "limit_stop"), Env, Now);
        Assert.Single(Alerts.Read(Env.Paths));
    }

    [Fact]
    public void TestNtfySecretsRoundTripWithoutGoingIntoConfigOrLog()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string token = "sample-token";
        const string fallback = "https://example.invalid/sample-fallback";
        Setup(c => c.Alerts.NtfyServer = "https://example.invalid");
        Assert.False(Alerts.Test(Env).Ntfy);
        Setup(c => { c.Alerts.NtfyServer = "https://example.invalid"; c.Alerts.NtfyTopic = "sample-topic"; });
        Gateway.StoreKey(token, Alerts.TokenEntry, Env);
        Gateway.StoreKey(fallback, Alerts.FallbackEntry, Env);
        // With the keys of the profiles, in the folder FILES.md names.
        Assert.Equal([".ntfy", ".ntfy-fallback"], Directory.GetFiles(Path.Combine(Env.Paths.Root, "secrets")).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal));
        Assert.Equal(token, Gateway.Key(Alerts.TokenEntry, Env));
        Assert.Equal(fallback, Gateway.Key(Alerts.FallbackEntry, Env));
        Assert.True(Alerts.Test(Env).Ntfy);
        foreach (var path in new[] { Env.Paths.Config, Env.Paths.Alerts })
        {
            var text = FileIO.ReadString(path)!;
            Assert.DoesNotContain(token, text);
            Assert.DoesNotContain(fallback, text);
        }
    }

    [Fact]
    public void TestSnapshotNamesLiveSessionsFromTheirTranscript()
    {
        var profile = new Profile("a", Path.Combine(Env.Home, ".claude"), false);
        FileIO.Encode(new HopperConfig { Profiles = [profile] }, Env.Paths.Config);
        const string id = "aaaaaaaa-0000-4000-8000-000000000001";
        var cwd = Path.Combine(box.Root, "x");
        var project = Path.Combine(profile.Dir, "projects", Transcripts.DirName(cwd), id + ".jsonl");
        FileIO.Write("""{"type":"user","message":{"content":"hi"}}""" + "\n"
            + """{"type":"custom-title","customTitle":"fix-the-tests"}""" + "\n", project);
        FileIO.Encode(new SessionRecord(id, id, Environment.ProcessId, 0, "a", cwd, "t"), Env.Paths.Session(id).Record);
        Assert.Equal("fix-the-tests", HopperSnapshot.Load(Env.Paths, Env.Home).Names[id]);
    }
}

internal sealed class AlertTestFolder : IDisposable
{
    internal string Root { get; } = Directory.CreateTempSubdirectory("hopper-core-").FullName;
    internal HopperEnvironment Env { get; }

    internal AlertTestFolder()
    {
        var home = Path.Combine(Root, "home");
        Directory.CreateDirectory(home);
        Env = new HopperEnvironment(home, Path.Combine(Root, "state"), Path.Combine(Root, "bin", "sessionhopper"));
    }

    internal Profile Profile(string name) => new(name, Path.Combine(Root, name), true);

    public void Dispose() => TestFolders.Remove(Root);
}
