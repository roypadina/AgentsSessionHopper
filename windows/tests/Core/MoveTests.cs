using System.Text;
using SessionHopper.Platform;

namespace SessionHopper.Tests;

/// <summary>
/// What must never happen when a session moves: two programs on one conversation, a move into another one, a request that is lost. The supervisor runs over
/// a small shell script that keeps conversations as the real one does. On a Mac only.
/// </summary>
[Collection("Supervisor")]
public sealed class MoveTests : IDisposable
{
    private readonly string root;
    private readonly HopperEnvironment env;
    private readonly List<string> said = [];

    public MoveTests()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "a shell script plays claude");
        root = Os.Files.Resolve(Directory.CreateTempSubdirectory("ash-moves-").FullName);
        // Like the real one: keeps conversations under its own folder, refuses an id that is not there or is there already.
        Write("claude", """
            #!/bin/bash
            T=$(dirname "$0"); D=${CLAUDE_CONFIG_DIR:-$T/home/.claude}
            if [ "$1" = auth ]; then [ -e "$T/on-auth" ] && . "$T/on-auth"; [ ! -e "$D/logged-out" ]; exit $?; fi
            echo "${D##*/} $*" >> "$T/launches"
            [ -e "$T/on-start" ] && . "$T/on-start"
            F="$D/projects/-w/$2.jsonl"
            mkdir -p "$D/projects/-w"
            if [ "$1" = --resume ] && [ ! -e "$F" ]; then echo "No conversation found" >> "$T/errors"; exit 1; fi
            if [ "$1" = --session-id ] && [ -e "$F" ]; then echo "Session ID is already in use" >> "$T/errors"; exit 1; fi
            trap 'exit 0' TERM
            echo "{\"type\":\"user\",\"message\":{\"content\":\"hello from ${D##*/}\"}}" >> "$F"
            echo '{"type":"assistant","message":{"stop_reason":"end_turn","content":[]}}' >> "$F"
            touch "$SESSIONHOPPER_STATE_DIR/sessions/$SESSIONHOPPER_SESSION_ID.started"
            while [ ! -e "$T/leave" ]; do
              if [ -e "$T/quit" ]; then trap '' TERM; sleep 1; exit 0; fi
              sleep 0.05
            done
            """);
        Rights(At("claude"), 7);
        foreach (var d in new[] { ".claude/projects", ".claude-work", ".claude-apart/projects" }) Directory.CreateDirectory(At("home/" + d));
        Os.Files.LinkFolder(At("home/.claude-work/projects"), At("home/.claude/projects"));
        env = new HopperEnvironment(At("home"), At("state"), "/usr/bin/true", At("claude"), killGrace: 3, pollInterval: 0.02, resetSlack: 0,
            vars: new Dictionary<string, string> { ["PATH"] = "/usr/bin:/bin", ["HOME"] = At("home"), ["SESSIONHOPPER_ASSUME_TTY"] = "0" });
        Save(new("default", At("home/.claude"), false), new("work", At("home/.claude-work"), true));
    }

    public void Dispose()
    {
        Write("leave", "");
        Thread.Sleep(300);
        if (File.Exists(env.Paths.Config)) Rights(env.Paths.Config, 6);
        TestFolders.Remove(root);
    }

    private void Save(params Profile[] profiles) => new HopperConfig { Profiles = [.. profiles] }.Save(env.Paths);
    /// <summary>As in chmod, for the owner.</summary>
    private static void Rights(string path, int digit) { if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, (UnixFileMode)(digit << 6)); }
    private string At(string name) => Path.Combine(root, name);
    private void Write(string name, string text) => File.WriteAllText(At(name), text + "\n");
    private string[] Launches => File.Exists(At("launches")) ? File.ReadAllLines(At("launches")) : [];
    private string Said { get { lock (said) return string.Join('\n', said); } }
    private string Story => $"\n--- launches\n{string.Join('\n', Launches)}\n--- said\n{Said}\n--- claude said\n{(File.Exists(At("errors")) ? File.ReadAllText(At("errors")) : "")}";

    private void Until(Func<bool> done, string what, int seconds = 10)
    {
        for (var end = Environment.TickCount64 + (long)(Patience.Of(seconds) * 1000); !done(); Thread.Sleep(10)) Assert.True(Environment.TickCount64 < end, $"never: {what}{Story}");
    }

    private (Thread Thread, Func<int> Code) Start(LaunchOptions? options = null)
    {
        var code = -1;
        var thread = new Thread(() => code = new Supervisor(env, options ?? new LaunchOptions(), text => { lock (said) said.Add(text); }).Run());
        thread.Start();
        return (thread, () => code);
    }

    private SessionFiles Up()
    {
        Until(() => Sessions.Live(env.Paths) is [{ Record.Child: > 0 } s] && File.Exists(env.Paths.Session(s.Id).Started), "a session");
        return env.Paths.Session(Sessions.Live(env.Paths)[0].Id);
    }

    private void Hook(SessionFiles files, string json, string? token = null)
    {
        var vars = new Dictionary<string, string>(env.Vars) { ["SESSIONHOPPER_SESSION_ID"] = files.Id, ["SESSIONHOPPER_LAUNCH"] = token ?? File.ReadAllText(files.Launch) };
        HookHandler.Handle(Encoding.UTF8.GetBytes(json), env with { Vars = vars }, null);
    }

    /// <summary>/resume in the claude we started: the test runs the hook itself, so the record names the parent of the test as that claude.</summary>
    private void Resume(SessionFiles files, string id)
    {
        FileIO.Encode(FileIO.Decode<SessionRecord>(files.Record)! with { Child = Os.Processes.Parent }, files.Record);
        Hook(files, $$"""{"hook_event_name":"SessionStart","source":"resume","session_id":"{{id}}"}""");
    }

    private static void Move(SessionFiles files, string to) => FileIO.Encode(new PendingMove(to, "confirm", "cli"), files.Pending);

    /// <summary>The user types /resume in Claude Code, picks another conversation and works in it. Then a move comes.</summary>
    [Fact]
    public void AfterResumeInsideClaudeTheMoveGoesOnWithThatConversation()
    {
        var (thread, _) = Start();
        var files = Up();
        const string other = Other;
        var transcript = At($"home/.claude/projects/-w/{other}.jsonl");
        File.WriteAllText(transcript, "{\"type\":\"user\",\"message\":{\"content\":\"long work\"}}\n");
        Resume(files, other);
        Hook(files, $$"""{"hook_event_name":"UserPromptSubmit","prompt":"long work","session_id":"{{other}}"}""");
        var busy = File.Exists(files.Busy);
        Move(files, "work");
        Thread.Sleep(2000);
        var during = Launches.Length;
        Write("leave", "");
        thread.Join(10_000);
        Assert.True(busy && during == 1, $"turn seen as running: {busy}; starts while that turn ran: {during}; other conversation {other}{Story}");
    }

    /// <summary>Two windows open the same conversation at once (a restored terminal, `claude -c` in both).</summary>
    [Fact]
    public void TheSameConversationIsNotOpenedTwice()
    {
        const string id = "11111111-2222-4333-8444-555555555555";
        Directory.CreateDirectory(At("home/.claude/projects/-w"));
        File.WriteAllText(At($"home/.claude/projects/-w/{id}.jsonl"), "{\"type\":\"user\",\"message\":{\"content\":\"hi\"}}\n");
        Write("on-auth", "sleep 0.7");   // the time a sign-in question takes on the PC
        var first = Start(new LaunchOptions { SessionID = id });
        Thread.Sleep(300);
        var second = Start(new LaunchOptions { SessionID = id });
        Until(() => Launches.Length >= 2 || Said.Contains("open in another process"), "two starts or a refusal");
        Until(() => Launches.Length >= 1, "the first start");
        Thread.Sleep(1000);
        Write("leave", "");
        first.Thread.Join(10_000); second.Thread.Join(10_000);
        Assert.True(Launches.Length == 1 && Said.Contains("open in another process"), Story);
    }

    /// <summary>A profile keeps its conversations in a folder of its own. It parks at its limit and goes on after the reset.</summary>
    [Fact]
    public void AParkedSessionOfAProfileOfItsOwnGoesOnWithItsConversation()
    {
        Save(new("default", At("home/.claude"), false), new("apart", At("home/.claude-apart"), true));
        var (thread, _) = Start(new LaunchOptions { Prefer = ["apart"] });
        var files = Up();
        var id = files.Id;
        var now = FileIO.Now();
        LimitStore.Write(new ProfileLimits(new LimitWindow(100, now + 3600), null, now), "default", env.Paths);
        LimitStore.Write(new ProfileLimits(new LimitWindow(100, now + 5), null, now), "apart", env.Paths);
        FileIO.Encode(new PendingMove(PendingMove.Park, "park", "engine"), files.Pending);
        Until(() => Launches.Length >= 2, "the start after the reset", 15);
        // The other one has room again a little later.
        LimitStore.Write(new ProfileLimits(new LimitWindow(1, now + 3600), null, FileIO.Now()), "default", env.Paths);
        Thread.Sleep(3000);
        Write("leave", "");
        thread.Join(10_000);
        var copies = Directory.GetFiles(At("home"), $"{id}.jsonl", SearchOption.AllDirectories);
        Assert.True(Launches[1].StartsWith(".claude-apart --resume") && copies.Length == 1, $"copies of the conversation:\n{string.Join('\n', copies)}{Story}");
    }

    /// <summary>The same, and the profile that has room first after the reset cannot see that conversation.</summary>
    [Fact]
    public void AParkedSessionDoesNotStartEmptyOnAProfileThatCannotSeeIt()
    {
        new HopperConfig { AutoMove = true, Profiles = [new("default", At("home/.claude"), false), new("apart", At("home/.claude-apart"), true)] }.Save(env.Paths);
        var (thread, _) = Start(new LaunchOptions { Prefer = ["apart"] });
        var files = Up();
        var id = files.Id;
        var now = FileIO.Now();
        LimitStore.Write(new ProfileLimits(new LimitWindow(100, now + 5), null, now), "default", env.Paths);
        LimitStore.Write(new ProfileLimits(new LimitWindow(100, now + 3600), null, now), "apart", env.Paths);
        FileIO.Encode(new PendingMove(PendingMove.Park, "park", "engine"), files.Pending);
        Until(() => Said.Contains("continues on apart"), "the wait");
        // The other one has room by then.
        Thread.Sleep(6000);
        Assert.Single(Launches);
        // The user asks for the one that cannot see it: said, and the wait goes on.
        FileIO.Encode(new PendingMove("default", "now", "app"), files.Ctl);
        Thread.Sleep(1000);
        Assert.Single(Launches);
        LimitStore.Write(new ProfileLimits(new LimitWindow(1, now + 3600), null, FileIO.Now()), "apart", env.Paths);
        Until(() => Launches.Length == 2, "the start after the reset");
        Assert.StartsWith(".claude-apart --resume", Launches[1]);
        Write("leave", "");
        thread.Join(10_000);
        var copies = Directory.GetFiles(At("home"), $"{id}.jsonl", SearchOption.AllDirectories);
        Assert.True(copies.Length == 1, $"copies of the conversation:\n{string.Join('\n', copies)}{Story}");
    }

    /// <summary><c>claude "fix the tests" --model opus</c>: the task is given once.</summary>
    [Theory]
    [InlineData("fix the tests", "--model", "opus")]
    [InlineData("fix the tests", "--dangerously-skip-permissions")]
    public void TheFirstPromptIsNotSentAgainAfterAMove(params string[] args)
    {
        var (thread, _) = Start(new LaunchOptions { ClaudeArgs = [.. args] });
        Move(Up(), "work");
        Until(() => Launches.Length == 2, "the move");
        Thread.Sleep(200);
        Write("leave", "");
        thread.Join(10_000);
        Assert.True(!Launches[1].Contains("fix the tests"), Story);
    }

    /// <summary>config.json cannot be read for a while, just when the old claude has been ended.</summary>
    [Fact]
    public void ABusyConfigDuringAMoveDoesNotEndTheSession()
    {
        var (thread, code) = Start();
        var files = Up();
        Write("on-auth", $"chmod 000 '{env.Paths.Config}'; (sleep 4; chmod 600 '{env.Paths.Config}') >/dev/null 2>&1 &");
        Move(files, "work");
        Until(() => Launches.Length == 2 || !thread.IsAlive, "a second start or the end");
        var starts = Launches.Length;
        Write("leave", "");
        thread.Join(10_000);
        Assert.True(starts == 2, $"exit {code()}{Story}");
    }

    /// <summary>The user leaves with /exit while the move is still asking for the sign-in: before claude has ended, its SessionEnd hook says so.</summary>
    [Theory]
    [InlineData("prompt_input_exit", 1)]
    [InlineData("other", 2)]
    public void AnEndedSessionIsNotStartedAgain(string reason, int expected)
    {
        var (thread, _) = Start();
        var files = Up();
        Write("on-auth", "touch \"$T/quit\"; sleep 0.4");
        Move(files, "work");
        Until(() => File.Exists(At("quit")), "the question");
        Hook(files, $$"""{"hook_event_name":"SessionEnd","reason":"{{reason}}","session_id":"{{files.Id}}"}""");
        File.Delete(At("on-auth"));
        Until(() => !thread.IsAlive || Launches.Length == 2, "the end or a second start");
        File.Delete(At("quit"));
        Write("leave", "");
        thread.Join(10_000);
        Assert.True(Launches.Length == expected, Story);
    }

    /// <summary>The clock was set back an hour after the last background job ended.</summary>
    [Fact]
    public void AClockSetBackDoesNotHoldAMove()
    {
        var (thread, _) = Start();
        var files = Up();
        File.WriteAllText(files.Jobs, "");
        File.SetLastWriteTimeUtc(files.Jobs, DateTime.UtcNow.AddHours(1));
        Move(files, "work");
        Thread.Sleep(6000);
        var starts = Launches.Length;
        Write("leave", "");
        thread.Join(10_000);
        Assert.True(starts == 2, $"after 6 s: {starts}{Story}");
    }

    /// <summary>"Move now", and one of the files cannot be read at that moment.</summary>
    [Fact]
    public void AMoveNowIsNotLostWhenAFileIsBusy()
    {
        var (thread, _) = Start();
        var files = Up();
        Rights(env.Paths.Config, 0);
        FileIO.Encode(new PendingMove("work", "now", "app"), files.Ctl);
        Thread.Sleep(1000);
        Rights(env.Paths.Config, 6);
        Thread.Sleep(3000);
        var starts = Launches.Length;
        var log = string.Join('\n', EventLog.Read(env.Paths).Select(e => $"{e.Type} {e.To} {e.Detail}"));
        Write("leave", "");
        thread.Join(10_000);
        Assert.True(starts == 2, $"starts: {starts}, request still there: {File.Exists(files.Ctl)}\n--- log\n{log}{Story}");
    }

    /// <summary>The usage file of a profile cannot be read just when the old claude has been ended.</summary>
    [Fact]
    public void ABusyUsageFileDuringAMoveDoesNotEndTheSession()
    {
        var (thread, code) = Start();
        var files = Up();
        LimitStore.Write(new ProfileLimits(new LimitWindow(10, FileIO.Now() + 3600), null, FileIO.Now()), "default", env.Paths);
        var usage = env.Paths.Limits("default");
        Write("on-auth", $"chmod 000 '{usage}'; (sleep 4; chmod 600 '{usage}') >/dev/null 2>&1 &");
        Move(files, "work");
        Until(() => Launches.Length == 2 || !thread.IsAlive, "a second start or the end");
        var starts = Launches.Length;
        Write("leave", "");
        thread.Join(10_000);
        Assert.True(starts == 2, $"exit {code()}{Story}");
    }

    /// <summary>"Move now" to the next one with room, and a usage file cannot be read at that moment.</summary>
    [Fact]
    public void AMoveNowIsNotLostWhenAUsageFileIsBusy()
    {
        var (thread, _) = Start();
        var files = Up();
        LimitStore.Write(new ProfileLimits(new LimitWindow(10, FileIO.Now() + 3600), null, FileIO.Now()), "work", env.Paths);
        Rights(env.Paths.Limits("work"), 0);
        FileIO.Encode(new PendingMove(PendingMove.Anywhere, "now", "app"), files.Ctl);
        Thread.Sleep(1000);
        Rights(env.Paths.Limits("work"), 6);
        Thread.Sleep(3000);
        var starts = Launches.Length;
        Write("leave", "");
        thread.Join(10_000);
        Assert.True(starts == 2, $"starts: {starts}, request still there: {File.Exists(files.Ctl)}{Story}");
    }

    private const string Other = "11111111-2222-4333-8444-555555555555";

    private void Saved(string id, string profile = ".claude", string line = "{\"type\":\"user\",\"message\":{\"content\":\"hi\"}}")
    {
        Directory.CreateDirectory(At($"home/{profile}/projects/-w"));
        File.WriteAllText(At($"home/{profile}/projects/-w/{id}.jsonl"), line + "\n");
    }

    private void End(params Thread[] threads)
    {
        Write("leave", "");
        foreach (var t in threads) Assert.True(t.Join(10_000), "a session did not end" + Story);
    }

    /// <summary>A start that is refused, or fails, takes nothing away from the session that runs.</summary>
    [Fact]
    public void AStartOnAConversationThatRunsLeavesItsFilesAlone()
    {
        var (first, _) = Start();
        var files = Up();
        Move(files, "nobody-yet");
        var second = Start(new LaunchOptions { SessionID = files.Id, SessionIsNew = true, Hold = "unknown" });
        Assert.True(second.Thread.Join(5000));
        Assert.Equal(1, second.Code());
        Assert.Contains("open in another process", Said);
        Assert.True(File.Exists(files.Record));
        Assert.True(File.Exists(files.Launch));
        End(first);
        Assert.Empty(Directory.GetFiles(env.Paths.SessionsDir));
    }

    /// <summary>After /resume the session is on another conversation: the list says so, and nobody can open it a second time.</summary>
    [Fact]
    public void AConversationTakenUpInsideClaudeCannotBeOpenedTwice()
    {
        Saved(Other);
        var (first, _) = Start();
        var files = Up();
        Resume(files, Other);
        Until(() => Sessions.Live(env.Paths) is [{ Record.Resume: Other }], "the record names it");
        var second = Start(new LaunchOptions { SessionID = Other });
        Assert.True(second.Thread.Join(5000));
        Assert.Contains($"session {Other} is open in another process", Said);
        Assert.Single(Launches);
        // Back to the first one: the other is free again.
        Resume(files, files.Id);
        Until(() => Sessions.Live(env.Paths)[0].Record.Resume == files.Id, "the record names the first one again");
        var third = Start(new LaunchOptions { SessionID = Other });
        Until(() => Launches.Length == 2, "the other one opens");
        End(first, third.Thread);
        Assert.Empty(Directory.GetFiles(env.Paths.SessionsDir));
    }

    /// <summary>The user took up, inside Claude Code, a conversation that another window has. That was his choice; a move does not start one more.</summary>
    [Fact]
    public void AMoveDoesNotStartAConversationThatAnotherWindowHas()
    {
        Saved(Other);
        var (first, _) = Start(new LaunchOptions { SessionID = Other });
        Until(() => Launches.Length == 1, "the first window");
        var (second, _) = Start();
        Until(() => Launches.Length == 2 && Sessions.Live(env.Paths).Count == 2, "the second window");
        var files = env.Paths.Session(Sessions.Live(env.Paths).Single(s => s.Id != Other).Id);
        Until(() => File.Exists(files.Started), "it is up");
        Resume(files, Other);
        Move(files, "work");
        Until(() => EventLog.Read(env.Paths).Exists(e => e.Type == "cancelled"), "the refusal");
        Assert.Contains("open in another process", EventLog.Read(env.Paths).Single(e => e.Type == "cancelled").Detail);
        Assert.Equal(2, Launches.Length);
        End(first, second);
    }

    /// <summary>A hook of the old launch that comes late does not decide which conversation the new launch is on.</summary>
    [Fact]
    public void ALateClearHookDoesNotChangeTheNewLaunch()
    {
        var (thread, _) = Start();
        var files = Up();
        var old = File.ReadAllText(files.Launch);
        // It has looked at the token and now waits for the lock that writing needs.
        Thread late;
        using (Os.Files.Lock(Path.Combine(env.Paths.Root, Conversations.LockName)))
        {
            late = new Thread(() => Hook(files, $$"""{"hook_event_name":"SessionStart","source":"clear","session_id":"{{Other}}"}""", old));
            late.Start();
            Thread.Sleep(300);
            File.WriteAllText(files.Launch, "the next launch");
        }
        late.Join();
        Assert.False(File.Exists(files.Current));
        End(thread);
    }

    /// <summary>The start of the new conversation could not be written down. The next hook of our own claude makes up for it; one of another program does not.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ANewConversationThatCouldNotBeWrittenDownIsMadeUpFor(bool ours)
    {
        var files = env.Paths.Session(Guid.NewGuid().ToString());
        FileIO.Write("token", files.Launch);
        FileIO.Encode(new SessionRecord(files.Id, files.Id, Environment.ProcessId, ours ? Os.Processes.Parent : 1, "default", "/", FileIO.IsoNow()), files.Record);
        Rights(env.Paths.SessionsDir, 5);
        try { Hook(files, $$"""{"hook_event_name":"SessionStart","source":"clear","session_id":"{{Other}}"}"""); }
        finally { Rights(env.Paths.SessionsDir, 7); }
        Assert.False(File.Exists(files.Current));
        Hook(files, $$"""{"hook_event_name":"UserPromptSubmit","prompt":"go","session_id":"{{Other}}"}""");
        Assert.Equal(ours ? Other : files.Id, Conversations.Of(files));
        Assert.Equal(ours, File.Exists(files.Busy));
    }

    /// <summary>
    /// <c>/fork</c> starts a copy in the background, a program of its own with the same hooks, and it may be started again with <c>--resume</c>. The
    /// session stays on its conversation.
    /// </summary>
    [Theory]
    [InlineData("fork", true)]
    [InlineData("fork", false)]
    [InlineData("resume", true)]
    [InlineData("resume", false)]
    public void OnlyAForkOrResumeOfOurOwnClaudeIsFollowed(string source, bool ours)
    {
        var files = env.Paths.Session(Guid.NewGuid().ToString());
        FileIO.Write("token", files.Launch);
        FileIO.Encode(new SessionRecord(files.Id, files.Id, Environment.ProcessId, ours ? Os.Processes.Parent : 1, "default", "/", FileIO.IsoNow()), files.Record);
        Hook(files, $$"""{"hook_event_name":"SessionStart","source":"{{source}}","session_id":"{{Other}}"}""");
        Assert.Equal(ours ? Other : files.Id, Conversations.Of(files));
    }

    /// <summary>The end of the conversation that was left is told after the start of the next one. An /exit of our own claude counts all the same.</summary>
    [Fact]
    public void ALateEndOfTheConversationThatWasLeftDoesNotLeadBack()
    {
        var files = env.Paths.Session(Guid.NewGuid().ToString());
        FileIO.Write("token", files.Launch);
        FileIO.Encode(new SessionRecord(files.Id, files.Id, Environment.ProcessId, Os.Processes.Parent, "default", "/", FileIO.IsoNow()), files.Record);
        Resume(files, Other);
        Hook(files, $$"""{"hook_event_name":"SessionEnd","reason":"resume","session_id":"{{files.Id}}"}""");
        Assert.Equal(Other, Conversations.Of(files));
        Assert.False(File.Exists(files.Leaving));
        Hook(files, $$"""{"hook_event_name":"SessionEnd","reason":"prompt_input_exit","session_id":"33333333-2222-4333-8444-555555555555"}""");
        Assert.True(File.Exists(files.Leaving));
    }

    /// <summary>The new claude ends at once, and the only one left with room keeps its conversations in a folder of its own.</summary>
    [Fact]
    public void AFailedStartDoesNotFallBackToAProfileThatCannotSeeTheConversation()
    {
        Save(new("default", At("home/.claude"), false), new("work", At("home/.claude-work"), true), new("apart", At("home/.claude-apart"), true));
        Write("on-start", "[ \"${D##*/}\" = .claude-work ] && exit 7");
        var now = FileIO.Now();
        var (thread, _) = Start();
        var files = Up();
        LimitStore.Write(new ProfileLimits(new LimitWindow(100, now + 3600), null, now), "default", env.Paths);
        Move(files, "work");
        Until(() => Said.Contains("parked") || Launches.Length == 3, "what comes after the failed start");
        Thread.Sleep(300);
        Assert.True(Launches.Length == 2, Story);
        Assert.Contains("sessionhopper --resume " + files.Id, Said);
        End(thread);
    }

    /// <summary>A conversation that is in the first profile's folder is not started where nobody would find it.</summary>
    [Fact]
    public void AResumeOnAProfileThatCannotSeeTheConversationSaysSo()
    {
        Saved(Other);
        Save(new("default", At("home/.claude"), false), new("apart", At("home/.claude-apart"), true));
        var (thread, _) = Start(new LaunchOptions { SessionID = Other, Prefer = ["apart"] });
        Until(() => Launches.Length == 1, "a start");
        Assert.StartsWith(".claude --resume", Launches[0]);
        Assert.Contains("apart: does not share this session's history", Said);
        End(thread);
    }

    /// <summary>What we print at the end of such a session works: it is looked for with every profile.</summary>
    [Fact]
    public void AResumeFindsTheProfileThatHasTheConversation()
    {
        Saved(Other, ".claude-apart");
        Save(new("default", At("home/.claude"), false), new("apart", At("home/.claude-apart"), true));
        var (thread, _) = Start(new LaunchOptions { SessionID = Other });
        Until(() => Launches.Length == 1, "a start");
        Assert.StartsWith(".claude-apart --resume", Launches[0]);
        End(thread);
    }

    /// <summary>The engine looked just before the hold and queues its move just after it. A held session is not moved or parked by the engine; the user's move is.</summary>
    [Theory]
    [InlineData("park", "park", false)]
    [InlineData("work", "auto", false)]
    [InlineData("work", "paused", false)]
    [InlineData("park", "park", true)]
    [InlineData("work", "hard", true)]
    public void AHeldSessionIsNotMovedByTheEngine(string to, string trigger, bool now)
    {
        var (thread, _) = Start();
        var files = Up();
        Control.SetHold(files.Id, true, env);
        FileIO.Encode(new PendingMove(to, trigger, "engine"), now ? files.Ctl : files.Pending);
        Until(() => EventLog.Read(env.Paths).Exists(e => e.Type == "cancelled") || Launches.Length == 2 || Said.Contains("parked"), "the engine's move");
        Assert.True(Launches.Length == 1 && !Said.Contains("parked"), Story);
        Assert.False(File.Exists(now ? files.Ctl : files.Pending));
        Move(files, "work");
        Until(() => Launches.Length == 2, "the user's own move");
        End(thread);
    }

    /// <summary>`hold on` drops what the engine has queued by then, also what came after it looked, and leaves the user's move.</summary>
    [Fact]
    public void AHoldDropsTheMoveOfTheEngineOnly()
    {
        var files = env.Paths.Session(Guid.NewGuid().ToString());
        FileIO.Encode(new SessionRecord(files.Id, files.Id, Environment.ProcessId, 0, "default", "/", FileIO.IsoNow()), files.Record);
        FileIO.Encode(new PendingMove("work", "auto", "engine"), files.Pending);
        Control.SetHold(files.Id, true, env);
        Assert.False(File.Exists(files.Pending));
        FileIO.Encode(new PendingMove("work", "confirm", "cli"), files.Pending);
        Control.SetHold(files.Id, true, env);
        Assert.True(File.Exists(files.Hold));
        Assert.True(File.Exists(files.Pending));
        Assert.Empty(Directory.GetFiles(env.Paths.SessionsDir, "*.cancelled"));
    }

    [Fact]
    public void ABrokenRequestIsRemovedAndAutomaticMovesGoOn()
    {
        var (thread, _) = Start();
        var files = Up();
        new HopperConfig { AutoMove = true, Profiles = [new("default", At("home/.claude"), false), new("work", At("home/.claude-work"), true)] }.Save(env.Paths);
        File.WriteAllText(files.Pending, "not json");
        File.WriteAllText(files.Ctl, "not json");
        LimitStore.Write(new ProfileLimits(new LimitWindow(97, FileIO.Now() + 3600), null, FileIO.Now()), "default", env.Paths);
        Until(() => Launches.Length == 2, "the automatic move");
        End(thread);
    }

    /// <summary>"Cancelled" is only said when it is true.</summary>
    [Fact]
    public void ACancelThatCannotBeDoneSaysSo()
    {
        var (thread, _) = Start();
        var files = Up();
        FileIO.Touch(files.Busy);
        Move(files, "work");
        Rights(env.Paths.SessionsDir, 5);
        try
        {
            Assert.Throws<HopperException>(() => Control.CancelMove(files.Id, env));
            Assert.Throws<IOException>(() => Control.SetHold(files.Id, true, env));
        }
        finally { Rights(env.Paths.SessionsDir, 7); }
        Assert.True(File.Exists(files.Pending));
        Assert.Equal("work", Control.CancelMove(files.Id, env)?.To);
        File.Delete(files.Busy);
        Thread.Sleep(500);
        Assert.Single(Launches);
        End(thread);
    }

    /// <summary>The session took the move while the command line was looking: that is no cancel.</summary>
    [Fact]
    public void ACancelThatComesTooLateSaysSo()
    {
        var files = env.Paths.Session(Guid.NewGuid().ToString());
        var seen = new PendingMove("work", "confirm", "cli");
        Assert.Contains("already", Assert.Throws<HopperException>(() => Control.TakeBack(files, seen)).Message);
        FileIO.Encode(seen, files.Pending);
        Control.TakeBack(files, seen);
        Assert.Empty(Directory.GetFiles(env.Paths.SessionsDir));
    }
}
