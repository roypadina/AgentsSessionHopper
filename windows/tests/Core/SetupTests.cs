using SessionHopper.Platform;

namespace SessionHopper.Tests;

// Swift: SetupStepTests.swift. In other files: InstallerTests and LaunchPlanTests of SetupTests.swift (HookInstaller, Doctor, LaunchPlan,
// Environment), TranscriptAndLogTests and RetentionTests (Transcripts, Events), testSupervisedSessionIsToldAtStart (HookHandler).

public sealed class SetupTests : IDisposable
{
    private readonly TestHome sb = new();
    public void Dispose() => sb.Dispose();
    private static bool OnWindows => OperatingSystem.IsWindows();

    private static void Put(string text, string path, double age = 0)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(-age));
    }

    private static string? Text(string path) => File.Exists(path) ? File.ReadAllText(path) : null;
    private static bool IsLink(string path) => Os.Files.LinkTarget(path) is not null;
    /// <summary>A link, or on Windows for a file the import line.</summary>
    private static bool IsShared(string at, string target) => Profiles.IsShared(at, target) && (IsLink(at) || (OnWindows && File.Exists(at)));

    private (Profile Base, Profile Work) Two()
    {
        string b = sb.ProfileDir(".claude"), w = sb.ProfileDir(".claude-work");
        return (new("default", b, false), new("work", w, true));
    }

    /// <summary>Without the processes of this computer: a real <c>claude</c> may run here.</summary>
    private static List<string> Share(Profile p, Profile b, bool dryRun = false, DateTimeOffset? now = null, Func<int, string?>? configDir = null, IReadOnlyList<ProcessFact>? running = null) =>
        Setup.Share(p, b, dryRun, null, now, configDir ?? (_ => null), running);

    [Fact]
    public void ShareLinksMergesAndNeverDeletes()
    {
        var (b, w) = Two();
        string At(Profile p, params string[] path) => Path.Combine([p.Dir, .. path]);
        Put("base only", At(b, "projects", "-a", "1.jsonl"));
        Put("old base copy", At(b, "projects", "-a", "2.jsonl"), age: 500);
        Put("newer in work", At(w, "projects", "-a", "2.jsonl"), age: 10);
        Put("older in work", At(w, "projects", "-a", "1.jsonl"), age: 900);
        Put("work only", At(w, "projects", "-b", "3.jsonl"));
        Put("# mine", At(w, "CLAUDE.md"));
        Put("# base", At(b, "CLAUDE.md"));
        Directory.CreateDirectory(At(w, "todos"));  // empty
        Put("""{"pid":999999,"sessionId":"ended"}""", At(w, "sessions", "999999.json"));  // registry of an ended session

        var plan = Share(w, b, dryRun: true, now: DateTimeOffset.UnixEpoch);
        Assert.Contains(plan, l => l.StartsWith("projects: moved to projects.ash-backup-", StringComparison.Ordinal));
        Assert.False(IsLink(At(w, "projects")), "dry run changes nothing");
        Assert.False(Path.Exists(At(b, "tasks")), "dry run changes nothing");

        var did = Share(w, b, now: DateTimeOffset.UnixEpoch);
        Assert.Contains("todos: empty folder replaced by a link", did);
        foreach (var item in new[] { "projects", "CLAUDE.md", "todos", "tasks", "file-history", "sessions" }) Assert.True(IsShared(At(w, item), At(b, item)), item);
        Assert.Equal("base only", Text(At(b, "projects", "-a", "1.jsonl")));
        Assert.Equal("newer in work", Text(At(b, "projects", "-a", "2.jsonl")));
        Assert.Equal("work only", Text(At(b, "projects", "-b", "3.jsonl")));
        var backups = Directory.GetFileSystemEntries(w.Dir).Select(f => Path.GetFileName(f)).Where(f => f.Contains(".ash-backup-")).ToList();
        Assert.Equal(["CLAUDE.md", "projects", "sessions"], backups.Select(f => f.Split(".ash-backup-")[0]).Order(StringComparer.Ordinal));
        Assert.False(File.Exists(At(b, "sessions", "999999.json")), "ended sessions are not merged into the live list");
        var pb = At(w, backups.First(f => f.StartsWith("projects", StringComparison.Ordinal)));
        Assert.Equal("older in work", Text(Path.Combine(pb, "-a", "1.jsonl")));
        Assert.Equal("old base copy", Text(Path.Combine(pb, ".replaced-in-default", "-a", "2.jsonl")));
        if (OnWindows) Assert.Equal($"@{At(b, "CLAUDE.md").Replace('\\', '/')}\n", Text(At(w, "CLAUDE.md")));
        else Assert.Equal("# base", Text(At(w, "CLAUDE.md")));
        Assert.Equal("# mine", Text(At(w, backups.First(f => f.StartsWith("CLAUDE", StringComparison.Ordinal)))));
        Assert.All(Share(w, b), l => Assert.EndsWith("already shared", l));
    }

    [Fact]
    public void AFailedStepPutsItsFolderBack()
    {
        var (b, w) = Two();
        string mine = Path.Combine(w.Dir, "projects", "-a", "1.jsonl"), theirs = Path.Combine(b.Dir, "projects", "-a", "1.jsonl");
        Put("newer in work", mine, age: 10);
        Put("work only", Path.Combine(w.Dir, "projects", "-z", "2.jsonl"));
        Put("old base copy", theirs, age: 500);
        // A file where the merge needs a folder.
        Put("in the way", Path.Combine(b.Dir, "projects", "-z"));
        var e = Assert.Throws<HopperException>(() => Share(w, b, now: DateTimeOffset.UnixEpoch));
        Assert.StartsWith("projects: ", e.Message);
        Assert.Contains("It was put back as it was.", e.Message);
        Assert.False(IsLink(Path.Combine(w.Dir, "projects")));
        Assert.Equal("newer in work", Text(mine));
        Assert.Equal("work only", Text(Path.Combine(w.Dir, "projects", "-z", "2.jsonl")));
        Assert.Empty(Directory.GetDirectories(Path.Combine(w.Dir, "projects"), ".replaced*"));
        // The base's older copy is not lost either.
        var kept = Directory.GetFiles(w.Dir, "1.jsonl", SearchOption.AllDirectories).Where(f => f != mine).ToList();
        Assert.True(Text(theirs) == "old base copy" || kept.Any(f => Text(f) == "old base copy"));
        Assert.DoesNotContain(Directory.GetFileSystemEntries(w.Dir), f => f.EndsWith("ash-backup-" + DateTimeOffset.UnixEpoch.LocalDateTime.ToString("yyyyMMdd-HHmmss"), StringComparison.Ordinal));
    }

    // What a kill or a power cut can leave behind, step by step through Share. "full" is the conversation as it was in the profile.

    private const string Full = "line 1\nline 2\nline 3\n", Stamp = "20261227-101112";

    public static TheoryData<string> CutPoints =>
    [
        "folder moved away, nothing copied",
        "some files copied",
        "a copy half written",
        "a copy half written under its final name",
        "the base's older file moved aside, the newer not in place yet",
        "everything copied, not linked",
        "an empty folder where the link should be",
        "Claude Code made a new folder and wrote into it",
    ];

    [Theory]
    [MemberData(nameof(CutPoints))]
    public void AShareThatWasCutOffIsFinished(string cut)
    {
        var (b, w) = Two();
        string projects = Path.Combine(w.Dir, "projects"), backup = Path.Combine(w.Dir, "projects.ash-backup-" + Stamp), target = Path.Combine(b.Dir, "projects");
        Directory.Delete(projects);
        foreach (var name in new[] { "1", "2", "3" }) Put(Full + name, Path.Combine(backup, "-a", name + ".jsonl"), age: 100);
        Put("line 1\n", Path.Combine(target, "-a", "2.jsonl"), age: 500);
        Put("only in the base", Path.Combine(target, "-b", "9.jsonl"), age: 500);
        void Copied(string name) => File.Copy(Path.Combine(backup, "-a", name + ".jsonl"), Path.Combine(target, "-a", name + ".jsonl"), overwrite: true);
        switch (Array.IndexOf([.. CutPoints.Select(c => c.Data)], cut))
        {
            case 1: Copied("1"); break;
            case 2: Put("line 1\nli", Path.Combine(target, "-a", "1.jsonl.ash-copy")); break;
            case 3: Put("line 1\nli", Path.Combine(target, "-a", "1.jsonl")); break;
            case 4:
                Put("line 1\n", Path.Combine(backup, ".replaced-in-default", "-a", "2.jsonl"), age: 500);
                File.Delete(Path.Combine(target, "-a", "2.jsonl"));
                break;
            case 5: Copied("1"); Copied("2"); Copied("3"); break;
            case 6: Directory.CreateDirectory(projects); break;
            case 7: Put("new", Path.Combine(projects, "-c", "7.jsonl")); Put("line 9\n", Path.Combine(projects, "-a", "3.jsonl")); break;
        }

        var plan = Share(w, b, dryRun: true);
        Assert.Contains(plan, l => l.StartsWith("projects: ", StringComparison.Ordinal) && l.Contains("projects.ash-backup-" + Stamp));
        Assert.False(IsLink(projects));

        var did = Share(w, b);
        Assert.DoesNotContain("projects: linked", did);
        Assert.Contains(did, l => l.StartsWith("projects: ", StringComparison.Ordinal) && l.Contains("projects.ash-backup-" + Stamp));
        Assert.True(IsShared(projects, target));
        foreach (var name in new[] { "1", "2", "3" })
        {
            Assert.Equal(Full + name, Text(Path.Combine(projects, "-a", name + ".jsonl")));
            Assert.Equal(Full + name, Text(Path.Combine(backup, "-a", name + ".jsonl")));
        }
        Assert.Equal("only in the base", Text(Path.Combine(projects, "-b", "9.jsonl")));
        if (cut == "Claude Code made a new folder and wrote into it") Assert.Equal("new", Text(Path.Combine(projects, "-c", "7.jsonl")));
        Assert.Empty(Directory.GetFiles(target, "*.ash-copy", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetDirectories(target, ".replaced*"));
        Assert.All(Share(w, b), l => Assert.EndsWith("already shared", l));
    }

    /// <summary>The same for a folder the profile's setup is in, and through "Add Profile" on a folder that is there already.</summary>
    [Fact]
    public void AddingAProfileFinishesACutOffShareToo()
    {
        var (b, w) = Two();
        Directory.Delete(Path.Combine(w.Dir, "projects"));
        Put(Full, Path.Combine(w.Dir, "projects.ash-backup-" + Stamp, "-a", "1.jsonl"));
        Put("mine", Path.Combine(w.Dir, "skills.ash-backup-" + Stamp, "s", "SKILL.md"));
        Directory.CreateDirectory(Path.Combine(b.Dir, "skills"));
        var did = Profiles.Create("work", w.Dir, b, sb.Home, shareSetup: true);
        Assert.Contains(did, l => l.Contains("projects.ash-backup-" + Stamp));
        Assert.Equal(Full, Text(Path.Combine(w.Dir, "projects", "-a", "1.jsonl")));
        Assert.Equal("mine", Text(Path.Combine(w.Dir, "skills", "s", "SKILL.md")));
    }

    /// <summary>The registry is never merged, and a file is one import line: a backup of them is finished work.</summary>
    [Fact]
    public void ABackupOfTheRegistryOrAFileIsNotMerged()
    {
        var (b, w) = Two();
        Put("{}", Path.Combine(w.Dir, "sessions.ash-backup-" + Stamp, "1.json"));
        Put("# base", Path.Combine(b.Dir, "CLAUDE.md"));
        Put("# mine", Path.Combine(w.Dir, "CLAUDE.md.ash-backup-" + Stamp));
        var did = Share(w, b);
        Assert.Contains("sessions: linked", did);
        Assert.Contains("CLAUDE.md: linked", did);
        Assert.Empty(Directory.GetFiles(Path.Combine(b.Dir, "sessions")));
        Assert.Equal("# base", Text(Path.Combine(b.Dir, "CLAUDE.md")));
    }

    [Theory]
    [InlineData("a\nb\n", 10, "a\n", 500, "a\nb\n")]        // ours is newer and longer
    [InlineData("a\nb\n", 500, "a\nb\nc\n", 10, "a\nb\nc\n")]  // the base went on with it
    [InlineData("a\nb\n", 500, "a\n", 10, "a\nb\n")]        // the base has only its beginning, whatever its date says
    [InlineData("a\n", 10, "a\nb\nc\n", 500, "a\nb\nc\n")]   // newer by date, but shorter
    [InlineData("a\nb\nc\n", 500, "x\n", 10, "x\n")]        // older, and not the same conversation: the base's stays, ours is in the backup
    public void AMergeNeverPutsAnOlderOrShorterConversationOverAnother(string mine, double myAge, string theirs, double theirAge, string expected)
    {
        var (b, w) = Two();
        Put(mine, Path.Combine(w.Dir, "projects", "-a", "1.jsonl"), myAge);
        Put(theirs, Path.Combine(b.Dir, "projects", "-a", "1.jsonl"), theirAge);
        Share(w, b, now: DateTimeOffset.UnixEpoch);
        Assert.Equal(expected, Text(Path.Combine(b.Dir, "projects", "-a", "1.jsonl")));
        // Both are still there.
        var all = Directory.GetFiles(w.Dir, "1.jsonl", SearchOption.AllDirectories).Append(Path.Combine(b.Dir, "projects", "-a", "1.jsonl")).Select(Text).ToList();
        Assert.Contains(mine, all);
        Assert.Contains(theirs, all);
    }

    /// <summary>A shorter skill is an edit like any other: for everything that is no conversation the date decides.</summary>
    [Fact]
    public void ANewerSkillReplacesALongerOne()
    {
        var (b, w) = Two();
        Put("short", Path.Combine(w.Dir, "skills", "s.md"), age: 10);
        Put("much longer", Path.Combine(b.Dir, "skills", "s.md"), age: 500);
        Share(w, b);
        Assert.Equal("short", Text(Path.Combine(b.Dir, "skills", "s.md")));
    }

    [Fact]
    public void AFinishThatFailsLosesNothingAndSaysWhereItIs()
    {
        var (b, w) = Two();
        Directory.Delete(Path.Combine(w.Dir, "projects"));
        var kept = Path.Combine(w.Dir, "projects.ash-backup-" + Stamp, "-z", "1.jsonl");
        Put(Full, kept);
        Put("in the way", Path.Combine(b.Dir, "projects", "-z"));
        var e = Assert.Throws<HopperException>(() => Share(w, b));
        Assert.Contains("projects.ash-backup-" + Stamp, e.Message);
        Assert.Equal(Full, Text(kept));
        Assert.False(Path.Exists(Path.Combine(w.Dir, "projects")));
    }

    [Fact]
    public void AFolderInUseIsNotTouched()
    {
        if (!OnWindows) return;  // elsewhere an open file does not hold its folder
        var (b, w) = Two();
        var mine = Path.Combine(w.Dir, "projects", "-a", "1.jsonl");
        Put("mine", mine);
        using var open = new FileStream(mine, FileMode.Open, FileAccess.Read, FileShare.Read);
        Assert.Contains("Nothing was changed there.", Assert.Throws<HopperException>(() => Share(w, b)).Message);
        Assert.Equal("mine", Text(mine));
        Assert.Equal(["projects"], Directory.GetFileSystemEntries(w.Dir).Select(f => Path.GetFileName(f)));
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(b.Dir, "projects")));
    }

    [Fact]
    public void ShareRefusesWhileClaudeRunsThere()
    {
        var (b, w) = Two();
        Put($$"""{"pid":{{Environment.ProcessId}},"sessionId":"x"}""", Path.Combine(w.Dir, "sessions", $"{Environment.ProcessId}.json"));
        Assert.Throws<HopperException>(() => Share(w, b));
    }

    [Fact]
    public void ShareCreatesTheMissingBaseFolderBehindADanglingLink()
    {
        var (b, w) = Two();
        var todos = Directory.CreateDirectory(Path.Combine(b.Dir, "todos")).FullName;
        Os.Files.LinkFolder(Path.Combine(w.Dir, "todos"), todos);
        Directory.Delete(todos);
        Assert.Contains("todos: already shared", Share(w, b));
        Assert.True(Directory.Exists(todos));
    }

    [Fact]
    public void SharedRegistryCountsOnlyThisProfilesSessions()
    {
        var (b, w) = Two();
        var me = Environment.ProcessId;
        Put($$"""{"pid":{{me}},"sessionId":"x"}""", Path.Combine(b.Dir, "sessions", $"{me}.json"));
        Os.Files.LinkFolder(Path.Combine(w.Dir, "sessions"), Path.Combine(b.Dir, "sessions"));
        Assert.Empty(Setup.LivePIDs(w, _ => b.Dir, null));
        Assert.Equal([me], Setup.LivePIDs(w, _ => w.Dir + "/", null));
        Assert.Equal([me], Setup.LivePIDs(w, _ => null, null));
        Assert.Throws<HopperException>(() => Share(w, b, configDir: _ => w.Dir));
        Assert.Contains("sessions: already shared", Share(w, b, configDir: _ => b.Dir));
    }

    [Fact]
    public void OnWindowsEveryClaudeCountsThatOurRecordsDoNotPlaceElsewhere()
    {
        var (b, w) = Two();
        ProcessFact[] running =
        [
            new(10, 1, @"C:\Users\me\.local\bin\claude.exe --resume a"),            // on work
            new(11, 1, @"""C:\Users\my name\.local\bin\claude.exe"" -p hi"),        // on default
            new(12, 1, @"C:\Users\my name\.local\bin\claude.exe"),                   // nobody knows
            new(13, 1, @"C:\Apps\AgentsSessionHopper\shim\claude.exe"),              // our own program
            new(14, 1, @"C:\Users\me\AppData\Local\AnthropicClaude\claude.exe"),     // the desktop app
            new(15, 1, @"C:\Program Files\WindowsApps\Claude_1.2_x64__abc\app\Claude.exe --type=gpu"),
            new(16, 1, @"C:\Windows\notepad.exe C:\notes\claude.exe.txt"),
        ];
        string? Where(int pid) => pid switch { 10 => w.Dir, 11 => b.Dir, _ => null };
        Assert.Equal([10, 12], Setup.LivePIDs(w, Where, running));
        Assert.Contains("(pid 10, 12)", Assert.Throws<HopperException>(() => Share(w, b, configDir: Where, running: running)).Message);
        Assert.Contains("may be using work", Assert.Throws<HopperException>(() => Share(w, b, configDir: Where, running: running[2..])).Message);
        Assert.Contains("projects: empty folder replaced by a link", Share(w, b, configDir: Where, running: running[3..]));
        // The registry may still name an ended session whose id another program has now.
        var me = Environment.ProcessId;
        Directory.Delete(Path.Combine(w.Dir, "projects"));
        Os.Files.Remove(Path.Combine(w.Dir, "sessions"));
        Put($$"""{"pid":{{me}}}""", Path.Combine(w.Dir, "sessions", $"{me}.json"));
        Assert.Empty(Setup.LivePIDs(w, Where, [new(me, 1, @"C:\Windows\explorer.exe")]));
        Assert.Equal([me], Setup.LivePIDs(w, Where, [new(me, 1, @"C:\Users\me\.local\bin\claude.exe")]));
    }

    [Fact]
    public void AClaudeStartedByOneOfOurSessionsBelongsToItsProfile()
    {
        var config = new HopperConfig { Profiles = [new("work", "/w", true)] };
        SessionRecord[] records = [new("s", "s", 5, 10, "work", "/", "2026-12-27T12:00:00Z")];
        ProcessFact[] running = [new(10, 5, "claude"), new(20, 10, "sh"), new(30, 20, "claude"), new(40, 10, "claude"), new(50, 1, "claude")];
        long? Started(int pid) => pid == 40 ? 9 : pid;  // 40 is older than the process that has its parent's id now
        string? Placed(int pid) => Setup.Placed(pid, records, config, running, Started);
        Assert.Equal("/w", Placed(10));
        Assert.Equal("/w", Placed(30));
        Assert.Null(Placed(40));
        Assert.Null(Placed(50));
        Assert.Null(Placed(99));
    }

    [Fact]
    public void ConfigDirFromPsEnvironment()
    {
        const string ps = "/x/claude --resume a CLAUDE_CONFIG_DIR=/tmp/arg PATH=/usr/bin CLAUDE_CONFIG_DIR=/Users/r/a b/.claude-x HOME=/Users/r\n";
        Assert.Equal("/Users/r/a b/.claude-x", Setup.ConfigDir(ps));
        Assert.Equal(Path.Combine("/h", ".claude"), Setup.ConfigDir("/x/claude PATH=/usr/bin HOME=/h\n", "/h"));
        Assert.Null(Setup.ConfigDir("/bin/sleep 3\n"));
        Assert.Null(Setup.ConfigDir(""));
    }

    [Fact]
    public void ShellLineInstallRemoveAndClashes()
    {
        if (OnWindows) return;  // aliases of Mac shells; Windows: ShellSetupTests
        var vars = new Dictionary<string, string> { ["SHELL"] = "/bin/zsh" };
        var none = new Dictionary<string, string>();
        string real = Path.Combine(sb.Root, "dotfiles", "zshrc"), rc = Path.Combine(sb.Home, ".zshrc");
        Put("export A=1", real);
        File.CreateSymbolicLink(rc, real);
        Assert.StartsWith("added", Setup.InstallShell(Setup.ShellKind.Zsh, "/A p/sessionhopper", sb.Home, vars));
        Assert.True(IsLink(rc), "a dotfiles link stays a link");
        Assert.Equal("export A=1\nalias claude=\"'/A p/sessionhopper' shim\"  # AgentsSessionHopper\n", Text(real));
        Assert.NotNull(Text(real + ".ash-backup"));
        Assert.True(Setup.ShellInstalled(Setup.ShellKind.Zsh, sb.Home, vars));
        Assert.StartsWith("already", Setup.InstallShell(Setup.ShellKind.Zsh, "/x", sb.Home, vars));
        Setup.RemoveShell(Setup.ShellKind.Zsh, sb.Home, vars);
        Assert.Equal("export A=1\n", Text(real));

        Put("claude() { command claude --model opus \"$@\"; }\n", Path.Combine(sb.Home, ".bash_profile"));
        Assert.Throws<HopperException>(() => Setup.InstallShell(Setup.ShellKind.Bash, "/x", sb.Home, none));

        Setup.InstallShell(Setup.ShellKind.Fish, "/x/sessionhopper", sb.Home, none);
        var fish = Path.Combine(sb.Home, ".config/fish/conf.d/sessionhopper.fish");
        Assert.Equal("alias claude \"'/x/sessionhopper' shim\"  # AgentsSessionHopper\n", Text(fish));
        Setup.RemoveShell(Setup.ShellKind.Fish, sb.Home, none);
        Assert.False(File.Exists(fish), "fish gets its own file, removed whole");

        Assert.Equal(".cshrc", Path.GetFileName(Setup.RcFile(Setup.ShellKind.Tcsh, sb.Home, none)));
        Assert.Equal("alias claude \"'/x' shim\"  # AgentsSessionHopper", Setup.AliasLine(Setup.ShellKind.Tcsh, "/x"));
        Assert.Equal("/z/.zshrc", Setup.RcFile(Setup.ShellKind.Zsh, sb.Home, new Dictionary<string, string> { ["ZDOTDIR"] = "/z" }));
        Assert.Equal(Setup.ShellKind.Tcsh, Setup.GetShellKind(new Dictionary<string, string> { ["SHELL"] = "/bin/tcsh" }));
        Assert.Equal(Setup.ShellKind.Zsh, Setup.GetShellKind(none));
    }

    [Fact]
    public void ShimLink()
    {
        if (OnWindows) return;  // Windows: ShellSetupTests
        Assert.StartsWith("linked", Setup.LinkShim("/x/sessionhopper", sb.Home));
        Assert.Equal("/x/sessionhopper", Os.Files.LinkTarget(Setup.ShimLink(sb.Home)));
        Assert.StartsWith("already", Setup.LinkShim("/x/sessionhopper", sb.Home));
    }

    [Theory]
    [InlineData("'C:/a b/sessionhopper.exe' statusline --profile w", true, false)]
    [InlineData("& 'C:\\a b\\sessionhopper.exe' statusline --profile w", false, true)]
    [InlineData("sessionhopper statusline", true, true)]
    [InlineData("C:/a/sessionhopper.exe statusline", true, true)]
    [InlineData(@"C:\a\sessionhopper.exe statusline", false, true)]
    public void StatusLineFormAndShell(string command, bool bash, bool powershell)
    {
        Assert.Equal(bash, Setup.FitsShell(command, @"C:\Program Files\Git\bin\bash.exe"));
        Assert.Equal(powershell, Setup.FitsShell(command, @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe"));
    }

    [Fact]
    public void AdminKeyIsKeptAsASecret()
    {
        var paths = new StatePaths(sb.State);
        Assert.Null(Spend.AdminKey(paths));
        Assert.Throws<HopperException>(() => Spend.StoreAdminKey("sk-ant-api03-x", paths));
        Assert.Throws<HopperException>(() => Spend.StoreAdminKey("sk-ant-admin01 x", paths));
        Spend.StoreAdminKey(" sk-ant-admin01-made_up\n", paths);
        Assert.Equal("sk-ant-admin01-made_up", Spend.AdminKey(paths));
        Spend.DeleteAdminKey(paths);
        Spend.DeleteAdminKey(paths);
        Assert.Null(Spend.AdminKey(paths));
    }
}
