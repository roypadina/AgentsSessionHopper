using SessionHopper.Platform;

namespace SessionHopper.Tests;

/// <summary>Not beside other tests: they take over this process's signals.</summary>
[CollectionDefinition("Supervisor", DisableParallelization = true)]
public sealed class SupervisorCollection;

/// <summary>
/// The supervisor itself, over a small shell script that plays <c>claude</c>: what the Swift tests cannot arrange. They run on a Mac only; on
/// Windows whole sessions are tested in <c>tests/Windows/SessionTests.cs</c>.
/// </summary>
[Collection("Supervisor")]
public sealed class SupervisorTests : IDisposable
{
    private readonly string root;
    private readonly HopperEnvironment env;
    private readonly List<string> said = [];

    public SupervisorTests()
    {
        // First: a skipped test is never disposed.
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "a shell script plays claude");
        root = Os.Files.Resolve(Directory.CreateTempSubdirectory("ash-supervisor-").FullName);
        Write("claude", """
            #!/bin/bash
            T=$(dirname "$0"); D=${CLAUDE_CONFIG_DIR:-$T/home/.claude}
            if [ "$1" = auth ]; then [ -e "$T/on-auth" ] && . "$T/on-auth"; [ ! -e "$D/logged-out" ]; exit $?; fi
            echo "$D $*" >> "$T/launches"
            trap 'exit 0' TERM
            mkdir -p "$T/home/.claude/projects/-w"
            [ -e "$T/no-transcript" ] || echo '{"type":"assistant","message":{"stop_reason":"end_turn","content":[]}}' >> "$T/home/.claude/projects/-w/$2.jsonl"
            touch "$SESSIONHOPPER_STATE_DIR/sessions/$SESSIONHOPPER_SESSION_ID.started"
            while [ ! -e "$T/leave" ]; do sleep 0.05; done
            """);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(At("claude"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        foreach (var d in new[] { ".claude/projects", ".claude-work", ".claude-apart/projects" }) Directory.CreateDirectory(At("home/" + d));
        Os.Files.LinkFolder(At("home/.claude-work/projects"), At("home/.claude/projects"));
        env = new HopperEnvironment(At("home"), At("state"), "/usr/bin/true", At("claude"), killGrace: 3, pollInterval: 0.02,
            vars: new Dictionary<string, string> { ["PATH"] = "/usr/bin:/bin", ["HOME"] = At("home"), ["SESSIONHOPPER_ASSUME_TTY"] = "0" });
        new HopperConfig
        {
            Profiles = [new("default", At("home/.claude"), false), new("work", At("home/.claude-work"), true), new("apart", At("home/.claude-apart"), true)],
        }.Save(env.Paths);
    }

    public void Dispose() => TestFolders.Remove(root);

    private string At(string name) => Path.Combine(root, name);
    private void Write(string name, string text) => File.WriteAllText(At(name), text + "\n");
    private string[] Launches => File.Exists(At("launches")) ? File.ReadAllLines(At("launches")) : [];
    private string Said { get { lock (said) return string.Join('\n', said); } }

    private void Until(Func<bool> done, string what)
    {
        for (var end = Environment.TickCount64 + (long)(Patience.Of(10) * 1000); !done(); Thread.Sleep(10)) Assert.True(Environment.TickCount64 < end, $"{what}\n{Said}");
    }

    /// <summary>Runs a session, lets <paramref name="act"/> work on it, ends it, and gives the exit code.</summary>
    private int Session(Action<SessionFiles> act)
    {
        var code = -1;
        var thread = new Thread(() => code = new Supervisor(env, new LaunchOptions(), text => { lock (said) said.Add(text); }).Run());
        thread.Start();
        try
        {
            Until(() => Sessions.Live(env.Paths) is [{ Record.Child: > 0 } s] && File.Exists(env.Paths.Session(s.Id).Started), "no session");
            act(env.Paths.Session(Sessions.Live(env.Paths)[0].Id));
        }
        finally { Write("leave", ""); }
        Assert.True(thread.Join(10_000), "the session did not end");
        Assert.Empty(Directory.GetFiles(env.Paths.SessionsDir));
        return code;
    }

    private void Move(SessionFiles files, string to) => FileIO.Encode(new PendingMove(to, "confirm", "cli"), files.Pending);
    private HopperEvent Cancelled()
    {
        Until(() => EventLog.Read(env.Paths).Exists(e => e.Type == "cancelled"), "the refusal");
        return EventLog.Read(env.Paths).Single(e => e.Type == "cancelled");
    }

    /// <summary>F-09: <c>claude</c> goes away between the last look and the start.</summary>
    [Fact]
    public void AStartThatFailsAfterAMoveSaysHowToGoOn()
    {
        var id = "";
        var code = Session(files =>
        {
            Write("on-auth", "rm -f \"$0\"");
            id = files.Id;
            Move(files, "work");
            Until(() => Said.Contains("cannot start"), "the failed start");
        });
        Assert.Equal(127, code);
        Assert.Contains("sessionhopper --resume " + id, Said);
        Assert.Single(Launches);
    }

    [Fact]
    public void AMoveThatCannotLandLeavesTheSessionAlone()
    {
        foreach (var (to, why) in new[] { ("apart", "sessionhopper doctor"), ("nobody", "unknown profile 'nobody'") })
        {
            Session(files =>
            {
                Move(files, to);
                Assert.Contains(why, Cancelled().Detail);
                Assert.False(File.Exists(files.Pending));
            });
            Assert.Single(Launches);
            foreach (var file in new[] { "leave", "launches", "state/events.jsonl" }) File.Delete(At(file));
        }
        Write("home/.claude-work/logged-out", "");
        Session(files =>
        {
            Move(files, "work");
            Assert.Equal("work: not logged in (sessionhopper login work)", Cancelled().Detail);
        });
        Assert.Single(Launches);
    }

    /// <summary>Nothing is saved before the first prompt, so there is no history to leave behind.</summary>
    [Fact]
    public void AnEmptySessionStartsAnewOnAProfileOfItsOwn()
    {
        Write("no-transcript", "");
        Session(files =>
        {
            Move(files, "apart");
            Until(() => Launches.Length == 2, "the second start");
            Until(() => File.Exists(files.Started), "it is up");
        });
        Assert.Contains("--session-id", Launches[1]);
    }

    /// <summary>The sign-in check takes a while. The user sent a prompt meanwhile: that turn is not cut.</summary>
    [Fact]
    public void ATurnThatStartsDuringTheCheckPutsTheMoveBack()
    {
        Session(files =>
        {
            Write("on-auth", $"touch '{files.Busy}'; touch \"$T/asked\"");
            Move(files, "work");
            Until(() => File.Exists(At("asked")), "the check");
            Thread.Sleep(300);
            Assert.Single(Launches);
            Assert.True(File.Exists(files.Pending));
            File.Delete(At("on-auth"));
            File.Delete(files.Busy);
            Until(() => Launches.Length == 2, "the move after the turn");
            Until(() => File.Exists(files.Started), "it is up");
        });
        Assert.StartsWith(At("home/.claude-work"), Launches[1]);
    }

    /// <summary>Swift leaves its files behind here; the exit code is the same.</summary>
    [Fact]
    public void CtrlCWhileParkedCleansUp()
    {
        var now = FileIO.Now();
        LimitStore.Write(new ProfileLimits(new LimitWindow(99, now + 3600), null, now), "default", env.Paths);
        var code = -1;
        var thread = new Thread(() => code = new Supervisor(env, new LaunchOptions { Prefer = ["default"], Only = true }, _ => { }).Run());
        thread.Start();
        Until(() => Sessions.Live(env.Paths) is [{ WaitingUntil: not null }], "the wait");
        if (!OperatingSystem.IsWindows()) UnixNative.kill(Environment.ProcessId, UnixNative.SIGINT);
        Assert.True(thread.Join(5000), "it still waits");
        Assert.Equal(130, code);
        Assert.Empty(Directory.GetFiles(env.Paths.SessionsDir));
        Assert.Empty(Launches);
    }

    /// <summary>A switch that lands while the first one is checked counts instead of it.</summary>
    [Fact]
    public void ANewerMoveIsNotLost()
    {
        Session(files =>
        {
            var newer = At("newer");
            FileIO.Encode(new PendingMove("nobody", "confirm", "app"), newer);
            Write("on-auth", $"[ -e '{newer}' ] && mv '{newer}' '{files.Pending}'");
            Move(files, "work");
            Assert.Equal("nobody", Cancelled().To);
        });
        Assert.Single(Launches);
    }

    /// <summary>G-05: the settings became unreadable while the session ran. The move goes on with those from before.</summary>
    [Fact]
    public void AConfigThatBreaksDuringASessionDoesNotEndIt()
    {
        var code = Session(files =>
        {
            File.WriteAllText(env.Paths.Config, "{ not json");
            Move(files, "work");
            Until(() => Launches.Length == 2, "the move");
            Until(() => File.Exists(files.Started), "it is up");
        });
        Assert.Equal(0, code);
        Assert.StartsWith(At("home/.claude-work"), Launches[1]);
        Assert.Contains($"{env.Paths.Config} cannot be read", Said);
        Assert.Equal("{ not json", File.ReadAllText(env.Paths.Config));
    }

    /// <summary>A backup or an editor holds the file just as claude starts.</summary>
    [Fact]
    public void AConfigThatIsBusyAtTheStartDoesNotEndTheSession()
    {
        Write("on-auth", $"chmod 000 '{env.Paths.Config}'");
        Session(files =>
        {
            Thread.Sleep(700);
            Assert.Single(Sessions.Live(env.Paths));
            Assert.DoesNotContain("denied", Said);
        });
        Assert.Single(Launches);
    }

    [Fact]
    public void AStartWithABrokenConfigNamesTheFile()
    {
        File.WriteAllText(env.Paths.Config, "{ not json");
        var e = Assert.Throws<HopperException>(() => new Supervisor(env, new LaunchOptions(), _ => { }).Run());
        Assert.Contains(env.Paths.Config, e.Message);
        Assert.Empty(Launches);
    }

    /// <summary>.NET keeps the first time zone for the life of the process: after a flight every time was the old one.</summary>
    [Fact]
    public void AChangeOfTimeZoneIsSeen()
    {
        var before = Environment.GetEnvironmentVariable("TZ");
        try
        {
            TimeZoneInfo Travel(string zone, Action look)
            {
                Environment.SetEnvironmentVariable("TZ", zone);
                look();
                return TimeZoneInfo.Local;
            }
            var day = new DateTime(2026, 12, 28);
            TimeZoneInfo.ClearCachedData();
            Assert.Equal(2, Travel("Asia/Jerusalem", () => { TimeZoneInfo.ClearCachedData(); }).GetUtcOffset(day).Hours);
            Assert.Equal(-5, Travel("America/New_York", () => HopperSnapshot.Load(env.Paths, env.Home)).GetUtcOffset(day).Hours);
            Session(_ =>
            {
                Environment.SetEnvironmentVariable("TZ", "Asia/Jerusalem");
                Until(() => TimeZoneInfo.Local.GetUtcOffset(day).Hours == 2, "the new zone");
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable("TZ", before);
            TimeZoneInfo.ClearCachedData();
        }
    }

    [Fact]
    public void TheSummaryAtTheEndHasNoControlCharacters()
    {
        Session(files => File.AppendAllText(At($"home/.claude/projects/-w/{files.Id}.jsonl"),
            """{"type":"user","message":{"content":"clear \u001b[2J it"}}""" + "\n" + """{"type":"custom-title","customTitle":"t\u001b]0;x\u0007"}""" + "\n"));
        Assert.Contains("session summary", Said);
        Assert.Contains("clear", Said);
        Assert.DoesNotContain(Said.Replace("\n", ""), char.IsControl);
    }
}
