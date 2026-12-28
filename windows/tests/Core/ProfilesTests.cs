using SessionHopper.Platform;

namespace SessionHopper.Tests;

// Swift: ProfileTests and ProfileEmailTests in SetupTests.swift. `testLoginScriptRunsClaudesOwnLogin` became LoginOpensAWindowWithOurOwnCommandLine:
// there is no script file any more. LabelTests and SignedOutPolicyTests test Config and Policy and are ported next to them.

/// <summary>A throwaway home, removed afterwards.</summary>
internal sealed class TestHome : IDisposable
{
    internal string Root { get; } = Os.Files.Resolve(Directory.CreateTempSubdirectory("hopper test ").FullName);
    internal string Home => Path.Combine(Root, "home");
    internal string State => Path.Combine(Root, "state");

    internal TestHome() => Directory.CreateDirectory(Home);

    internal HopperEnvironment Env(Dictionary<string, string>? vars = null, string? self = null, string claude = "/nonexistent/claude") =>
        new(Home, State, self ?? Path.Combine(Root, "sessionhopper.exe"), claude, 1, 0.05, vars: vars ?? new());

    internal string ProfileDir(string entry, string? settings = null)
    {
        var dir = Path.Combine(Home, entry);
        Directory.CreateDirectory(Path.Combine(dir, "projects"));
        if (settings is not null) File.WriteAllText(Path.Combine(dir, "settings.json"), settings);
        return dir;
    }

    public void Dispose() => TestFolders.Remove(Root);
}

public sealed class ProfilesTests : IDisposable
{
    private readonly TestHome sb = new();
    public void Dispose() => sb.Dispose();
    private static bool OnWindows => OperatingSystem.IsWindows();
    private static Profile P(string name, string dir, bool export = true, string? kind = null) => new(name, dir, export, kind);

    [Fact]
    public void Discovery()
    {
        sb.ProfileDir(".claude");
        sb.ProfileDir(".claude-work");
        sb.ProfileDir(".claude3");
        Directory.CreateDirectory(Path.Combine(sb.Home, ".claude-unrelated-tool"));
        File.WriteAllText(Path.Combine(sb.Home, ".claude.json"), "{}");
        foreach (var n in new[] { ".claude-swap-backup", ".claude-bak", ".claude-tmp", ".claude3.backup" }) sb.ProfileDir(n, "{}");
        Directory.CreateDirectory(Path.Combine(sb.Home, ".claude-sessions-only", "sessions"));
        var found = Profiles.Discover(sb.Home);
        Assert.Equal(["default", "work", "claude3"], found.Select(p => p.Name));
        Assert.Equal([false, true, true], found.Select(p => p.ExportConfigDir));
        Assert.Empty(Profiles.Discover(Path.Combine(sb.Home, "missing")));
    }

    /// <summary>PowerShell's Tab key adds the separator; Windows ignores the letter case.</summary>
    [Fact]
    public void AFolderThatIsListedIsNotFoundAgain()
    {
        sb.ProfileDir(".claude");
        var work = sb.ProfileDir(".claude-work");
        var config = new HopperConfig { Profiles = [P("job", work + Path.DirectorySeparatorChar)] };
        Assert.Equal(["default"], Profiles.FindNew(sb.Home, config).Select(p => p.Name));
        if (!OnWindows && !Directory.Exists(work.ToUpperInvariant())) return;
        config.Profiles[0].Dir = Path.Combine(sb.Home, ".CLAUDE-WORK");
        Assert.Equal(["default"], Profiles.FindNew(sb.Home, config).Select(p => p.Name));
    }

