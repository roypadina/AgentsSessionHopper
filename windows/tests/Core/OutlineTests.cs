using System.Text.Json;
using System.Text.Json.Nodes;

namespace SessionHopper.Tests;

public sealed class OutlineTests
{
    private const string ProfileJson = """
        {"name":"studio","dir":"/sample/studio","exportConfigDir":true,"kind":"gateway","keyFile":"/sample/key",
         "models":{"haiku":"sample-model"},"baseURL":"https://example.invalid/api","resets":"weekly",
         "priority":2,"label":"Équipe 東京","mcpShare":true,"suggestThreshold":81,"hardThreshold":96,
         "weeklyBlockThreshold":92,"pausedUntil":1842000000,"sharePlugins":true,"extraUsage":false,"extraPriority":6,
         "warmup":{"enabled":true}}
        """;
    private const string LimitsJson = """
        {"five_hour":{"used_percentage":22,"resets_at":1842000900},"seven_day":{"used_percentage":65},
         "spend_limit":{"used_percentage":10},"sampled_at":1842000000,"session":"demo"}
        """;
    private const string RecordJson = """
        {"session":"demo","resume":"next","pid":42,"pidStart":133805048000000000,"child":43,
         "profile":"studio","cwd":"/sample/project","started":"2026-12-27T12:00:00Z"}
        """;
    private const string MoveJson = """{"to":"studio","trigger":"confirm","source":"cli"}""";
    private const string SuggestionJson = """
        {"from":"studio","to":"backup","percent":86,"reason":"threshold","dismissed":false,"detail":"A sample notice"}
        """;
    private const string GuardJson = """
        {"state":"armed","off":false,"note":"A sample request","nudges":1,"relaunched":false,
         "candidate":{"promptId":"prompt-a","time":1842000100},"since":1842000000}
        """;
    private const string LiveJson = $$"""
        {"record":{{RecordJson}},"busy":true,"held":false,"pending":{{MoveJson}},"suggestion":{{SuggestionJson}},
         "waitingUntil":1842000300,"stalledSince":1842000050,"pendingSince":1842000000,"waitingOn":"turn","guardState":{{GuardJson}}}
        """;
    private const string SampleJson = """{"dir":"/sample/studio","five_hour":22,"seven_day":65,"sampled_at":1842000000}""";
    private const string EventJson = $$"""
        {"v":1,"ts":"2026-12-27T12:00:00Z","type":"switch","session":"demo","cwd":"/sample/project","from":"studio","to":"backup",
         "trigger":"confirm","source":"cli","detail":"A sample notice","profiles":{"studio":{{SampleJson}} } }
        """;
    private const string AlertJson = """
        {"id":"alert-a","ts":"2026-12-27T12:00:00Z","kind":"switch","profile":"studio",
         "title":"Moved to another profile","body":"A sample alert","mac":true,"ntfy":false,"to":"backup"}
        """;

