using System.Text.Json.Nodes;
using static SessionHopper.Tests.PolicyFixtures;

namespace SessionHopper.Tests;

// testKeyFileMustBePrivate, testLinuxReadsSystemdCredentialThenDefaultFile and
// testPanelNeverUsesAManualGateway require the key store package.
public sealed class GatewayTests
{
    private static Profile Router(Dictionary<string, string>? models = null, string? resets = null) =>
        P("or", Gateway.OpenRouter) with { Models = models, Resets = resets };

    [Fact]
    public void TestOldConfigLoadsAndGatewayFieldsRoundTrip()
    {
        var old = HopperConfig.Decode("""{"profiles":[{"name":"a","dir":"/p/a","exportConfigDir":true}]}"""u8.ToArray());
        var profile = Assert.Single(old.Profiles);
        Assert.False(profile.IsGateway);
        Assert.Null(profile.Kind);
        var next = old with { Profiles = [profile, Router(new() { ["opus"] = "vendor/opus" }, "weekly")] };
        var encoded = VectorTests.Encode(next);
        var back = VectorTests.Decode<HopperConfig>(encoded)!;
        Assert.True(JsonNode.DeepEquals(encoded, VectorTests.Encode(back)));
        Assert.True(back.Profiles[1].IsGateway);
    }

    [Fact]
    public void TestEnvironmentPointsClaudeAtTheGateway()
    {
        var env = Gateway.Environment(Router(new() { ["opus"] = "vendor/opus", ["haiku"] = "vendor/haiku" }), "made-up");
        Assert.Equal("https://openrouter.ai/api", env["ANTHROPIC_BASE_URL"]);
        Assert.Equal("made-up", env["ANTHROPIC_AUTH_TOKEN"]);
        Assert.Equal("", env["ANTHROPIC_API_KEY"]);
        Assert.Equal("true", env["ENABLE_TOOL_SEARCH"]);
        Assert.Equal("1", env["CLAUDE_CODE_ENABLE_GATEWAY_MODEL_DISCOVERY"]);
        Assert.Equal("vendor/opus", env["ANTHROPIC_DEFAULT_OPUS_MODEL"]);
        Assert.Equal("vendor/haiku", env["ANTHROPIC_DEFAULT_HAIKU_MODEL"]);
        Assert.False(env.ContainsKey("ANTHROPIC_DEFAULT_SONNET_MODEL"));
    }

    [Fact]
    public void TestAnthropicKeyGoesStraightToTheAnthropicAPI()
    {
        var profile = P("api", Gateway.Anthropic);
        Assert.True(profile.IsGateway);
        var env = Gateway.Environment(profile, "made-up");
        Assert.Equal("https://api.anthropic.com", env["ANTHROPIC_BASE_URL"]);
        Assert.Equal("made-up", env["ANTHROPIC_API_KEY"]);
        Assert.Equal("", env["ANTHROPIC_AUTH_TOKEN"]);
        Assert.False(env.ContainsKey("CLAUDE_CODE_ENABLE_GATEWAY_MODEL_DISCOVERY"));
        Assert.Equal("Anthropic API", Gateway.KindName(profile));
    }

    [Fact]
    public void TestCustomGatewayUsesItsURL()
    {
        var profile = P("llm", Gateway.Custom) with { BaseURL = "http://localhost:4000", Models = new() { ["opus"] = "vendor/model" } };
        Assert.True(profile.IsGateway);
        var env = Gateway.Environment(profile, "made-up");
        Assert.Equal("http://localhost:4000", env["ANTHROPIC_BASE_URL"]);
        Assert.Equal("made-up", env["ANTHROPIC_AUTH_TOKEN"]);
        Assert.Equal("vendor/model", env["ANTHROPIC_DEFAULT_OPUS_MODEL"]);
        Assert.Equal("gateway localhost", Gateway.KindName(profile));
        Assert.True(Gateway.ValidURL("https://llm.example.com/anthropic"));
        Assert.False(Gateway.ValidURL("localhost:4000"));
        Assert.False(Gateway.ValidURL("ftp://x"));
    }

