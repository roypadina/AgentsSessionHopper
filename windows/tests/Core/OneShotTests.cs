using System.IO.Pipes;
using System.Text;
using SessionHopper.Platform;

namespace SessionHopper.Tests;

public sealed class OneShotTests
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;
    private const double Now = 1_793_700_000;
    private const string Success = """{"type":"result","subtype":"success","is_error":false,"result":"ok"}""";

    [Fact]
    public void TestPrepareSwapsTheOutputFormat()
    {
        var text = OneShot.Prepare(["--model", "opus", "--session-id", "x"]);
        Assert.Equal(OneShot.Format.Text, text.Format);
        Assert.Equal(["-p", "--model", "opus", "--session-id", "x", "--output-format", "stream-json", "--verbose"], text.Args);
        var json = OneShot.Prepare(["-p", "--output-format", "json"]);
        Assert.Equal(OneShot.Format.Json, json.Format);
        Assert.Equal(["-p", "--output-format", "stream-json", "--verbose"], json.Args);
        var stream = OneShot.Prepare(["-p", "--output-format=stream-json", "--verbose"]);
        Assert.Equal(OneShot.Format.StreamJSON, stream.Format);
        Assert.Equal(["-p", "--verbose", "--output-format", "stream-json"], stream.Args);
    }

    [Fact]
    public void TestRateLimitEventBecomesProfileLimits()
    {
        var attempt = new OneShot.Attempt();
        attempt.Read("""{"type":"rate_limit_event","rate_limit_info":{"status":"allowed","resetsAt":1793715000,"rateLimitType":"five_hour","unifiedWindows":{"five_hour":{"utilization":0.16,"resetsAt":1793715000,"status":"allowed"},"seven_day":{"utilization":0.03,"resetsAt":1794204000,"status":"allowed"}}}}""", Now);
        attempt.Read(Success, Now);
        Assert.Equal(new LimitWindow(16, 1_793_715_000), attempt.Limits?.FiveHour);
        Assert.Equal(1_794_204_000, attempt.Limits?.SevenDay?.ResetsAt);
        Assert.Equal("ok", attempt.ResultText);
        Assert.Equal(new OneShot.Failure.None(), OneShot.Classify(attempt, Now));
    }

    [Fact]
    public void TestRejectedEventIsALimit()
    {
        var attempt = new OneShot.Attempt();
        attempt.Read("""{"type":"rate_limit_event","rate_limit_info":{"status":"rejected","resetsAt":1794204000,"rateLimitType":"seven_day"}}""", Now);
        Assert.Equal(new OneShot.Failure.Limit(1_794_204_000, true), OneShot.Classify(attempt, Now));
    }

    [Fact]
    public void TestFailureText()
    {
        OneShot.Failure Failing(string text)
        {
            var attempt = new OneShot.Attempt { Exit = 1 };
            var json = FileIO.Sorted(new System.Text.Json.Nodes.JsonObject { ["type"] = "result", ["is_error"] = true, ["result"] = text });
            attempt.Read(json, Now);
            return OneShot.Classify(attempt, Now);
        }

        Assert.Equal(new OneShot.Failure.Limit(1_793_736_000, true), Failing("You've hit your weekly limit · resets Nov 3, 8pm (UTC)"));
        Assert.Equal(new OneShot.Failure.Limit(1_793_715_000, false), Failing("Claude AI usage limit reached|1793715000"));
        Assert.Equal(new OneShot.Failure.Credits(), Failing("API Error: 402 This request requires more credits, or fewer max_tokens"));
        Assert.Equal(new OneShot.Failure.Credits(), Failing("API Error: 400 Your credit balance is too low to access the Anthropic API."));
        Assert.Equal(new OneShot.Failure.Credits(), Failing("""API Error: 429 {"error":{"type":"insufficient_quota"}}"""));
        Assert.Equal(new OneShot.Failure.Login(), Failing("OAuth access token is invalid"));
        Assert.Equal(new OneShot.Failure.Login(), Failing("Not logged in · Please run /login"));
        Assert.Equal(new OneShot.Failure.Other(), Failing("Error: tool crashed"));
        var ok = new OneShot.Attempt();
        ok.Read("""{"type":"result","is_error":false,"result":"the docs say usage limit is 5"}""", Now);
        Assert.Equal(new OneShot.Failure.None(), OneShot.Classify(ok, Now));
    }

    [Fact]
    public void TestResetTextParsing()
    {
        Assert.Equal(1_793_763_000, OneShot.ResetEpoch("resets 3:30am (utc)", Now));
        Assert.Equal(1_793_736_000, OneShot.ResetEpoch("resets 8pm (utc)", Now));
        Assert.Equal(1_798_848_000, OneShot.ResetEpoch("resets jan 2, 12am (utc)", Now));
        Assert.Null(OneShot.ResetEpoch("resets 8pm (europe/london)", Now));
        Assert.Equal(1_793_715_000, OneShot.ResetEpoch("limit reached|1793715000000", Now));
    }

    [Fact]
    public async Task TestInputForAnEndedClaudeFailsTheWriteInsteadOfEndingUs()
    {
        var feed = new InputFeed("hi\n"u8.ToArray());
        var (read, write) = FakeRunProcesses.Pipe();
        read.Dispose();
        await Task.Run(() => feed.Copy(write, feed.Turn), Cancellation).WaitAsync(TimeSpan.FromSeconds(5), Cancellation);
    }

    [Fact]
    public void TestRemoteTriggerCallsAreReadFromTheStream()
    {
        var attempt = new OneShot.Attempt();
        foreach (var line in new[]
        {
            """{"type":"assistant","message":{"content":[{"type":"tool_use","id":"t0","name":"ToolSearch","input":{"query":"select:RemoteTrigger"}}]}}""",
            """{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"t0","content":[{"type":"tool_reference","tool_name":"RemoteTrigger"}]}]}}""",
            """{"type":"assistant","message":{"content":[{"type":"tool_use","id":"t1","name":"RemoteTrigger","input":{"action":"get","trigger_id":"trig_X"}}]}}""",
            """{"type":"user","message":{"content":[{"tool_use_id":"t1","type":"tool_result","content":"HTTP 200\n{\"trigger\":{\"id\":\"trig_X\",\"cron_expression\":\"CRON_TZ=UTC 0 6 * * *\",\"enabled\":true}}"}]}}""",
        }) attempt.Read(line, 0);

        var call = Assert.Single(attempt.Remote);
        Assert.Equal("get", call.Action);
        Assert.Equal(200, call.Status);
        var trigger = CloudJob.ParseTrigger(FileIO.JsonObject(Assert.IsType<string>(call.Body)));
        Assert.Equal("trig_X", trigger?.Id);
        Assert.Equal("CRON_TZ=UTC 0 6 * * *", trigger?.Cron);
        Assert.Null(CloudJob.ParseTrigger(new System.Text.Json.Nodes.JsonObject { ["id"] = "trig_x; rm -rf" }));
        Assert.Equal("CRON_TZ=Asia/Jerusalem 5 6 * * 0,6", CloudJob.Cron(6 * 60 + 5, [1, 7], "Asia/Jerusalem"));
        Assert.Equal("CRON_TZ=UTC 0 0 * * *", CloudJob.Cron(0, null, "UTC"));
        Assert.Equal("CRON_TZ=UTC 0 0 * * 0,1,6", CloudJob.Cron(0, [7, 1, 7, 2], "UTC"));
    }

    [Fact]
    public void TestRemoteTriggerBodyKeepsATrailingArray()
    {
        var attempt = new OneShot.Attempt();
        attempt.Read("""{"type":"assistant","message":{"content":[{"type":"tool_use","id":"t1","name":"RemoteTrigger","input":{"action":"update","trigger_id":"trig_X"}}]}}""", 0);
        attempt.Read("""{"type":"user","message":{"content":[{"tool_use_id":"t1","type":"tool_result","content":"HTTP 200\n[{\"id\":\"trig_X\"}]\nDone."}]}}""", 0);
        Assert.Equal("trig_X", attempt.Remote[0].TriggerID);
        Assert.Equal("""[{"id":"trig_X"}]""", attempt.Remote[0].Body);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DrainsBothOutputPipesWhileInputIsBlocked(bool readsInput)
    {
        var data = Enumerable.Repeat((byte)'x', 512 * 1024).ToArray();
        var diagnostics = Enumerable.Repeat((byte)'e', 256 * 1024).ToArray();
        var processes = new FakeRunProcesses(_ => new FakeRunChild((input, output, error) =>
        {
            error.Write(diagnostics);
            output.Write(data);
            output.Write("\n"u8);
            output.Write(Encoding.UTF8.GetBytes(Success));
            if (readsInput)
            {
                using var received = new MemoryStream();
                input.CopyTo(received);
                return received.ToArray().SequenceEqual(data) ? 0 : 70;
            }

            // Exit with the parent's writer still blocked.
            return 9;
        }));
        using var stop = new Terminator(processes, handleSignals: false);
        using var stdout = new MemoryStream();
        using var stderr = new MemoryStream();
        var attempt = await Task.Run(() => OneShot.RunAttempt("fixture", [], new Dictionary<string, string>(),
            new InputFeed(data), true, stop, output: stdout, error: stderr), Cancellation).WaitAsync(TimeSpan.FromSeconds(10), Cancellation);

        Assert.Equal("ok", attempt.ResultText);
        Assert.Equal(readsInput ? 0 : 9, attempt.Exit);
        Assert.Equal(new string('e', 64 * 1024), attempt.Stderr);
        Assert.Equal(diagnostics, stderr.ToArray());
        Assert.Equal(data.Concat("\n"u8.ToArray()).Concat(Encoding.UTF8.GetBytes(Success)), stdout.ToArray());
    }

    [Fact]
    public async Task ReplaysTheTurnAndFeedsLaterInputWithoutClosingIt()
    {
        var (source, send) = FakeRunProcesses.Pipe();
        using var callerStdin = source;
        using var callerWriter = send;
        var feed = new InputFeed(source);
        var launches = 0;
        var processes = new FakeRunProcesses(_ =>
        {
            var launch = ++launches;
            return new FakeRunChild((input, output, _) =>
            {
                var turn = new byte[4];
                input.ReadExactly(turn);
                if (!turn.AsSpan().SequenceEqual("turn"u8)) return 70;
                if (launch == 1)
                {
                    output.Write("""{"type":"result","is_error":true,"result":"usage limit"}"""u8);
                    output.Write("\n"u8);
                    output.Flush();
                    return input.ReadByte() == -1 ? 1 : 70;
                }

                var result = input.ReadByte();
                output.Write(Encoding.UTF8.GetBytes(Success));
                return result == '!' ? 0 : 70;
            });
        });
        using var stop = new Terminator(processes, handleSignals: false);
        send.Write("turn"u8);
        var first = await Task.Run(() => OneShot.RunAttempt("fixture", [], new Dictionary<string, string>(),
            feed, false, stop), Cancellation).WaitAsync(TimeSpan.FromSeconds(5), Cancellation);
        Assert.Equal(new OneShot.Failure.Limit(null, false), OneShot.Classify(first, Now));
        Assert.Equal(1, first.Exit);

        var retry = Task.Run(() => OneShot.RunAttempt("fixture", [], new Dictionary<string, string>(), feed, false, stop), Cancellation);
        send.Write("!"u8);
        var second = await retry.WaitAsync(TimeSpan.FromSeconds(5), Cancellation);
        Assert.Equal(0, second.Exit);
        Assert.Equal(new OneShot.Failure.None(), OneShot.Classify(second, Now));
        Assert.Equal(2, launches);
    }

    [Fact]
    public async Task ARejectedTurnCannotLeaveAWriterBlocked()
    {
        var processes = new FakeRunProcesses(_ => new FakeRunChild((input, output, _) =>
        {
            input.ReadExactly(new byte[4096]);
            output.Write("""{"type":"result","is_error":true,"result":"usage limit"}"""u8);
            output.Write("\n"u8);
            output.Flush();
            return 1;
        }, waitForKill: true));
        using var stop = new Terminator(processes, handleSignals: false);
        var attempt = await Task.Run(() => OneShot.RunAttempt("fixture", [], new Dictionary<string, string>(),
            new InputFeed(new byte[2 * 1024 * 1024]), false, stop), Cancellation).WaitAsync(TimeSpan.FromSeconds(5), Cancellation);
        Assert.False(stop.Requested);
        Assert.Equal(new OneShot.Failure.Limit(null, false), OneShot.Classify(attempt, Now));
    }

    [Fact]
    public async Task CtrlCWhileInputIsBlockedEndsTheChildAndRequestsStop()
    {
        using var childStarted = new ManualResetEventSlim();
        var processes = new FakeRunProcesses(_ => new FakeRunChild((input, _, _) =>
        {
            input.ReadExactly(new byte[4096]);
            childStarted.Set();
            return 1;
        }, waitForKill: true));
        using var stop = new Terminator(processes);
        var run = Task.Run(() => OneShot.RunAttempt("fixture", [], new Dictionary<string, string>(),
            new InputFeed(new byte[2 * 1024 * 1024]), false, stop), Cancellation);
        Assert.True(childStarted.Wait(TimeSpan.FromSeconds(5), Cancellation));
        Assert.True(processes.Signals.Waiting);
        processes.Signal();
        var attempt = await run.WaitAsync(TimeSpan.FromSeconds(5), Cancellation);
        Assert.True(stop.Requested);
        Assert.Equal(143, attempt.Exit);
        Assert.Equal(143, OneShot.RunAttempt("fixture", [], new Dictionary<string, string>(), new InputFeed([]), false, stop).Exit);
        Assert.Equal(1, processes.LaunchCount);
    }

    [Fact]
    public async Task WatchdogEndsOnlyTheProbe()
    {
        var processes = new FakeRunProcesses(_ => new FakeRunChild((_, _, _) => 1, waitForKill: true));
        using var stop = new Terminator(processes, handleSignals: false);
        var attempt = await Task.Run(() => OneShot.RunAttempt("fixture", [], new Dictionary<string, string>(),
            new InputFeed([]), false, stop, timeout: 0.1), Cancellation).WaitAsync(TimeSpan.FromSeconds(5), Cancellation);
        Assert.False(stop.Requested);
        Assert.Equal(143, attempt.Exit);
    }

    [Fact]
    public void EmitsExactUtf8AndLineEndings()
    {
        const string json = """{"type":"result","subtype":"success","result":"café"}""";
        var attempt = new OneShot.Attempt();
        attempt.Read(json, Now);
        using var bytes = new MemoryStream();
        OneShot.Emit(attempt, OneShot.Format.Text, bytes);
        Assert.Equal("café\n"u8.ToArray(), bytes.ToArray());
        bytes.SetLength(0);
        OneShot.Emit(attempt, OneShot.Format.Json, bytes);
        Assert.Equal(Encoding.UTF8.GetBytes(json + "\n"), bytes.ToArray());
        bytes.SetLength(0);
        OneShot.Emit(attempt, OneShot.Format.StreamJSON, bytes);
        Assert.Empty(bytes.ToArray());
    }
}

