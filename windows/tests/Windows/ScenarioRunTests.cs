using System.Diagnostics;
using System.Text.Json.Nodes;
using SessionHopper.Tests.Bench;

namespace SessionHopper.Tests;

/// <summary>The commands that run Claude Code without a window: <c>run</c>, <c>delegate</c>, warm-up and the cloud jobs, with the program we ship.</summary>
public class ScenarioRunTests
{
    private static readonly string Real = TestFolder.Claude ?? "";
    /// <summary>What a command line, a pipe or a code page may break.</summary>
    private const string Odd = "שלום \"עולם\" 100% & ^ | <b> \\\" C:\\dir\\ 😀";

    private sealed class Commands
    {
        private readonly TestFolder t;
        private readonly Dictionary<string, string> vars;
        public HopperEnvironment Env { get; }

        public Commands(TestFolder t, string claude, params (string, string)[] more)
        {
            this.t = t;
            Engine.Prepare(t);
            (Env, vars) = Engine.Settings(t, claude, more);
        }

        public PipedProcess Start(params string[] args)
        {
            var p = new PipedProcess(t.Program, args, vars, t.Work, t.Job);
            t.Owns(p);
            return p;
        }

        public (int Code, string Output, string Error) Run(string[] args, string? input = null)
        {
            var p = Start(args);
            if (input != null) p.Send(input);
            p.CloseInput();
            return End(p, string.Join(' ', args));
        }

        public (int Code, string Output, string Error) End(PipedProcess p, string what)
        {
            var code = p.Process.Wait(Patience.Of(60)) ?? throw new TimeoutException($"{what}\n{t.Report()}\n{string.Join('\n', p.Output.Concat(p.Error))}");
            Assert.True(p.Drained());
            return (code, string.Join('\n', p.Output), string.Join('\n', p.Error));
        }

        public List<HopperEvent> Events(string type) => [.. EventLog.Read(Env.Paths).Where(e => e.Type == type)];
    }

    /// <summary>All texts of the last request, as the server got them.</summary>
    private static string Asked(string body) =>
        string.Join('\n', JsonNode.Parse(body)!["messages"]!.AsArray().Select(m => m!["content"]).Select(c => c is JsonArray a ? string.Join('\n', a.Select(b => b!["text"]?.ToString())) : c?.ToString()));

    [ClaudeFact]
    public void Run_answers_and_goes_on_with_the_next_profile_at_a_limit()
    {
        using var t = new TestFolder();
        var c = new Commands(t, Real);
        t.Api.PerToken[Engine.TokenOne] = "limit";
        var (code, output, error) = c.Run(["run", "--", "-p", Odd], "FROM-THE-PIPE " + Odd);
        Assert.True(code == 0, error);
        Assert.Equal("ANSWER-1", output);
        Assert.Contains("default cannot take this run, retrying on two", error);
        var asked = Asked(t.Api.Turns[^1].Body);
        Assert.Contains("FROM-THE-PIPE " + Odd, asked);
        Assert.Equal(2, asked.Split(Odd).Length - 1);
        var run = Assert.Single(c.Events("run"));
        Assert.Equal(("default", "two", "ok"), (run.From, run.To, run.Trigger));
        Assert.Equal(100, LimitStore.Read("default", c.Env.Paths)?.FiveHour?.UsedPercentage);
        // The next one does not try the full profile again, and its long answer is whole.
        var before = t.Api.Turns.Count;
        (code, output, error) = c.Run(["run", "--", "[[big 500]]"]);
        Assert.True(code == 0, error);
        Assert.EndsWith("END-OF-BIG", output);
        Assert.Equal(500, output.Split('\n').Count(l => l == new string('x', 1023)));
        Assert.Equal(before + 1, t.Api.Turns.Count);
        t.Until("the end of all programs", () => t.Running().Length == 0, 5);
    }

