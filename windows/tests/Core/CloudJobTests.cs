using System.Text;
using System.Text.Json.Nodes;

namespace SessionHopper.Tests;

public sealed class CloudJobTests
{
    [Fact]
    public void CronUsesAnIanaNameForAWindowsZone()
    {
        Assert.Equal("CRON_TZ=America/New_York 5 6 * * 0,6",
            CloudJob.Cron(365, [7, 1, 7], "Eastern Standard Time"));
    }

    [Fact]
    public void CreateBodyUsesCompactSortedJsonAndFreshLowercaseIds()
    {
        const string cron = "CRON_TZ=Europe/Rome 30 6 * * *";
        var body = CloudJob.CreateBody(cron);
        var data = JsonNode.Parse(body)!["job_config"]!["ccr"]!["events"]![0]!["data"]!;
        var uuid = data["uuid"]!.GetValue<string>();
        Assert.True(Guid.TryParseExact(uuid, "D", out var guid));
        Assert.Equal(guid.ToString("D"), uuid);
        Assert.NotEqual(body, CloudJob.CreateBody(cron));
        Assert.Equal(
            """{"clear_mcp_connections":true,"cron_expression":"CRON_TZ=Europe/Rome 30 6 * * *","enabled":true,"job_config":{"ccr":{"environment_id":"ENVIRONMENT_ID","events":[{"data":{"message":{"content":"reply ok","role":"user"},"parent_tool_use_id":null,"session_id":"","type":"user","uuid":"@UUID@"}}],"session_context":{"allowed_tools":[],"model":"claude-haiku-5-5","sources":[]}}},"name":"ASH warm-up"}""",
            body.Replace(uuid, "@UUID@", StringComparison.Ordinal));
    }

    [Fact]
    public void CreateAndListValidateArgumentsBeforeStartingAChild()
    {
        var env = new HopperEnvironment("fixture-home", "fixture-state", "fixture");
        var api = new Profile("sample", "sample-profile", true, Gateway.Anthropic);
        var profile = api with { Kind = null };
        var processes = new FakeRunProcesses(_ => throw new InvalidOperationException("unexpected launch"));
        using var stop = new Terminator(processes, handleSignals: false);

        Assert.Equal("sample is an API-key profile: it has no 5-hour window to warm up",
            Assert.Throws<HopperException>(() => CloudJob.Create(api, null, null, "scheduled", false, env, stop)).Message);
        Assert.Equal("delivery is scheduled or both",
            Assert.Throws<HopperException>(() => CloudJob.Create(profile, null, null, "local", false, env, stop)).Message);
        Assert.Equal("days is empty: give sun,mon,… or all",
            Assert.Throws<HopperException>(() => CloudJob.Create(profile, null, [], "scheduled", false, env, stop)).Message);
        Assert.Equal("sample is an API-key profile: it has no cloud jobs",
            Assert.Throws<HopperException>(() => CloudJob.List(api, env, stop)).Message);
        Assert.Equal("sample has no cloud job stored",
            Assert.Throws<HopperException>(() => CloudJob.Off(profile, env, stop)).Message);
        Assert.Equal(0, processes.LaunchCount);
    }
}

public sealed class CloudJobLaterTests
{
    [Fact]
    public void CreateStoresTheFirstReadableJobAndReportsExtras()
    {
        using var stub = new Stub();
        stub.Reply(
            Remote("first", "create", null, 201, """{"trigger":{"id":"trig_First","enabled":true}}"""),
            Remote("second", "create", null, 201, """{"trigger":{"id":"trig_Second"}}"""));
        var result = CloudJob.Create(stub.Profile, 365, [1, 7], "both", false, stub.Env, stub.Stop);
        Assert.Equal("trig_First", result.Trigger.Id);
        Assert.Equal("06:05", result.Time);
        Assert.Equal(1, result.Extra);
        var settings = HopperConfig.Load(stub.Env.Paths).Profiles[0].Warmup!;
        Assert.Equal("trig_First", settings.CloudJobId);
        Assert.Equal("06:05", settings.ScheduledTime);
        Assert.Equal([1, 7], settings.ScheduledDays);
        Assert.Equal("both", settings.Delivery);
        var run = Assert.Single(stub.Runs);
        Assert.Equal(new[]
        {
            "-p", "--model", "sonnet", "--tools", "RemoteTrigger,Skill,ToolSearch", "--allowedTools", "RemoteTrigger,Skill,ToolSearch",
            "--permission-mode", "bypassPermissions", "--strict-mcp-config", "--setting-sources", "",
            "--no-session-persistence", "--max-turns", "8", "--output-format", "stream-json", "--verbose",
        }, run.Launch.Args);
        Assert.Equal(Path.GetTempPath(), run.Launch.Folder);
        var body = Assert.Single(run.Prompt.Split('\n'), line => line.StartsWith('{'));
        Assert.Equal(CloudJob.CreatePrompt(stub.Profile, body), run.Prompt);
        Assert.Equal(CloudJob.Cron(365, [1, 7]), JsonNode.Parse(body)!["cron_expression"]!.GetValue<string>());
        Assert.Equal("cloud job created trig_First 06:05", EventLog.Read(stub.Env.Paths).LastOrDefault()?.Detail);
    }

