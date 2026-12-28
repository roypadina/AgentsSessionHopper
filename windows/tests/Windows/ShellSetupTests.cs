using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;
using SessionHopper.Platform;

namespace SessionHopper.Tests;

/// <summary>
/// The <c>claude</c> of every terminal, on a scratch registry key and in a test folder. The user's real PATH, profiles and
/// <c>.bashrc</c> are never written: every place is a parameter.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ShellSetupTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("ash shell ").FullName;
    private readonly string keyName = @"Software\ash-test-" + Guid.NewGuid().ToString("N")[..8];
    private readonly RegistryKey key;
    private int announced;

    private string App => Path.Combine(root, "app folder");
    private string Home => Path.Combine(root, "home");
    private string Program => Path.Combine(App, "sessionhopper.exe");
    private string Shim => Path.Combine(App, "shim", "claude.exe");
    private string Command => Path.Combine(App, "shim", "sessionhopper.exe");
    /// <summary>In a folder that is not there yet, as on a PC without a profile.</summary>
    private string Profile => Path.Combine(root, "cloud", "Documents", "WindowsPowerShell", "Microsoft.PowerShell_profile.ps1");
    private string Rc => Path.Combine(Home, ".bashrc");
    private string Record => Path.Combine(root, "state", "shell-setup.json");

    public ShellSetupTests()
    {
        key = Registry.CurrentUser.CreateSubKey(keyName);
        key.CreateSubKey("user").Dispose();
        key.CreateSubKey("machine").Dispose();
        Directory.CreateDirectory(App);
        Directory.CreateDirectory(Home);
        File.WriteAllText(Program, "our program");
        SetMachine(@"%SystemRoot%\system32");
    }

    public void Dispose()
    {
        key.Dispose();
        Registry.CurrentUser.DeleteSubKeyTree(keyName, throwOnMissingSubKey: false);
        TestFolders.Remove(root);
    }

    private void SetMachine(string path)
    {
        using var k = key.OpenSubKey("machine", writable: true)!;
        k.SetValue("Path", path, RegistryValueKind.ExpandString);
    }

    private RawValue? UserPath
    {
        get => WindowsShellSetup.ReadValue(key, "user", "Path");
        set => WindowsShellSetup.WriteValue(key, "user", "Path", value);
    }

    private ShellPlaces Places(string policy = "RemoteSigned", bool powershell = true, bool bash = true) =>
        ShellPlaces.OnRegistry(key, "user", key, "machine") with
        {
            Program = Program,
            StateDir = Path.Combine(root, "state"),
            PathExt = ".COM;.EXE;.BAT;.CMD",
            PowerShells = powershell ? [new("Windows PowerShell", [Profile, Path.Combine(Path.GetDirectoryName(Profile)!, "profile.ps1")], policy)] : [],
            BashHome = bash ? Home : null,
            Announce = () => announced++,
        };

    /// <summary>A <c>claude</c> in the PATH of the whole PC.</summary>
    private string MachineClaude()
    {
        var file = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "machine bin")).FullName, "claude.exe");
        File.WriteAllText(file, "the real one");
        SetMachine(@"%SystemRoot%\system32;" + Path.GetDirectoryName(file));
        return file;
    }

    /// <summary>Everything there is, except the state folder: names, bytes, attributes, rights and the PATH value.</summary>
    private string Picture()
    {
        var all = new StringBuilder();
        foreach (var f in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            if (f.StartsWith(Path.Combine(root, "state"), StringComparison.Ordinal)) continue;
            all.Append(Path.GetRelativePath(root, f)).Append(' ').Append(File.GetAttributes(f)).Append(' ');
            if (File.Exists(f)) all.Append(Convert.ToHexString(File.ReadAllBytes(f))).Append(' ').Append(File.GetCreationTimeUtc(f).Ticks).Append(' ').Append(Run("icacls.exe", [f]));
            all.Append('\n');
        }
        return all.Append(UserPath is { } p ? $"{p.Kind} {Convert.ToHexString(p.Data)}" : "no PATH").ToString();
    }

    /// <summary>Everything is as in <paramref name="before"/>; else the first line that is not, whole.</summary>
    private void Same(string before)
    {
        string[] was = before.Split('\n'), now = Picture().Split('\n');
        var i = was.Zip(now).TakeWhile(l => l.First == l.Second).Count();
        if (i < Math.Max(was.Length, now.Length)) Assert.Fail($"line {i}\n  was: {was.ElementAtOrDefault(i)}\n  now: {now.ElementAtOrDefault(i)}\n  file: {was.Take(i + 1).LastOrDefault(l => !l.StartsWith(' '))}");
    }

    /// <summary>In a folder without programs: cmd looks in its current folder before PATH, and the tests' own one has a claude.exe.</summary>
    private static string Run(string exe, string[] args, Dictionary<string, string>? env = null)
    {
        var start = new ProcessStartInfo(exe, args) { WorkingDirectory = Environment.SystemDirectory, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8 };
        foreach (var (name, value) in env ?? []) start.Environment[name] = value;
        using var p = Process.Start(start)!;
        p.StandardInput.Close();
        var error = p.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        var text = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return text.Length > 0 ? text : error.Result;
    }

    // MARK: PATH

    public static TheoryData<int, string?> Paths => new()
    {
        { 2, @"%USERPROFILE%\bin;C:\Tools" },
        { 1, @"C:\Tools;%NOT_EXPANDED%\x" },
        { 2, @"C:\Tools;" },
        { 2, @";C:\Tools;;""C:\a b"";C:\TOOLS\" },
        { 1, "" },
        { 0, null },
        { 2, string.Join(';', Enumerable.Range(0, 400).Select(i => $@"C:\folder number {i}\bin")) },
        { 1, @"C:\כלים;C:\Ünï" },
    };

    [Theory]
    [MemberData(nameof(Paths))]
    public void PathGetsOneEntryAndComesBackByteForByte(int kind, string? old)
    {
        UserPath = old is null ? null : RawValue.Of(old, kind);
        var before = Picture();
        var said = WindowsShellSetup.Install(Places());
        var now = UserPath!;
        Assert.Equal(old is null ? RawValue.ExpandingText : kind, now.Kind);
        Assert.Equal(string.IsNullOrEmpty(old) ? Path.GetDirectoryName(Shim) : Path.GetDirectoryName(Shim) + ";" + old, now.String);
        Assert.Equal(1, announced);
        Assert.True(File.Exists(Record));
        Assert.Contains("Command Prompt: claude starts AgentsSessionHopper.", said);
        Assert.All(WindowsShellSetup.NewShellFinds(Places()), f => Assert.Equal(Shim, f.Path));
        Assert.False(File.Exists(Profile) || File.Exists(Rc) || File.Exists(Path.Combine(Home, ".bash_profile")), "PATH is enough, so no shell's file is touched");

        // Again: nothing more.
        Assert.StartsWith("Already set up", WindowsShellSetup.Install(Places())[0]);
        Assert.True(RawValue.Same(now, UserPath));

        Assert.Equal(["Everything is back exactly as it was before."], WindowsShellSetup.Remove(Places()));
        Same(before);
        Assert.False(File.Exists(Record));
        Assert.StartsWith("Nothing to remove", Assert.Single(WindowsShellSetup.Remove(Places())));
    }

    [Fact]
    public void AValueWithoutItsEndMarkComesBackToo()
    {
        UserPath = new(RawValue.ExpandingText, Encoding.Unicode.GetBytes(@"C:\Tools"));
        var before = Picture();
        WindowsShellSetup.Install(Places());
        Assert.EndsWith(@"\shim;C:\Tools", UserPath!.String);
        WindowsShellSetup.Remove(Places());
        Same(before);
    }

    [Fact]
    public void AValueOfAnotherKindIsLeftAlone()
    {
        UserPath = new(3, [1, 2, 3]);
        var before = Picture();
        Assert.Throws<HopperException>(() => WindowsShellSetup.Install(Places()));
        Same(before);
    }

    [Fact]
    public void APathChangedSinceLosesOnlyOurEntry()
    {
        UserPath = RawValue.Of(@"C:\Tools;", RawValue.ExpandingText);
        WindowsShellSetup.Install(Places());
        UserPath = RawValue.Of(UserPath!.String + @"C:\New app;%X%\bin", RawValue.ExpandingText);
        Assert.Contains("Only our folder was taken out", Assert.Single(WindowsShellSetup.Remove(Places())));
        Assert.Equal(@"C:\Tools;C:\New app;%X%\bin", UserPath!.String);
        Assert.False(Path.Exists(Path.GetDirectoryName(Shim)));
    }

    // MARK: A `claude` in the PATH of the whole PC

    public static TheoryData<string, byte[]?, byte[]?> Files()
    {
        var utf8 = new UTF8Encoding(false);
        byte[] Mark(Encoding e, string text) => [.. e.GetPreamble(), .. e.GetBytes(text)];
        return new()
        {
            { "missing", null, null },
            { "empty", [], [] },
            { "plain", utf8.GetBytes("function hi { 'שלום' }\r\n"), utf8.GetBytes("alias ll='ls -l'\n# שלום\n") },
            { "no line end", utf8.GetBytes("$a = 1\r\n$b = 2"), utf8.GetBytes("export A=1") },
            { "with a mark", Mark(new UTF8Encoding(true), "$a = 'ü'\r\n"), utf8.GetBytes("export A=1\r\nexport B=2\r\n") },
            { "utf-16", Mark(Encoding.Unicode, "$a = 'ü'\r\n"), utf8.GetBytes("\n\n") },
            { "utf-16 big", Mark(Encoding.BigEndianUnicode, "$a = 'ü'"), utf8.GetBytes("x=1\n") },
            { "old code page", [(byte)'#', 0xFC, 0xE9, 13, 10], [(byte)'#', 0xFC, 0x80, 0xFF, 10] },
        };
    }

    /// <summary>A profile that was moved here from another folder has only rights of its own, none that its folder passes on.</summary>
    [Fact]
    public void AProfileFromAnotherFolderKeepsItsRights()
    {
        MachineClaude();
        var from = Directory.CreateDirectory(Path.Combine(root, "from"));
        var closed = new System.Security.AccessControl.DirectorySecurity();
        closed.SetAccessRuleProtection(true, false);
        closed.AddAccessRule(new(System.Security.Principal.WindowsIdentity.GetCurrent().User!, System.Security.AccessControl.FileSystemRights.FullControl, System.Security.AccessControl.AccessControlType.Allow));
        from.SetAccessControl(closed);
        File.WriteAllText(Path.Combine(from.FullName, "p.ps1"), "function a {}");
        Directory.CreateDirectory(Path.GetDirectoryName(Profile)!);
        File.Move(Path.Combine(from.FullName, "p.ps1"), Profile);
        from.Delete();
        var before = Picture();
        Assert.DoesNotContain("(I)", Run("icacls.exe", [Profile]));
        WindowsShellSetup.Install(Places());
        Assert.DoesNotContain("(I)", Run("icacls.exe", [Profile]));
        WindowsShellSetup.Remove(Places());
        Same(before);
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void ShellFilesComeBackByteForByte(string what, byte[]? profile, byte[]? rc)
    {
        var real = MachineClaude();
        UserPath = RawValue.Of(@"C:\Tools", RawValue.Text);
        if (profile is not null) Put(Profile, profile);
        if (rc is not null) Put(Rc, rc);
        // Windows sets the archive mark with every write, so it is there from the start.
        if (profile is not null) File.SetAttributes(Profile, FileAttributes.Hidden | FileAttributes.Archive);
        var before = Picture();

        var plan = WindowsShellSetup.Plan(Places());
        Same(before);
        Assert.False(plan.On);
        Assert.Equal(5, plan.Changes.Count);
        Assert.Equal($"Makes {Command}, the same program under its own name, so that you can type sessionhopper in every new terminal.", plan.Changes[1]);
        Assert.Contains("that alone does not change what claude starts", plan.Changes[2]);
        Assert.EndsWith("Type sessionhopper there instead.", plan.Shells[0].Sentence);
        Assert.Equal([("Command Prompt", real, real, false), ("Windows PowerShell", real, Shim, true), ("Git Bash", real, Shim, true)],
            plan.Shells.Select(s => (s.Shell, s.Before, s.After, s.Wrapped)));

        WindowsShellSetup.Install(Places());
        Assert.Equal(plan.Shells.Select(s => (s.Shell, s.After)), WindowsShellSetup.NewShellFinds(Places()));
        var on = WindowsShellSetup.Plan(Places());
        Assert.True(on.On, what);
        Assert.Empty(on.Changes);
        if (profile is not null)
        {
            Assert.Equal(profile, File.ReadAllBytes(Profile)[..profile.Length]);
            Assert.True(File.GetAttributes(Profile).HasFlag(FileAttributes.Hidden));
        }

        Assert.Equal(["Everything is back exactly as it was before."], WindowsShellSetup.Remove(Places()));
        Same(before);
        Assert.Equal(profile is not null, Directory.Exists(Path.Combine(root, "cloud")));
    }

    private static void Put(string path, byte[] data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, data);
    }

    [Fact]
    public void AFileChangedSinceLosesOnlyOurLine()
    {
        MachineClaude();
        Put(Profile, Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("$a = 1\r\n")).ToArray());
        Put(Rc, "a=1\n"u8.ToArray());
        WindowsShellSetup.Install(Places());
        File.AppendAllText(Profile, "$b = 'ü'\r\n", new UnicodeEncoding(false, false));
        File.WriteAllText(Rc, "first=0\n" + File.ReadAllText(Rc) + "last=9\n");
        var said = WindowsShellSetup.Remove(Places());
        Assert.Equal(2, said.Count);
        Assert.All(said, s => Assert.Contains("Only our line was taken out", s));
        Assert.Equal("$a = 1\r\n$b = 'ü'\r\n", File.ReadAllText(Profile));
        Assert.Equal("first=0\na=1\nlast=9\n", File.ReadAllText(Rc));
    }

    [Fact]
    public void AFileWeMadeStaysWhenTheUserWroteIntoIt()
    {
        MachineClaude();
        WindowsShellSetup.Install(Places());
        File.AppendAllText(Profile, "$mine = 1\r\n");
        File.WriteAllText(Path.Combine(root, "cloud", "Documents", "letter.txt"), "x");
        WindowsShellSetup.Remove(Places());
        Assert.Equal("$mine = 1\r\n", File.ReadAllText(Profile));
        Assert.False(File.Exists(Path.Combine(Home, ".bash_profile")));
        Assert.True(File.Exists(Path.Combine(root, "cloud", "Documents", "letter.txt")));
    }

    [Theory]
    [InlineData("function claude { & claude.exe --model opus @args }", "claude() { command claude --model opus \"$@\"; }")]
    [InlineData("Set-Alias -Name claude C:\\my\\claude.exe", "alias claude='claude --verbose'")]
    public void TheUsersOwnClaudeIsNeverReplaced(string ps, string bash)
    {
        var real = MachineClaude();
        Put(Path.Combine(Path.GetDirectoryName(Profile)!, "profile.ps1"), Encoding.UTF8.GetBytes("# x\r\n" + ps + "\r\n"));
        Put(Path.Combine(Home, ".bash_profile"), Encoding.UTF8.GetBytes(". ~/.bashrc\n" + bash + "\n"));
        Put(Rc, "a=1\n"u8.ToArray());
        var before = Picture();
        var plan = WindowsShellSetup.Plan(Places());
        Assert.Equal(3, plan.Changes.Count);  // our program under two names, and PATH
        Assert.Equal($"Git Bash: claude is something you defined yourself there ({Path.Combine(Home, ".bash_profile")}, line 2). It stays as it is. The claude it calls is still {real}. To use AgentsSessionHopper there, let it call \"{Shim.Replace('\\', '/')}\".", plan.Shells[2].Sentence);
        Assert.Equal([false, false, false], plan.Shells.Select(s => s.Wrapped));
        WindowsShellSetup.Install(Places());
        Assert.False(File.Exists(Profile));
        Assert.Equal("a=1\n", File.ReadAllText(Rc));
        WindowsShellSetup.Remove(Places());
        Same(before);
    }

    [Fact]
    public void ClaudeTgIsNotClaude()
    {
        MachineClaude();
        Put(Profile, "function claude-tg { 1 }\r\nSet-Alias claude2 x\r\n"u8.ToArray());
        Put(Rc, "alias claude-tg=x\nmw-claude() { claude; }\n"u8.ToArray());
        Assert.Equal([false, true, true], WindowsShellSetup.Plan(Places()).Shells.Select(s => s.Wrapped));
    }

    [Theory]
    [InlineData("Restricted")]
    [InlineData("AllSigned")]
    public void ARuleThatBlocksProfilesIsSaidAndNothingIsWritten(string policy)
    {
        MachineClaude();
        var plan = WindowsShellSetup.Plan(Places(policy));
        Assert.Contains($"Its rule for scripts ({policy}) keeps it from reading its profile file, so nothing is written there.", plan.Shells[1].Sentence);
        WindowsShellSetup.Install(Places(policy));
        Assert.False(Path.Exists(Path.Combine(root, "cloud")));
    }

    // MARK: Our own programs

    [Fact]
    public void AProgramThatWasThereBeforeStays()
    {
        Setup.LinkShim(Program, Home);
        File.Delete(Command);
        var before = Picture();
        WindowsShellSetup.Install(Places());
        Assert.True(File.Exists(Command));
        WindowsShellSetup.Remove(Places());
        Same(before);
        Assert.True(File.Exists(Shim));
    }

    /// <summary>A copy that runs can only be renamed, not deleted: the setup is off, and that one file waits for the next try.</summary>
    [Fact]
    public void AProgramInUseWaitsInTheRecord()
    {
        File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), Program, overwrite: true);
        var before = Picture();
        WindowsShellSetup.Install(Places());
        File.Delete(Command);
        File.Copy(Program, Command);
        using (var running = Process.Start(new ProcessStartInfo(Command, ["-n", "60", "127.0.0.1"]) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!)
        {
            try { Assert.Contains($"{Command} could not be put back", Assert.Throws<HopperException>(() => WindowsShellSetup.Remove(Places())).Message); }
            finally { running.Kill(); running.WaitForExit(); }
        }
        Assert.Null(UserPath);
        Assert.False(File.Exists(Shim));
        WindowsShellSetup.Remove(Places());
        Same(before);
        Assert.False(File.Exists(Record));
    }

    // MARK: When something fails

    [Fact]
    public void WithoutARecordNothingIsChanged()
    {
        MachineClaude();
        UserPath = RawValue.Of(@"C:\Tools", RawValue.Text);
        Directory.CreateDirectory(Record);  // a folder where the record belongs
        var before = Picture();
        Assert.Contains("nothing was changed", Assert.Throws<HopperException>(() => WindowsShellSetup.Install(Places())).Message);
        Same(before);
        Assert.Equal(0, announced);
    }

    [Fact]
    public void AStepThatFailsTakesTheOthersBack()
    {
        MachineClaude();
        UserPath = RawValue.Of(@"C:\Tools", RawValue.Text);
        Put(Rc, "a=1\n"u8.ToArray());
        File.SetAttributes(Rc, FileAttributes.ReadOnly);  // PowerShell's profile is written before it
        var before = Picture();
        Assert.EndsWith("Everything is back as it was.", Assert.Throws<HopperException>(() => WindowsShellSetup.Install(Places())).Message);
        Same(before);
        Assert.False(File.Exists(Record));
    }

    [Fact]
    public void APlaceThatCannotBePutBackStaysInTheRecord()
    {
        MachineClaude();
        Put(Rc, "a=1\n"u8.ToArray());
        var before = Picture();
        WindowsShellSetup.Install(Places());
        using (new FileStream(Rc, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Contains(".bashrc could not be put back", Assert.Throws<HopperException>(() => WindowsShellSetup.Remove(Places())).Message);
        Assert.Null(UserPath);
        Assert.True(File.Exists(Record));
        WindowsShellSetup.Remove(Places());
        Same(before);
        Assert.False(File.Exists(Record));
    }

    [Fact]
    public void WithoutTheRecordOnlyWhatIsOursGoes()
    {
        MachineClaude();
        UserPath = RawValue.Of(@"C:\Tools", RawValue.Text);
        Put(Rc, "a=1\n"u8.ToArray());
        var before = Picture();
        WindowsShellSetup.Install(Places());
        File.Delete(Record);
        Assert.StartsWith("The note of how it was before is gone", Assert.Single(WindowsShellSetup.Remove(Places())));
        // The folders made for the profile file are not known any more; empty ones stay.
        Assert.False(File.Exists(Profile));
        TestFolders.Remove(Path.Combine(root, "cloud"));
        Same(before);
    }

    [Fact]
    public void AShellThatCameLaterIsAddedAndTheFirstStateStaysTheTruth()
    {
        MachineClaude();
        Put(Rc, "a=1\n"u8.ToArray());
        UserPath = RawValue.Of(@"C:\Tools", RawValue.Text);
        var before = Picture();
        WindowsShellSetup.Install(Places(powershell: false));
        var plan = WindowsShellSetup.Plan(Places());
        Assert.True(plan.On);
        Assert.Contains(Profile, Assert.Single(plan.Changes));
        WindowsShellSetup.Install(Places());
        Assert.True(File.Exists(Profile));
        WindowsShellSetup.Remove(Places());
        Same(before);
    }

    [Fact]
    public void AnotherHomeFolderNeverReachesTheRealPlaces()
    {
        var env = new HopperEnvironment(Home, Path.Combine(root, "state"), Program, vars: new Dictionary<string, string> { ["PATH"] = Environment.GetEnvironmentVariable("PATH")! });
        var real = WindowsShellSetup.ReadValue(Registry.CurrentUser, "Environment", "Path");
        Assert.Contains("SESSIONHOPPER_HOME", Assert.Throws<HopperException>(() => Setup.InstallShell(env)).Message);
        Assert.Contains("SESSIONHOPPER_HOME", Assert.Throws<HopperException>(() => Setup.RemoveShell(env)).Message);
        Assert.True(RawValue.Same(real, WindowsShellSetup.ReadValue(Registry.CurrentUser, "Environment", "Path")));
        Assert.False(Path.Exists(Path.Combine(root, "state")));
    }

    // MARK: Our program under the name `claude`

    [Fact]
    public void TheShimIsTheSameFileAndClaudeIsNeverOurselves()
    {
        Assert.True(WindowsShellSetup.PlaceShims(Program));
        Assert.False(WindowsShellSetup.PlaceShims(Program));
        Assert.True(Os.Files.Same(Shim, Program) && Os.Files.Same(Command, Program));
        Assert.Equal([], Os.Files.OthersWithAccess(Path.GetDirectoryName(Shim)!) ?? ["not known"]);
        Assert.Equal(Program, WindowsShellSetup.ProgramOf(Shim));
        Assert.Equal(Program, WindowsShellSetup.ProgramOf(Command));
        Assert.Equal(Program, WindowsShellSetup.ProgramOf(Program));

        var real = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "real")).FullName, "claude.exe");
        File.WriteAllText(real, "real");
        var vars = new Dictionary<string, string> { ["Path"] = $"{Path.GetDirectoryName(Shim)};{Path.GetDirectoryName(real)}" };
        Assert.Equal(real, Claude.Locate(new HopperEnvironment(Home, root, Program, vars: vars)), ignoreCase: true);
        Assert.Equal(real, Claude.Locate(new HopperEnvironment(Home, root, Shim, vars: vars)), ignoreCase: true);

        // A copy, as on a drive without second names.
        foreach (var shim in new[] { Shim, Command }) { File.Delete(shim); File.Copy(Program, shim); }
        Assert.False(Os.Files.Same(Shim, Program) || Os.Files.Same(Command, Program));
        Assert.True(Claude.IsOurs(Command, new HopperEnvironment(Home, root, Program)));
        Assert.False(WindowsShellSetup.PlaceShims(Program));
        Assert.Equal(real, Claude.Locate(new HopperEnvironment(Home, root, Program, vars: vars)), ignoreCase: true);

        // npm's folder: the program behind claude.cmd.
        var npm = Directory.CreateDirectory(Path.Combine(root, "npm", "npm")).FullName;
        var inside = Path.Combine(Directory.CreateDirectory(Path.Combine(npm, "node_modules", "@anthropic-ai", "claude-code", "bin")).FullName, "claude.exe");
        File.WriteAllText(inside, "real");
        File.WriteAllText(Path.Combine(npm, "claude.cmd"), "@echo off");
        Assert.Equal(inside, Claude.Locate(new HopperEnvironment(Home, root, Program, vars: new Dictionary<string, string> { ["PATH"] = "", ["APPDATA"] = Path.Combine(root, "npm") })), ignoreCase: true);
    }

    [Theory]
    [InlineData(false, "claude.exe")]
    [InlineData(true, "claude.exe")]
    [InlineData(false, "sessionhopper.exe")]
    [InlineData(true, "sessionhopper.exe")]
    public void AnUpdateMakesTheShimNewAlsoWhileASessionRunsFromIt(bool copy, string name)
    {
        var shim = Path.Combine(App, "shim", name);
        File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), Program, overwrite: true);
        WindowsShellSetup.PlaceShims(Program);
        if (copy) { File.Delete(shim); File.Copy(Program, shim); }
        using var running = Process.Start(new ProcessStartInfo(shim, ["-n", "60", "127.0.0.1"]) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        try
        {
            // How an installer replaces a program that runs.
            File.Move(Program, Program + ".old");
            File.WriteAllText(Program, "the next version");
            Assert.True(WindowsShellSetup.PlaceShims(Program));
            Assert.All(new[] { Shim, Command }, f => Assert.Equal("the next version", File.ReadAllText(f)));
        }
        finally { running.Kill(); running.WaitForExit(); }
        File.Delete(Program);
        File.WriteAllText(Program, "and the next");
        WindowsShellSetup.PlaceShims(Program);
        Assert.All(new[] { Shim, Command }, f => Assert.Equal("and the next", File.ReadAllText(f)));
        Assert.Equal(["claude.exe", "sessionhopper.exe"], Directory.GetFiles(Path.GetDirectoryName(Shim)!).Select(f => Path.GetFileName(f)));
    }

    // MARK: The real shells

    /// <summary>Says its own name and its arguments, one per line, and what it was given on its input.</summary>
    private const string Echo = "using System; class P { static void Main(string[] a) { Console.OutputEncoding = new System.Text.UTF8Encoding(false); Console.WriteLine(\"exe=\" + System.Reflection.Assembly.GetEntryAssembly().Location); "
        + "foreach (var x in a) Console.WriteLine(\"arg=\" + x); if (a.Length > 0 && a[0] == \"in\") Console.WriteLine(\"in=\" + Console.In.ReadToEnd().Trim()); } }";

    private string PowerShellExe => Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    private void EchoPrograms(params string[] at)
    {
        var made = Path.Combine(root, "echo.exe");
        Run(PowerShellExe, ["-NoProfile", "-NonInteractive", "-Command", $"Add-Type -TypeDefinition '{Echo}' -OutputAssembly '{made}' -OutputType ConsoleApplication"]);
        Assert.True(File.Exists(made));
        foreach (var file in at) { Directory.CreateDirectory(Path.GetDirectoryName(file)!); File.Copy(made, file, overwrite: true); }
    }

    /// <summary>What Windows gives a new terminal, from the scratch key; the test's folders in place of the user's.</summary>
    private Dictionary<string, string> NewTerminal() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["PATH"] = WindowsShellSetup.ReadValue(key, "machine", "Path")!.Expanded + ";" + UserPath?.Expanded,
        ["PATHEXT"] = ".COM;.EXE;.BAT;.CMD",
        ["HOME"] = Home,
        ["PSModulePath"] = "",
        ["PSExecutionPolicyPreference"] = "",
    };

    private static string Value(string text, string name) => text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith(name + "=", StringComparison.Ordinal))?[(name.Length + 1)..] ?? $"none in: {text}";
    private static IEnumerable<string> Arguments(string text) => text.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("arg=", StringComparison.Ordinal)).Select(l => l[4..]);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryShellStartsWhatWeSay(bool machineHasClaude)
    {
        var real = Path.Combine(root, "machine bin", "claude.exe");
        EchoPrograms(Program, real);
        SetMachine(@"%SystemRoot%\system32;%SystemRoot%\System32\WindowsPowerShell\v1.0" + (machineHasClaude ? ";" + Path.GetDirectoryName(real) : ""));
        UserPath = RawValue.Of(machineHasClaude ? @"C:\Tools" : @"C:\Tools;" + Path.GetDirectoryName(real), RawValue.ExpandingText);
        var gitBash = Os.Processes.UserShell("", HopperEnvironment.Current().Vars).Exe;
        var bash = Path.GetFileName(gitBash) == "bash.exe";
        // A made-up profile is read by dot-sourcing it: the real one's place cannot be moved for a test.
        string[] ps = ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command"];
        var read = $"[Console]::OutputEncoding = New-Object Text.UTF8Encoding $false; if (Test-Path '{Profile}') {{ . '{Profile}' }}; ";

        void Check()
        {
            var env = NewTerminal();
            var finds = WindowsShellSetup.NewShellFinds(Places(bash: bash)).ToDictionary(f => f.Shell, f => f.Path);
            Assert.Equal(finds["Command Prompt"], Value(Run(Path.Combine(Environment.SystemDirectory, "cmd.exe"), ["/d", "/c", "claude"], env), "exe"), ignoreCase: true);
            Assert.Equal(finds["Windows PowerShell"], Value(Run(PowerShellExe, [.. ps, read + "claude"], env), "exe"), ignoreCase: true);
            if (bash) Assert.Equal(finds["Git Bash"], Value(Run(gitBash, ["--login", "-i", "-c", "claude"], env), "exe"), ignoreCase: true);
        }

        void CheckCommand()
        {
            var env = NewTerminal();
            Assert.Equal(Command, Value(Run(Path.Combine(Environment.SystemDirectory, "cmd.exe"), ["/d", "/c", "sessionhopper"], env), "exe"), ignoreCase: true);
            Assert.Equal(Command, Value(Run(PowerShellExe, [.. ps, read + "sessionhopper"], env), "exe"), ignoreCase: true);
            if (bash) Assert.Equal(Command, Value(Run(gitBash, ["--login", "-i", "-c", "sessionhopper"], env), "exe"), ignoreCase: true);
        }

        Check();
        WindowsShellSetup.Install(Places(bash: bash));
        Check();
        CheckCommand();
        Assert.Equal(machineHasClaude ? real : Shim, WindowsShellSetup.NewShellFinds(Places(bash: bash))[0].Path);
        Assert.Equal(Shim, WindowsShellSetup.NewShellFinds(Places(bash: bash))[1].Path);

        // Arguments and input arrive as they were typed.
        var text = Run(PowerShellExe, [.. ps, read + "claude mcp add x -- cmd 'a b' --flag:on; 'piped' | claude in"], NewTerminal());
        Assert.Equal(["mcp", "add", "x", "--", "cmd", "a b", "--flag:on", "in"], Arguments(text));
        Assert.Equal("piped", Value(text, "in"));
        if (bash)
        {
            text = Run(gitBash, ["--login", "-i", "-c", "claude mcp add x -- cmd 'a b' '$HOME'; echo piped | claude in"], NewTerminal());
            Assert.Equal(["mcp", "add", "x", "--", "cmd", "a b", "$HOME", "in"], Arguments(text));
            Assert.Equal("piped", Value(text, "in"));
        }
    }

    /// <summary>Their profile loads it from another file, where reading the profile does not show it: our line then steps back by itself.</summary>
    [Fact]
    public void ALineOfOursGivesWayToAClaudeDefinedElsewhere()
    {
        var real = Path.Combine(root, "machine bin", "claude.exe");
        EchoPrograms(Program, real);
        SetMachine(@"%SystemRoot%\system32;" + Path.GetDirectoryName(real));
        var other = Path.Combine(root, "tools.ps1");
        File.WriteAllText(other, "function claude { 'exe=theirs' }");
        Put(Profile, Encoding.UTF8.GetBytes($". '{other}'\r\n"));
        File.WriteAllText(Path.Combine(root, "tools.sh"), "claude() { echo exe=theirs; }\n");
        Put(Rc, Encoding.UTF8.GetBytes($". '{Path.Combine(root, "tools.sh").Replace('\\', '/')}'\n"));
        WindowsShellSetup.Install(Places());
        Assert.Equal("theirs", Value(Run(PowerShellExe, ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", $". '{Profile}'; claude"], NewTerminal()), "exe"));
        var gitBash = Os.Processes.UserShell("", HopperEnvironment.Current().Vars).Exe;
        if (Path.GetFileName(gitBash) == "bash.exe") Assert.Equal("theirs", Value(Run(gitBash, ["--login", "-i", "-c", "claude"], NewTerminal()), "exe"));
    }

    [Theory]
    [InlineData("it's a $folder `x")]
    [InlineData("משתמש’s ünï")]
    public void OddFolderNamesWorkInBothFiles(string name)
    {
        var shim = Path.Combine(root, name, "claude.exe");
        EchoPrograms(shim);
        Put(Profile, Encoding.ASCII.GetBytes(WindowsShellSetup.PowerShellLine(shim)));
        Assert.True(WindowsShellSetup.PowerShellLine(shim).All(char.IsAscii));
        Assert.Equal(shim, Value(Run(PowerShellExe, ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", $". '{Profile}'; claude"], NewTerminal()), "exe"));
        Put(Rc, Encoding.UTF8.GetBytes(WindowsShellSetup.BashLine(shim) + "\n"));
        var gitBash = Os.Processes.UserShell("", HopperEnvironment.Current().Vars).Exe;
        if (Path.GetFileName(gitBash) == "bash.exe") Assert.Equal(shim, Value(Run(gitBash, ["-i", "-c", "claude"], NewTerminal()), "exe"));
    }

    [Fact]
    public void ThePowerShellsOfThisPcAnswer()
    {
        var facts = WindowsShellSetup.AskPowerShells(Environment.GetEnvironmentVariable("PATH")!, HopperEnvironment.Current().Vars);
        var old = Assert.Single(facts, f => f.Name == "Windows PowerShell");
        Assert.EndsWith(@"\WindowsPowerShell\Microsoft.PowerShell_profile.ps1", old.Profiles[0]);
        Assert.Equal(4, old.Profiles.Length);
        Assert.Contains(old.Policy, new[] { "Restricted", "AllSigned", "RemoteSigned", "Unrestricted", "Bypass" });
    }

    [Theory]
    [InlineData(new[] { ".bashrc", ".bash_profile" }, "test -f ~/.bashrc && . ~/.bashrc", ".bashrc")]
    [InlineData(new[] { ".bashrc", ".bash_profile" }, "export A=1", ".bash_profile")]
    [InlineData(new[] { ".bashrc" }, "", ".bashrc")]
    [InlineData(new[] { ".profile" }, "", ".profile")]
    [InlineData(new string[0], "", ".bash_profile")]
    public void TheFileGitBashReallyReads(string[] there, string text, string file)
    {
        foreach (var f in there) File.WriteAllText(Path.Combine(Home, f), text);
        Assert.Equal(Path.Combine(Home, file), WindowsShellSetup.BashFile(Home));
    }
}