    [Fact]
    public void CreateLinksHistoryAndNeverOverwrites()
    {
        var @base = sb.ProfileDir(".claude", """{"a":1}""");
        File.WriteAllText(Path.Combine(@base, "CLAUDE.md"), "rules");
        Directory.CreateDirectory(Path.Combine(@base, "agents"));
        var baseProfile = P("default", @base, export: false);
        var dir = Path.Combine(sb.Home, ".claude-work");
        var did = Profiles.Create("work", dir, baseProfile, sb.Home, shareSetup: true);
        Assert.Equal(["linked projects", "linked CLAUDE.md", "linked agents", "copied settings.json"], did);
        foreach (var item in new[] { "projects", "agents" })
        {
            Assert.NotNull(Os.Files.LinkTarget(Path.Combine(dir, item)));
            Assert.True(Os.Files.Same(Path.Combine(dir, item), Path.Combine(@base, item)));
        }
        var rules = Path.Combine(dir, "CLAUDE.md");
        if (OnWindows) Assert.Equal("@" + Path.Combine(@base, "CLAUDE.md").Replace('\\', '/') + "\n", File.ReadAllText(rules));
        else Assert.NotNull(Os.Files.LinkTarget(rules));
        Assert.Null(Os.Files.LinkTarget(Path.Combine(dir, "settings.json")));
        Assert.Equal("""{"a":1}""", File.ReadAllText(Path.Combine(dir, "settings.json")));
        Assert.Equal([], Os.Files.OthersWithAccess(dir) ?? ["not known"]);

        // Again: everything is there already.
        did = Profiles.Create("work", dir, baseProfile, sb.Home, shareSetup: true);
        Assert.Equal(["projects: already linked", "CLAUDE.md: already linked", "agents: already linked"], did);

        // A second profile with its own history: left alone.
        var own = sb.ProfileDir(".claude-own");
        did = Profiles.Create("own", own, baseProfile, sb.Home, shareSetup: false);
        Assert.Contains("projects: exists, left alone", did);
        Assert.Throws<HopperException>(() => Profiles.Create("bad name", own, null, sb.Home, shareSetup: false));
        Assert.StartsWith(@base, Assert.Single(Profiles.Create("default", @base, baseProfile, sb.Home, shareSetup: true)));
    }

    [Fact]
    public void ALinkToAnotherFolderIsLeftAlone()
    {
        var @base = sb.ProfileDir(".claude");
        var other = Directory.CreateDirectory(Path.Combine(sb.Home, "elsewhere")).FullName;
        var dir = Directory.CreateDirectory(Path.Combine(sb.Home, ".claude-x")).FullName;
        Os.Files.LinkFolder(Path.Combine(dir, "projects"), other);
        Assert.Equal(["projects: links elsewhere, left alone"], Profiles.Create("x", dir, P("default", @base), sb.Home, shareSetup: false));
    }

    [Theory]
    [InlineData("work", true)]
    [InlineData("Équipe_2", true)]
    [InlineData("שלום-1", true)]
    [InlineData("comet", true)]
    [InlineData("", false)]
    [InlineData("a b", false)]
    [InlineData("a.b", false)]
    [InlineData("a/b", false)]
    [InlineData(@"..\x", false)]
    [InlineData("a%PATH%", false)]
    [InlineData("con", false)]
    [InlineData("NUL", false)]
    [InlineData("Com1", false)]
    [InlineData("lpt²", false)]
    public void Names(string name, bool valid) => Assert.Equal(valid, Profiles.IsValidName(name));

    [Fact]
    public void NameLengthCountsWhatPeopleSee()
    {
        Assert.True(Profiles.IsValidName(new string('a', 32)));
        Assert.False(Profiles.IsValidName(new string('a', 33)));
        Assert.True(Profiles.IsValidName(string.Concat(Enumerable.Repeat("e\u0301", 32))));
    }

    [Fact]
    public void NamesThatDifferOnlyInCaseClash()
    {
        var config = new HopperConfig { Profiles = [P("Work", "/p/w")] };
        Assert.Equal("Work", Profiles.NameClash("work", config));
        Assert.Null(Profiles.NameClash("home", config));
    }

