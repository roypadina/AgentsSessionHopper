using System.Text.Json.Nodes;

namespace SessionHopper.Tests;

/// <summary>
/// The tests about <c>LaunchPlan</c> in <c>SetupTests</c>, <c>ResumePromptTests</c>, <c>SwitchQAUnitTests</c> and <c>GuardTests</c>, the shared
/// vectors, and the Windows form of the settings, which the vectors do not have. The form is a parameter, so both are tested on both systems.
/// Not here: the end of <c>test_R07_promptComposition</c> about <c>HookHandler.describe</c>, which belongs to the hook tests.
/// </summary>
public sealed class LaunchPlanTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("ash-launch-plan-").FullName;
    public void Dispose() => TestFolders.Remove(root);

    private HopperEnvironment Env(string self = "/opt/x/sessionhopper") => new(Path.Combine(root, "home"), Path.Combine(root, "state"), self);
    private static JsonObject Json(string text) => FileIO.JsonObject(text)!;
    private static string Unix(string self, JsonObject? status = null, JsonObject? caller = null, bool waiter = false) => LaunchPlan.SettingsJSON(self, status, caller, waiter, windows: false);
    private static string Windows(string self, JsonObject? status = null, JsonObject? caller = null, bool waiter = false) => LaunchPlan.SettingsJSON(self, status, caller, waiter, windows: true);

    /// <summary>The commands of one event, over all its groups.</summary>
    private static List<JsonObject> Commands(JsonObject settings, string ev) =>
        [.. FileIO.Arr(FileIO.Obj(settings, "hooks"), ev)!.SelectMany(g => FileIO.Arr(g as JsonObject, "hooks") ?? []).Select(h => h!.AsObject())];

    [Fact]
    public void RelaunchDropsTrailingPrompt()
    {
        Assert.Equal([], LaunchPlan.RelaunchArgs(["fix the tests"]));
        Assert.Equal(["--model", "opus"], LaunchPlan.RelaunchArgs(["--model", "opus"]));
        Assert.Equal(["--model", "opus"], LaunchPlan.RelaunchArgs(["--model", "opus", "fix it"]));
        Assert.Equal(["--verbose"], LaunchPlan.RelaunchArgs(["--verbose"]));
        Assert.Equal([], LaunchPlan.RelaunchArgs([]));
    }

    [Fact]
    public void R13_relaunchArgsTable()
    {
        Assert.Equal([], LaunchPlan.RelaunchArgs(["fix the tests"]));
        Assert.Equal(["--model", "opus"], LaunchPlan.RelaunchArgs(["--model", "opus"]));
        Assert.Equal(["--model", "opus"], LaunchPlan.RelaunchArgs(["--model", "opus", "fix"]));
        // Swift keeps the word: there a flag without a value looks like one with it (windows/PORTING.md).
        Assert.Equal(["--verbose"], LaunchPlan.RelaunchArgs(["--verbose", "word"]));
    }

    /// <summary>The task is given once, wherever it stands. A value stays with its flag, and no flag is dropped.</summary>
    [Theory]
    [InlineData("fix the tests|--model|opus", "--model|opus")]
    [InlineData("fix|--dangerously-skip-permissions", "--dangerously-skip-permissions")]
    [InlineData("--dangerously-skip-permissions|fix|--model|opus", "--dangerously-skip-permissions|--model|opus")]
    [InlineData("--model=opus|fix", "--model=opus")]
    [InlineData("--append-system-prompt|be brief", "--append-system-prompt|be brief")]
    [InlineData("--append-system-prompt|- be brief|fix it", "--append-system-prompt|- be brief")]
    [InlineData("--add-dir|a|b c|--verbose|fix", "--add-dir|a|b c|--verbose")]
    [InlineData("--allowedTools|Bash(npm test)|Read|--model|opus|fix", "--allowedTools|Bash(npm test)|Read|--model|opus")]
    [InlineData("--new-flag|word|fix", "--new-flag|word")]
    [InlineData("--verbose|--|--model is a word here", "--verbose")]
    [InlineData("-w|feature|fix", "-w|feature")]
    [InlineData("--managed-settings|{\"a\": 1}|--model|opus|fix", "--managed-settings|{\"a\": 1}|--model|opus")]
    [InlineData("--prompt-suggestions|off", "--prompt-suggestions|off")]
    public void RelaunchDropsThePromptAnywhere(string args, string kept) => Assert.Equal(kept.Split('|'), LaunchPlan.RelaunchArgs(args.Split('|')));

    [Fact]
    public void SettingsJSON()
    {
        var s = Json(Unix("/a b/sessionhopper", new() { ["command"] = "x", ["refreshInterval"] = 5 }));
        Assert.Equal(LaunchPlan.HookEvents.Order(StringComparer.Ordinal), FileIO.Obj(s, "hooks")!.Select(h => h.Key));
        Assert.Equal("'/a b/sessionhopper' hook", FileIO.Str(Commands(s, "Stop")[0], "command"));
        var status = FileIO.Obj(s, "statusLine");
        Assert.Equal("'/a b/sessionhopper' statusline", FileIO.Str(status, "command"));
        Assert.Equal(5, FileIO.Num(status, "refreshInterval"));
    }

    [Fact]
    public void IG26_settingsJSONAddsTheWaiterOnlyWhenAsked()
    {
        var plain = Unix("/opt/x/sh");
        Assert.DoesNotContain("asyncRewake", plain);
        var with = Json(Unix("/opt/x/sh", waiter: true));
        foreach (var ev in LaunchPlan.HookEvents)
        {
            var commands = Commands(with, ev);
            var waiters = commands.Where(c => FileIO.Bool(c, "asyncRewake") == true).ToList();
            Assert.Equal(ev is "Stop" or "SessionStart" ? 1 : 0, waiters.Count);
            foreach (var w in waiters)
            {
                Assert.Equal("'/opt/x/sh' hook --guard-wait", FileIO.Str(w, "command"));
                Assert.Equal(86400, FileIO.Num(w, "timeout"));
            }
            Assert.Contains(commands, c => FileIO.Str(c, "command") == "'/opt/x/sh' hook");
        }
    }

    [Fact(SkipExceptions = [typeof(NotImplementedException)])]
    public void ChildEnvironment()
    {
        var e = LaunchPlan.ChildEnvironment(new Dictionary<string, string> { ["CLAUDECODE"] = "1", ["CLAUDE_CODE_SESSION_ID"] = "old", ["PATH"] = "/bin" },
            new Profile("w", "/p/w", true), "sid", Env(), null, windows: false);
        Assert.False(e.ContainsKey("CLAUDECODE"));
        Assert.False(e.ContainsKey("CLAUDE_CODE_SESSION_ID"));
        Assert.Equal("/bin", e["PATH"]);
        Assert.Equal("/p/w", e["CLAUDE_CONFIG_DIR"]);
        Assert.Equal("sid", e["SESSIONHOPPER_SESSION_ID"]);
        Assert.Equal("w", e["SESSIONHOPPER_PROFILE"]);
        Assert.False(e.ContainsKey("SESSIONHOPPER_USER_STATUSLINE"));
    }

    [Fact]
    public void ContinuePromptListsJobs()
    {
        Assert.Contains("- shell b1 - tail -f build.log", LaunchPlan.ContinuePrompt(["shell b1 - tail -f build.log"], limitStop: false));
        Assert.Contains("usage limit", LaunchPlan.ContinuePrompt([], limitStop: true));
    }

    [Fact]
    public void DefaultPromptKeepsItsText()
    {
        var p = LaunchPlan.ContinuePrompt(["shell b1 - tail -f build.log"], limitStop: false);
        Assert.StartsWith("[sessionhopper] This conversation was moved", p);
        Assert.Contains("\n\nBackground jobs that were still running:\n- shell b1 - tail -f build.log\n\nDo this, in order:\n1. Re-read", p);
        Assert.DoesNotContain("{", p);
        Assert.DoesNotContain("Scheduled tasks", p);
        Assert.DoesNotContain("\r", p);
    }

    [Fact]
    public void CronsAndOwnTemplate()
    {
        var p = LaunchPlan.ContinuePrompt([], limitStop: true, crons: ["7 10 * * * (recurring) - check the branch"]);
        Assert.Contains("usage limit", p);
        Assert.Contains("Run CronList first and re-create only what is missing:\n- 7 10 * * * (recurring) - check the branch", p);
        var own = LaunchPlan.ContinuePrompt(["j"], limitStop: false, from: "work", to: "home", template: "Moved {from} -> {to}. {reason}{jobs}{crons} Go on.");
        Assert.StartsWith("[sessionhopper] Moved work -> home. This conversation was moved", own);
        Assert.EndsWith("- j Go on.", own);
        Assert.Equal(LaunchPlan.ContinuePrompt([], limitStop: false), LaunchPlan.ContinuePrompt([], limitStop: false, template: "  \n"));
    }

    [Fact]
    public void R07_promptComposition()
    {
        string[] jobs = ["shell b1 - tail -f build.log"], crons = ["*/5 * * * * (recurring) - ping"];
        const string login = "login expired", limit = "stopped on a usage limit", cut = "restarted Claude Code in the middle";
        foreach (var loginFailed in new[] { false, true })
            foreach (var limitStop in new[] { false, true })
                foreach (var j in new[] { [], jobs })
                    foreach (var c in new[] { [], crons })
                    {
                        var p = LaunchPlan.ContinuePrompt(j, limitStop, c, loginFailed);
                        Assert.StartsWith("[sessionhopper] ", p);
                        var want = loginFailed ? login : limitStop ? limit : cut;
                        foreach (var needle in new[] { login, limit, cut }) Assert.Equal(needle == want, p.Contains(needle));
                        Assert.Equal(j.Length > 0, p.Contains($"Background jobs that were still running:\n- {jobs[0]}"));
                        Assert.Equal(c.Length > 0, p.Contains("Scheduled tasks before the move"));
                        if (j.Length > 0 && c.Length > 0) Assert.True(p.IndexOf("Background jobs", StringComparison.Ordinal) < p.IndexOf("Scheduled tasks", StringComparison.Ordinal));
                        Assert.DoesNotContain("{", p);
                    }
        var own = LaunchPlan.ContinuePrompt(jobs, limitStop: true, crons, from: "a", to: "b", template: "R={reason}|J={jobs}|C={crons}|{from}>{to}");
        Assert.StartsWith("[sessionhopper] R=", own);
        foreach (var token in new[] { "{reason}", "{jobs}", "{crons}", "{from}", "{to}" }) Assert.DoesNotContain(token, own);
        Assert.Contains("|a>b", own);
        Assert.True(own.Contains(jobs[0]) && own.Contains(crons[0]) && own.Contains(limit));
        Assert.Contains("Re-read the end of the conversation", LaunchPlan.ContinuePrompt([], limitStop: false, template: "  \n"));
    }

    // MARK: the shared vectors

    private static IEnumerable<JsonObject> Vectors(string group) =>
        Json(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "vectors", "launch_plan.json")))[group]!.AsArray().Select(e => e!.AsObject());

    private static List<string> Strings(JsonObject entry, string key) => [.. entry[key]!.AsArray().Select(s => (string)s!)];

    private static void Same(JsonObject entry, JsonNode? want, JsonNode? got) =>
        Assert.True(JsonNode.DeepEquals(want, got), $"{entry["name"]}\nwant {want?.ToJsonString()}\ngot  {got?.ToJsonString()}");

    [Fact]
    public void Vectors_settings()
    {
        foreach (var e in Vectors("settings"))
            if (e.ContainsKey("self_path"))
                Same(e, e["out"], Json(Unix((string)e["self_path"]!, FileIO.Obj(e, "user_status_line"), FileIO.Obj(e, "caller"), (bool)e["guard_waiter"]!)));
    }

    [Fact]
    public void Vectors_saves_nothing()
    {
        foreach (var e in Vectors("saves_nothing"))
            Assert.True(FileIO.Bool(e, "out") == LaunchPlan.SavesNothing(Strings(e, "args")), FileIO.Str(e, "name"));
    }

    [Fact]
    public void Vectors_relaunch_args()
    {
        foreach (var e in Vectors("relaunch_args"))
            Assert.Equal(Strings(e, "out"), LaunchPlan.RelaunchArgs(Strings(e, "args")));
    }

    [Fact]
    public void Vectors_continue_prompt()
    {
        foreach (var e in Vectors("continue_prompt"))
        {
            bool Is(string key) => (bool)e[key]!;
            Assert.Equal((string)e["out"]!, LaunchPlan.ContinuePrompt(Strings(e, "jobs"), Is("limit_stop"), Strings(e, "crons"), Is("login_failed"), (string)e["from"]!, (string)e["to"]!,
                (string?)e["template"], Is("jobs_stale"), Is("wind_down"), Is("schedules_only")));
        }
    }

    [Fact(SkipExceptions = [typeof(NotImplementedException)])]
    public void Vectors_extract_settings()
    {
        // The paths are in JSON texts and in arguments, so a Windows one is written with forward slashes.
        var at = root.Replace('\\', '/');
        foreach (var e in Vectors("extract_settings"))
        {
            foreach (var (name, text) in e["files"]!.AsObject()) File.WriteAllText(name.Replace("@ROOT@", at), (string)text!);
            var (args, settings) = LaunchPlan.ExtractSettings([.. Strings(e, "args").Select(a => a.Replace("@ROOT@", at))]);
            Assert.Equal(Strings(e, "out_args"), args.Select(a => a.Replace(at, "@ROOT@")));
            Same(e, e["out_settings"], settings);
        }
    }

    [Fact(SkipExceptions = [typeof(NotImplementedException)])]
    public void Vectors_child_environment()
    {
        // Key files that only their owner can read: `vectors/README.md`, "What does not hold on Windows".
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the vector has Unix file modes");
        foreach (var e in Vectors("child_environment"))
        {
            JsonObject At(string key) => Json(e[key]!.ToJsonString().Replace("@ROOT@", root));
            foreach (var (name, text) in At("key_files"))
            {
                File.WriteAllText(name, (string)text!);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(name, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            var env = Env((string)e["self_path"]!);
            Directory.CreateDirectory(env.Paths.Root);
            File.WriteAllText(env.Paths.Config, At("config").ToJsonString());
            var profile = HopperConfig.Load(env.Paths).Profiles.Single(p => p.Name == (string)e["profile"]!);
            var got = LaunchPlan.ChildEnvironment(At("base").ToDictionary(v => v.Key, v => (string)v.Value!), profile, (string)e["session"]!, env, (string?)e["user_status_line"], windows: false);
            Same(e, At("out"), new JsonObject(got.Select(v => KeyValuePair.Create(v.Key, (JsonNode?)v.Value))));
        }
    }

    // MARK: the Windows form, one case per branch of the vectors

    private const string Self = @"C:\Program Files\it's\sessionhopper.exe";
    private const string SelfInJson = """C:\\Program Files\\it's\\sessionhopper.exe""";
    private const string Hook = $$"""{"hooks":[{"args":["hook"],"command":"{{SelfInJson}}","timeout":10,"type":"command"}]}""";
    private const string EndHook = $$"""{"hooks":[{"args":["hook"],"command":"{{SelfInJson}}","timeout":3,"type":"command"}]}""";
    private const string Waiter = $$"""{"hooks":[{"args":["hook","--guard-wait"],"asyncRewake":true,"command":"{{SelfInJson}}","timeout":86400,"type":"command"}]}""";

    [Fact]
    public void Windows_plain_also_with_a_space_and_a_quote_in_the_path() => Assert.Equal(
        $$$"""{"hooks":{"PostToolUse":[{{{Hook}}}],"SessionEnd":[{{{EndHook}}}],"SessionStart":[{{{Hook}}}],"Stop":[{{{Hook}}}],"StopFailure":[{{{Hook}}}],"SubagentStop":[{{{Hook}}}],"UserPromptSubmit":[{{{Hook}}}]},"statusLine":{"command":"sessionhopper statusline","type":"command"}}""",
        Windows(Self));

    [Fact]
    public void Windows_with_the_guards_waiter() => Assert.Equal(
        $$$"""{"hooks":{"PostToolUse":[{{{Hook}}}],"SessionEnd":[{{{EndHook}}}],"SessionStart":[{{{Hook}}},{{{Waiter}}}],"Stop":[{{{Hook}}},{{{Waiter}}}],"StopFailure":[{{{Hook}}}],"SubagentStop":[{{{Hook}}}],"UserPromptSubmit":[{{{Hook}}}]},"statusLine":{"command":"sessionhopper statusline","type":"command"}}""",
        Windows(Self, waiter: true));

    [Fact]
    public void Windows_the_users_status_line_passes_on_three_keys() => Assert.Equal(
        """{"command":"sessionhopper statusline","hideVimModeIndicator":true,"padding":2,"refreshInterval":5,"type":"command"}""",
        FileIO.Obj(Json(Windows(Self, Json("""{"type":"command","command":"mine","padding":2,"refreshInterval":5,"hideVimModeIndicator":true,"colour":"red"}"""))), "statusLine")!.ToJsonString());

    [Fact]
    public void Windows_the_callers_settings_and_hooks_stay()
    {
        var caller = Json("""{"model":"opus","statusLine":{"command":"theirs"},"hooks":{"Stop":[{"hooks":[{"type":"command","command":"x"}]}],"PreToolUse":[{"matcher":"Bash"}]}}""");
        var before = caller.ToJsonString();
        var s = Json(Windows(Self, caller: caller, waiter: true));
        Assert.Equal("opus", FileIO.Str(s, "model"));
        Assert.Equal("sessionhopper statusline", FileIO.Str(FileIO.Obj(s, "statusLine"), "command"));
        Assert.Equal(["x", Self, Self], Commands(s, "Stop").Select(c => FileIO.Str(c, "command")));
        Assert.Equal("""[{"matcher":"Bash"}]""", FileIO.Arr(FileIO.Obj(s, "hooks"), "PreToolUse")!.ToJsonString());
        Assert.Equal(before, caller.ToJsonString());
    }

    [Theory]
    [InlineData("""{"hooks":"none"}""")]
    [InlineData("""{"hooks":{"Stop":"none"}}""")]
    public void Windows_hooks_of_a_wrong_type_give_way(string caller) => Assert.Equal(Windows(Self), Windows(Self, caller: Json(caller)));

    [Fact(SkipExceptions = [typeof(NotImplementedException)])]
    public void Windows_child_environment_finds_our_program_first()
    {
        var self = Path.Combine(root, "app", "sessionhopper.exe");
        var folder = Path.GetDirectoryName(self);
        Dictionary<string, string> Child(string name, string? path) => LaunchPlan.ChildEnvironment(
            new Dictionary<string, string>(path == null ? [] : [KeyValuePair.Create(name, path)]) { ["ClaudeCode"] = "1" }, new Profile("w", "/p/w", true), "sid", Env(self), "mine", windows: true);
        // Windows writes the name "Path". A second variable beside it would hide one of the two.
        var e = Child("Path", @"C:\Windows;C:\x");
        Assert.Equal($@"{folder};C:\Windows;C:\x", e["PATH"]);
        Assert.Single(e.Keys, k => k.Equals("PATH", StringComparison.OrdinalIgnoreCase));
        Assert.False(e.ContainsKey("CLAUDECODE"));
        Assert.Equal(self, e["SESSIONHOPPER_BIN"]);
        Assert.Equal("mine", e["SESSIONHOPPER_USER_STATUSLINE"]);
        Assert.Equal(folder, Child("Path", null)["PATH"]);
        // A session inside a session: not a second time.
        Assert.Equal($@"{folder};C:\x", Child("PATH", $@"{folder};C:\x")["PATH"]);
    }
}
