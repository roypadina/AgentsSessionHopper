using System.Text;
using System.Text.Json.Nodes;

namespace SessionHopper.Tests;

public sealed class TranscriptsTests : IDisposable
{
    private readonly ReadingSandbox box = new();
    private const string Id = "bbbbbbbb-0000-4000-8000-000000000001";
    private string Launch => Path.Combine(box.Root, "work", "team");
    private string Sub => Path.Combine(Launch, "api");

    public TranscriptsTests() => Directory.CreateDirectory(Sub);

    [Fact]
    public void AccountMoveAfterACdIntoASubFolderResumesInTheLaunchFolder()
    {
        Transcript(Launch, Launch, Sub, Sub);
        Assert.Equal(Launch, Transcripts.ResumeFolder(Id, box.Projects, Sub));
        Assert.Null(Transcripts.ResumeFolder(Id, box.Projects, Launch));
    }

    [Fact]
    public void NoRecordInTheLaunchFolderStillFindsIt()
    {
        Transcript(Launch, Sub, Sub);
        Assert.Equal(Launch, Transcripts.ResumeFolder(Id, box.Projects, Sub));
        Assert.Equal(Launch, Transcripts.Cwd(Transcripts.Find(Id, box.Projects)!));
    }

    [Fact]
    public void ASessionLaunchedInTheSubFolderKeepsIt()
    {
        Transcript(Sub, Sub, Launch);
        Assert.Equal(Sub, Transcripts.ResumeFolder(Id, box.Projects, Launch));
        Assert.Null(Transcripts.ResumeFolder(Id, box.Projects, Sub));
    }

    [Fact]
    public void ParentWalkEndsOnADotDotPath()
    {
        Transcript("/sample/else", "/sample/work/..", "/sample/work/../x");
        Assert.Equal("/sample/work/..", Transcripts.Cwd(Transcripts.Find(Id, box.Projects)!));
    }

    [Fact]
    public void ALaterLaunchNeverMovesOnAGuess()
    {
        Transcript("/sample/else", Sub);
        Assert.Equal(Sub, Transcripts.ResumeFolder(Id, box.Projects, Launch));
        Assert.Null(Transcripts.ResumeFolder(Id, box.Projects, Launch, matchOnly: true));
    }

    [Fact]
    public void NoTranscriptStays() => Assert.Null(Transcripts.ResumeFolder(Id, box.Projects, Sub));

    public static bool WindowsPathSemantics => OperatingSystem.IsWindows();

