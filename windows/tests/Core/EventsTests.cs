namespace SessionHopper.Tests;

public sealed class EventsTests : IDisposable
{
    private readonly ReadingSandbox box = new();

    [Fact]
    public void EventLogRoundTrip()
    {
        var paths = box.Env().Paths;
        EventLog.Append(new HopperEvent("switch", session: "s", from: "a", to: "b", trigger: "confirm", source: "cli"), paths);
        EventLog.Append(new HopperEvent("park", session: "s", from: "b"), paths);
        var read = EventLog.Read(paths);
        Assert.Equal(new[] { "switch", "park" }, read.Select(e => e.Type));
        Assert.Equal(1, read[0].V);
        Assert.Equal("park", Assert.Single(EventLog.Read(paths, last: 1)).Type);
        Assert.Equal(read[0].Id, read[0].Ts + "switchs");
    }

    [Fact]
    public void PruneDropsOldEntries()
    {
        var paths = box.Env().Paths;
        EventLog.Append(new HopperEvent("switch", ts: "2020-01-01T10:00:00+00:00"), paths);
        EventLog.Append(new HopperEvent("park", ts: "2027-01-15T08:00:00Z"), paths);
        EventLog.Prune(paths, days: 90, now: new DateTimeOffset(2027, 1, 15, 8, 0, 0, TimeSpan.Zero));
        Assert.Equal("park", Assert.Single(EventLog.Read(paths)).Type);
    }

    /// <summary>The disk was full in the middle of a Hebrew letter.</summary>
    [Fact]
    public void ALineCutInsideALetterFailsAlone()
    {
        var paths = box.Env().Paths;
        EventLog.Append(new HopperEvent("switch", ts: "2020-01-01T10:00:00+00:00"), paths);
        EventLog.Append(new HopperEvent("park", ts: "2027-01-15T08:00:00Z"), paths);
        SessionHopper.Platform.Os.Files.Append(paths.Events, [.. "{\"v\":1,\"detail\":\""u8, 0xD7, (byte)'\n']);
        EventLog.Append(new HopperEvent("park", ts: "2027-01-15T09:00:00Z"), paths);
        Assert.Equal(["switch", "park", "park"], EventLog.Read(paths).Select(e => e.Type));
        EventLog.Prune(paths, days: 90, now: new DateTimeOffset(2027, 1, 15, 10, 0, 0, TimeSpan.Zero));
        Assert.Equal(["park", "park"], EventLog.Read(paths).Select(e => e.Type));
    }

    [Fact]
    public void LastServedPrefersTheConversationAndSkipsErrorsAndMalformedLines()
    {
        box.Write("state/events.jsonl", """
            {"v":1,"ts":"t","type":"run","session":"s","to":"studio"}
            {"v":1,"ts":"t","type":"run","session":"s","to":"failed","trigger":"error"}
            {"v":1,"ts":"t","type":"switch","session":"s","to":"other"}
            {"v":1,"ts":"t","type":"run","session":"other","to":"backup"}
            {"v":1,"ts":"t","type":"run","session":"s","to":false}
            {"v":1
            """);
        var paths = box.Env().Paths;
        Assert.Equal("studio", EventLog.LastServed("s", paths));
        Assert.Equal("backup", EventLog.LastServed("absent", paths));
        Assert.Equal("backup", EventLog.LastServed(null, paths));
    }

    [Fact]
    public void OnWakeRunsTheCommandWithTheWakeEvent()
    {
        var paths = box.Env().Paths;
        var outFile = Path.Combine(box.Root, "wake.log");
        EventLog.Wake(paths);
        var command = ReadingSandbox.UsesPowerShell(box.Env(shell: true).Vars)
            ? $"[IO.File]::WriteAllText('{outFile.Replace("'", "''")}', \"$env:SESSIONHOPPER_EVENT`n\")"
            : $"printf '%s\\n' \"$SESSIONHOPPER_EVENT\" > {FileIO.ShellQuote(outFile.Replace('\\', '/'))}";
        new HopperConfig { OnWake = command }.Save(paths);
        Assert.Equal(command, HopperConfig.Load(paths).OnWake);
        EventLog.Wake(paths);
        WaitFor(outFile, "wake\n");
    }