    [WindowsFact]
    public void Run_gives_input_output_and_exit_code_as_they_are()
    {
        using var t = new TestFolder();
        var c = new Commands(t, TestFolder.FakeClaude);
        var answer = new JsonObject { ["type"] = "result", ["subtype"] = "error", ["is_error"] = true, ["result"] = Odd }.ToJsonString();
        File.WriteAllText(t["scenario"], $"read\nerror a warning {Odd}\nprint {answer}\nexit 7\n");
        var (code, output, error) = c.Run(["run", "--", "-p", Odd], "typed " + Odd);
        Assert.Equal((7, Odd), (code, output));
        Assert.Contains("a warning " + Odd, error);
        Assert.Equal("typed " + Odd, File.ReadAllText(t["input"]).Trim());
        Assert.Equal(["-p", Odd], File.ReadAllText(Directory.GetFiles(t.Root, "argv-*").Single()).Split('\0')[..2]);
        // As it came, for programs that read it line by line.
        (code, output, _) = c.Run(["run", "--", "-p", "x", "--output-format", "stream-json"], "typed");
        Assert.Equal((7, answer), (code, output));
    }

    [ClaudeFact]
    public void Ctrl_C_ends_a_run_and_so_does_the_end_of_its_caller()
    {
        using var t = new TestFolder();
        var c = new Commands(t, Real);
        var e = new Engine(t, Real, ["run", "--", "-p", "[[slow 40]] go"]);
        t.Until("the turn", () => t.Api.Turns.Count == 1, 30, e.Console);
        var clock = Stopwatch.StartNew();
        e.Console.Send("\u0003");
        t.Until("the end", () => e.Console.Program.HasExited, 10, e.Console);
        TestFolder.Note($"Ctrl-C: ended after {clock.ElapsedMilliseconds} ms, code {e.Console.Program.ExitCode}");
        Assert.Equal(143, e.Console.Program.ExitCode);
        t.Until("the end of claude", () => t.Running().All(p => p.Name is not ("claude.exe" or "sessionhopper.exe")), 5);

        var p = c.Start("run", "--", $"[[bash {Session.LongTool("tool")}]] go");
        p.CloseInput();
        t.Until("the command", () => t.Read("tools.log", "start").Count == 1, 30);
        p.Process.Kill();
        t.Until("the end of claude and its command", () => t.Running().All(r => r.Name is not ("claude.exe" or "sessionhopper.exe" or "bash.exe")), 10);
    }

    [ClaudeFact]
    public void Delegate_asks_the_named_model_on_another_profile()
    {
        using var t = new TestFolder();
        // As from inside a session on the first profile, which must not be asked.
        var c = new Commands(t, Real, ("SESSIONHOPPER_PROFILE", "default"));
        t.Api.PerToken[Engine.TokenOne] = "auth";
        var (code, output, error) = c.Run(["delegate", "--model", "claude-haiku-5-5", Odd]);
        Assert.True((code, output) == (0, "ANSWER-1"), $"{code} {output} {error}");
        Assert.Contains(Odd, Asked(t.Api.Turns[^1].Body));
        Assert.StartsWith("claude-haiku-5-5", t.Api.Turns[^1].Model);
        // The task from a pipe.
        (code, output, error) = c.Run(["delegate", "--model=claude-sonnet-5-6"], "PIPED " + Odd);
        Assert.True((code, output) == (0, "ANSWER-2"), $"{code} {output} {error}");
        Assert.Contains("PIPED " + Odd, Asked(t.Api.Turns[^1].Body));
        Assert.StartsWith("claude-sonnet-5-6", t.Api.Turns[^1].Model);
        Assert.Equal(["two", "two"], c.Events("run").Select(e => e.To));
        Assert.Equal(2, t.Api.Turns.Count);
    }

