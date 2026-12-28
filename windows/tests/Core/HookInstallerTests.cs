using System.Text.Json.Nodes;
using SessionHopper.Platform;

namespace SessionHopper.Tests;

public sealed class HookInstallerTests
{
    [Theory]
    [InlineData("/sample tools/sessionhopper", false)]
    [InlineData(@"C:\Sample Tools\sessionhopper.exe", true)]
    public void TestIsOursForBothCommandForms(string executable, bool windows)
    {
        var args = new JsonObject { ["command"] = executable, ["args"] = new JsonArray("hook", "--profile", "sample") };
        var legacy = new JsonObject { ["command"] = HookInstaller.HookCommand(executable, "sample") };
        Assert.True(HookInstaller.IsOurs(args, "hook"));
        Assert.True(HookInstaller.IsOurs(legacy, "hook"));
        Assert.False(HookInstaller.IsOurs(args, "statusline"));
        Assert.False(HookInstaller.IsOurs(new JsonObject { ["command"] = windows ? @"C:\example.exe" : "/example", ["args"] = new JsonArray("hook") }, "hook"));
    }

    [Fact]
    public void TestStatusLineUsesTheClaudeShell()
    {
        const string executable = @"C:\Sample's Tools\sessionhopper.exe";
        Assert.Equal("'C:/Sample'\\''s Tools/sessionhopper.exe' statusline --profile work",
            HookInstaller.WindowsStatusLineCommand(executable, "work", @"C:\Sample\bash.exe"));
        Assert.Equal(@"& 'C:\Sample''s Tools\sessionhopper.exe' statusline --profile work",
            HookInstaller.WindowsStatusLineCommand(executable, "work", @"C:\Sample\pwsh.exe"));
    }
}

public sealed class HookInstallerLaterTests : IDisposable
{
    private const string Original = """
        {"model":"opus","hooks":{"StopFailure":[{"hooks":[{"type":"command","command":"my-alert"}]}],"Stop":[{"hooks":[{"type":"command","command":"x"}]}]},"statusLine":{"type":"command","command":"sample-status","padding":1}}
        """;
    private readonly AlertTestFolder box = new();

    public void Dispose() => box.Dispose();

    private Profile Setup(string name, string? settings = null)
    {
        var profile = box.Profile(name);
        Directory.CreateDirectory(profile.Dir);
        if (settings is not null) FileIO.Write(settings, Path.Combine(profile.Dir, "settings.json"));
        return profile;
    }

    /// <summary>Claude Code takes both: a key that is there twice further inside, and the mark PowerShell 5.1 puts in front.</summary>
    [Fact]
    public void SettingsThatClaudeCodeReadsAreNotBroken()
    {
        var profile = Setup("w", "\uFEFF" + """{"env":{"A":"1","A":"2"}}""");
        HookInstaller.Install(profile, box.Env);
        Assert.True(HookInstaller.IsInstalled(profile));
        Assert.Equal("2", FileIO.Str(FileIO.Obj(FileIO.JsonObject(FileIO.Read(Path.Combine(profile.Dir, "settings.json"))), "env"), "A"));
    }

    [Fact]
    public void TestInstallIsIdempotentAndUninstallRestores()
    {
        var profile = Setup("w", Original);
        var env = box.Env;
        var settings = Path.Combine(profile.Dir, "settings.json");
        HookInstaller.Install(profile, env);
        var once = FileIO.Read(settings)!;
        HookInstaller.Install(profile, env);
        Assert.Equal(once, FileIO.Read(settings));
        Assert.True(HookInstaller.IsInstalled(profile));

        var obj = FileIO.JsonObject(once)!;
        var sl = FileIO.Obj(obj, "statusLine");
        var expected = OperatingSystem.IsWindows()
            ? HookInstaller.WindowsStatusLineCommand(env.SelfPath, "w", Os.Processes.UserShell("", env.Vars).Exe)
            : $"'{env.SelfPath}' statusline --profile w";
        Assert.Equal(expected, FileIO.Str(sl, "command"));
        Assert.Equal(1, FileIO.Num(sl, "padding"));
        var failures = FileIO.Arr(FileIO.Obj(obj, "hooks"), "StopFailure")!;
        Assert.Equal(2, failures.Count);
        var ours = (JsonObject)FileIO.Arr((JsonObject)failures[1]!, "hooks")![0]!;
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(env.SelfPath, FileIO.Str(ours, "command"));
            Assert.True(JsonNode.DeepEquals(new JsonArray("hook", "--profile", "w"), ours["args"]));
        }
        Assert.Equal("sample-status", FileIO.Str(FileIO.JsonObject(FileIO.Read(env.Paths.SavedStatusLine("w"))), "command"));

