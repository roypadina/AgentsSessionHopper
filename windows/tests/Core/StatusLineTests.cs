using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using SessionHopper.Platform;

namespace SessionHopper.Tests;

public sealed class StatusLineTests : IDisposable
{
    private readonly ReadingSandbox box = new();
    private readonly double reset = Math.Round(FileIO.Now()) + 3600;
    private const string Input = """
        {"session_id":"s","model":{"display_name":"Opus"},"rate_limits":{"five_hour":{"used_percentage":42.4,"resets_at":4102444800},"seven_day":{"used_percentage":61,"resets_at":4102444800}}}
        """;

    private StatePaths Paths => box.Env().Paths;
    private ProfileLimits? Stored => LimitStore.Read("work", Paths);

    [Fact]
    public void RecordsLimitsAndPrintsDefault()
    {
        var env = box.Env(new() { ["SESSIONHOPPER_PROFILE"] = "work" });
        Assert.Equal("work · 5h 42% · 7d 61%\n", Run(Input, env));
        Assert.Equal(42.4, Stored?.FiveHour?.UsedPercentage);
    }

    [Fact]
    public void ChainsUserCommandWithSameStdin()
    {
        var env = box.Env(new() { ["SESSIONHOPPER_PROFILE"] = "work" }, shell: true);
        var seen = Path.Combine(box.Root, "seen.json");
        env.Vars["SESSIONHOPPER_USER_STATUSLINE"] = ReadingSandbox.UsesPowerShell(env.Vars)
            ? $"[IO.File]::WriteAllText('{seen.Replace("'", "''")}', [Console]::In.ReadToEnd()); [Console]::Write(\"mine`n\")"
            : $"cat > {FileIO.ShellQuote(seen.Replace('\\', '/'))}; printf 'mine\\n'";
        Assert.Equal("mine\n", Run(Input, env));
        Assert.Equal(Input, File.ReadAllText(seen));
    }

    [Fact]
    public void SlowUserCommandTimesOut()
    {
        var env = box.Env(shell: true);
        var command = ReadingSandbox.UsesPowerShell(env.Vars) ? "Start-Sleep -Seconds 30" : "sleep 30";
        var (exe, args) = Os.Processes.UserShell(command, env.Vars);
        var elapsed = Stopwatch.StartNew();
        Assert.Equal(124, Shell.Run(exe, args, timeout: 0.5, env: env.Vars).Status);
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(5));