public sealed class OneShotLaterTests
{
    [Fact]
    public void TestRetryResumesOnlyAnExistingTranscript()
    {
        using var box = new RunTestFolder();
        var projects = Path.Combine(box.Root, "projects");
        const string id = "8a1f1d3c-0000-4000-8000-000000000001";
        string[] args = ["-p", "--session-id", id];
        Assert.Equal(args, OneShot.RetryArgs(args, projects));
        box.Write("{}", "projects", "-w", id + ".jsonl");
        Assert.Equal(["-p", "--resume", id], OneShot.RetryArgs(args, projects));
        Assert.Equal(["-p", "--resume", id], OneShot.RetryArgs(["-p", "--session-id=" + id], projects));
    }
}

internal sealed class FakeRunProcesses(Func<FakeRunProcesses.Launch, IHiddenChild> start) : IProcesses
{
    internal sealed record Launch(string Exe, IReadOnlyList<string> Args, IReadOnlyDictionary<string, string>? Env, string? Folder);
    internal sealed class FakeSignals : ITerminalSignals
    {
        public bool Waiting { get; set; }
        public bool Interrupted => false;
        public ITerminalChild? Child { get; set; }
        public void Dispose() { }
    }

    private Action? ending;
    internal FakeSignals Signals { get; } = new();
    internal int LaunchCount { get; private set; }
    internal void Signal() => ending!();