    [ClaudeFact]
    public void A_planned_warm_up_sends_one_small_request_on_its_profile()
    {
        using var t = new TestFolder();
        var c = new Commands(t, Real);
        t.Api.PerToken[Engine.TokenOne] = "auth";
        t.Api.ResetsAt = DateTimeOffset.UtcNow.AddHours(5).ToUnixTimeSeconds();
        foreach (var args in new[] { $"set two mode fixed time {DateTime.Now.AddMinutes(-2):HH\\:mm}", "on two" })
            Assert.Equal(0, c.Run(["warmup", .. args.Split(' ')]).Code);
        var now = FileIO.Now();
        LimitStore.Write(new ProfileLimits(new LimitWindow(50, now - 600), new LimitWindow(10, now + 86_400), now - 7200), "two", c.Env.Paths);

        // Two at the same moment, as the app and the user can start them.
        var (a, b) = (c.Start("warmup", "tick"), c.Start("warmup", "tick"));
        a.CloseInput();
        b.CloseInput();
        var ends = new[] { c.End(a, "tick"), c.End(b, "tick") };
        Assert.All(ends, end => Assert.Equal(0, end.Code));
        Assert.Contains(ends, end => end.Output.StartsWith("two: started the window until ", StringComparison.Ordinal));
        Assert.Equal("", c.Run(["warmup", "tick"]).Output);

        var request = Assert.Single(t.Api.Requests, r => r.Path.StartsWith("/v1/messages", StringComparison.Ordinal) && !r.Path.Contains("count_tokens"));
        TestFolder.Note($"the request: {request.Model}, {request.Body.Length} characters, {request.Tools} tools");
        Assert.Contains("haiku", request.Model);
        Assert.Equal(0, request.Tools);
        Assert.Contains("reply ok", Asked(request.Body));
        Assert.Equal("two", Assert.Single(c.Events("warmup")).To);
        Assert.Equal(42, LimitStore.Read("two", c.Env.Paths)?.FiveHour?.UsedPercentage);
        Assert.Contains("window open until ", c.Run(["warmup", "status"]).Output);
        // By hand while it is open: refused.
        var (code, output, _) = c.Run(["warmup", "now", "two"]);
        Assert.True(code == 1 && output.Contains("refused, its window is open"), output);
    }

    private const string Job = "trig_01AbCdEf";

