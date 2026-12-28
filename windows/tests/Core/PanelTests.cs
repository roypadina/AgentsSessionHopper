using System.Collections.Concurrent;
using System.Text;
using SessionHopper.Platform;

namespace SessionHopper.Tests;

// OP-01's CLI promise and the paid-profile listing need the CLI dispatch. The core tests below check
// that --now still waits for the active turn and that the paid profile carries its label in the switch hook.
public sealed class PanelTests
{
    private static readonly string[] Flags = ["--output-format", "stream-json", "--verbose", "--input-format", "stream-json", "--replay-user-messages"];
    private const string Sid = "5b0c7f2e-0000-4000-8000-00000000beef";
    private const string Initialize = """{"type":"control_request","request_id":"init-1","request":{"subtype":"initialize"}}""";
    private const string Mode = """{"type":"control_request","request_id":"mode-1","request":{"subtype":"set_permission_mode","mode":"default"}}""";
    private const string Hello = """{"type":"user","message":{"role":"user","content":"hello"}}""";
    private const string Second = """{"type":"user","message":{"role":"user","content":"second"}}""";

    [Fact]
    public void RecognizesOnlyAnAbsolutePathToClaude()
    {
        var root = Directory.CreateTempSubdirectory("hopper-panel-path-").FullName;
        try
        {
            foreach (var name in new[] { "claude", "claude.exe", "other.exe" })
            {
                var path = Path.Combine(root, name);
                File.WriteAllText(path, "#!/bin/sh\n");
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                Assert.Equal(name != "other.exe", PanelWrapper.IsWrapperCall([path, "--version"]));
                Assert.Equal(name != "other.exe", PanelWrapper.IsWrapperCall([path.Replace('\\', '/')]));
            }
            if (OperatingSystem.IsWindows())
            {
                Assert.True(PanelWrapper.IsWrapperCall([Path.Combine(root, "CLAUDE.EXE")]));
                Assert.False(PanelWrapper.IsWrapperCall([@"\tools\claude.exe"]));
                Assert.False(PanelWrapper.IsWrapperCall(["C:claude.exe"]));
            }
            Assert.False(PanelWrapper.IsWrapperCall([]));
            Assert.False(PanelWrapper.IsWrapperCall(["claude.exe"]));
            Assert.False(PanelWrapper.IsWrapperCall([Path.Combine(root, "absent", "claude.exe")]));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void ResumeArgsReplacesTheSessionFlags()
    {
        Assert.Equal(["--verbose", "--resume", Sid], PanelWrapper.ResumeArgs(
            ["--resume", "first", "-r", "second", "--session-id", "third", "--resume=fourth", "--session-id=fifth",
                "--continue", "-c", "--fork-session", "--verbose"], Sid));
    }

    /// <summary>A background task ends and Claude starts a turn by itself. A queued move waits for its end.</summary>
    [Fact]
    public async Task ATurnClaudeStartedByItselfIsNotCut()
    {
        using var t = new PanelFixture();
        t.Write("behave-default", "own");
        using var run = t.Start();
        run.Input.Send(Initialize, Hello);
        await Until(() => run.Output.Contains("own turn 2"), "its own turn runs");
        t.Queue();
        await Until(() => t.Events().Any(e => e.Type == "switch"), "the move after that turn");
        Assert.True(FileIO.Exists(t.At("own-done")), run.Output);
        run.Input.End();
        await run.Wait();
    }

    private const string Named = """{"type":"user","uuid":"m-1","message":{"role":"user","content":"/compact"}}""";

    /// <summary>Claude finished a message and named it, without repeating it. A move much later does not send it again.</summary>
    [Theory]
    [InlineData("lifecycle")]
    [InlineData("result")]
    public async Task AFinishedMessageIsNotSentAgainByALaterMove(string sign)
    {
        using var t = new PanelFixture();
        t.Write("silent-default", sign);
        using var run = t.Start();
        run.Input.Send(Initialize, Named);
        await Until(() => run.Output.Contains("done once"), "the result");
        await Task.Delay(6000, TestContext.Current.CancellationToken);
        t.Queue();
        await Until(() => t.Events().Any(e => e.Type == "switch"), "the move");
        await Task.Delay(500, TestContext.Current.CancellationToken);
        run.Input.End();
        await run.Wait();
        Assert.Equal(["work " + Initialize], t.InputLines("work"));
    }

    /// <summary>A waiting command has begun and says nothing for long. A move waits for its end.</summary>
    [Fact]
    public async Task ACommandThatWorksInSilenceIsNotCut()
    {
        using var t = new PanelFixture();
        using var run = await t.StartHeld();
        run.Input.Send(Named);
        t.Write("silent-default", "slow");
        t.Queue();
        t.Write("release-1", "");
        await Until(() => t.Events().Any(e => e.Type == "switch"), "the move", 20);
        Assert.True(FileIO.Exists(t.At("slow-done")), run.Output);
        run.Input.End();
        await run.Wait();
        Assert.Equal(["work " + Initialize], t.InputLines("work"));
    }

    /// <summary>Claude skips a message whose name the conversation has already. The turn that is done again gets another one, and the panel sees its own.</summary>
    [Fact]
    public async Task ATurnThatIsDoneAgainIsNotSkippedAsKnown()
    {
        using var t = new PanelFixture();
        t.Write("behave-default", "limit");
        using var run = t.Start();
        run.Input.Send(Initialize, Named);
        await Until(() => run.Output.Contains("panel answer from work"), "the answer");
        run.Input.End();
        await run.Wait();
        var sent = t.InputLines("work")[1];
        Assert.DoesNotContain("m-1", sent);
        Assert.DoesNotContain(FileIO.Str(FileIO.JsonObject(sent[5..]), "uuid")!, run.Output);
        Assert.Contains("\"user_message_uuid\":\"m-1\"", run.Output);
        Assert.Equal(1, Count(run.Output, """"content":"/compact""""));
    }

    /// <summary>It skips one without a result. The panel is free again.</summary>
    [Fact]
    public async Task ASkippedMessageDoesNotHoldAMove()
    {
        using var t = new PanelFixture();
        using var run = t.Start();
        run.Input.Send(Initialize, Hello);
        await Until(() => run.Output.Contains("panel answer"), "the answer");
        t.Write("known", "m-1\n");
        run.Input.Send(Named);
        await Until(() => run.Output.Contains("completed"), "the skip");
        t.Queue();
        await Until(() => t.Events().Any(e => e.Type == "switch"), "the move");
        run.Input.End();
        await run.Wait();
        Assert.Equal(["work " + Initialize], t.InputLines("work"));
    }

    [Fact]
    public async Task ABusyFileDoesNotEndThePanel()
    {
        using var t = new PanelFixture();
        using var run = t.Start();
        run.Input.Send(Initialize, Hello);
        await Until(() => run.Output.Contains("panel answer"), "the answer");
        await Until(() => FileIO.Exists(t.Env.Paths.Limits("default")), "usage");
        string[] held = [t.Env.Paths.Limits("default"), t.Env.Paths.Config];
        foreach (var file in held) if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.None);
        await Task.Delay(3500, TestContext.Current.CancellationToken);
        foreach (var file in held) if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Assert.False(run.Code.IsCompleted, "the panel's session ended: " + run.Code.Exception?.InnerException?.Message);
    }

    private const string Fork = "5b0c7f2e-0000-4000-8000-00000000f04c";

    /// <summary>The extension opens a copy of a conversation: Claude names the new one, and the move goes on with that.</summary>
    [Fact]
    public async Task AForkMovesAsItselfAndNotAsItsParent()
    {
        using var t = new PanelFixture { Args = ["--resume", Sid, "--fork-session", "--resume-session-at", "some-message"] };
        t.Write("sid", Fork);
        // The parent is open in another window: a copy of it may be opened all the same.
        using var parent = Owner.Of(Sid, t.Env.Paths);
        using var run = t.Start();
        await Until(() => Sessions.Find(Fork, t.Env.Paths) is not null, "the record of the copy");
        Assert.Null(Sessions.Find(Sid, t.Env.Paths));
        run.Input.Send(Initialize, Hello);
        await Until(() => run.Output.Contains("panel answer"), "the answer");
        t.Queue(Fork);
        await Until(() => t.Events().Any(e => e.Type == "switch"), "the move");
        var last = t.Read("launches").TrimEnd().Split('\n').Last();
        Assert.EndsWith("--resume " + Fork, last);
        Assert.DoesNotContain("--resume-session-at", last);
        run.Input.End();
        await run.Wait();
        Assert.Equal([Sid + ".lock"], Directory.GetFiles(t.Env.Paths.SessionsDir).Select(Path.GetFileName));
    }

    /// <summary>The conversation changes while a request for the old one waits: it goes along.</summary>
    [Fact]
    public async Task ANewConversationInThePanelIsFollowed()
    {
        using var t = new PanelFixture { Args = ["--resume", Sid] };
        t.Write("behave-default", "hold");
        using var run = t.Start();
        run.Input.Send(Initialize, Hello);
        await Until(() => t.InputLines("default").Length == 2 && Sessions.Find(Sid, t.Env.Paths) is not null, "a turn");
        t.Queue();
        t.Write("sid-next", Fork);
        t.Write("release-1", "");
        await Until(() => t.Events().Any(e => e.Type == "switch"), "the move");
        Assert.EndsWith("--resume " + Fork, t.Read("launches").TrimEnd().Split('\n').Last());
        run.Input.End();
        await run.Wait();
        Assert.Empty(Directory.GetFiles(t.Env.Paths.SessionsDir));
    }

    /// <summary>A panel that is opened again while the one before still ends waits for it. One that is open somewhere stays there alone.</summary>
    [Fact]
    public async Task AConversationIsOpenInOnePanelOnly()
    {
        using var t = new PanelFixture { Args = ["--resume", Sid] };
        var before = Owner.Of(Sid, t.Env.Paths)!;
        Directory.CreateDirectory(Path.Combine(t.Default.Dir, "projects", "-w"));
        File.WriteAllText(Path.Combine(t.Default.Dir, "projects", "-w", Sid + ".jsonl"), """{"type":"ai-title","aiTitle":"Fix the tests"}""" + "\n");
        using (var run = t.Start())
        {
            await Task.Delay(500, TestContext.Current.CancellationToken);
            Assert.Equal("", t.Read("launches"));
            before.Dispose();
            await Until(() => t.Read("launches").Length > 0, "the start");
            using var second = t.Start(patience: 300);
            await second.Wait();
            Assert.Equal(1, await second.Code);
            // One sentence: where it is open, and what to do.
            Assert.Equal($"session {Sid} is open in another process (\"Fix the tests\", folder {t.Env.Tilde(Environment.CurrentDirectory)}, profile default). Go on there, or end it there and open it here again.", Assert.Single(second.Said));
            Assert.NotNull(Sessions.Find(Sid, t.Env.Paths));
            Assert.Single(t.Read("launches").TrimEnd().Split('\n'));
            run.Input.End();
            await run.Wait();
        }
    }

    /// <summary>Nothing of such a run is saved: it runs beside any other one, touches none of its files, and hands a limit to its caller.</summary>
    [Fact]
    public async Task ARunThatSavesNothingNeedsNoTurnAndIsNotMoved()
    {
        using var t = new PanelFixture { Args = ["--no-session-persistence", "--session-id", Sid] };
        using var other = Owner.Of(Sid, t.Env.Paths);
        t.Queue();
        var request = FileIO.ReadString(t.Env.Paths.Session(Sid).Pending);
        t.Write("behave-default", "limit");
        using var run = t.Start(patience: 300);
        run.Input.Send(Hello);
        await Until(() => run.Output.Contains("session limit"), "the limit");
        run.Input.End();
        await run.Wait();
        Assert.Contains(run.Said, line => line.Contains("this run is not saved"));
        Assert.DoesNotContain(t.Events(), e => e.Type == "switch");
        Assert.Equal(request, FileIO.ReadString(t.Env.Paths.Session(Sid).Pending));
        Assert.Equal(2, Directory.GetFiles(t.Env.Paths.SessionsDir).Length);
    }

    /// <summary>Claude names the conversation of such a run later: that takes no lock and makes no files either.</summary>
    [Fact]
    public async Task ARunThatSavesNothingKeepsNoFilesWhenClaudeNamesIt()
    {
        using var t = new PanelFixture { Args = ["--no-session-persistence"] };
        t.Write("behave-default", "hold");
        using var run = t.Start();
        run.Input.Send(Initialize, Hello);
        await Until(() => t.InputLines("default").Contains("default " + Hello), "hello reached Claude");
        await Until(() => run.Output.Contains(Sid), "the name");
        Assert.True(!Directory.Exists(t.Env.Paths.SessionsDir) || Directory.GetFiles(t.Env.Paths.SessionsDir).Length == 0);
        t.Write("release-1", "");
        await Until(() => run.Output.Contains("panel answer"), "the answer");
        run.Input.End();
        await run.Wait();
    }

    /// <summary>Claude takes long to pick the second message up. A move goes ahead, and the message with it.</summary>
    [Fact]
    public async Task AMessageThatClaudeNeverTookUpGoesWithTheMove()
    {
        using var t = new PanelFixture();
        t.Write("deaf-default", "");
        using var run = await t.StartHeld();
        run.Input.Send(Second);
        t.Queue();
        t.Write("release-1", "");
        await Until(() => t.InputLines("work").Contains("work " + Second), "the message on the other account");
        await Until(() => run.Output.Contains("panel answer from work"), "its answer");
        Assert.Equal(["work " + Initialize, "work " + Second], t.InputLines("work"));
        run.Input.End();
        await run.Wait();
    }

    /// <summary>One the user took back is not sent again.</summary>
    [Fact]
    public async Task AMessageTakenBackStaysAway()
    {
        using var t = new PanelFixture();
        t.Write("deaf-default", "");
        using var run = await t.StartHeld();
        run.Input.Send("""{"type":"user","uuid":"m-2","message":{"role":"user","content":"second"}}""");
        run.Input.Send("""{"type":"control_request","request_id":"c-1","request":{"subtype":"cancel_async_message","message_uuid":"m-2"}}""");
        t.Queue();
        t.Write("release-1", "");
        await Until(() => t.Events().Any(e => e.Type == "switch"), "the move");
        run.Input.End();
        await run.Wait();
        Assert.Equal(["work " + Initialize], t.InputLines("work"));
    }

    /// <summary>"Move now" replaces what was queued before, and a request that an earlier panel left behind is nobody's.</summary>
    [Fact]
    public async Task OnlyTheLastRequestCounts()
    {
        using var t = new PanelFixture { Args = ["--resume", Sid] };
        t.Save(t.Config with { Profiles = [t.Default, t.Work, t.Work with { Name = "third" }] });
        t.Queue();
        using var run = t.Start();
        await Until(() => Sessions.Find(Sid, t.Env.Paths) is not null, "the record");
        Assert.False(FileIO.Exists(t.Env.Paths.Session(Sid).Pending));
        t.Write("behave-default", "hold");
        run.Input.Send(Initialize, Hello);
        await Until(() => t.InputLines("default").Length == 2, "a turn");
        _ = Control.RequestMove(Sid, "work", now: false, "cli", t.Env);
        _ = Control.RequestMove(Sid, "third", now: true, "cli", t.Env);
        t.Write("release-1", "");
        await Until(() => t.Events().Any(e => e.Type == "switch"), "the move");
        await Task.Delay(3000, TestContext.Current.CancellationToken);
        Assert.Equal(["third"], t.Events().Where(e => e.Type == "switch").Select(e => e.To));
        run.Input.End();
        await run.Wait();
    }

    [Fact]
    public async Task testPassesTheStreamThroughAndRecordsUsage()
    {
        using var t = new PanelFixture();
        using var run = t.Start();
        run.Input.Send(Initialize, Hello);
        run.Input.End();
        await run.Wait();

        Assert.Equal(0, await run.Code);
        Assert.StartsWith("{\"type\":\"system\",\"subtype\":\"init\"", run.Output);
        Assert.Contains("\"request_id\":\"init-1\"", run.Output);
        Assert.EndsWith("\"panel answer from default\"}\n", run.Output);
        Assert.Equal("default claude-vscode new\n", t.Read("panel-env"));
        Assert.Equal(40, LimitStore.Read("default", t.Env.Paths)?.FiveHour?.UsedPercentage);
        var e = t.Events().Last();
        Assert.Equal(["run", "default", "vscode"], new[] { e.Type, e.To, e.Source });
        Assert.Null(Sessions.Find(Sid, t.Env.Paths));
    }

    [Fact]
    public async Task testALimitMovesTheConversationAndRedoesTheTurnWithoutThePanelNoticing()
    {
        using var t = new PanelFixture();
        t.Write("behave-default", "limit");
        using var run = t.Start();
        run.Input.Send(Initialize, Mode);
        run.Input.SendRaw(Hello + "\r\n");
        run.Input.End();
        await run.Wait();

        Assert.Equal(0, await run.Code);
        Assert.Contains("panel answer from work", run.Output);
        Assert.DoesNotContain("session limit", run.Output);
        Assert.DoesNotContain("rejected", run.Output);
        Assert.Equal(1, Count(run.Output, """"subtype":"init""""));
        Assert.Equal(1, Count(run.Output, "init-1"));
        Assert.Equal(1, Count(run.Output, "mode-1"));
        Assert.Equal(1, Count(run.Output, """"content":"hello""""));
        Assert.Equal(["work " + Initialize, "work " + Mode, "work " + Hello + "\r"], t.InputLines("work"));
        Assert.Contains("--resume " + Sid, t.Read("launches").Split('\n', StringSplitOptions.RemoveEmptyEntries).Last());
        var e = t.Events().Last();
        Assert.Equal(["switch", "default", "work", "limit"], new[] { e.Type, e.From, e.To, e.Trigger });
        Assert.Contains("moved this conversation from default to work (limit)", run.Said);
    }

    [Fact]
    public async Task testALimitMoveOntoAnAPIKeyGivesAPaidAlertAndLabelsToTheHook()
    {
        using var t = new PanelFixture();
        var hook = t.At("hook-env");
        t.Save(t.Config with
        {
            Profiles = [t.Default, t.Work with { Kind = Gateway.Anthropic, ExportConfigDir = false, Label = "paid-key" }],
            OnSwitch = """printf 'SESSIONHOPPER_TO=%s\nSESSIONHOPPER_TO_LABEL=%s\nSESSIONHOPPER_FROM_LABEL=%s\n' "$SESSIONHOPPER_TO" "$SESSIONHOPPER_TO_LABEL" "$SESSIONHOPPER_FROM_LABEL" > """ + FileIO.ShellQuote(hook),
        });
        t.Write("behave-default", "limit");
        using var run = t.Start();
        run.Input.Send(Initialize, Hello);
        run.Input.End();
        await run.Wait();

        Assert.Equal(0, await run.Code);
        Assert.Contains("panel answer from work", run.Output);
        var e = t.Events().Last();
        Assert.Equal(["switch", "default", "work"], new[] { e.Type, e.From, e.To });
        Assert.Equal(["work"], Alerts.Read(t.Env.Paths).Where(a => a.Kind == "paid").Select(a => a.Profile));
        await Until(() => t.Read("hook-env").Contains("SESSIONHOPPER_FROM_LABEL=", StringComparison.Ordinal), "switch hook");
        var variables = t.Read("hook-env");
        Assert.Contains("SESSIONHOPPER_TO=work\n", variables);
        Assert.Contains("SESSIONHOPPER_TO_LABEL=paid-key\n", variables);
        Assert.Contains("SESSIONHOPPER_FROM_LABEL=default\n", variables);
        Assert.Equal("paid-key", HopperConfig.Load(t.Env.Paths).Display("work"));
    }

    [Fact]
    public async Task testAConfirmedSwitchMovesAtTheTurnEnd()
    {
        using var t = new PanelFixture();
        t.Queue();
        using var run = t.Start();
        run.Input.Send(Initialize, Hello);
        run.Input.End();
        await run.Wait();

        Assert.Contains("panel answer from default", run.Output);
        var e = t.Events().Last();
        Assert.Equal(["switch", "default", "work", "confirm"], new[] { e.Type, e.From, e.To, e.Trigger });
        Assert.Equal(["work " + Initialize], t.InputLines("work"));
    }

    [Fact]
    public async Task test_OP01_nowOnAPanelSessionKeepsItsPromise()
    {
        using var t = new PanelFixture();
        using var run = await t.StartHeld();
        _ = Control.RequestMove(Sid, "work", now: true, "cli", t.Env);
        await Task.Delay(1200, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(t.Events(), e => e.Type == "switch");
        t.Write("release-1", "");
        await Until(() => t.Events().Any(e => e.Type == "switch" && e.Trigger == "now"), "move at turn end");
        run.Input.End();
        await run.Wait();
    }

    [Fact]
    public async Task test_OP02_aQueuedMoveWaitsForTheMessageInFlight()
    {
        using var t = new PanelFixture();
        using var run = await t.StartHeld();
        _ = Control.RequestMove(Sid, "work", now: false, "cli", t.Env);
        run.Input.Send(Second);
        await Task.Delay(1500, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(t.Events(), e => e.Type == "switch");
        Assert.Empty(t.InputLines("work"));

        t.Write("release-1", "");
        await Until(() => t.InputLines("default").Length == 3, "second message reached Claude");
        Assert.Empty(t.InputLines("work"));
        t.Write("release-2", "");
        await Until(() => t.Events().Any(e => e.Type == "switch"), "queued move");
        var e = t.Events().Last(e => e.Type == "switch");
        Assert.Equal(["default", "work", "confirm"], new[] { e.From, e.To, e.Trigger });
        run.Input.End();
        await run.Wait();
        Assert.Equal(["default " + Initialize, "default " + Hello, "default " + Second], t.InputLines("default"));
    }

    [Fact]
    public void testOtherCallsRunOnTheChosenProfile()
    {
        using var t = new PanelFixture();
        t.RequireKeys();
        t.Full();
        Assert.Equal(23, PanelWrapper.Run(t.Env, [t.Claude, "auth", "status", "--json"], _ => { }));
        Assert.Contains(t.Work.Dir, t.Read("auths"));
    }

    [Fact]
    public void testPanelSkipsAProfileThatIsNotLoggedIn()
    {
        using var t = new PanelFixture();
        t.RequireKeys();
        t.Full();
        FileIO.Touch(Path.Combine(t.Work.Dir, "logged-out"));
        PanelWrapper.Run(t.Env, [t.Claude, "auth", "status", "--json"], _ => { });
        Assert.Equal("<unset> auth status --json", t.Read("auths").TrimEnd().Split('\n').Last());
        Assert.True(LoginStore.SignedOut("work", t.Env.Paths));
    }

    [Fact]
    public async Task testPanelDropsAMoveToAProfileThatIsNotLoggedIn()
    {
        using var t = new PanelFixture();
        using var run = await t.StartHeld();
        var before = t.WorkProbes;
        FileIO.Touch(Path.Combine(t.Work.Dir, "logged-out"));
        t.Queue();
        t.Write("release-1", "");
        await Until(() => !FileIO.Exists(t.Env.Paths.Session(Sid).Pending), "move refused");
        await Task.Delay(5000, TestContext.Current.CancellationToken);
        Assert.Equal(1, t.WorkProbes - before);
        Assert.DoesNotContain(t.Events(), e => e.Type == "switch");
        Assert.False(FileIO.Exists(t.Env.Paths.Session(Sid).Pending));
        run.Input.End();
        await run.Wait();
    }

    [Fact]
    public void testPanelSkipsAFirstProfileThatIsNotLoggedIn()
    {
        using var t = new PanelFixture();
        t.RequireKeys();
        FileIO.Touch(Path.Combine(t.Default.Dir, "logged-out"));
        PanelWrapper.Run(t.Env, [t.Claude, "auth", "status", "--json"], _ => { });
        Assert.Equal($"{t.Work.Dir} auth status --json", t.Read("auths").TrimEnd().Split('\n').Last());
    }

    [Fact]
    public async Task AReplacementMustAnswerBeforeTheMoveCounts()
    {
        using var t = new PanelFixture();
        t.Write("behave-default", "limit");
        t.Write("withhold-work", "");
        using var run = t.Start();
        run.Input.Send(Initialize, Hello);
        await Until(() => t.Read("panel-env").Contains("work ", StringComparison.Ordinal), "the replacement runs");
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(t.Events(), e => e.Type == "switch");
        Assert.DoesNotContain(run.Said, line => line.StartsWith("moved ", StringComparison.Ordinal));
        Assert.Equal("default", Sessions.Find(Sid, t.Env.Paths)?.Record.Profile);

        t.Write("release-work", "");
        await Until(() => t.Events().Any(e => e.Type == "switch"), "replacement answered");
        Assert.Equal("work", Sessions.Find(Sid, t.Env.Paths)?.Record.Profile);
        run.Input.End();
        await run.Wait();
        Assert.Contains("panel answer from work", run.Output);
    }

    [Fact]
    public async Task AReplacementThatExitsBeforeAnsweringDoesNotCount()
    {
        using var t = new PanelFixture();
        t.Write("behave-default", "limit");
        t.Write("exit-work", "");
        using var run = t.Start();
        run.Input.Send(Initialize, Hello);
        await run.Wait();

        Assert.Equal(7, await run.Code);
        Assert.Contains("You have hit your session limit", run.Output);
        Assert.DoesNotContain(t.Events(), e => e.Type == "switch");
        Assert.Contains(run.Said, line => line.Contains("sessionhopper --resume " + Sid, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("login")]
    [InlineData("credits")]
    public async Task ATurnThatFailedOnTheSignInOrCreditIsDoneAgainToo(string failure)
    {
        using var t = new PanelFixture();
        t.Write("behave-default", failure);
        using var run = t.Start();
        run.Input.Send(Initialize, Hello);
        run.Input.End();
        await run.Wait();

        Assert.Equal(0, await run.Code);
        Assert.Equal(["work " + Initialize, "work " + Hello], t.InputLines("work"));
        Assert.Contains(t.Events(), e => e.Type == "switch" && e.Trigger == failure);
        Assert.Equal(1, Count(run.Output, "\"type\":\"result\""));
        Assert.Contains("panel answer from work", run.Output);
    }

    [Theory]
    [InlineData("ok", "panel answer from backup")]
    [InlineData("limit", "You have hit your session limit")]
    public async Task ALimitGoesOnToTheNextProfileAndEachGetsTheTurnOnce(string last, string answer)
    {
        using var t = new PanelFixture();
        t.Write("behave-default", "limit");
        t.Write("behave-work", "limit");
        t.Write("behave-backup", last);
        t.Save(t.Config with { Profiles = [t.Default, t.Work, t.Work with { Name = "backup" }] });
        using var run = t.Start();
        run.Input.Send(Initialize, Hello);
        run.Input.End();
        await run.Wait();

        Assert.Equal(0, await run.Code);
        foreach (var name in new[] { "default", "work", "backup" })
            Assert.Equal([$"{name} {Initialize}", $"{name} {Hello}"], t.InputLines(name));
        Assert.Equal(["work", "backup"], t.Events().Where(e => e.Type == "switch").Select(e => e.To));
        Assert.Equal(1, Count(run.Output, "\"type\":\"result\""));
        Assert.Equal(1, Count(run.Output, """"content":"hello""""));
        Assert.Contains(answer, run.Output);
    }

    [Fact]
    public async Task ARefusedStartupRequestDoesNotEndThePanel()
    {
        using var t = new PanelFixture();
        t.Write("behave-default", "limit");
        t.Write("reject-setup-work", "");
        using var run = t.Start();
        run.Input.Send(Initialize, Hello);
        run.Input.End();
        await run.Wait();

        Assert.Equal(0, await run.Code);
        Assert.Contains("panel answer from work", run.Output);
        Assert.Equal(1, Count(run.Output, "init-1"));
    }

    [Fact]
    public async Task AMessageDuringATurnGoesStraightToClaude()
    {
        using var t = new PanelFixture();
        t.Write("reader-default", "");
        using var run = await t.StartHeld();
        run.Input.Send(Second);
        await Until(() => t.InputLines("default").Contains("default " + Second), "not held back until the turn ends");
        t.Write("release-1", "");
        run.Input.End();
        await run.Wait();
    }

    [Fact]
    public async Task AMessageClaudeHadNotTakenUpGoesWithTheMove()
    {
        using var t = new PanelFixture();
        using var run = await t.StartHeld();
        run.Input.Send(Second);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        t.Write("behave-default", "limit");
        t.Write("release-1", "");
        await Until(() => Count(run.Output, "panel answer from work") == 2, "both messages answered");
        Assert.Equal(["work " + Initialize, "work " + Hello, "work " + Second], t.InputLines("work"));
        Assert.Equal(1, Count(run.Output, """"content":"hello""""));
        Assert.Equal(1, Count(run.Output, """"content":"second""""));
        run.Input.End();
        await run.Wait();
    }

    [Fact]
    public async Task DrainsBothPipesWhileTheOldClaudeEnds()
    {
        using var t = new PanelFixture();
        t.Write("drain-default", "");
        using var run = await t.StartHeld();
        t.Queue();
        t.Write("release-1", "");
        await Until(() => t.Events().Any(e => e.Type == "switch"), "move after draining");
        run.Input.End();
        await run.Wait();

        Assert.True(FileIO.Exists(t.At("drained")));
        Assert.Equal(200000, run.Error.Length);
        Assert.DoesNotContain('\0', run.Output);
    }

    [Fact]
    public async Task AnInputEndKillsAChildThatNeverReadsItAgain()
    {
        using var t = new PanelFixture();
        t.Write("stubborn-default", "");
        using var run = t.Start();
        run.Input.Send(Initialize, Hello);
        await Until(() => t.InputLines("default").Length == 2, "child began its turn");
        run.Input.End();
        await run.Wait();

        Assert.Equal(137, await run.Code);
        Assert.True(FileIO.Exists(t.At("terminate-default")));
        Assert.Null(Sessions.Find(Sid, t.Env.Paths));
    }

    [Fact]
    public async Task ATargetWithSeparateProjectsLeavesTheOldClaudeRunning()
    {
        using var t = new PanelFixture();
        FileIO.Remove(Path.Combine(t.Work.Dir, "projects"));
        Directory.CreateDirectory(Path.Combine(t.Work.Dir, "projects"));
        using var run = await t.StartHeld();
        t.Queue();
        t.Write("release-1", "");
        await Until(() => run.Said.Any(line => line.Contains("projects/ is not shared", StringComparison.Ordinal)), "projects check");
        run.Input.Send(Second);
        t.Write("release-2", "");
        await Until(() => t.InputLines("default").Length == 3, "old Claude read another message");
        run.Input.End();
        await run.Wait();
        Assert.DoesNotContain(t.Events(), e => e.Type == "switch");
        Assert.Empty(t.InputLines("work"));
    }

    [Fact]
    public async Task AFailedStartPrintsTheResumeCommandAndDoesNotCount()
    {
        using var t = new PanelFixture { FailStart = true };
        t.Write("behave-default", "limit");
        using var run = t.Start();
        run.Input.Send(Initialize, Hello);
        run.Input.End();
        await run.Wait();

        Assert.Equal(127, await run.Code);
        Assert.Contains("You have hit your session limit", run.Output);
        Assert.Contains(run.Said, line => line.Contains("sessionhopper --resume " + Sid, StringComparison.Ordinal));
        Assert.DoesNotContain(t.Events(), e => e.Type == "switch");
    }

    [Fact]
    public void AHelperWithNoProfilesReturnsTheRealExitCode()
    {
        using var t = new PanelFixture();
        t.Save(new HopperConfig());
        Assert.Equal(23, PanelWrapper.Run(t.Env, [t.Claude, "auth", "status", "--json"], _ => { }));
        Assert.Equal("<unset> auth status --json\n", t.Read("auths"));
        Assert.Empty(t.Events());
    }

    private static int Count(string text, string needle) => text.Split(needle, StringSplitOptions.None).Length - 1;

    private static async Task Until(Func<bool> seen, string what, int seconds = 10)
    {
        for (var deadline = Environment.TickCount64 + seconds * 1000; !seen(); await Task.Delay(20))
            Assert.True(Environment.TickCount64 < deadline, what);
    }

    private sealed class PanelFixture : IDisposable
    {
        private readonly string root;
        internal HopperEnvironment Env { get; }
        internal Profile Default { get; }
        internal Profile Work { get; }
        internal HopperConfig Config => HopperConfig.Load(Env.Paths);
        internal string Claude => At("claude");
        internal bool FailStart { get; init; }
        internal string[] Args { get; init; } = [];
        internal int WorkProbes => Read("probes").Split('\n').Count(line => line == "work");

        internal PanelFixture()
        {
            // The shell stub runs in the Mac parity system layer. It never starts the installed Claude.
            Assert.SkipUnless(OperatingSystem.IsMacOS(), "the test Claude is a shell stub for the Mac parity layer");
            root = Directory.CreateTempSubdirectory("hopper-panel-").FullName;
            var home = At("home");
            Default = new Profile("default", Path.Combine(home, ".claude"), false);
            Work = new Profile("work", Path.Combine(home, ".claude-work"), true);
            Directory.CreateDirectory(Path.Combine(Default.Dir, "projects"));
            Directory.CreateDirectory(Work.Dir);
            Os.Files.LinkFolder(Path.Combine(Work.Dir, "projects"), Path.Combine(Default.Dir, "projects"));
            Env = new HopperEnvironment(home, At("state"), At("test-program"), Claude, vars: new Dictionary<string, string>
            {
                ["HOME"] = home,
                ["PATH"] = "/usr/bin:/bin",
                ["DISABLE_UPDATES"] = "1",
                ["P"] = root,
                ["CLAUDE_CODE_ENTRYPOINT"] = "claude-vscode",
            });
            Write("claude", Script + "\n");
            if (OperatingSystem.IsMacOS()) File.SetUnixFileMode(Claude, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            Save(new HopperConfig { Profiles = [Default, Work] });
        }

        internal void RequireKeys()
        {
            try { _ = Gateway.Key(Default, Env); }
            catch (NotImplementedException) { Assert.Skip("Gateway.Key is still a stub in this worktree"); }
            catch (HopperException) { }
        }

        internal void Full() => LimitStore.Write(new ProfileLimits(new LimitWindow(99, 4_102_444_800), null, FileIO.Now()), "default", Env.Paths);
        internal string At(string name) => Path.Combine(root, name);
        internal void Write(string name, string text) => FileIO.Write(text, At(name));
        internal string Read(string name) => FileIO.ReadString(At(name)) ?? "";
        internal void Save(HopperConfig config) => config.Save(Env.Paths);
        internal List<HopperEvent> Events() => EventLog.Read(Env.Paths);
        internal string[] InputLines(string profile) => Read("panel-in").Split('\n').Where(line => line.StartsWith(profile + " ", StringComparison.Ordinal)).ToArray();
        internal void Queue(string sid = Sid) => FileIO.Encode(new PendingMove("work", "confirm", "cli"), Env.Paths.Session(sid).Pending);

        internal RunningPanel Start(int patience = 10_000)
        {
            var run = new RunningPanel();
            var panel = new PanelSession(Claude, [.. Flags, .. Args], Default, OneShot.SessionID(Args), Env, run.Said.Enqueue, run.Input, run.Stdout, run.Stderr,
                (profile, args) =>
                {
                    if (FailStart && profile.Name == "work") throw new HopperException("cannot start test Claude");
                    var variables = Profiles.Environment(profile, Env.Vars);
                    variables["SESSIONHOPPER_PROFILE"] = profile.Name;
                    return Os.Processes.StartHidden(Claude, args, variables, root);
                },
                profile =>
                {
                    FileIO.AppendLine(profile.Name, At("probes"));
                    return !FileIO.Exists(Path.Combine(profile.Dir, "logged-out"));
                }) { OwnerPatience = patience };
            run.Code = Task.Factory.StartNew(panel.Run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            return run;
        }

        internal async Task<RunningPanel> StartHeld()
        {
            Write("behave-default", "hold");
            var run = Start();
            try
            {
                run.Input.Send(Initialize, Hello);
                await Until(() => InputLines("default").Contains("default " + Hello), "hello reached Claude");
                await Until(() => Sessions.Find(Sid, Env.Paths) is not null, "panel session record");
                return run;
            }
            catch { run.Dispose(); throw; }
        }

        public void Dispose() => Directory.Delete(root, recursive: true);

        private const string Script = """
            #!/bin/sh
            who=${SESSIONHOPPER_PROFILE:-default}
            if [ "$1" = auth ]; then
              printf '%s %s\n' "${CLAUDE_CONFIG_DIR:-<unset>}" "$*" >> "$P/auths"
              [ "$3" = --json ] && exit 23
              [ ! -f "${CLAUDE_CONFIG_DIR:-$HOME/.claude}/logged-out" ]
              exit $?
            fi
            printf '%s %s\n' "$who" "$*" >> "$P/launches"
            requested=new
            prev=
            for arg in "$@"; do
              [ "$prev" = --resume ] && requested=$arg
              prev=$arg
            done
            printf '%s %s %s\n' "$who" "$CLAUDE_CODE_ENTRYPOINT" "$requested" >> "$P/panel-env"
            [ -f "$P/exit-$who" ] && exit 7
            trap 'if [ -f "$P/drain-$who" ]; then
                    /usr/bin/head -c 9000000 /dev/zero
                    /usr/bin/head -c 200000 /dev/zero >&2
                    : > "$P/drained"
                  fi
                  exit 0' TERM
            if [ -f "$P/withhold-$who" ]; then
              i=0; while [ ! -e "$P/release-$who" ] && [ "$i" -lt 200 ]; do i=$((i+1)); sleep 0.05; done
            fi
            sid=5b0c7f2e-0000-4000-8000-00000000beef
            [ -f "$P/sid" ] && sid=$(cat "$P/sid")
            printf '{"type":"system","subtype":"init","session_id":"%s"}\n' "$sid"
            n=0
            while IFS= read -r line; do
              printf '%s %s\n' "$who" "$line" >> "$P/panel-in"
              case "$line" in
                *'"type":"control_request"'*)
                  id=$(printf '%s' "$line" | sed 's/.*"request_id":"\([^"]*\)".*/\1/')
                  if [ -f "$P/reject-setup-$who" ]; then
                    printf '{"type":"control_response","response":{"subtype":"error","request_id":"%s"}}\n' "$id"
                    continue
                  fi
                  printf '{"type":"control_response","response":{"subtype":"success","request_id":"%s"}}\n' "$id";;
                *'"type":"user"'*)
                  [ "$n" -ge 1 ] && [ -f "$P/deaf-$who" ] && while :; do sleep 0.05; done
                  # As the real one: it reports on a message that has a name, and skips one whose name the conversation has already.
                  uuid=$(printf '%s' "$line" | sed -n 's/.*"uuid":"\([^"]*\)".*/\1/p')
                  state() { printf '{"type":"command_lifecycle","command_uuid":"%s","state":"%s"}\n' "$uuid" "$1"; }
                  if [ -n "$uuid" ]; then
                    if grep -qx "$uuid" "$P/known" 2>/dev/null; then printf '%s\n' "$line"; state completed; continue; fi
                    echo "$uuid" >> "$P/known"
                    case "$(cat "$P/silent-$who" 2>/dev/null)" in
                      lifecycle) state started; state completed; echo '{"type":"result","subtype":"success","is_error":false,"result":"done once"}'; continue;;
                      result) printf '{"type":"result","subtype":"success","is_error":false,"result":"done once","user_message_uuid":"%s"}\n' "$uuid"; continue;;
                      slow) state started; sleep 8; : > "$P/slow-done"; printf '{"type":"result","subtype":"success","is_error":false,"result":"","user_message_uuid":"%s"}\n' "$uuid"; state completed; continue;;
                    esac
                  fi
                  printf '%s\n' "$line"
                  if [ -f "$P/stubborn-$who" ]; then
                    trap ': > "$P/terminate-$who"' TERM
                    while :; do sleep 0.05; done
                  fi
                  if [ -f "$P/reader-$who" ]; then
                    IFS= read -r line; printf '%s %s\n' "$who" "$line" >> "$P/panel-in"
                  fi
                  case "$(cat "$P/behave-$who" 2>/dev/null)" in
                    hold)
                      n=$((n+1)); i=0; while [ ! -e "$P/release-$n" ] && [ "$i" -lt 200 ]; do i=$((i+1)); sleep 0.05; done;;
                  esac
                  [ -f "$P/sid-next" ] && printf '{"type":"system","subtype":"init","session_id":"%s"}\n' "$(cat "$P/sid-next")"
                  case "$(cat "$P/behave-$who" 2>/dev/null)" in
                    own)
                      echo '{"type":"result","subtype":"success","is_error":false,"result":"started a build in the background"}'
                      i=0; while [ "$i" -lt 10 ]; do i=$((i+1)); echo "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"own turn $i\"}]}}"; sleep 0.5; done
                      : > "$P/own-done"
                      echo '{"type":"result","subtype":"success","is_error":false,"result":"own turn done"}';;
                    limit)
                      echo '{"type":"rate_limit_event","rate_limit_info":{"status":"rejected","rateLimitType":"five_hour","resetsAt":4102444800}}'
                      echo '{"type":"assistant","message":{"content":[{"type":"text","text":"You have hit your session limit"}]}}'
                      echo '{"type":"result","subtype":"success","is_error":true,"result":"You have hit your session limit"}';;
                    login) echo '{"type":"result","subtype":"success","is_error":true,"result":"not logged in"}';;
                    credits) echo '{"type":"result","subtype":"success","is_error":true,"result":"insufficient credits"}';;
                    *)
                      echo '{"type":"rate_limit_event","rate_limit_info":{"status":"allowed","unifiedWindows":{"five_hour":{"utilization":0.4,"resetsAt":4102444800}}}}'
                      printf '{"type":"result","subtype":"success","is_error":false,"result":"panel answer from %s"%s}\n' "$who" "${uuid:+,\"user_message_uuid\":\"$uuid\"}";;
                  esac;;
              esac
            done
            if [ -f "$P/drain-$who" ]; then while :; do sleep 0.05; done; fi
            exit 0
            """;
    }

    private sealed class RunningPanel : IDisposable
    {
        internal Feed Input { get; } = new();
        internal MemoryStream Stdout { get; } = new();
        internal MemoryStream Stderr { get; } = new();
        internal ConcurrentQueue<string> Said { get; } = new();
        internal Task<int> Code { get; set; } = null!;
        internal string Output => Encoding.UTF8.GetString(Stdout.ToArray());
        internal string Error => Encoding.UTF8.GetString(Stderr.ToArray());
        internal Task Wait() => Code.WaitAsync(TimeSpan.FromSeconds(15));

        public void Dispose()
        {
            Input.End();
            try { Code.Wait(TimeSpan.FromSeconds(15)); }
            catch (AggregateException) { }
            Input.Dispose();
            Stdout.Dispose();
            Stderr.Dispose();
        }
    }

    private sealed class Feed : MemoryStream
    {
        private readonly BlockingCollection<byte[]> chunks = new();
        private byte[]? current;
        private int offset;

        internal void Send(params string[] lines) => SendRaw(string.Join('\n', lines) + "\n");
        internal void SendRaw(string text) => chunks.Add(Encoding.UTF8.GetBytes(text));
        internal void End() => chunks.CompleteAdding();

        public override int Read(byte[] buffer, int index, int count)
        {
            if (current is null || offset == current.Length)
            {
                if (!chunks.TryTake(out current, Timeout.Infinite)) return 0;
                offset = 0;
            }
            var size = Math.Min(count, current.Length - offset);
            current.AsSpan(offset, size).CopyTo(buffer.AsSpan(index, size));
            offset += size;
            return size;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) chunks.Dispose();
            base.Dispose(disposing);
        }
    }
}
