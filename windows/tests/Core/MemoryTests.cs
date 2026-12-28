using SessionHopper.Platform;

namespace SessionHopper.Tests;

/// <summary>Not beside other tests: what they hold would be counted too.</summary>
[CollectionDefinition("Memory", DisableParallelization = true)]
public sealed class MemoryCollection;

/// <summary>
/// Issue #79: a supervisor grew by gigabytes over a day. .NET has no autorelease pools, so what Swift measures in malloc's zones is measured
/// here in what the collector finds still in use.
/// </summary>
[Collection("Memory")]
public sealed class MemoryTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("ash-memory-").FullName;
    public void Dispose() => TestFolders.Remove(root);

    /// <summary>
    /// Runs the supervisor's real watch loop (1 ms poll) over a child that only sleeps, for <paramref name="seconds"/>, then ends the child.
    /// <paramref name="pending"/>: a move is queued while the transcript's last turn is unfinished, so every pass reads the transcript's tail:
    /// the heaviest thing the loop does.
    /// </summary>
    private (HopperEnvironment Env, long First, long Last) Watching(bool pending, double seconds, Dictionary<string, string>? vars = null)
    {
        var env = new HopperEnvironment(Path.Combine(root, "home"), Path.Combine(root, "state"), "/opt/x/sessionhopper", pollInterval: 0.001, vars: vars);
        string Dir(string name) => Directory.CreateDirectory(Path.Combine(env.Home, name)).FullName;
        var config = new HopperConfig
        {
            Profiles = [new Profile("default", Dir(".claude"), false), new Profile("other", Dir(".claude-other"), true)],
        };
        config.Save(env.Paths);
        var id = Guid.NewGuid().ToString();
        var files = env.Paths.Session(id);
        if (pending)
        {
            var dir = Directory.CreateDirectory(Path.Combine(Profiles.ProjectsDir(config, env.Home), "-w")).FullName;
            var result = """{"type":"user","timestamp":"2026-12-14T09:00:00.000Z","message":{"content":[{"type":"tool_result","content":"X"}]}}""".Replace("X", new string('x', 2000));
            File.WriteAllText(Path.Combine(dir, id + ".jsonl"), string.Concat(Enumerable.Repeat(result + "\n", 32)));
            FileIO.Encode(new PendingMove("other", "confirm", "cli"), files.Pending);
        }
        var variables = HopperEnvironment.Current().Vars;
        var (exe, args) = OperatingSystem.IsWindows() ? (Path.Combine(Environment.SystemDirectory, "ping.exe"), new[] { "-n", "600", "127.0.0.1" }) : ("/bin/sleep", ["600"]);
        var child = Os.Processes.StartInTerminal(exe, args, variables, supervised: true);
        Exception? error = null;
        try
        {
            var supervisor = new Supervisor(env, new LaunchOptions(), _ => { });
            var loop = new Thread(() =>
            {
                try { supervisor.Watch(child, config.Profiles[0], config.Profiles, files, id, Profiles.ProjectsDir(config, env.Home), relaunch: false, guarded: false); }
                catch (Exception e) { error = e; }
            });
            loop.Start();
            Thread.Sleep(500);   // past the first passes: caches, statics
            var first = GC.GetTotalMemory(true);
            Thread.Sleep(TimeSpan.FromSeconds(seconds));
            var last = GC.GetTotalMemory(true);
            child.Kill();
            Assert.True(loop.Join(TimeSpan.FromSeconds(10)), "the loop ends when its child does");
            if (error is NotImplementedException) throw error;
            Assert.Null(error);
            return (env, first, last);
        }
        finally { child.Kill(); }
    }

    [Fact(SkipExceptions = [typeof(NotImplementedException)])]
    public void WatchLoopDoesNotGrow()
    {
        var (_, first, last) = Watching(pending: true, seconds: 2);
        Assert.True(last - first < 8 << 20, $"the watch loop kept {(last - first) / 1024} KB");
    }

    [Fact]
    public void ParsingAStreamLeavesNothingBehind()
    {
        var line = """{"type":"assistant","message":{"content":[{"type":"text","text":"X"}]}}""".Replace("X", new string('x', 2000));
        var parsed = Parse(line);   // caches and shared buffers of the first round are no leak
        var before = GC.GetTotalMemory(true);
        Assert.DoesNotContain(parsed, one => one.IsAlive);
        // Ten times Swift's 2,000 lines for eight times its limit: the test runner itself puts 1 to 2 MB aside meanwhile.
        for (var i = 0; i < 10; i++) Parse(line);
        var grown = GC.GetTotalMemory(true) - before;
        Assert.True(grown < 8 << 20, $"20,000 parsed lines kept {grown / 1024} KB");

        // Not inlined: this method would still hold the last line.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static List<WeakReference> Parse(string line) => [.. Enumerable.Range(0, 2000).Select(_ => new WeakReference(FileIO.JsonObject(line)))];
    }

    [Fact(SkipExceptions = [typeof(NotImplementedException)])]
    public void SupervisorPastTheMemoryLimitSaysSoOnce()
    {
        // A 1 MB limit, looked at on every evaluation: this test process is well past it.
        var env = Watching(pending: false, seconds: 1.3, new() { ["SESSIONHOPPER_MEMORY_LIMIT_MB"] = "1", ["SESSIONHOPPER_MEMORY_CHECK"] = "0" }).Env;
        var events = EventLog.Read(env.Paths).Where(e => e.Type == "memory").ToList();
        Assert.Single(events);
        var alert = Assert.Single(Alerts.Read(env.Paths), a => a.Kind == "memory");
        Assert.True(alert.Mac, "on by default: nobody watches a supervisor's memory");
        Assert.Contains(events[0].Detail ?? "?", alert.Body);
        Assert.Equal(AlertStyle.Capsule, AlertKind.Memory.DefaultStyle);
    }

    [Fact(SkipExceptions = [typeof(NotImplementedException)])]
    public void FootprintReadsALiveProcess()
    {
        Assert.True(Footprint.Bytes() > 1 << 20, "this test process holds more than 1 MB");
        Assert.Equal(Footprint.Bytes() is null, Footprint.Bytes(Environment.ProcessId) is null);
        Assert.Null(Footprint.Bytes(99_999_999));
    }

    [Theory]
    [InlineData(38UL << 20, "38 MB")]
    [InlineData(7987UL << 20, "7.8 GB")]
    [InlineData((38UL << 20) + (1 << 19), "39 MB")]
    [InlineData(1280UL << 20, "1.2 GB")]
    [InlineData(1792UL << 20, "1.8 GB")]
    [InlineData(2048UL << 20, "2.0 GB")]
    public void FootprintText(ulong bytes, string text) => Assert.Equal(text, Footprint.Text(bytes));

    [Fact(SkipExceptions = [typeof(NotImplementedException)])]
    public void DoctorListsTheSessionsThatHoldTooMuch()
    {
        var small = (new SessionRecord("aaaa", "aaaa", 1, 1, "p", "/w/small", ""), 38UL << 20);
        var big = (new SessionRecord("bbbb", "bbbb", 1, 1, "p", "/w/big", ""), 7987UL << 20);
        Assert.Null(Doctor.Memory([], p => p));
        var fine = Doctor.Memory([small], p => p)!;
        Assert.Equal(Doctor.Level.Ok, fine.Level);
        Assert.Contains("38 MB", fine.Message);
        var warn = Doctor.Memory([small, big], p => p)!;
        Assert.Equal(Doctor.Level.Warn, warn.Level);
        Assert.Contains("1 of 2", warn.Message);
        Assert.Contains("7.8 GB  /w/big  sessionhopper --resume bbbb", warn.Message);
        Assert.DoesNotContain("/w/small", warn.Message);
    }
}
