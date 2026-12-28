using System.Security.AccessControl;
using System.Security.Principal;
using SessionHopper.Platform;

namespace SessionHopper.Tests;

public sealed class DoctorTests
{
    [Fact]
    public void TestClaudeVersionGate()
    {
        Assert.True(Doctor.AtLeast("2.1.300 (Claude Code)", Doctor.MinClaude));
        Assert.True(Doctor.AtLeast("2.1.145", Doctor.MinClaude));
        Assert.False(Doctor.AtLeast("2.1.99 (Claude Code)", Doctor.MinClaude));
        Assert.Null(Doctor.AtLeast("dev build", Doctor.MinClaude));
    }

    [Fact]
    public void TestUnsupervisedSessions()
    {
        const string ps = """
              1     0 launchd
            100     1 -/bin/zsh
            101   100 /sample/bin/sessionhopper --resume abc
            102   101 /sample/bin/claude --resume abc --settings {"hooks":{}}
            200     1 -/bin/zsh
            201   200 /sample/bin/claude --dangerously-skip-permissions fix mcp server
            202   201 /sample/bin/claude -p summarize
            300   200 /sample/claude/versions/2.1.300 mcp serve
            301   200 claude -p hello
            400   200 bash /sample/bin/other-wrapper
            401   400 /sample/claude/versions/2.1.300 --continue
            """;
        Assert.Equal([201, 401], Doctor.Unsupervised(ps));
    }

    [Fact]
    public void TestProcessFactsRecognizeQuotedWindowsExecutablesAndParents()
    {
        ProcessFact[] facts =
        [
            new(100, 1, "pwsh.exe"),
            new(101, 100, """ "C:\Sample Tools\sessionhopper.exe" --resume abc """),
            new(102, 101, """ "C:\Sample Tools\claude.exe" --resume abc """),
            new(103, 100, """ "C:\Sample Tools\Claude.EXE" --continue """),
            new(104, 103, "claude.exe --continue"),
            new(105, 100, "claude.cmd auth status"),
            new(106, 100, """claude.exe "--print" hello"""),
            new(107, 100, @"C:\Sample Tools\claude.exe")
        ];
        Assert.Equal([103, 107], Doctor.Unsupervised(facts));
    }

    [Fact]
    public void TestTheDesktopAppAndOurShimAreNotUnsupervisedClaudes()
    {
        ProcessFact[] facts =
        [
            new(200, 1, @"C:\Users\me\AppData\Local\AnthropicClaude\claude.exe"),
            new(201, 200, """ "C:\Program Files\WindowsApps\Claude_1.0_x64__a\app\Claude.exe" --type=renderer """),
            new(210, 1, """ "C:\My Apps\hopper\shim\claude.exe" --resume abc """),
            new(211, 210, """ "C:\Users\me\.local\bin\claude.exe" --resume abc """),
            new(220, 1, """ "C:\Users\me\.local\bin\claude.exe" --continue """),
        ];
        Assert.Equal([220], Doctor.Unsupervised(facts));
    }

    [Fact]
    public void TestTheAliasOfAMacShellIsCheckedOnTheMacOnly()
    {
        using var box = new AlertTestFolder();
        // A path that is not there: the Claude Code of this computer is never started.
        var env = box.Env with { ClaudeBin = Path.Combine(box.Root, "missing", "claude"), Vars = new() { ["PATH"] = box.Root } };
        var profile = box.Profile("sample");
        Directory.CreateDirectory(profile.Dir);
        FileIO.Encode(new HopperConfig { Profiles = [profile] }, env.Paths.Config);
        var checks = Doctor.Run(env, () => [("Command Prompt", "x")]);
        Assert.Equal(!OperatingSystem.IsWindows(), checks.Exists(c => c.Message.Contains("AgentsSessionHopper alias")));
        Assert.Contains(checks, c => c.Message == "Command Prompt: a new terminal starts x");
    }

    [Fact]
    public void TestStaleCarrierIsTheOldestAncestorWithTheValue()
    {
        const string value = "/gone/claude";
        const string variable = "SESSIONHOPPER_CLAUDE_BIN=" + value;
        Doctor.Proc[] chain = [new(30, "bash", [variable]), new(20, "shell-host", ["A=1", variable]), new(10, "systemd", [])];
        Assert.Equal("shell-host", Doctor.StaleCarrier(value, chain)?.Name);
        Assert.Null(Doctor.StaleCarrier(value, [new Doctor.Proc(5, "zsh", [])]));
        Assert.Null(Doctor.StaleCarrier(value, []));
    }

    [Fact]
    public void TestSharedClaudeMdWarnsOnlyWhenTheImportHasCompany()
    {
        using var box = new AlertTestFolder();
        var profile = box.Profile("other");
        var @base = box.Profile("base");
        var import = "@" + Path.GetRelativePath(profile.Dir, Path.Combine(@base.Dir, "CLAUDE.md"));
        Assert.Null(Doctor.ClaudeMdWarning(profile, @base, import + "\n\n"));
        Assert.Null(Doctor.ClaudeMdWarning(profile, @base, "Independent rules\nMore rules"));
        Assert.Equal(new Doctor.Check(Doctor.Level.Warn, "other: CLAUDE.md holds more than the import line for base's CLAUDE.md"),
            Doctor.ClaudeMdWarning(profile, @base, import + "\r\n\r\nAdditional instructions"));
    }