    [Theory(Skip = "These recorded paths use Windows drive and share roots.", SkipUnless = nameof(WindowsPathSemantics))]
    [InlineData(@"D:\", @"d:\work\deep", @"d:\")]
    [InlineData(@"D:\", "d:/work/deep", "d:/")]
    [InlineData(@"\\sample-host\share", @"\\sample-host\share\work\deep", @"\\sample-host\share")]
    [InlineData(@"\\sample-host\share", "//sample-host/share/work/deep", "//sample-host/share")]
    public void ParentWalkEndsAtADriveOrShareRoot(string launch, string recorded, string expected)
    {
        // These drive and share paths occur only inside a local transcript.
        Assert.Equal(expected, Transcripts.Cwd(Transcript(launch, recorded)));
    }

    [Fact]
    public void ResumeFolderAndListIgnoreCase()
    {
        var path = Transcript(Launch.ToUpperInvariant(), Launch, Sub);
        Assert.Equal(Launch, Transcripts.Cwd(path));
        Assert.Null(Transcripts.ResumeFolder(Id, box.Projects, Launch));
        if (OperatingSystem.IsWindows())
            Assert.Null(Transcripts.ResumeFolder(Id, box.Projects, Launch.ToLowerInvariant().Replace('\\', '/')));
        Assert.Equal(Id, Assert.Single(Transcripts.List(Launch, box.Projects, new HashSet<string>(), 10)).Id);
    }

    [Fact]
    public void DirNameCountsSwiftCharacters()
    {
        Assert.Equal("-sample-my-app-v2", Transcripts.DirName("/sample/my_app.v2"));
        Assert.Equal("-w--", Transcripts.DirName("/w/😀"));
        Assert.Equal("-w-caf-", Transcripts.DirName("/w/cafe\u0301"));
    }

    [Fact]
    public void ListNewestFirstSkippingLiveAndSubagents()
    {
        var folder = "projects/" + Transcripts.DirName("/sample/app");
        var a = box.Write($"{folder}/a.jsonl", """{"type":"user","cwd":"/sample/app","message":{"content":"  first  prompt  "}}""" + "\n");
        var b = box.Write($"{folder}/b.jsonl", """{"type":"user","message":{"content":[{"type":"text","text":"second"},{"text":"prompt"}]}}""" + "\n");
        box.Write($"{folder}/c.jsonl", """{"type":"user","isSidechain":true,"message":{"content":"subagent"}}""" + "\n");
        box.Write($"{folder}/d.jsonl", """{"type":"user","message":{"content":"live"}}""" + "\n");
        File.SetLastWriteTimeUtc(a, DateTime.UnixEpoch);
        File.SetLastWriteTimeUtc(b, DateTime.UnixEpoch.AddSeconds(100));
        var list = Transcripts.List("/sample/app", box.Projects, new HashSet<string> { "d" }, 10);
        Assert.Equal(new[] { "b", "a" }, list.Select(item => item.Id));
        Assert.Equal(new[] { "second prompt", "first prompt" }, list.Select(item => item.FirstPrompt));
        Assert.Equal("/sample/app", Transcripts.Cwd(Transcripts.Find("a", box.Projects)!));
    }

    [Fact]
    public void SummaryNamesTheSession()
    {
        var named = box.Write("named.jsonl", """
            {"type":"user","timestamp":"2027-01-15T07:00:00.000Z","message":{"content":"first ask"}}
            {"type":"ai-title","aiTitle":"A wider topic"}
            {"type":"custom-title","customTitle":"My work"}
            {"type":"user","isMeta":true,"message":{"content":"meta"}}
            {"type":"user","message":{"content":"/compact"}}
            {"type":"user","message":{"content":[{"type":"tool_result"}]}}
            {"type":"user","message":{"content":"second   ask"}}
            {"type":"user","message":{"content":"[Request interrupted by user]"}}
            {"type":"user","message":{"content":[{"type":"text","text":"third ask"}]}}
            {"type":"assistant","timestamp":"2027-01-15T08:00:00.250Z"}
            {"type":"untimed"}
            """ + "\n");
        var summary = Transcripts.Summarize(named);
        Assert.Equal("My work", summary.Name);
        Assert.Equal("A wider topic", summary.About);
        Assert.Equal(new DateTimeOffset(2027, 1, 15, 7, 0, 0, TimeSpan.Zero), summary.Started);
        Assert.Equal(new DateTimeOffset(2027, 1, 15, 8, 0, 0, 250, TimeSpan.Zero), summary.LastActive);
        Assert.Equal(new[] { "first ask", "second ask", "third ask" }, summary.Recent);
        Assert.Equal(new[] { "third ask" }, Transcripts.LastPrompts(named, 1));

        var automatic = box.Write("auto.jsonl", """
            {"type":"user","message":{"content":"first ask"}}
            {"type":"ai-title","aiTitle":"Auto title"}
            """);
        summary = Transcripts.Summarize(automatic);
        Assert.Equal("Auto title", summary.Name);
        Assert.Equal("first ask", summary.About);
        Assert.Empty(summary.Recent);
    }

    [Fact]
    public void TurnFinishedFromTranscriptTail()
    {
        const string prompt = """{"type":"user","message":{"content":"go"}}""";
        const string tool = """{"type":"assistant","message":{"stop_reason":"tool_use"}}""";
        const string result = """{"type":"user","message":{"content":[{"type":"tool_result"}]}}""";
        const string reply = """{"type":"assistant","message":{"stop_reason":"end_turn","content":[{"type":"text","text":"Done."}]}}""";
        const string stop = """{"type":"system","subtype":"stop_hook_summary"}""";
        const string noise = """{"type":"attachment","attachment":{"type":"hook_success"}}""";
        bool Finished(params string[] lines) => Transcripts.TurnFinished(box.Write("turn.jsonl", string.Join('\n', lines) + "\n"));
        Assert.True(Finished(prompt, tool, result, reply, noise, stop));
        Assert.True(Finished(prompt, reply));
        Assert.False(Finished(prompt, tool, result, noise));
        Assert.False(Finished(prompt, tool));
        Assert.False(Finished(reply, prompt));
        Assert.True(Finished(prompt, tool, result, """{"type":"user","message":{"content":[{"type":"text","text":"[Request interrupted by user for tool use]"}]}}""",
            """{"type":"system","subtype":"turn_duration"}"""));
        Assert.True(Finished(prompt, result, """{"type":"assistant","message":{"stop_reason":"stop_sequence","content":[{"type":"text","text":"No response requested."}]}}"""));
        Assert.False(Finished(prompt, """{"type":"assistant","isApiErrorMessage":true,"message":{"content":[{"type":"text","text":"API Error"}]}}"""));
        Assert.True(Finished(prompt, reply, """{"type":"user","message":{"content":"/compact keep it short"}}""",
            """{"type":"user","isCompactSummary":true,"message":{"content":"This session is being continued"}}"""));
        Assert.True(Finished(prompt, reply, """{"type":"user","message":{"content":"<local-command-stdout>ok</local-command-stdout>"}}""",
            """{"type":"user","isMeta":true,"message":{"content":"skill text"}}"""));
        Assert.True(Finished(prompt, reply, """{"type":"user","isSidechain":true,"message":{"content":[{"type":"tool_result"}]}}"""));
        Assert.True(Finished(noise));
        Assert.True(Transcripts.TurnFinished(null));
        Assert.True(Finished("{\"type\":\"user\",\"message\":{\"conte", reply));
    }

    [Fact]
    public void TranscriptCanBeReadWhileTheWriterHasItOpen()
    {
        var path = box.Write("stream.jsonl", "{\"customTitle\":\"Complete\"}\n");
        using var writer = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        writer.Write(Encoding.UTF8.GetBytes("""
            {"type":"assistant","message":{"stop_reason":"end_turn"}}
            {"type":"user","customTitle":"Partial"
            """));
        writer.Flush();

        Assert.True(Transcripts.TurnFinished(path));
        Assert.Equal("Complete", Transcripts.Title(path));

        writer.Write("}\n"u8);
        writer.Flush();
        Assert.False(Transcripts.TurnFinished(path));
        Assert.Equal("Partial", Transcripts.Title(path));
    }

    [Fact]
    public void AnAmbiguousSessionPrefixMatchesNothing()
    {
        const string first = "3f2a9c10-0000-4000-8000-000000000001";
        box.Write($"projects/-sample-a/{first}.jsonl", "");
        Assert.Equal(first, Transcripts.IdPrefix("3f2a", box.Projects));
        Assert.Null(Transcripts.IdPrefix("3f2", box.Projects));
        Assert.Null(Transcripts.IdPrefix("3f2a9", Path.Combine(box.Projects, "none")));
        box.Write("projects/-sample-b/3f2a0000-0000-4000-8000-000000000002.jsonl", "");
        Assert.Null(Transcripts.IdPrefix("3f2a", box.Projects));
    }

    [Fact]
    public void T07_TurnFinishedTableAddedRows()
    {
        const string prompt = """{"type":"user","message":{"content":"fix the tests"}}""";
        const string tool = """{"type":"assistant","message":{"stop_reason":"tool_use"}}""";
        const string result = """{"type":"user","message":{"content":[{"type":"tool_result"}]}}""";
        const string reply = """{"type":"assistant","message":{"stop_reason":"end_turn"}}""";
        bool Finished(params string[] lines) => Transcripts.TurnFinished(box.Write("qa.jsonl", string.Join('\n', lines)));
        Assert.True(Finished(prompt, tool, result, """{"type":"user","message":{"content":"[Request interrupted by user]"}}"""));
        Assert.True(Finished(prompt, tool, """{"type":"user","message":{"content":[{"type":"text","text":"[Request interrupted by user for tool use]"}]}}"""));
        Assert.True(Finished(prompt, reply, "{\"type\":\"user\",\"message\":{\"content\":\"{\\\"type\\\":\\\"us"));
        Assert.True(Finished());
        Assert.True(Finished(prompt, reply, """{"type":"user","message":{"content":"<system-reminder>x</system-reminder>"}}"""));
        Assert.True(Finished(prompt, reply, """{"type":"user","message":{"content":"/clear"}}"""));
        Assert.False(Finished(prompt, tool, result));
        Assert.False(Finished(prompt, tool, result, """{"type":"user","message":{"content":"<x>y</x>"}}"""));
    }

    [Fact(Skip = "knownBug T-08: Swift assumes the turn finished when the last 512 KB contain no deciding record.")]
    public void T08_ALongTailOfUndecidingRecordsIsNotFinished()
    {
        const string cutoff = "{\"type\":\"assistant\",\"message\":{\"stop_reason\":\"tool_use\"}}\n";
        const string noise = "{\"type\":\"attachment\",\"attachment\":{\"type\":\"hook_success\"}}\n";
        Assert.False(Transcripts.TurnFinished(box.Write("short.jsonl", cutoff)));
        Assert.False(Transcripts.TurnFinished(box.Write("long.jsonl", cutoff + string.Concat(Enumerable.Repeat(noise, 600_000 / noise.Length + 1)))));
    }

    [Fact]
    public void PickerNumbersCarryOverAcrossPages()
    {
        var inputs = new Queue<string>(new[] { "m", "12" });
        var shown = new StringBuilder();
        Assert.Equal(11, Picker.Choose(25, index => $"row {index + 1}", () => inputs.Dequeue(), value => shown.Append(value)));
        Assert.Contains(" 1. row 1\n", shown.ToString(), StringComparison.Ordinal);
        Assert.Contains("20. row 20\n", shown.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("row 21", shown.ToString(), StringComparison.Ordinal);
        Assert.Null(Picker.Choose(25, _ => "row", () => "", _ => { }));
        Assert.Null(Picker.Choose(25, _ => "row", () => "30", _ => { }));
        Assert.Null(Picker.Choose(25, _ => "row", () => "11", _ => { }));
    }

    /// <summary>What Claude Code 2.1.358 writes when a Stop hook of the user sends it on, and when the last of them is through.</summary>
    [Fact]
    public void AStopHookThatBlocksKeepsTheTurnOpen()
    {
        const string prompt = """{"type":"user","message":{"content":"go"}}""";
        const string reply = """{"type":"assistant","version":"2.1.358","timestamp":"2026-12-27T22:11:18.000Z","message":{"stop_reason":"end_turn","content":[{"type":"text","text":"Done."}]}}""";
        const string feedback = """{"type":"user","isMeta":true,"message":{"role":"user","content":"Stop hook feedback:\n[check]: go on"}}""";
        const string summary = """{"type":"system","subtype":"stop_hook_summary","hookErrors":["[check]: go on"],"preventedContinuation":false}""";
        const string quiet = """{"type":"system","subtype":"stop_hook_summary","hookErrors":[],"preventedContinuation":false}""";
        const string duration = """{"type":"system","subtype":"turn_duration","durationMs":493}""";
        string File(params string[] lines) => box.Write("hooks.jsonl", string.Join('\n', lines) + "\n");

        Assert.False(Transcripts.TurnFinished(File(prompt, reply, feedback)));
        Assert.False(Transcripts.TurnFinished(File(prompt, reply, feedback, summary)));
        Assert.True(Transcripts.TurnFinished(File(prompt, reply, feedback, summary, reply)));
        Assert.True(Transcripts.TurnFinished(File(prompt, reply, feedback, summary, reply, quiet, duration)));
        Assert.True(Transcripts.TurnFinished(File(prompt, reply, quiet)));

        Assert.Equal((1798409478, true), Transcripts.StopHooksSince(File(prompt, reply)));
        Assert.Null(Transcripts.StopHooksSince(File(prompt, reply, quiet)));
        Assert.Null(Transcripts.StopHooksSince(File(prompt, reply, duration)));
        Assert.Equal((1798409478, true), Transcripts.StopHooksSince(File(prompt, reply, feedback, summary, reply)));
        Assert.Null(Transcripts.StopHooksSince(File(prompt)));
        Assert.Null(Transcripts.StopHooksSince(null));
        // One that does not name its version may not write a summary at all.
        Assert.Equal((1798409478, false), Transcripts.StopHooksSince(File(prompt, reply.Replace("\"version\":\"2.1.358\",", ""))));
    }

    /// <summary>C-04: a dead session's entry, whose process id belongs to another program by now.</summary>
    [Fact]
    public void AnEntryOlderThanItsProcessIsNotLive()
    {
        var env = new HopperEnvironment(box.Root, Path.Combine(box.Root, "state"), "/opt/x/sessionhopper");
        var dir = Path.Combine(box.Root, "profile");
        var config = new HopperConfig { Profiles = [new Profile("a", dir, true)] };
        var me = Environment.ProcessId;
        var started = SessionHopper.Platform.Os.Processes.StartedAt(me)!.Value;
        Assert.InRange(started, FileIO.Now() - 3600, FileIO.Now());
        HashSet<string> Live(double at)
        {
            FileIO.Write(FormattableString.Invariant($$"""{"pid":{{me}},"sessionId":"s","startedAt":{{at * 1000:0}}}"""), Path.Combine(dir, "sessions", $"{me}.json"));
            return Transcripts.LiveIDs(config, env.Paths);
        }
        Assert.Contains("s", Live(started + 1));
        Assert.Contains("s", Live(started - 2));
        Assert.DoesNotContain("s", Live(started - 60));
    }

    [Fact]
    public void LiveIDsUsesThePidWithoutComparingClaudeProcStart()
    {
        var env = box.Env();
        var profile = new Profile("studio", Path.Combine(box.Home, "profile"), exportConfigDir: true);
        var config = new HopperConfig { Profiles = [profile] };
        box.Write($"home/profile/sessions/{Environment.ProcessId}.json",
            FormattableString.Invariant($$"""{"pid":{{Environment.ProcessId}},"procStart":"clock:own-format","sessionId":"live-id"}"""));
        box.Write("home/profile/sessions/0.json", """{"pid":0,"sessionId":"dead-id"}""");
        box.Write("home/profile/sessions/bad.json", "{");
        var ids = Transcripts.LiveIDs(config, env.Paths);
        Assert.Contains("live-id", ids);
        Assert.DoesNotContain("dead-id", ids);
    }

    /// <summary>A pasted screenshot is in the first message, which is one line.</summary>
    [Fact]
    public void AConversationThatStartsWithALargePictureIsFound()
    {
        var picture = new string('A', 3 * 1024 * 1024);
        var path = box.Write($"projects/{Transcripts.DirName(Launch)}/{Id}.jsonl",
            new JsonObject
            {
                ["type"] = "user", ["cwd"] = Launch,
                ["message"] = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "image", ["data"] = picture }, new JsonObject { ["type"] = "text", ["text"] = "what is this" }) },
            }.ToJsonString() + "\n"
            + """{"type":"assistant","message":{"content":[]}}""" + "\n");
        Assert.Equal("what is this", Assert.Single(Transcripts.List(Launch, box.Projects, new HashSet<string>(), 10)).FirstPrompt);
        Assert.Equal(Launch, Transcripts.Cwd(path));
        Assert.Equal(Launch, Transcripts.ResumeFolder(Id, box.Projects, box.Root));
    }

    /// <summary>A drive that is locked or not there. The conversation is in another profile.</summary>
    [Fact]
    public void AProfileThatCannotBeListedHidesNoOther()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "rights are taken away with chmod");
        var env = box.Env();
        string locked = Path.Combine(box.Home, "locked"), good = Path.Combine(box.Home, "good");
        box.Write($"home/good/sessions/{Environment.ProcessId}.json", FormattableString.Invariant($$"""{"pid":{{Environment.ProcessId}},"sessionId":"live-id"}"""));
        var sessions = Directory.CreateDirectory(Path.Combine(locked, "sessions")).FullName;
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(sessions, UnixFileMode.None);
        try { Assert.Contains("live-id", Transcripts.LiveIDs(new() { Profiles = [new("locked", locked, true), new("good", good, true)] }, env.Paths)); }
        finally { if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(sessions, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    /// <summary>Claude Code names the folder after the real one.</summary>
    [Fact]
    public void AFolderReachedThroughALinkIsListed()
    {
        var link = Path.Combine(box.Root, "link");
        SessionHopper.Platform.Os.Files.LinkFolder(link, Launch);
        Transcript(SessionHopper.Platform.Os.Files.Resolve(Launch), Launch);
        Assert.Equal(Id, Assert.Single(Transcripts.List(link, box.Projects, new HashSet<string>(), 10)).Id);
    }

    [Fact]
    public void IG27_PromptOriginTable()
    {
        var path = box.Write("origins.jsonl", """
            {"type":"user","promptId":"typed","origin":{"kind":"human"},"promptSource":"typed","message":{"content":"x"}}
            {"type":"user","promptId":"queued","origin":{"kind":"human"},"promptSource":"queued","message":{"content":"x"}}
            {"type":"user","promptId":"peer","origin":{"kind":"peer"},"promptSource":"system","isMeta":true,"message":{"content":"x"}}
            {"type":"user","promptId":"task","origin":{"kind":"task-notification","producer":"session-task"},"promptSource":"system","message":{"content":"x"}}
            {"type":"user","promptId":"cron","promptSource":"system","isMeta":true,"message":{"content":"x"}}
            {"type":"user","promptId":"bare","message":{"content":"x"}}
            {"type":"user","promptId":"weird","origin":{"kind":"future"},"message":{"content":"x"}}
            {"type":"user","promptId":"cron","message":{"content":[{"type":"tool_result","content":"ok"}]}}
            {"type":"user","promptId":"onlytool","message":{"content":[{"type":"tool_result","content":"ok"}]}}
            {"type":"user","promptId":"loopcmd","origin":{"kind":"human"},"message":{"content":"/loop 1m x"}}
            {"type":"user","promptId":"loopcmd","isMeta":true,"message":{"content":[{"type":"text","text":"x"}]}}
            {"type":"assistant","promptId":"typed","message":{}}
            not json
            """);
        var expected = new Dictionary<string, Transcripts.PromptOrigin>
        {
            ["typed"] = Transcripts.PromptOrigin.Human, ["queued"] = Transcripts.PromptOrigin.Human,
            ["peer"] = Transcripts.PromptOrigin.Peer, ["task"] = Transcripts.PromptOrigin.TaskNotification,
            ["cron"] = Transcripts.PromptOrigin.System, ["bare"] = Transcripts.PromptOrigin.Human,
            ["weird"] = Transcripts.PromptOrigin.Other, ["loopcmd"] = Transcripts.PromptOrigin.Human,
        };
        foreach (var (id, origin) in expected) Assert.Equal(origin, Transcripts.GetPromptOrigin(path, id));
        Assert.Null(Transcripts.GetPromptOrigin(path, "onlytool"));
        Assert.Null(Transcripts.GetPromptOrigin(path, "missing"));
        Assert.Null(Transcripts.GetPromptOrigin(null, "typed"));
    }

    private string Transcript(string launchedIn, params string[] recorded) =>
        box.Write($"projects/{Transcripts.DirName(launchedIn)}/{Id}.jsonl", string.Concat(recorded.Select(cwd => new JsonObject
        {
            ["type"] = "user", ["cwd"] = cwd, ["message"] = new JsonObject { ["content"] = "x" },
        }.ToJsonString() + "\n")));

    public void Dispose() => box.Dispose();
}