    [Fact]
    public void TestModelAliasIsRewritten()
    {
        var profile = Router(new() { ["opus"] = "vendor/opus" });
        Assert.Equal(["-p", "--model", "vendor/opus"], Gateway.ModelArgs(["-p", "--model", "opus"], profile));
        Assert.Equal(["--model=vendor/opus"], Gateway.ModelArgs(["--model=opus"], profile));
        Assert.Equal(["--model", "sonnet"], Gateway.ModelArgs(["--model", "sonnet"], profile));
    }

    [Fact]
    public void TestNextResetIsTheNextUTCBoundary()
    {
        const double now = 1_793_700_000;
        Assert.Equal(1_793_750_400, Gateway.NextReset(Router(), now));
        Assert.Equal(1_794_182_400, Gateway.NextReset(Router(resets: "weekly"), now));
        Assert.Equal(1_796_083_200, Gateway.NextReset(Router(resets: "monthly"), now));
    }

    [Fact]
    public void TestGatewayUseRule()
    {
        var gateway = Router();
        var config = new HopperConfig { Profiles = [gateway, P("a")] };
        var full = new Dictionary<string, ProfileLimits> { ["a"] = L(99) };
        Assert.Equal("a", new Policy(config, [], 0).Pick(config.Profiles)?.Name);
        config = config with { GatewayUse = "order" };
        Assert.Equal("or", new Policy(config, [], 0).Pick(config.Profiles)?.Name);
        Assert.Equal(new Decision.None(), new Policy(config, [], 0).Evaluate(gateway, config.Profiles, false));
        config = config with { GatewayUse = "manual" };
        Assert.Null(new Policy(config, full, 0).Pick(config.Profiles));
        Assert.Equal("or", new Policy(config, full, 0).Pick([gateway])?.Name);

        using var sandbox = new ValuesSandbox();
        Assert.Throws<HopperException>(() => (config with { GatewayUse = "sometimes" }).Save(sandbox.Env.Paths));
    }

    [Fact]
    public void TestWeeklyHoldNeverOpensAManualGateway()
    {
        var a = P("a");
        var gateway = Router();
        var config = new HopperConfig { Profiles = [a, gateway], GatewayUse = "manual", WeeklyBlockThreshold = 90 };
        var held = new Dictionary<string, ProfileLimits> { ["a"] = L(10, 92, 5000) };
        var policy = new Policy(config, held, 1000);
        Assert.NotNull(policy.WeeklyHold("a"));
        Assert.Null(policy.Pick(config.Profiles));
        Assert.Equal("or", policy.Pick([gateway])?.Name);

        var spent = new Dictionary<string, ProfileLimits> { ["a"] = L(99, 92, 5000) };
        foreach (var auto in new[] { false, true })
        {
            var decision = new Policy(config with { AutoMove = auto }, spent, 1000).Evaluate(a, config.Profiles, false);
            Assert.True(decision is Decision.None or Decision.Park);
        }
        Assert.Equal("or", new Policy(config with { GatewayUse = "last" }, held, 1000).Pick(config.Profiles)?.Name);
    }

    [Fact(SkipExceptions = [typeof(NotImplementedException)])]
    public void TestLimitStopNeverQueuesAManualGateway()
    {
        var a = P("a");
        var b = P("b");
        var gateway = Router();
        var config = new HopperConfig { Profiles = [a, gateway], GatewayUse = "manual", AutoMove = true };
        var policy = new Policy(config, [], 1000);
        Assert.Equal("or", policy.Pick([gateway], excluding: "a")?.Name);

        List<Profile> Open(IReadOnlyList<Profile> order, Dictionary<string, double> blocked,
            IReadOnlyList<Profile> launch, string? on = null) =>
            Supervisor.Open(order, current: null, blocked, 1000, config.GatewayUse, launch, on);

        Assert.Null(policy.Pick(Open(config.Profiles, new() { ["a"] = 5000 }, config.Profiles), excluding: "a"));
        config = config with { Profiles = [a, b, gateway] };
        Assert.Null(policy.Pick(Open([b, gateway], new() { ["b"] = 5000 }, config.Profiles), excluding: "a"));
        Assert.Equal("b", policy.Pick(Open(config.Profiles, new() { ["a"] = 5000 }, config.Profiles), excluding: "a")?.Name);
        Assert.Equal("or", policy.Pick(Open([gateway], new() { ["a"] = 5000 }, [gateway]))?.Name);
        Assert.Equal("or", Assert.Single(Open([gateway], [], config.Profiles, on: "or")).Name);
        config = config with { GatewayUse = "last" };
        Assert.Equal("or", Assert.Single(Open(config.Profiles, new() { ["a"] = 5000, ["b"] = 5000 }, config.Profiles)).Name);
    }