        env.Vars["SESSIONHOPPER_USER_STATUSLINE"] = command;
        elapsed.Restart();
        Assert.Equal("", Run("{}", env));
        Assert.InRange(elapsed.Elapsed.TotalSeconds, 4, 10);
    }

    [Fact]
    public void NoRateLimitsLeavesSampleAlone()
    {
        LimitStore.Write(new ProfileLimits(new LimitWindow(50, null), null, FileIO.Now()), "work", Paths);
        Run("""{"model":{}}""", box.Env(new() { ["SESSIONHOPPER_PROFILE"] = "work" }));
        Assert.Equal(50, Stored?.FiveHour?.UsedPercentage);
    }

    [Fact]
    public void AnIdleSessionsOldNumbersDoNotReplaceNewerOnes()
    {
        Report("busy", five: (100, reset), week: (33, reset + 86_400));
        Report("idle", five: (40, reset - 7200), week: (7, reset + 86_400));
        Assert.Equal(new LimitWindow(100, reset), Stored?.FiveHour);
        Assert.Equal(33, Stored?.SevenDay?.UsedPercentage);
        Report("idle2", week: (35, reset + 86_400));
        Assert.Equal(35, Stored?.SevenDay?.UsedPercentage);
        Assert.Equal(100, Stored?.FiveHour?.UsedPercentage);
    }

    [Fact]
    public void AnUnchangedRedrawWritesNothing()
    {
        Report("a", five: (40, reset));
        LimitStore.Write(new ProfileLimits(new LimitWindow(5, reset), null, 1), "work", Paths);
        var seen = FileIO.Read(Paths.SeenLimits("work"));
        Report("a", five: (40, reset));
        Assert.Equal(5, Stored?.FiveHour?.UsedPercentage);
        Assert.Equal(1, Stored?.SampledAt);
        Assert.Equal(seen, FileIO.Read(Paths.SeenLimits("work")));
    }

    [Fact]
    public void AnEqualValueFromANewReplyRefreshesTheSampleTime()
    {
        Report("a", five: (39, reset));
        LimitStore.Write(new ProfileLimits(new LimitWindow(40, reset), null, 1), "work", Paths);
        Report("a", five: (40, reset));
        Assert.True((Stored?.SampledAt ?? 0) > 1);
    }

    [Fact]
    public void ALimitResetSeenByOneSessionIsTaken()
    {
        Report("a", five: (95, reset));
        Report("a", five: (5, reset));
        Assert.Equal(5, Stored?.FiveHour?.UsedPercentage);
    }

    [Fact]
    public void ResetTimesAMinuteApartAreOneWindow()
    {
        Report("a", five: (90, reset));
        Report("b", five: (10, reset + 59));
        Assert.Equal(90, Stored?.FiveHour?.UsedPercentage);
        Report("c", five: (10, reset + 61));
        Assert.Equal(10, Stored?.FiveHour?.UsedPercentage);
    }

    [Fact]
    public void AGuessedResetGivesWayToARealSample()
    {
        OneShot.MarkFull(new Profile("work", Path.Combine(box.Home, "work"), exportConfigDir: true),
            new OneShot.Failure.Limit(null, false), new OneShot.Attempt { Exit = 1 }, Paths, FileIO.Now());
        Assert.Equal(100, Stored?.FiveHour?.UsedPercentage);
        Report("a", five: (20, FileIO.Now() + 1200));
        Assert.Equal(20, Stored?.FiveHour?.UsedPercentage);
    }

    [Fact]
    public void TheLastSpendReportWins()
    {
        Report("a", spend: (100, reset));
        Report("b", spend: (30, reset));
        Assert.Equal(30, Stored?.SpendLimit?.UsedPercentage);
        Report("a", spend: (100, reset));
        Assert.Equal(30, Stored?.SpendLimit?.UsedPercentage);
    }

    [Fact]
    public void ParallelReportsKeepTheHighest()
    {
        var paths = Paths;
        Parallel.For(0, 40, i =>
        {
            var limits = new ProfileLimits(new LimitWindow(i + 1, reset), null, FileIO.Now(), session: $"s{i}");
            LimitStore.Report(limits, "work", paths);
        });
        Assert.Equal(40, Stored?.FiveHour?.UsedPercentage);
        Assert.Equal(40, FileIO.Decode<Dictionary<string, ProfileLimits>>(paths.SeenLimits("work"))?.Count);
    }

    [Fact]
    public void ShellRunSurvivesACommandThatIgnoresItsInput()
    {
        var env = box.Env(shell: true);
        var command = ReadingSandbox.UsesPowerShell(env.Vars) ? "exit 0" : "true";
        var (exe, args) = Os.Processes.UserShell(command, env.Vars);
        Assert.Equal(0, Shell.Run(exe, args, timeout: 5, stdin: new byte[1 << 20], env: env.Vars).Status);
    }

    [Fact]
    public void InstalledModeUsesSavedStatusLine()
    {
        var env = box.Env(shell: true);
        var command = ReadingSandbox.UsesPowerShell(env.Vars) ? "[Console]::Write(\"saved`n\")" : "printf 'saved\\n'";
        box.Write("state/profiles/p1.statusline.json", new JsonObject { ["type"] = "command", ["command"] = command }.ToJsonString());
        Assert.Equal("saved\n", Run(Input, env, installed: "p1"));
        Assert.NotNull(LimitStore.Read("p1", env.Paths));
    }

    [Fact]
    public void EffectiveUserStatusLinePrecedence()
    {
        var settings = box.Write("home/profile/settings.json", """{"statusLine":{"type":"command","command":"user-cmd","padding":2}}""");
        var profile = new Profile("w", Path.GetDirectoryName(settings)!, exportConfigDir: true);
        var cwd = Path.Combine(box.Root, "project");
        Assert.Equal("user-cmd", FileIO.Str(StatusLineBridge.EffectiveUserStatusLine(cwd, profile, Paths), "command"));
        box.Write("project/.claude/settings.local.json", """{"statusLine":{"type":"command","command":"local-cmd"}}""");
        Assert.Equal("local-cmd", FileIO.Str(StatusLineBridge.EffectiveUserStatusLine(cwd, profile, Paths), "command"));
    }

    [Fact]
    public void L08_ALowerSampleOfTheSameWindowKeepsTheHigherOne()
    {
        Report("busy", five: (96, reset));
        Assert.Equal(96, Stored?.FiveHour?.UsedPercentage);
        Report("idle", five: (10, reset));
        var same = Stored?.FiveHour?.UsedPercentage;
        Report("idle", five: (10, reset + 18_000));
        Assert.Equal(96, same);
        Assert.Equal(10, Stored?.FiveHour?.UsedPercentage);
    }

    private void Report(string session, (double Used, double Reset)? five = null, (double Used, double Reset)? week = null,
        (double Used, double Reset)? spend = null)
    {
        var windows = new JsonObject();
        foreach (var (key, window) in new[] { ("five_hour", five), ("seven_day", week), ("spend_limit", spend) })
            if (window is { } sample)
                windows[key] = new JsonObject { ["used_percentage"] = sample.Used, ["resets_at"] = sample.Reset };
        Run(new JsonObject { ["session_id"] = session, ["rate_limits"] = windows }.ToJsonString(),
            box.Env(new() { ["SESSIONHOPPER_PROFILE"] = "work" }));
    }

    private static string Run(string input, HopperEnvironment env, string? installed = null) =>
        StatusLineBridge.Run(Encoding.UTF8.GetBytes(input), env, installed);

    public void Dispose() => box.Dispose();
}