    internal static (Stream Read, Stream Write) Pipe()
    {
        var read = new AnonymousPipeServerStream(PipeDirection.In);
        var write = new AnonymousPipeClientStream(PipeDirection.Out, read.ClientSafePipeHandle);
        return (read, write);
    }

    public IHiddenChild StartHidden(string exe, IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? env, string? folder)
    {
        LaunchCount++;
        return start(new Launch(exe, args, env, folder));
    }

    public ITerminalSignals TakeSignals(Action finish)
    {
        ending = finish;
        return Signals;
    }

    public ITerminal Terminal => throw new NotSupportedException();
    public ITerminalChild StartInTerminal(string exe, IReadOnlyList<string> args, IReadOnlyDictionary<string, string> env, bool supervised) => throw new NotSupportedException();
    public void StartDetached(string exe, IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? env) => throw new NotSupportedException();
    public bool IsAlive(int pid, long? started = null) => throw new NotSupportedException();
    public long? StartTime(int pid) => throw new NotSupportedException();
    public double? StartedAt(int pid) => throw new NotSupportedException();
    public IReadOnlyList<ProcessFact> All() => throw new NotSupportedException();
    public int Parent => throw new NotSupportedException();
    public Func<bool> WatchParent() => throw new NotSupportedException();
    public double Uptime() => throw new NotSupportedException();
    public ulong? Footprint(int? pid = null) => throw new NotSupportedException();
    public string? Which(string name, string? path, Func<string, bool>? skip = null) => throw new NotSupportedException();
    public (string Exe, string[] Args) UserShell(string command, IReadOnlyDictionary<string, string> env) => throw new NotSupportedException();
}