    [Fact]
    public void TestWindowsShellChecksReportTheFormAndTheLauncher()
    {
        using var box = new AlertTestFolder();
        var profile = box.Profile("work");
        Assert.Null(Doctor.StatusLineWarning(profile, true));
        Assert.Null(Doctor.StatusLineWarning(profile, null));
        Assert.Equal(new Doctor.Check(Doctor.Level.Warn,
            "work: the installed status line does not fit Claude Code's shell. Run: sessionhopper install-hooks --profile work"),
            Doctor.StatusLineWarning(profile, false));
        var claude = Path.Combine(box.Root, "claude.exe");
        var shim = Path.Combine(box.Root, "shim", "claude.exe");
        Assert.Equal(
            [new Doctor.Check(Doctor.Level.Info, $"PowerShell: a new terminal starts {claude}"),
             new Doctor.Check(Doctor.Level.Info, $"Git Bash: a new terminal starts {shim}")],
            Doctor.NewShellChecks(box.Env, [("PowerShell", claude), ("Git Bash", shim)]));
    }
}

public sealed class DoctorLaterTests
{
    [Fact]
    public void TestDoctorSeesSymlinkedFoldersAsShared()
    {
        using var box = new AlertTestFolder();
        var @base = box.Profile("base");
        var other = box.Profile("other");
        foreach (var folder in new[] { "todos", "file-history" }) Directory.CreateDirectory(Path.Combine(@base.Dir, folder));
        Directory.CreateDirectory(Path.Combine(other.Dir, "file-history"));
        var link = Path.Combine(other.Dir, "todos");
        Os.Files.LinkFolder(link, Path.Combine(@base.Dir, "todos"));
        Assert.NotNull(Os.Files.LinkTarget(link));
        Assert.Equal(["file-history"], Doctor.NotShared(["todos", "file-history"], other.Dir, @base.Dir));
    }

    [Fact]
    public void TestDoctorListsTheSessionsThatHoldTooMuch()
    {
        var small = (new SessionRecord("aaaa", "aaaa", 10, 0, "p", "/w/small", "t"), 38UL << 20);
        var big = (new SessionRecord("bbbb", "bbbb", 20, 0, "p", "/w/big", "t"), 7987UL << 20);
        Assert.Null(Doctor.Memory([], p => p));
        var fine = Assert.IsType<Doctor.Check>(Doctor.Memory([small], p => p));
        Assert.Equal(Doctor.Level.Ok, fine.Level);
        Assert.Contains("38 MB", fine.Message);
        var warn = Assert.IsType<Doctor.Check>(Doctor.Memory([small, big], p => p));
        Assert.Equal(Doctor.Level.Warn, warn.Level);
        Assert.Contains("1 of 2", warn.Message);
        Assert.Contains("7.8 GB  /w/big  sessionhopper --resume bbbb", warn.Message);
        Assert.DoesNotContain("/w/small", warn.Message);
    }

    [Fact]
    public void TestMcpSharingDoesNotAddAProbe()
    {
        using var box = new AlertTestFolder();
        var missingClaude = Path.Combine(box.Root, "missing", "claude");
        var env = box.Env with { ClaudeBin = missingClaude, Vars = new() { ["PATH"] = box.Root } };
        var profile = box.Profile("sample") with { McpShare = true };
        Directory.CreateDirectory(profile.Dir);
        FileIO.Encode(new HopperConfig { Profiles = [profile] }, env.Paths.Config);
        var checks = Doctor.Run(env, () => []);
        Assert.Contains(checks, c => c.Message.StartsWith("claude not found on PATH.", StringComparison.Ordinal));
        Assert.DoesNotContain(checks, c => c.Message.StartsWith("MCP share:", StringComparison.Ordinal));
    }

    [Fact]
    public void TestOthersWithAccessWarnsForBothCredentialsAndState()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var box = new AlertTestFolder();
        var profile = box.Profile("sample");
        Directory.CreateDirectory(profile.Dir);
        var state = Directory.CreateDirectory(box.Env.Paths.Root);
        var credentials = new FileInfo(Path.Combine(profile.Dir, ".credentials.json"));
        using (credentials.Create()) { }
        var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        var fileRights = credentials.GetAccessControl();
        fileRights.AddAccessRule(new FileSystemAccessRule(everyone, FileSystemRights.ReadData, AccessControlType.Allow));
        credentials.SetAccessControl(fileRights);
        var dirRights = state.GetAccessControl();
        dirRights.AddAccessRule(new FileSystemAccessRule(everyone, FileSystemRights.ReadAndExecute, AccessControlType.Allow));
        state.SetAccessControl(dirRights);

        foreach (var path in new[] { credentials.FullName, state.FullName })
        {
            var warning = Assert.IsType<Doctor.Check>(Doctor.AccessWarning(path, path));
            Assert.Equal(Doctor.Level.Warn, warning.Level);
            Assert.StartsWith($"others can read or change {path}", warning.Message);
        }
    }
}