    [Fact]
    public void OnWakeDropsTheSessionTheAppWasOpenedFrom()
    {
        var paths = box.Env().Paths;
        var output = Path.Combine(box.Root, "wake-env.log");
        var vars = box.Env(shell: true).Vars;
        var command = ReadingSandbox.UsesPowerShell(vars)
            ? $"[IO.File]::WriteAllLines('{output.Replace("'", "''")}', @(Get-ChildItem Env: | ForEach-Object {{ $_.Name + '=' + $_.Value }}))"
            : $"env > {FileIO.ShellQuote(output.Replace('\\', '/') + ".tmp")} && mv {FileIO.ShellQuote(output.Replace('\\', '/') + ".tmp")} {FileIO.ShellQuote(output.Replace('\\', '/'))}";
        var previousZmx = Environment.GetEnvironmentVariable("ZMX_SESSION");
        var previousGhost = Environment.GetEnvironmentVariable("GHOSTEX_GLOBAL_SESSION_REF");
        try
        {
            Environment.SetEnvironmentVariable("ZMX_SESSION", "S1-P1-G1");
            Environment.SetEnvironmentVariable("GHOSTEX_GLOBAL_SESSION_REF", "S1:P1:G1");
            new HopperConfig { OnWake = command }.Save(paths);
            EventLog.Wake(paths);
            Assert.True(SpinWait.SpinUntil(() => File.Exists(output), TimeSpan.FromSeconds(5)));
            var environment = File.ReadAllText(output);
            Assert.Contains("SESSIONHOPPER_EVENT=wake", environment, StringComparison.Ordinal);
            if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("HOME") is not null)
                Assert.Contains("HOME=", environment, StringComparison.Ordinal);
            Assert.DoesNotContain("ZMX_SESSION", environment, StringComparison.Ordinal);
            Assert.DoesNotContain("GHOSTEX_", environment, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ZMX_SESSION", previousZmx);
            Environment.SetEnvironmentVariable("GHOSTEX_GLOBAL_SESSION_REF", previousGhost);
        }
    }

    [Fact]
    public void OnSwitchReceivesTheEventAndDisplayLabels()
    {
        var paths = box.Env().Paths;
        var output = Path.Combine(box.Root, "switch.log");
        var command = ReadingSandbox.UsesPowerShell(box.Env(shell: true).Vars)
            ? $"$value = \"$env:SESSIONHOPPER_EVENT|$env:SESSIONHOPPER_FROM|$env:SESSIONHOPPER_FROM_LABEL|$env:SESSIONHOPPER_TO|$env:SESSIONHOPPER_TO_LABEL|$env:SESSIONHOPPER_REASON|$env:SESSIONHOPPER_DETAIL|$env:SESSIONHOPPER_SESSION`n\"; [IO.File]::WriteAllText('{output.Replace("'", "''")}', $value)"
            : $"printf '%s\\n' \"$SESSIONHOPPER_EVENT|$SESSIONHOPPER_FROM|$SESSIONHOPPER_FROM_LABEL|$SESSIONHOPPER_TO|$SESSIONHOPPER_TO_LABEL|$SESSIONHOPPER_REASON|$SESSIONHOPPER_DETAIL|$SESSIONHOPPER_SESSION\" > {FileIO.ShellQuote(output.Replace('\\', '/'))}";
        new HopperConfig
        {
            OnSwitch = command,
            Profiles =
            [
                new Profile("a", Path.Combine(box.Home, "a"), exportConfigDir: true) { Label = "Studio" },
                new Profile("b", Path.Combine(box.Home, "b"), exportConfigDir: true) { Label = "Backup" },
            ],
        }.Save(paths);
        EventLog.Append(new HopperEvent("run", session: "s", to: "a"), paths);
        Assert.False(File.Exists(output));
        EventLog.Append(new HopperEvent("run", session: "s", from: "a", to: "b", trigger: "limit", detail: "retry"), paths);
        WaitFor(output, "run|a|Studio|b|Backup|limit|retry|s\n");
    }

    private static void WaitFor(string file, string expected)
    {
        string? contents = null;
        Assert.True(SpinWait.SpinUntil(() =>
        {
            try { contents = File.ReadAllText(file); }
            catch (IOException) { return false; }
            return contents == expected;
        }, TimeSpan.FromSeconds(5)));
        Assert.Equal(expected, contents);
    }

    public void Dispose() => box.Dispose();
}