    /// <summary>One answer of claude.ai to the tool that makes cloud jobs, as Claude Code writes both down.</summary>
    private static string Remote(JsonObject input, string answer) => string.Concat(new JsonObject[]
    {
        new() { ["type"] = "assistant", ["message"] = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_use", ["id"] = "toolu_1", ["name"] = "RemoteTrigger", ["input"] = input }) } },
        new() { ["type"] = "user", ["message"] = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = "toolu_1", ["content"] = answer }) } },
        new() { ["type"] = "result", ["subtype"] = "success", ["is_error"] = false, ["result"] = "done" },
    }.Select(line => $"print {line.ToJsonString()}\n")) + "exit 0\n";

    /// <summary>
    /// With the fake Claude Code: the real one takes the switch that keeps the bench off the network as a reason not to ask claude.ai
    /// (<see cref="The_real_Claude_Code_has_the_tool_for_cloud_jobs"/>).
    /// </summary>
    [WindowsFact]
    public void A_cloud_job_is_made_listed_and_turned_off()
    {
        using var t = new TestFolder();
        var c = new Commands(t, TestFolder.FakeClaude);
        WarmupSettings? Stored() => HopperConfig.Load(c.Env.Paths).Profile("two")!.Warmup;
        string Trigger(bool on) => new JsonObject { ["id"] = Job, ["name"] = "ASH warm-up", ["cron_expression"] = "CRON_TZ=UTC 30 6 * * 1,3", ["enabled"] = on, ["next_run_at"] = "2027-01-04T06:30:00Z" }.ToJsonString();

        File.WriteAllText(t["scenario"], string.Concat(Enumerable.Repeat("read\n", 7)) + Remote(new() { ["action"] = "create" }, $"HTTP 200\n{{\"trigger\":{Trigger(true)}}}\nCreated."));
        var (code, output, error) = c.Run(["warmup", "cloud", "create", "two", "time", "06:30", "days", "mon,wed"]);
        Assert.True(code == 0, error);
        Assert.Equal($"Cloud job {Job} created on two: 06:30 Mon,Wed, delivery both, next run 2027-01-04T06:30:00Z\nManage or delete it on claude.ai: https://claude.ai/code/routines/{Job}", output);
        Assert.Equal((Job, "06:30", "both"), (Stored()!.CloudJobId, Stored()!.ScheduledTime, Stored()!.Delivery));
        var body = JsonNode.Parse(File.ReadAllLines(t["input"])[5])!;
        // claude.ai knows the names of time zones that the rest of the world uses, not those of Windows.
        Assert.Matches(@"^CRON_TZ=(UTC|[A-Za-z_]+/[A-Za-z_/]+) 30 6 \* \* 1,3\z", (string)body["cron_expression"]!);
        Assert.Contains(".claude-two -p --model sonnet --tools RemoteTrigger,Skill,ToolSearch ", File.ReadAllLines(t["launches"])[0]);
        // A second one only when it is asked for.
        (code, _, error) = c.Run(["warmup", "cloud", "create", "two"]);
        Assert.True(code == 1 && error.Contains("already has cloud job " + Job), error);

        File.WriteAllText(t["scenario"], Remote(new() { ["action"] = "list" }, $"HTTP 200\n{{\"triggers\":[{Trigger(true)}]}}"));
        (code, output, error) = c.Run(["warmup", "cloud", "list", "two"]);
        Assert.True(code == 0, error);
        Assert.Equal($"Stored: {Job}\n  {Job}  ASH warm-up  CRON_TZ=UTC 30 6 * * 1,3  enabled  next 2027-01-04T06:30:00Z", output);

        // Refused by claude.ai: it stays stored.
        File.WriteAllText(t["scenario"], Remote(new() { ["action"] = "update", ["trigger_id"] = Job }, "HTTP 500\n{\"error\":\"later\"}"));
        Assert.Equal(1, c.Run(["warmup", "cloud", "off", "two"]).Code);
        Assert.Equal(Job, Stored()!.CloudJobId);
        File.WriteAllText(t["scenario"], Remote(new() { ["action"] = "update", ["trigger_id"] = Job }, $"HTTP 200\n{{\"trigger\":{Trigger(false)}}}"));
        (code, output, error) = c.Run(["warmup", "cloud", "off", "two"]);
        Assert.True(code == 0, error);
        Assert.StartsWith($"Cloud job {Job} turned off; two is back to local delivery.", output);
        Assert.Equal((null, "local"), (Stored()!.CloudJobId, Stored()!.Delivery));
        Assert.Equal(["cloud", "cloud"], c.Events("warmup").Select(e => e.Trigger));
    }

    /// <summary>The real one takes our command line, has the tool and runs it without a question. The tool itself does not work in the bench, and nothing is stored.</summary>
    [ClaudeFact]
    public void The_real_Claude_Code_has_the_tool_for_cloud_jobs()
    {
        using var t = new TestFolder();
        var c = new Commands(t, Real);
        foreach (var action in new[] { "create", "list" })
        {
            // What a model does with our words: the tool, once, with the body as it stands there.
            t.Api.Tool = r =>
            {
                if (r.Body.Contains("tool_result", StringComparison.Ordinal) || !r.Body.Contains("exactly once", StringComparison.Ordinal)) return null;
                var input = new JsonObject { ["action"] = action };
                if (Asked(r.Body).Split('\n').FirstOrDefault(l => l.StartsWith('{')) is { } body) input["body"] = JsonNode.Parse(body);
                return ("RemoteTrigger", input);
            };
            var (code, _, error) = c.Run(["warmup", "cloud", action, "two"]);
            Assert.Equal(1, code);
            Assert.Contains(action == "create" ? "the create call's result was not read" : "could not list the cloud jobs", error);
            Assert.Contains("Cloud scheduled tasks unavailable", t.Api.Requests.Last(r => r.Path.StartsWith("/v1/messages", StringComparison.Ordinal)).Body);
        }
        Assert.Null(HopperConfig.Load(c.Env.Paths).Profile("two")!.Warmup);
        Assert.Empty(t.Api.Refused);
    }
}