        HookInstaller.Uninstall(profile, env);
        Assert.True(JsonNode.DeepEquals(FileIO.JsonObject(Original), FileIO.JsonObject(FileIO.Read(settings))));
        Assert.False(HookInstaller.IsInstalled(profile));
        var backups = Directory.GetFiles(env.Paths.BackupsDir);
        Assert.NotEmpty(backups);
        Assert.Equal(3, backups.Length);
        Assert.Contains(backups, path => FileIO.ReadString(path) == Original);
    }

    [Fact]
    public void TestInstallWithoutSettingsAndUninstallLeavesEmptyObject()
    {
        var profile = Setup("n");
        HookInstaller.Install(profile, box.Env);
        HookInstaller.Uninstall(profile, box.Env);
        Assert.Empty(FileIO.JsonObject(FileIO.Read(Path.Combine(profile.Dir, "settings.json")))!);
    }

    [Fact]
    public void TestTracesAreFoundWithoutTheStatusLineAndInABrokenFile()
    {
        var profile = Setup("t", "{\"statusLine\":{\"type\":\"command\",\"command\":\"sample-status\"}}");
        var settings = Path.Combine(profile.Dir, "settings.json");
        Assert.False(HookInstaller.HasTraces(profile));
        HookInstaller.Install(profile, box.Env);
        Assert.True(HookInstaller.HasTraces(profile));
        // The user chose another status line since.
        var obj = FileIO.JsonObject(FileIO.Read(settings))!;
        obj["statusLine"] = new JsonObject { ["type"] = "command", ["command"] = "another" };
        FileIO.Write(obj.ToJsonString(), settings);
        Assert.False(HookInstaller.IsInstalled(profile));
        Assert.True(HookInstaller.HasTraces(profile));
        HookInstaller.Uninstall(profile, box.Env);
        Assert.False(HookInstaller.HasTraces(profile));
        Assert.Equal("another", FileIO.Str(FileIO.Obj(FileIO.JsonObject(FileIO.Read(settings)), "statusLine"), "command"));

        FileIO.Write("{ broken \"command\": \"C:/x/sessionhopper.exe\"", settings);
        Assert.True(HookInstaller.HasTraces(profile));
        FileIO.Write("{ broken", settings);
        Assert.False(HookInstaller.HasTraces(profile));
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("[]")]
    public void TestRefusesBrokenSettings(string broken)
    {
        var profile = Setup("b", broken);
        Assert.Throws<HopperException>(() => HookInstaller.Install(profile, box.Env));
        Assert.Throws<HopperException>(() => HookInstaller.Uninstall(profile, box.Env));
        Assert.Equal(broken, FileIO.ReadString(Path.Combine(profile.Dir, "settings.json")));
        Assert.False(Directory.Exists(box.Env.Paths.BackupsDir));
    }

    [Fact]
    public void TestLinkAndOtherHooksInItsGroupSurvive()
    {
        var profile = Setup("linked");
        var target = Path.Combine(box.Root, "linked-settings.json");
        FileIO.Write("""
            {"hooks":{"StopFailure":[{"matcher":"*","hooks":[{"type":"command","command":"sample-command"},{"type":"command","command":"sessionhopper hook --profile old"}]}]}}
            """, target);
        var link = Path.Combine(profile.Dir, "settings.json");
        CreateFileLink(link, target);

        HookInstaller.Install(profile, box.Env);
        Assert.NotNull(Os.Files.LinkTarget(link));
        HookInstaller.Uninstall(profile, box.Env);
        Assert.NotNull(Os.Files.LinkTarget(link));
        var group = Assert.IsType<JsonObject>(Assert.Single(FileIO.Arr(FileIO.Obj(FileIO.JsonObject(FileIO.Read(target)), "hooks"), "StopFailure")!));
        Assert.Equal("*", FileIO.Str(group, "matcher"));
        var hook = Assert.IsType<JsonObject>(Assert.Single(FileIO.Arr(group, "hooks")!));
        Assert.Equal("sample-command", FileIO.Str(hook, "command"));
    }

    internal static void CreateFileLink(string link, string target)
    {
        try { File.CreateSymbolicLink(link, target); }
        catch (Exception e) when (OperatingSystem.IsWindows() && e is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("This Windows test account cannot create file symlinks.");
        }
    }
}