    [Fact]
    public void OffChecksTheTargetAndForgetsA404()
    {
        using var stub = new Stub("trig_Stored");
        stub.Reply(Remote("first", "update", "trig_Other", 200, "{}"));
        var error = Assert.Throws<HopperException>(() => CloudJob.Off(stub.Profile, stub.Env, stub.Stop));
        Assert.Contains("update trig_Other", error.Message, StringComparison.Ordinal);
        Assert.Equal("trig_Stored", HopperConfig.Load(stub.Env.Paths).Profiles[0].Warmup?.CloudJobId);
        stub.Reply(Remote("second", "update", "trig_Stored", 404, """{"error":"missing"}"""));
        Assert.Equal(("trig_Stored", true), CloudJob.Off(stub.Profile, stub.Env, stub.Stop));
        var saved = HopperConfig.Load(stub.Env.Paths).Profiles[0].Warmup!;
        Assert.Null(saved.CloudJobId);
        Assert.Equal("local", saved.Delivery);
        Assert.Equal("08:00", saved.ScheduledTime);
        Assert.Equal(CloudJob.Intro(stub.Profile, "off") +
            """Call the RemoteTrigger tool exactly once, with action "update", trigger_id "trig_Stored" and body {"enabled": false}. Call nothing else. Then reply with the tool's result.""",
            stub.Runs[1].Prompt);
        Assert.Contains("bypassPermissions", stub.Runs[1].Launch.Args);
        Assert.Equal("cloud job trig_Stored gone, forgotten", EventLog.Read(stub.Env.Paths).LastOrDefault()?.Detail);
    }

    [Fact]
    public void ListWarnsAboutOtherCallsAndKeepsReadableJobs()
    {
        using var stub = new Stub("trig_Stored");
        stub.Reply(Remote("one", "list", null, 200, """{"jobs":[{"id":"trig_Listed"},{"id":"other"}]}"""),
            Remote("two", "update", "trig_Other", 200, "{}"));
        var (jobs, warning) = CloudJob.List(stub.Profile, stub.Env, stub.Stop);
        Assert.Equal("trig_Listed", Assert.Single(jobs).Id);
        Assert.Equal("warning: the run made RemoteTrigger calls it was not asked for (update trig_Other): check `sessionhopper warmup cloud list sample` again and claude.ai/code/routines", warning);
        var run = Assert.Single(stub.Runs);
        Assert.DoesNotContain("--permission-mode", run.Launch.Args);
        Assert.Equal(CloudJob.Intro(stub.Profile, "list") +
            """Call the RemoteTrigger tool exactly once, with action "list". Call nothing else. Then reply with the tool's result.""",
            run.Prompt);
        Assert.Equal("trig_Stored", HopperConfig.Load(stub.Env.Paths).Profiles[0].Warmup?.CloudJobId);
    }

    [Fact]
    public void CreateDistinguishesRefusalFromAnUnreadableSuccess()
    {
        using var stub = new Stub();
        stub.Reply(Remote("first", "create", null, 403, """{"error":"refused"}"""));
        Assert.Equal("""claude.ai refused the cloud job (HTTP 403): {"error":"refused"}""",
            Assert.Throws<HopperException>(() => CloudJob.Create(stub.Profile, null, null, "scheduled", false, stub.Env, stub.Stop)).Message);
        stub.Reply(Remote("second", "create", null, 201, "{}"));
        Assert.Contains("a cloud job may exist anyway", Assert.Throws<HopperException>(() =>
            CloudJob.Create(stub.Profile, null, null, "scheduled", false, stub.Env, stub.Stop)).Message, StringComparison.Ordinal);
        Assert.Null(HopperConfig.Load(stub.Env.Paths).Profiles[0].Warmup?.CloudJobId);
    }

    private static string Remote(string toolId, string action, string? triggerId, int status, string body)
    {
        var input = new JsonObject { ["action"] = action, ["trigger_id"] = triggerId };
        var call = new JsonObject { ["type"] = "tool_use", ["id"] = toolId, ["name"] = "RemoteTrigger", ["input"] = input };
        var reply = new JsonObject
        {
            ["type"] = "tool_result", ["tool_use_id"] = toolId, ["content"] = FormattableString.Invariant($"HTTP {status}\n{body}"),
        };
        return Message("assistant", call) + "\n" + Message("user", reply) + "\n";

        static string Message(string type, JsonObject content) => FileIO.Sorted(new JsonObject
        {
            ["type"] = type, ["message"] = new JsonObject { ["content"] = new JsonArray(content) },
        });
    }

    private sealed class Stub : IDisposable
    {
        private readonly RunTestFolder box = new();
        private readonly Queue<string> replies = new();
        internal HopperEnvironment Env { get; }
        internal Terminator Stop { get; }
        internal Profile Profile { get; }
        internal List<(FakeRunProcesses.Launch Launch, string Prompt)> Runs { get; } = [];

        internal Stub(string? stored = null)
        {
            Env = box.Env;
            var path = Path.Combine(Env.Home, "sample-profile");
            Directory.CreateDirectory(path);
            Profile = new Profile("sample", path, true)
            {
                Warmup = new WarmupSettings { CloudJobId = stored, ScheduledTime = "08:00", Delivery = "both" },
            };
            new HopperConfig { Profiles = [Profile] }.Save(Env.Paths);
            Stop = new Terminator(new FakeRunProcesses(launch =>
            {
                var response = replies.Dequeue();
                return new FakeRunChild((stdin, stdout, _) =>
                {
                    using var input = new StreamReader(stdin, Encoding.UTF8, leaveOpen: true);
                    Runs.Add((launch, input.ReadToEnd()));
                    stdout.Write(Encoding.UTF8.GetBytes(response + WarmupFixture.Ok + "\n"));
                    return 0;
                });
            }), handleSignals: false);
        }

        internal void Reply(params string[] calls) => replies.Enqueue(string.Concat(calls));

        public void Dispose()
        {
            Stop.Dispose();
            box.Dispose();
        }
    }
}