    [Fact]
    public void ConfigAndAlertsUseSwiftKeys()
    {
        const string rule = """{"mac":true,"ntfy":false,"activeOnly":true}""";
        var alerts = $$"""{"ntfyServer":"https://example.invalid","ntfyTopic":"sample","rules":{"*":{"usage-warning":{{rule}} } } }""";
        const string warmup = """
            {"enabled":true,"mode":"fixed","time":"06:00","days":[2,4],"leadMinutes":45,"followResets":false,
             "maxPerDay":3,"dryRun":true,"keepAwake":false,"delivery":"both","scheduledTime":"07:30",
             "scheduledDays":[3],"followResetsWhenScheduled":true,"cloudJobId":"trig_demo"}
            """;
        var config = $$"""
            {"profiles":[{{ProfileJson}}],"suggestThreshold":82,"hardThreshold":95,"autoMove":true,"parkBeforePaid":false,
             "moveNowAtHard":true,"waitForReset":false,"continuePrompt":"Continue","gatewayUse":"order","onSwitch":"sample switch",
             "onWake":"sample wake","mcpStore":"/sample/mcp","alerts":{{alerts}},"sessionRules":"A sample rule",
             "warmup":{{warmup}},"alertStyles":{"usage-warning":"island"},"idleGuard":false,"guardIdleMinutes":14,
             "weeklyBlockThreshold":90}
            """;

        RoundTrip<Profile>(ProfileJson);
        RoundTrip<AlertRule>(rule);
        RoundTrip<AlertSettings>(alerts);
        RoundTrip<WarmupSettings>(warmup);
        RoundTrip<HopperConfig>(config);
        RoundTrip<AlertStyle>(""" "handoff" """);
        RoundTrip<AlertKind>(""" "usage-warning" """);
        RoundTrip<AlertRecord>(AlertJson);
        RoundTrip<List<AlertRecord>>($"[{AlertJson}]");
        RoundTrip<Alerts.Memory>("""{"until":1842003600,"window":1842000500}""");
        RoundTrip<Dictionary<string, Alerts.Memory>>("""{"studio":{"until":1842003600},"backup":{"window":1842000500}}""");
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"alertStyles":false,"idleGuard":"false","guardIdleMinutes":[10],"weeklyBlockThreshold":{"value":80}}""")]
    [InlineData("""{"profiles":null,"suggestThreshold":null,"hardThreshold":null,"autoMove":null,"parkBeforePaid":null,"moveNowAtHard":null,"waitForReset":null,"gatewayUse":null,"alerts":null,"warmup":null,"alertStyles":null,"idleGuard":null,"guardIdleMinutes":null,"weeklyBlockThreshold":null}""")]
    [InlineData("""{"alertStyles":{"usage-warning":null},"unknown":"ignored"}""")]
    public void ConfigDefaultsMatchSwift(string json)
    {
        const string expected = """
            {"profiles":[],"suggestThreshold":85,"hardThreshold":97,"autoMove":false,"parkBeforePaid":true,
             "moveNowAtHard":false,"waitForReset":true,"gatewayUse":"last","alerts":{"rules":{}},"warmup":{},
             "alertStyles":{},"idleGuard":true,"guardIdleMinutes":20,"weeklyBlockThreshold":100}
            """;
        RoundTrip<HopperConfig>(json, expected);
    }

    [Fact]
    public void LimitsSessionsGuardAndEventsUseSwiftKeys()
    {
        RoundTrip<LimitWindow>("""{"used_percentage":22,"resets_at":1842000900}""");
        RoundTrip<ProfileLimits>(LimitsJson);
        RoundTrip<Dictionary<string, ProfileLimits>>($$"""{"demo":{{LimitsJson}} }""");
        RoundTrip<Dictionary<string, double>>("""{"sample-model":1842000900}""");
        RoundTrip<SessionRecord>(RecordJson);
        RoundTrip<SessionRecord>(
            """{"session":"demo","resume":"next","pid":42,"child":43,"profile":"studio","cwd":"/sample/project","started":"2026-12-27T12:00:00Z","pidStart":null}""",
            """{"session":"demo","resume":"next","pid":42,"child":43,"profile":"studio","cwd":"/sample/project","started":"2026-12-27T12:00:00Z"}""");
        RoundTrip<PendingMove>(MoveJson);
        RoundTrip<Suggestion>(SuggestionJson);
        RoundTrip<LiveSession>(LiveJson);
        RoundTrip<GuardState>(GuardJson);
        RoundTrip<GuardState.Phase>(""" "gaveup" """);
        RoundTrip<GuardState.Candidate>("""{"promptId":"prompt-a","time":1842000100}""");
        RoundTrip<HopperEvent>(EventJson);
        RoundTrip<ProfileSample>(SampleJson);
    }

    [Fact]
    public void WarmupStateAndStatusUseSwiftKeys()
    {
        const string send = """{"t":1842000000,"trigger":"planned","result":"started","resetsAt":1842018000,"checked":true}""";
        var profile = $$"""
            {"sends":[{{send}}],"failures":1,"backoffUntil":1842000600,"disabledUntil":1842000900,
             "disabledWhy":"sample","autoPaused":"sample","mismatches":2,"previewUntil":1842001800}
            """;
        const string row = """
            {"profile":"studio","enabled":true,"delivery":"both","verdict":"wait","why":"window open","until":1842000900,
             "scheduled":"sample","cloudJob":"trig_demo","cloudTime":"06:00"}
            """;
        var snapshot = $$"""
            {"config":{"profiles":[],"suggestThreshold":85,"hardThreshold":97,"autoMove":false,"parkBeforePaid":true,
                       "moveNowAtHard":false,"waitForReset":true,"gatewayUse":"last","alerts":{"rules":{} },"warmup":{},
                       "alertStyles":{},"idleGuard":true,"guardIdleMinutes":20,"weeklyBlockThreshold":100},
             "limits":{"studio":{{LimitsJson}} },"sessions":[{{LiveJson}}],"events":[{{EventJson}}],"now":1842000000,
             "emails":{},"names":{"demo":"Sample title"},"signedOut":["backup"]}
            """;

        RoundTrip<WarmupState.Send>(send);
        RoundTrip<WarmupState.Profile>(profile);
        RoundTrip<WarmupState>($$"""{"since":1842000000,"profiles":{"studio":{{profile}} } }""");
        RoundTrip<Warmup.Row>(row);
        RoundTrip<List<Warmup.Row>>($"[{row}]");
        RoundTrip<HopperSnapshot>(snapshot);
        var legacy = Decode<HopperSnapshot>("""{"config":{},"limits":{},"sessions":[],"events":[],"now":1842000000,"names":null}""");
        Assert.Empty(legacy.Emails);
        Assert.Empty(legacy.Names);
        Assert.Empty(legacy.SignedOut);
        RoundTrip<JsonObject>("""{"t":1842000000}""");
    }

    [Fact]
    public void MissingRequiredKeysAndWrongTypesFail()
    {
        Assert.Throws<JsonException>(() => Decode<HopperConfig>("""{"suggestThreshold":"85"}"""));
        Assert.Throws<JsonException>(() => Decode<HopperConfig>("""{"profiles":[null]}"""));
        Assert.Throws<JsonException>(() => Decode<HopperConfig>("""{"alerts":{}}"""));
        Assert.Throws<JsonException>(() => Decode<Profile>("""{"name":"studio","dir":null,"exportConfigDir":true}"""));
        Assert.Throws<JsonException>(() => Decode<Profile>("""{"name":"studio","dir":"/sample/studio"}"""));
        Assert.Throws<JsonException>(() => Decode<ProfileLimits>("""{"sampledAt":1842000000}"""));
        Assert.Throws<JsonException>(() => Decode<Suggestion>("""{"from":"studio","reason":"limit"}"""));
        Assert.Throws<JsonException>(() => Decode<HopperEvent>("""{"v":1,"type":"switch","ts":null}"""));
        Assert.Throws<JsonException>(() => Decode<GuardState>("""{"state":"ARMED","off":false,"nudges":0,"relaunched":false,"since":0}"""));
        Assert.Throws<JsonException>(() => Decode<GuardState.Phase>("1"));
    }

    [Fact]
    public void PrettyAndCompactJsonLeaveUnicodeAndSlashesReadable()
    {
        var profile = Decode<Profile>(ProfileJson);
        var compact = JsonSerializer.Serialize(profile, CoreJson.Compact.Profile);
        var pretty = JsonSerializer.Serialize(profile, CoreJson.Pretty.Profile);
        Assert.DoesNotContain('\n', compact);
        Assert.Contains("\n  ", pretty);
        Assert.Contains("Équipe 東京", compact);
        Assert.Contains("https://example.invalid/api", compact);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(compact), JsonNode.Parse(pretty)));
    }

    [Fact]
    public void EnvironmentUsesSystemPathsAndKeepsWindowsVariableComparer()
    {
        var home = Path.Combine(Path.GetTempPath(), "sample-home");
        var root = Path.Combine(home, "state");
        var env = new HopperEnvironment(home, root, selfPath: Path.Combine(home, "hopper"),
            vars: new Dictionary<string, string> { ["sessionhopper_session_id"] = "demo" });
        Assert.Equal(OperatingSystem.IsWindows() ? "demo" : null, env.CurrentSessionID);
        Assert.Equal("claude", HopperEnvironment.ClaudeOverride(env.Vars).Bin);
        env.Vars = new() { ["sessionhopper_claude_bin"] = "sample-claude" };
        Assert.Equal(OperatingSystem.IsWindows() ? "sample-claude" : "claude", HopperEnvironment.ClaudeOverride(env.Vars).Bin);
        Assert.Equal("~", env.Tilde(home));
        Assert.Equal(Path.Combine("~", "work"), env.Tilde(Path.Combine(home, "work")));
        Assert.Equal(home + "-other", env.Tilde(home + "-other"));
        Assert.Equal(Path.Combine(root, "profiles", "studio.limits.json"), env.Paths.Limits("studio"));
        var files = env.Paths.Session("demo");
        Assert.Equal(Path.Combine(root, "sessions", "demo.taken"), files.Taken);
        Assert.Equal(Path.Combine(root, "sessions", "demo.settings.json"), files.Settings);
        Assert.Contains(files.Taken, files.TurnFiles);
        Assert.Contains(files.Settings, files.TurnFiles);
        Assert.Contains(files.Taken, files.All);
        Assert.Contains(files.Settings, files.All);
    }

    private static T Decode<T>(string json) => JsonSerializer.Deserialize(json, CoreJson.Compact.TypeInfo<T>())!;

    private static void RoundTrip<T>(string input, string? expected = null)
    {
        var value = Decode<T>(input);
        var encoded = JsonSerializer.Serialize(value, CoreJson.Pretty.TypeInfo<T>());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected ?? input), JsonNode.Parse(encoded)), encoded);

        var decoded = Decode<T>(encoded);
        Assert.Equal(encoded, JsonSerializer.Serialize(decoded, CoreJson.Pretty.TypeInfo<T>()));
    }
}