    [Fact]
    public void TestGatewayIsLastResortAndOffersTheWayBack()
    {
        var a = P("a");
        var gateway = Router();
        var config = new HopperConfig { Profiles = [gateway, a, P("b")] };
        var none = new Policy(config, [], 0);
        var full = new Dictionary<string, ProfileLimits> { ["a"] = L(99), ["b"] = L(98) };
        Assert.Equal("a", none.Pick(config.Profiles)?.Name);
        Assert.Equal("or", new Policy(config, full, 0).Pick(config.Profiles)?.Name);
        Assert.Equal("b", new Policy(config, new() { ["a"] = L(99), ["b"] = L(90) }, 0).Pick(config.Profiles)?.Name);
        var spent = new Dictionary<string, ProfileLimits>(full) { ["or"] = new(null, null, 0, new LimitWindow(100, null)) };
        Assert.Null(new Policy(config, spent, 0).Pick(config.Profiles));
        Assert.Equal(new Decision.Suggest("a", 0), none.Evaluate(gateway, config.Profiles, false));
        config = config with { AutoMove = true };
        Assert.Equal(new Decision.AutoMove("a", 0), new Policy(config, [], 0).Evaluate(gateway, config.Profiles, false));
        Assert.Equal(new Decision.AutoMove("or", 99), new Policy(config, full, 0).Evaluate(a, config.Profiles, false));
    }

    [Fact]
    public void GatewayLaunchDropsCallerToken()
    {
        using var sandbox = new ValuesSandbox();
        var env = sandbox.Env;
        var vars = env.Vars;
        vars["CLAUDE_CODE_OAUTH_TOKEN"] = "made-up";
        vars[Gateway.TokenOwner] = "a";
        Gateway.ApplyClaudeToken(ref vars, Router(), env);
        Assert.False(vars.ContainsKey("CLAUDE_CODE_OAUTH_TOKEN"));
        Assert.False(vars.ContainsKey(Gateway.TokenOwner));
    }
}

[Collection("Shared vector settings")]
public sealed class GatewayFileTests
{
    [Fact]
    public void TestMockLimitsOverrideReportedUsage()
    {
        using var sandbox = new ValuesSandbox();
        var paths = sandbox.Env.Paths;
        LimitStore.Write(L(10), "a", paths);
        var mock = Path.Combine(paths.Root, "mock");
        FileIO.Encode(L(99), Path.Combine(mock, "a.limits.json"));
        const string variable = "SESSIONHOPPER_MOCK_LIMITS";
        var previous = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, mock);
            Assert.Equal(99, LimitStore.Read("a", paths)?.FiveHour?.UsedPercentage);
            Assert.Null(LimitStore.Read("b", paths));
            Environment.SetEnvironmentVariable(variable, null);
            Assert.Equal(10, LimitStore.Read("a", paths)?.FiveHour?.UsedPercentage);
        }
        finally { Environment.SetEnvironmentVariable(variable, previous); }
    }

    [Fact]
    public void MarkFullStoresAGatewaySpendWindow()
    {
        using var sandbox = new ValuesSandbox();
        var profile = P("or", Gateway.OpenRouter);
        Gateway.MarkFull(profile, 2000, sandbox.Env.Paths, 1000);
        var limits = LimitStore.Read(profile.Name, sandbox.Env.Paths);
        Assert.Equal(100, limits?.Percent(1000));
        Assert.Equal(2000, limits?.FreeAt(97, 1000));
        Assert.Null(limits?.FiveHour);
        Assert.Null(limits?.SevenDay);
    }
}