internal sealed class FakeRunChild : IHiddenChild
{
    private readonly ManualResetEventSlim killed = new();
    private readonly Task<int> work;

    internal FakeRunChild(Func<Stream, Stream, Stream, int> run, bool waitForKill = false)
    {
        var (stdin, input) = FakeRunProcesses.Pipe();
        var (output, stdout) = FakeRunProcesses.Pipe();
        var (error, stderr) = FakeRunProcesses.Pipe();
        Input = input;
        Output = output;
        Error = error;
        work = Task.Run(() =>
        {
            using (stdin)
            using (stdout)
            using (stderr)
            {
                var exit = run(stdin, stdout, stderr);
                if (!waitForKill) return exit;
                if (!killed.Wait(TimeSpan.FromSeconds(15))) return 70;
                return 137;
            }
        });
    }

    public int Pid => 42;
    public Stream Input { get; }
    public Stream Output { get; }
    public Stream Error { get; }
    public bool HasExited => work.IsCompleted;

    public int? Wait(TimeSpan? timeout = null)
    {
        if (timeout is { } duration && !work.Wait(duration)) return null;
        return work.GetAwaiter().GetResult();
    }

    public void Terminate() => killed.Set();
    public void Kill() => killed.Set();

    public void Dispose()
    {
        Input.Dispose();
        Output.Dispose();
        Error.Dispose();
        killed.Dispose();
    }
}

internal sealed class RunTestFolder : IDisposable
{
    internal string Root { get; } = Directory.CreateTempSubdirectory("hopper-run-").FullName;
    internal HopperEnvironment Env
    {
        get
        {
            var home = Path.Combine(Root, "home");
            var state = Path.Combine(Root, "state");
            Directory.CreateDirectory(home);
            Directory.CreateDirectory(state);
            // The test runner is a local executable. Every attempted launch is intercepted by the fake.
            return new HopperEnvironment(home, state, Path.Combine(Root, "hopper-fixture"), Environment.ProcessPath!,
                vars: new Dictionary<string, string> { ["DISABLE_UPDATES"] = "1" });
        }
    }

    internal void Write(string text, params string[] parts)
    {
        var path = Path.Combine(Root, Path.Combine(parts));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    public void Dispose() => TestFolders.Remove(Root);
}
