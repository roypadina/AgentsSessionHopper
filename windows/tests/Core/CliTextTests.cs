using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using SessionHopper.Platform;

namespace SessionHopper.Tests;

public sealed class CliTextTests : IDisposable
{
    private readonly string root = Os.Files.Resolve(Directory.CreateTempSubdirectory("ash-cli-").FullName);

    private const string NeedsMac = "These CLI text tests use the Mac parity backend and a shell-script Claude.";

    public static bool HasMacPlatform => OperatingSystem.IsMacOS();

    private string HomeDir => Path.Combine(root, "home");
    private StatePaths Paths => new(Path.Combine(root, "state"));
    private string Work => Path.Combine(root, "work");
    private string FakeClaude => Path.Combine(root, "fake-claude");

    public CliTextTests()
    {
        Directory.CreateDirectory(HomeDir);
        Directory.CreateDirectory(Paths.Root);
        Directory.CreateDirectory(Work);
        if (!OperatingSystem.IsMacOS()) return;
        File.WriteAllText(FakeClaude, """
            #!/bin/sh
            case "$1 $2" in
              'auth status') exit 0 ;;
              'auth login') printf 'mock auth login\n'; exit 0 ;;
              'setup-token ') exit 13 ;;
              '--version ') printf '2.1.999 (Claude Code)\n'; exit 0 ;;
              'plugin list') printf '[]\n'; exit 0 ;;
              'plugin marketplace'|'plugin install'|'plugin update') exit 0 ;;
            esac
            printf '[%s]\n' "$@"
            printf 'mock stderr\n' >&2
            exit 7

            """);
        File.SetUnixFileMode(FakeClaude, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static string ProgramPath()
    {
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        var configuration = output.Parent!.Name;
        for (var dir = output; dir is not null; dir = dir.Parent)
        {
            var cli = Path.Combine(dir.FullName, "src", "Cli");
            if (File.Exists(Path.Combine(cli, "Cli.csproj")))
                return Path.Combine(cli, "bin", configuration, output.Name, "sessionhopper");
        }
        throw new InvalidOperationException("Build the Windows solution before running the CLI tests.");
    }

    private (int Code, string Stdout, string Stderr) Run(string[] args, string input = "", bool setHome = true, string? claude = null)
    {
        var start = new ProcessStartInfo(ProgramPath())
        {
            WorkingDirectory = Work,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        start.Environment.Clear();
        foreach (var name in new[] { "DOTNET_ROOT", "DOTNET_ROOT_ARM64", "DOTNET_ROOT_X64" })
            if (Environment.GetEnvironmentVariable(name) is { } value) start.Environment[name] = value;
        start.Environment["HOME"] = HomeDir;
        start.Environment["TMPDIR"] = root;
        start.Environment["PATH"] = root;
        start.Environment["SHELL"] = "/bin/zsh";
        start.Environment["NO_COLOR"] = "1";
        start.Environment["DISABLE_UPDATES"] = "1";
        if (setHome) start.Environment["SESSIONHOPPER_HOME"] = HomeDir;
        start.Environment["SESSIONHOPPER_STATE_DIR"] = Paths.Root;
        start.Environment["SESSIONHOPPER_CLAUDE_BIN"] = claude ?? FakeClaude;
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.StandardInput.Write(input);
        process.StandardInput.Close();
        if (!process.WaitForExit(Patience.Span(20)))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"sessionhopper {string.Join(' ', args)}");
        }
        return (process.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
    }

    private void AddProfiles(params string[] names)
    {
        var config = HopperConfig.Load(Paths);
        foreach (var name in names)
        {
            var dir = Path.Combine(HomeDir, ".claude-" + name);
            Directory.CreateDirectory(dir);
            config.Profiles.Add(new Profile(name, dir, exportConfigDir: true));
        }
        config.Save(Paths);
    }

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Theory(Skip = NeedsMac, SkipUnless = nameof(HasMacPlatform))]
    [InlineData("status", 0, "No profiles yet. Run: sessionhopper profiles import", "")]
    [InlineData("profiles", 0, "No profiles configured or found.", "")]
    [InlineData("log -n 0", 0, "No hand-offs yet.", "")]
    [InlineData("log --json", 0, "", "")]
    [InlineData("sessions all --all-dirs", 1, "No resumable sessions in any folder.", "")]
    [InlineData("--resume --all-dirs", 1, "No resumable sessions in any folder.", "")]
    [InlineData("--list 0 --all-dirs", 1, "No resumable sessions in any folder.", "")]
    [InlineData("--account", 1, "", "--account needs a value")]
    [InlineData("--session-id", 1, "", "--session-id needs a value")]
    [InlineData("--hold", 1, "", "--hold needs a value")]
    [InlineData("switch --all", 1, "", "usage: sessionhopper switch <profile> --all")]
    [InlineData("switch --cancel", 1, "", "not inside a sessionhopper session; pass --session <id> (see: sessionhopper status)")]
    [InlineData("switch --cancel --session absent", 1, "", "no live session absent")]
    [InlineData("hold invalid --all", 1, "", "usage: sessionhopper hold on|off [--all] [--session <id>]")]
    [InlineData("hold on", 1, "", "not inside a sessionhopper session; pass --session <id> or --all")]
    [InlineData("guard status --session absent --json", 1, "", "no live session absent")]
    [InlineData("guard status --json", 1, "", "not inside a sessionhopper session; pass --session <id>")]
    [InlineData("refresh --stale absent", 1, "", "no profile named absent")]
    [InlineData("refresh", 0, "", "")]
    [InlineData("profiles import", 0, "Nothing new found.\nNothing inside the profile folders was changed. Check sharing with: sessionhopper doctor", "")]
    [InlineData("profiles add sample --openrouter", 1, "", "add your Claude profiles first (sessionhopper profiles import); the API-key profile goes last")]
    [InlineData("login missing --token", 1, "", "usage: sessionhopper login <profile> [--token]")]
    [InlineData("mcp status", 1, "", "not available on Windows yet")]
    [InlineData("alerts deliver missing", 1, "", "")]
    [InlineData("alerts set absent bad ntfy on", 1, "", "No profile named absent. See: sessionhopper profiles list")]
    [InlineData("run -P missing -- -p", 1, "", "no profiles yet. Run: sessionhopper profiles import")]
    [InlineData("delegate --bogus task", 1, "", "unknown option --bogus. usage: sessionhopper delegate [--model M] [-P a,b] [--here] \"<self-contained task>\" [-- <claude args>]   (or the task on stdin)")]
    [InlineData("delegate a", 1, "", "no other profile to delegate to")]
    [InlineData("plugin install", 1, "", "no such profile")]
    [InlineData("plugins sync", 0, "plugin on/off lists already match", "")]
    [InlineData("plugins status", 0, "base: - (-)\nsharing: none (sessionhopper profiles share-plugins <name...>|--all)\nno problems", "")]
    [InlineData("config guard maybe", 1, "", "usage: sessionhopper config guard on|off")]
    [InlineData("config guard-idle many", 1, "", "guard-idle takes minutes, at least 2")]
    [InlineData("config rules", 0, "no session rules. Add: sessionhopper config rules --file rules.md", "")]
    [InlineData("shell invalid --shell other", 1, "", "unknown shell other: zsh, bash, fish or tcsh")]
    [InlineData("warmup tick", 0, "", "")]
    [InlineData("warmup forget", 0, "Learned start times deleted.", "")]
    [InlineData("warmup default", 1, "", "usage: sessionhopper warmup default <profile>  (clears its own warm-up settings)")]
    [InlineData("warmup cloud list absent", 1, "", "no profile named absent")]
    [InlineData("install-hooks", 1, "", "usage: sessionhopper install-hooks --profile <name>  (one profile, on purpose)")]
    [InlineData("uninstall-hooks --profile absent", 1, "", "unknown profile 'absent'")]
    public void MatchesSwiftTextAndExitCode(string words, int code, string stdout, string error)
    {
        Assert.Equal((code, stdout.Length == 0 ? "" : stdout + "\n", error.Length == 0 ? "" : "[sessionhopper] " + error + "\n"),
            Run(words.Split(' ')));
    }

    [Theory(Skip = NeedsMac, SkipUnless = nameof(HasMacPlatform))]
    [InlineData("config guard-idle 30")]
    [InlineData("profiles import")]
    [InlineData("status")]
    [InlineData("doctor")]
    [InlineData("shim")]
    public void ABrokenConfigIsNamedAndKept(string words)
    {
        const string broken = """{"profiles":[] "autoMove":true}""";
        File.WriteAllText(Paths.Config, broken);
        Directory.CreateDirectory(Path.Combine(HomeDir, ".claude", "projects"));
        var (code, stdout, stderr) = Run(words.Split(' '));
        Assert.Equal(1, code);
        Assert.Contains($"{Paths.Config} cannot be read", stdout + stderr);
        Assert.DoesNotContain("profiles import", stdout + stderr);
        Assert.Equal(broken, File.ReadAllText(Paths.Config));
    }

    /// <summary>The uninstaller stops then, and says why; what it finds without the list is still put back.</summary>
    [Fact(Skip = NeedsMac, SkipUnless = nameof(HasMacPlatform))]
    public void UninstallWithABrokenConfigStillTakesTheHooksOut()
    {
        AddProfiles("work");
        Assert.Equal(0, Run(["install-hooks", "--profile", "work"]).Code);
        File.WriteAllText(Paths.Config, "{ not json");
        var (code, stdout, stderr) = Run(["__uninstall"]);
        Assert.Equal(1, code);
        Assert.Contains($"{Paths.Config} cannot be read", stderr);
        Assert.Contains("StopFailure hook removed", stdout);
    }

    [Fact(Skip = NeedsMac, SkipUnless = nameof(HasMacPlatform))]
    public void AFolderWithASeparatorAtTheEndIsTheSameFolder()
    {
        var dir = Path.Combine(HomeDir, ".claude-work");
        Directory.CreateDirectory(Path.Combine(dir, "projects"));
        Assert.Equal(0, Run(["profiles", "add", "job", "--no-login", "--dir", dir + "/"]).Code);
        Assert.Equal(dir, HopperConfig.Load(Paths).Profiles.Single().Dir);
        Directory.CreateDirectory(Path.Combine(HomeDir, ".claude-new", "projects"));
        Assert.StartsWith("Added: ", Run(["profiles", "import"]).Stdout);
        Assert.Equal(1, HopperConfig.Load(Paths).Profiles.Count(p => p.Dir == dir));
    }

    /// <summary>The name was used before, for another account or an API key. A folder that is imported is most likely that same profile.</summary>
    [Theory(Skip = NeedsMac, SkipUnless = nameof(HasMacPlatform))]
    [InlineData("profiles add work --no-login", false)]
    [InlineData("profiles import", true)]
    public void AClaudeProfileDoesNotGetTheSecretOfAnEarlierOne(string words, bool keeps)
    {
        AddProfiles("other");
        var secrets = Path.Combine(Paths.Root, "secrets");
        Os.Files.StoreSecret(secrets, "work", "fake-old-token");
        Os.Files.StoreSecret(secrets, "other", "fake-own-token");
        if (keeps) Directory.CreateDirectory(Path.Combine(HomeDir, ".claude-work", "projects"));
        var (code, stdout, _) = Run(words.Split(' '));
        Assert.Equal(0, code);
        Assert.Equal(!keeps, stdout.Contains("Removed the key or token that was still stored for work, from an earlier profile of that name.\n"));
        Assert.DoesNotContain("fake", stdout);
        Assert.Equal(keeps ? "fake-old-token" : null, Os.Files.ReadSecret(secrets, "work"));
        Assert.Equal("fake-own-token", Os.Files.ReadSecret(secrets, "other"));
    }

    [Fact(Skip = NeedsMac, SkipUnless = nameof(HasMacPlatform))]
    public void ANewProfileGetsNoHooksOfAnother()
    {
        var dir = Path.Combine(HomeDir, ".claude");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "settings.json"), """{"model":"opus","statusLine":{"type":"command","command":"my-line"}}""");
        new HopperConfig { Profiles = [new("default", dir, false)] }.Save(Paths);
        Assert.Equal(0, Run(["install-hooks", "--profile", "default"]).Code);
        Assert.Equal(0, Run(["profiles", "add", "extra", "--no-login"]).Code);
        var copy = FileIO.JsonObject(FileIO.Read(Path.Combine(HomeDir, ".claude-extra", "settings.json")))!;
        Assert.Equal("""{"model":"opus","statusLine":{"command":"my-line","type":"command"}}""", FileIO.Sorted(copy));
        Assert.True(HookInstaller.IsInstalled(new("default", dir, false)));
    }

    /// <summary>A title, a prompt or a folder may hold what a terminal obeys: clear the screen, write the clipboard.</summary>
    [Fact(Skip = NeedsMac, SkipUnless = nameof(HasMacPlatform))]
    public void WhatATranscriptHoldsIsPrintedWithoutControlCharacters()
    {
        AddProfiles("work");
        const string evil = "\u001b]52;c;eA==\u0007\u001b[2J\u009b31m\u007f\r\u0000";
        const string id = "aaaaaaaa-0000-4000-8000-00000000e511";
        var folder = Path.Combine(HomeDir, ".claude-work", "projects", Transcripts.DirName(Work));
        Directory.CreateDirectory(folder);
        string Line(params (string, object)[] fields) => new JsonObject(fields.Select(f => KeyValuePair.Create(f.Item1, (JsonNode?)(f.Item2 as JsonNode ?? JsonValue.Create((string)f.Item2))))).ToJsonString() + "\n";
        File.WriteAllText(Path.Combine(folder, id + ".jsonl"),
            Line(("type", "user"), ("cwd", Work + evil), ("message", new JsonObject { ["content"] = "hello " + evil + "there" })) + Line(("type", "custom-title"), ("customTitle", "title" + evil)));
        FileIO.Encode(new SessionRecord(id, id, Environment.ProcessId, 0, "work", Work + evil, "t"), Paths.Session("live").Record);
        FileIO.Write("shell x - run" + evil + "\n", Paths.Session(id).Jobs);
        FileIO.Encode(new PendingMove("other", "confirm", "cli"), Paths.Session(id).Pending);
        EventLog.Append(new HopperEvent("switch", id, Work, "a", "b", ts: "2025-01-01T12:30:00Z"), Paths);
        foreach (var words in new[] { "status", "status --json", "log" }) Clean(words);
        FileIO.Remove(Paths.Session("live").Record);
        foreach (var words in new[] { "sessions", "sessions --all-dirs", "--resume" }) Assert.Contains("hello", Clean(words));

        string Clean(string words)
        {
            var (_, stdout, stderr) = Run(words.Split(' '));
            Assert.DoesNotContain((stdout + stderr).Replace("\n", ""), char.IsControl);
            return stdout;
        }
    }

    [Fact(Skip = NeedsMac, SkipUnless = nameof(HasMacPlatform))]
    public void RealFolderGuardRunsBeforeVersion()
    {
        Assert.Equal((64, "", "[sessionhopper] this build runs outside Windows for tests only: set SESSIONHOPPER_HOME and SESSIONHOPPER_STATE_DIR to test folders\n"),
            Run(["version"], setHome: false));
    }

    [Fact(Skip = NeedsMac, SkipUnless = nameof(HasMacPlatform))]
    public void VersionAndHelpAliases()
    {
        foreach (var verb in new[] { "version", "--version", "-v" })
            Assert.Equal((0, $"sessionhopper {HopperInfo.Version}\n", ""), Run([verb]));
        var help = Run(["help"]);
        Assert.Equal(0, help.Code);
        Assert.Empty(help.Stderr);
        Assert.StartsWith("sessionhopper: profiles for Claude Code.", help.Stdout);
        Assert.Contains("sessionhopper shell [install|remove|status]", help.Stdout);
        Assert.Contains("not available on Windows yet", help.Stdout);
        Assert.Equal(help, Run(["--help"]));
    }

    [Fact(Skip = NeedsMac, SkipUnless = nameof(HasMacPlatform))]
    public void ShimPreservesArgumentsAndHookDispatch()
    {
        Assert.Equal((7, "[-p]\n[two words]\n[--only]\n", "mock stderr\n"), Run(["shim", "-p", "two words", "--only"]));
        Assert.Equal((0, "", ""), Run(["hook"], input: "{}"));
        Assert.Equal((0, "", ""), Run(["shim", "hook", "--guard-wait"], input: "{}"));
        Assert.Equal((0, "sample\n", ""), Run(["statusline", "--profile", "sample"], input: "{}"));
        Assert.Equal((0, "sessionhopper\n", ""), Run(["shim", "statusline"], input: "{}"));
        Assert.Equal((1, "", ""), Run(["shim", "alerts", "deliver", "missing"]));
        Assert.Equal((1, "", "[sessionhopper] `claude` on PATH is this shim; point the shim at the real claude with SESSIONHOPPER_CLAUDE_BIN\n"),
            Run(["shim", "-p"], claude: ProgramPath()));
    }

    [Fact(Skip = NeedsMac, SkipUnless = nameof(HasMacPlatform))]
    public void StatusAndLogJsonUseSwiftKeys()
    {
        EventLog.Append(new HopperEvent("switch", from: "sample", to: "backup", ts: "2025-01-01T12:30:00Z", detail: """旅/道😺\u2603"""), Paths);
        Assert.Equal((0, """{"detail":"旅/道😺\\u2603","from":"sample","to":"backup","ts":"2025-01-01T12:30:00Z","type":"switch","v":1}""" + "\n", ""),
            Run(["log", "--json", "-n", "1"]));
        Assert.Equal((0, "01-01 12:30  switch    sample -> backup\n", ""), Run(["log"]));
        var status = Run(["status", "--json"]);
        Assert.Equal(0, status.Code);
        Assert.Empty(status.Stderr);
        Assert.Contains("\"sessions\" : [\n\n  ]", status.Stdout);
        using var json = JsonDocument.Parse(status.Stdout);
        var snapshot = json.RootElement;
        Assert.Equal(new[] { "config", "emails", "events", "limits", "names", "now", "sessions", "signedOut" },
            snapshot.EnumerateObject().Select(p => p.Name));
        Assert.Equal("backup", snapshot.GetProperty("events")[0].GetProperty("to").GetString());
        Assert.Equal(85, snapshot.GetProperty("config").GetProperty("suggestThreshold").GetInt32());
        Assert.Equal(0, snapshot.GetProperty("sessions").GetArrayLength());
    }

    [Fact(Skip = NeedsMac, SkipUnless = nameof(HasMacPlatform))]
    public void SessionsAndResumeListReadTheSameTranscripts()
    {
        const string session = "a12bc345-0000-4000-8000-123456789abc";
        var projects = Path.Combine(HomeDir, ".claude", "projects", Transcripts.DirName(Work));
        Directory.CreateDirectory(projects);
        File.WriteAllText(Path.Combine(projects, session + ".jsonl"),
            """{"type":"user","message":{"role":"user","content":"Summarize the notes."}}""" + "\n");
        var listing = Run(["sessions", "1"]);
        Assert.Equal(0, listing.Code);
        Assert.Empty(listing.Stderr);
        Assert.Equal($"Resumable sessions in {Work}:\n  {session}  0m ago   Summarize the notes.\n"
            + "\n  resume:  sessionhopper --resume <id>      newest:  sessionhopper -c\n", listing.Stdout);
        Assert.Equal(listing, Run(["--resume"]));
    }

    [Fact(Skip = NeedsMac, SkipUnless = nameof(HasMacPlatform))]
    public void OneShotValidationPreservesExitTwo()
    {
        AddProfiles("sample");
        const string error = "[sessionhopper] unknown profile 'absent' (known: sample)\n";
        Assert.Equal((2, "", error), Run(["run", "-P", "absent", "--", "-p"], input: "A test prompt."));
        Assert.Equal((2, "", error), Run(["delegate", "-P", "absent", "A test prompt."]));
    }

    [Fact(Skip = NeedsMac, SkipUnless = nameof(HasMacPlatform))]
    public void ConfigFilesAndHoldUseTestState()
    {
        var text = Path.Combine(Work, "instruction.txt");
        File.WriteAllText(text, "A test instruction.");
        var prompt = Run(["config", "prompt", "--file", text]);
        Assert.Equal(0, prompt.Code);
        Assert.Empty(prompt.Stderr);
        Assert.StartsWith("continue prompt: your own", prompt.Stdout);
        Assert.EndsWith("\n\nA test instruction.\n", prompt.Stdout);
        Assert.Equal((0, "session rules (given to every session at its start; new sessions and resumes pick them up):\n\nA test instruction.\n", ""),
            Run(["config", "rules", "--file", text]));
        Assert.Equal((0, "no session rules. Add: sessionhopper config rules --file rules.md\n", ""), Run(["config", "rules", "--reset"]));
        var hold = Run(["hold", "on", "--all", "--session", "absent"]);
        Assert.Equal((0, "Held: every session stays on its profile; no park, no automatic move. Past 100% Claude Code may bill extra usage if your plan allows it.\n", ""), hold);
        Assert.True(File.Exists(Paths.HoldAll));
        Assert.Equal((0, "Hold removed.\n", ""), Run(["hold", "off", "--all"]));
        Assert.False(File.Exists(Paths.HoldAll));
    }

    [Fact(Skip = NeedsMac, SkipUnless = nameof(HasMacPlatform))]
    public void ProfilesChangeInSwiftOrder()
    {
        AddProfiles("sample", "backup");
        Assert.Equal((0, "sample: label \"Field notes\"\n", ""), Run(["profiles", "label", "sample", "Field", "notes"]));
        Assert.Equal((1, "", "[sessionhopper] profile 'sample' exists\n"), Run(["profiles", "add", "SAMPLE", "--no-login"]));
        Assert.Equal((0, "Order: backup, sample\n", ""), Run(["profiles", "order", "backup"]));
        Assert.Equal((0, "No session to move: every live session is on backup already.\n", ""), Run(["switch", "backup", "--all"]));
        Assert.Equal((0, "sample: suggest at 70%, park at 90%\n", ""), Run(["profiles", "thresholds", "sample", "70", "90"]));
        Assert.Equal((0, "sample: weekly hold off\n", ""), Run(["profiles", "weekly-block", "sample", "off"]));
        Assert.Equal((0, "sample: paused until you unpause it. Nothing starts or moves there; its sessions move off at their turn end. Undo: sessionhopper profiles unpause sample\n", ""),
            Run(["profiles", "pause", "sample", "forever"]));
        Assert.Equal((0, "sample: in use again\n", ""), Run(["profiles", "unpause", "sample"]));
        Assert.Equal((0, "Priorities: backup 1, sample 2\n", ""), Run(["profiles", "priority", "sample", "2"]));
        Assert.Equal((0, "Order of use: backup (1) → sample (2) → sample extra usage (3)\n", ""),
            Run(["profiles", "extra", "sample", "on", "--priority", "3"]));
        Assert.Equal((0, "sample: CLAUDE_CONFIG_DIR is left unset when launching.\n", ""),
            Run(["profiles", "export-config-dir", "sample", "off"]));
        Assert.Equal((0, "  backup is the base profile; nothing to share\nDry run: nothing changed. Run again without --dry-run to apply.\n", ""),
            Run(["profiles", "share", "--dry-run", "backup"]));
        Assert.Equal((0, "Removed sample from the list. Its folder and login are untouched.\n", ""), Run(["profiles", "remove", "sample"]));
        Assert.True(Directory.Exists(Path.Combine(HomeDir, ".claude-sample")));
    }

    [Fact(Skip = NeedsMac, SkipUnless = nameof(HasMacPlatform))]
    public void ShellCommandsUseTheTestHome()
    {
        var rc = Path.Combine(HomeDir, ".zshrc");
        var status = Run(["shell", "status"]);
        Assert.Equal(0, status.Code);
        Assert.Empty(status.Stderr);
        Assert.StartsWith("zsh (~/.zshrc): not set up\nline: alias claude=", status.Stdout);
        Assert.Equal((0, $"added to {rc} (open a new terminal tab)\n", ""), Run(["shell", "install"]));
        Assert.Contains("# AgentsSessionHopper", File.ReadAllText(rc));
        Assert.Equal((0, $"removed from {rc}\n", ""), Run(["shell", "remove"]));
        var shim = Path.Combine(HomeDir, ".local", "bin", "sessionhopper-shim");
        Assert.Equal((0, $"linked {shim}. Use it as the Claude binary path in cmux or JetBrains.\n", ""), Run(["shell", "link-shim"]));
        Assert.Equal(ProgramPath(), File.ResolveLinkTarget(shim, returnFinalTarget: true)?.FullName);
    }

    [Fact(Skip = NeedsMac, SkipUnless = nameof(HasMacPlatform))]
    public void AlertsAndWarmupWithNoRemoteCalls()
    {
        var alerts = Run(["alerts", "set", "all", "warmup", "ntfy", "on"]);
        Assert.Equal(0, alerts.Code);
        Assert.Equal("[sessionhopper] ntfy is not set up yet: sessionhopper alerts ntfy <server url> <topic>\n", alerts.Stderr);
        Assert.StartsWith("ntfy: not set up\n", alerts.Stdout);
        Assert.Equal((0, "Test alert written; the app shows it as a pop-up.\nntfy: not set up (sessionhopper alerts ntfy <server url> <topic>)\n", ""),
            Run(["alerts", "test"]));
        var log = Run(["alerts", "log", "-n", "1"]);
        Assert.Equal(0, log.Code);
        Assert.Empty(log.Stderr);
        Assert.EndsWith("  test           *          mac  AgentsSessionHopper test alert\n", log.Stdout);
        var warmup = Run(["warmup", "set", "mode", "fixed", "time", "06:00", "--json"]);
        Assert.Equal(0, warmup.Code);
        Assert.Empty(warmup.Stderr);
        using var json = JsonDocument.Parse(warmup.Stdout);
        Assert.Equal(0, json.RootElement.GetProperty("profiles").GetArrayLength());
        Assert.Equal("06:00", json.RootElement.GetProperty("settings").GetProperty("time").GetString());
        Assert.Equal("fixed", json.RootElement.GetProperty("settings").GetProperty("mode").GetString());
    }

    [Fact(Skip = NeedsMac, SkipUnless = nameof(HasMacPlatform))]
    public void PluginHookAndLoginCommandsUseFakeClaude()
    {
        AddProfiles("sample");
        Assert.Equal((0, "sample     not installed (sessionhopper plugin install)\n", ""), Run(["plugin", "status", "--profile", "sample"]));
        Assert.Equal((0, $"sample: {Setup.Plugin} installed\n", ""), Run(["plugin", "install", "--profile", "sample"]));
        var settings = Path.Combine(HomeDir, ".claude-sample", "settings.json");
        var install = Run(["install-hooks", "--profile", "sample"]);
        Assert.Equal(0, install.Code);
        Assert.Empty(install.Stderr);
        Assert.EndsWith("Installed into ~/.claude-sample/settings.json. Undo with: sessionhopper uninstall-hooks --profile sample\n", install.Stdout);
        Assert.True(File.Exists(settings));
        var uninstall = Run(["uninstall-hooks", "--profile", "sample"]);
        Assert.Equal(0, uninstall.Code);
        Assert.Empty(uninstall.Stderr);
        Assert.EndsWith("Removed from ~/.claude-sample/settings.json.\n", uninstall.Stdout);
        // The uninstaller's way: every profile that has them.
        Assert.Equal(0, Run(["install-hooks", "--profile", "sample"]).Code);
        Assert.Equal(0, Run(["__uninstall"]).Code);
        Assert.DoesNotContain("statusline", File.ReadAllText(settings));
        var tokenFailure = Run(["login", "sample", "--token"]);
        Assert.Equal(1, tokenFailure.Code);
        Assert.StartsWith("=== Profile sample: sign in as the account for sample ===\n", tokenFailure.Stdout);
        Assert.Equal("[sessionhopper] claude setup-token failed (exit 13). Nothing stored.\n", tokenFailure.Stderr);
        Assert.Empty(Directory.GetDirectories(root, "ash-login-*"));
        Assert.Equal((1, "", "[sessionhopper] that does not look like a setup-token (sk-ant-oat01-…). Nothing stored.\n"),
            Run(["profiles", "key", "sample"], input: "invalid\n"));
    }

    [Fact(Skip = NeedsMac, SkipUnless = nameof(HasMacPlatform))]
    public void DoctorFormatsChecksOnStdout()
    {
        var doctor = Run(["doctor"]);
        Assert.SkipWhen(doctor.Stderr == "[sessionhopper] cannot start /bin/ps: Operation not permitted\n",
            "The sandbox denies the process listing used by Core's doctor.");
        Assert.Equal(0, doctor.Code);
        Assert.Empty(doctor.Stderr);
        Assert.StartsWith($"ok    claude: {FakeClaude} 2.1.999 (Claude Code)\n", doctor.Stdout);
        Assert.EndsWith("warn  no profiles configured. Found 0 on disk: run `sessionhopper profiles import`\n", doctor.Stdout);
    }
}