    [Fact]
    public void EnvironmentAndLogin()
    {
        var def = P("default", "/h/.claude", export: false);
        var work = P("work", "/h/.claude-work");
        Assert.False(Profiles.Environment(def, new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = "/elsewhere" }).ContainsKey("CLAUDE_CONFIG_DIR"));
        Assert.Equal("/h/.claude-work", Profiles.Environment(work, new Dictionary<string, string>())["CLAUDE_CONFIG_DIR"]);
        Assert.Equal("1", Profiles.Environment(def, new Dictionary<string, string>())["CLAUDE_CODE_DISABLE_ACCOUNT_DIALOG"]);
        Assert.Equal(OnWindows ? "sessionhopper login work" : "CLAUDE_CONFIG_DIR=~/.claude-work claude auth login",
            Profiles.LoginCommand(work, p => p.Replace("/h", "~")));
        Assert.Equal("claude auth login", Profiles.LoginCommand(def, p => p));
    }

    [Fact]
    public void TheSharedMcpStoreIsNotPassedOn()
    {
        var env = Profiles.Environment(P("w", "/w"), new Dictionary<string, string>
            { ["CLAUDE_SECURESTORAGE_CONFIG_DIR"] = "/s", ["DISABLE_LOGIN_COMMAND"] = "1", ["DISABLE_LOGOUT_COMMAND"] = "1", ["OTHER"] = "x" });
        Assert.Equal(["CLAUDE_CODE_DISABLE_ACCOUNT_DIALOG", "CLAUDE_CONFIG_DIR", "OTHER"], env.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("1", Profiles.Environment(P("w", "/w"), new Dictionary<string, string> { ["DISABLE_LOGIN_COMMAND"] = "1" })["DISABLE_LOGIN_COMMAND"]);
    }

    [Fact]
    public void EmailFromClaudeJson()
    {
        var dir = sb.ProfileDir(".claude-e");
        var p = P("e", dir);
        Assert.Null(Profiles.Email(p, sb.Home));
        File.WriteAllText(Path.Combine(dir, ".claude.json"), """{"oauthAccount":{"emailAddress":"a@b.co"}}""");
        Assert.Equal("a@b.co", Profiles.Email(p, sb.Home));
        Assert.Null(Profiles.Email(p with { Kind = Gateway.OpenRouter }, sb.Home));
        // The default profile's file is in the home folder.
        File.WriteAllText(Path.Combine(sb.Home, ".claude.json"), """{"oauthAccount":{"emailAddress":"home@b.co"}}""");
        Assert.Equal("home@b.co", Profiles.Email(P("default", dir, export: false), sb.Home));
    }

    [Fact]
    public void ProjectsDirIsTheFirstProfilesRealFolder()
    {
        var real = sb.ProfileDir(".claude");
        var linked = Directory.CreateDirectory(Path.Combine(sb.Home, ".claude-l")).FullName;
        Os.Files.LinkFolder(Path.Combine(linked, "projects"), Path.Combine(real, "projects"));
        Assert.Equal(Path.Combine(real, "projects"), Profiles.ProjectsDir(new() { Profiles = [P("l", linked)] }, sb.Home));
        Assert.Equal(Path.Combine(real, "projects"), Profiles.ProjectsDir(new(), sb.Home));
    }

    [Fact]
    public void LoginOpensAWindowWithOurOwnCommandLine()
    {
        var env = sb.Env();
        var start = Claude.LoginWindow(P("w", "/h/.claude-w"), env);
        Assert.Equal(env.SelfPath, start.FileName);
        Assert.Equal(["login", "w"], start.ArgumentList);
        Assert.True(start.UseShellExecute);
    }

    [Fact]
    public void StartedFromTheFolderInPathWeStillNameTheRealProgram()
    {
        var program = Path.Combine(Directory.CreateDirectory(Path.Combine(sb.Root, "app")).FullName, "sessionhopper.exe");
        File.WriteAllText(program, "x");
        var shims = Directory.CreateDirectory(Path.Combine(sb.Root, "app", "shim")).FullName;
        foreach (var name in new[] { "claude.exe", "sessionhopper.exe" })
            Assert.Equal(program, HopperEnvironment.Current(Path.Combine(shims, name)).SelfPath);
        Assert.Equal(program, HopperEnvironment.Current(program).SelfPath);
        // A folder of that name without our program above it is somebody else's.
        var other = Path.Combine(sb.Root, "shim", "claude.exe");
        Assert.Equal(other, HopperEnvironment.Current(other).SelfPath);
    }

    private static string Program(string dir, string name, string text = "real")
    {
        var file = Path.Combine(Directory.CreateDirectory(dir).FullName, OnWindows ? name + ".exe" : name);
        File.WriteAllText(file, text);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return file;
    }

    [Fact]
    public void LocatePassesOurOwnProgramOver()
    {
        // Our program under another name, first in PATH; the real one after it.
        var self = Program(Path.Combine(sb.Root, "app"), "sessionhopper", "ours");
        var ours = Path.Combine(Directory.CreateDirectory(Path.Combine(sb.Root, "first")).FullName, Path.GetFileName(self).Replace("sessionhopper", "claude"));
        if (OnWindows) File.Copy(self, ours); else File.CreateSymbolicLink(ours, self);
        var real = Program(Path.Combine(sb.Root, "second"), "claude");
        var vars = new Dictionary<string, string> { ["PATH"] = string.Join(Path.PathSeparator, Path.GetDirectoryName(ours), Path.GetDirectoryName(real)) };
        // A copy elsewhere is another file: only the shim folder's one is known without the same identity (ShellSetupTests).
        if (!OnWindows) Assert.Equal(real, Claude.Locate(sb.Env(vars, self, "claude")));

        // Not on PATH: the usual place in the home folder.
        var local = Program(Path.Combine(sb.Home, ".local", "bin"), "claude");
        // Windows adds the ending as PATHEXT spells it.
        Assert.Equal(local, Claude.Locate(sb.Env(new() { ["PATH"] = Path.Combine(sb.Root, "none") }, self, "claude")), ignoreCase: OnWindows);
        // An explicit path wins.
        Assert.Equal(real, Claude.Locate(sb.Env(vars, self, real)));
    }
}
