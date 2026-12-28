using System.Text.Json.Nodes;
using SessionHopper.Platform;

namespace SessionHopper.Tests;

public sealed class PluginShareTests
{
    [Fact]
    public void TestJsonComparisonDoesNotTreatBooleansAsNumbers()
    {
        Assert.True(PluginShare.Same(JsonNode.Parse("""{"a":true,"b":false}"""), JsonNode.Parse("""{"b":false,"a":true}""")));
        Assert.False(PluginShare.Same(JsonNode.Parse("true"), JsonNode.Parse("1")));
    }
}

public sealed class PluginShareLaterTests : IDisposable
{
    private readonly AlertTestFolder box = new();

    public void Dispose() => box.Dispose();

    private HopperConfig Setup()
    {
        var config = new HopperConfig { Profiles = new[] { "base", "two", "three" }.Select(box.Profile).ToList() };
        FileIO.Write("""{"enabledPlugins":{"a@m":true,"b@m":false},"extraKnownMarketplaces":{"m":{"source":{"source":"github","repo":"x/y"}}},"model":"opus"}""",
            Path.Combine(box.Root, "base", "settings.json"));
        FileIO.Write("""{"enabledPlugins":{"c@m":true,"gone@m":true},"model":"sonnet","env":{"KEEP":"1"}}""",
            Path.Combine(box.Root, "two", "settings.json"));
        var root = Path.Combine(box.Root, "base", "plugins");
        var installed = new JsonObject
        {
            ["plugins"] = new JsonObject
            {
                ["a@m"] = new JsonArray(new JsonObject { ["installPath"] = Path.Combine(root, "cache", "m", "a", "1") }),
                ["c@m"] = new JsonArray(new JsonObject { ["installPath"] = Path.Combine(root, "cache", "m", "c", "1") })
            }
        };
        FileIO.Write(FileIO.Sorted(installed), Path.Combine(root, "installed_plugins.json"));
        return config;
    }

    private JsonObject Json(params string[] path) => FileIO.JsonObject(FileIO.Read(Path.Combine([box.Root, .. path]))) ?? new();

    [Fact]
    public void AKeyThatIsThereTwiceDoesNotEndTheStart()
    {
        var c = Setup();
        PluginShare.Set(true, "two", ref c);
        var settings = Path.Combine(box.Root, "two", "settings.json");
        FileIO.Write(FileIO.ReadString(settings)!.Replace("\"KEEP\"", "\"KEEP\": \"0\", \"KEEP\""), settings);
        FileIO.Write("""{"enabledPlugins":{"a@m":false,"a@m":true},"env":{"X":"1","X":"2"}}""", Path.Combine(box.Root, "base", "settings.json"));
        PluginShare.Sync(c);
        Assert.Equal("1", FileIO.Str(FileIO.Obj(Json("two", "settings.json"), "env"), "KEEP"));
        Assert.True(FileIO.Bool(FileIO.Obj(Json("two", "settings.json"), "enabledPlugins"), "a@m"));
    }

    [Fact]
    public void TestShareWritesTheEnvKeyAndSyncsTheOnOffList()
    {
        var c = Setup();
        PluginShare.Set(true, "two", ref c);
        Assert.True(c.Profile("two")?.SharePlugins);
        var env = FileIO.Obj(Json("two", "settings.json"), "env");
        Assert.Equal(Path.Combine(box.Root, "base", "plugins"), FileIO.Str(env, PluginShare.EnvVar));
        Assert.Equal("1", FileIO.Str(env, "KEEP"));
        Assert.NotEmpty(PluginShare.Problems(c));

        Assert.Contains(PluginShare.Sync(c), line => line.Contains("c@m", StringComparison.Ordinal));
        var baseOn = FileIO.Obj(Json("base", "settings.json"), "enabledPlugins");
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"a@m":true,"b@m":false,"c@m":true}"""), baseOn));
        var two = Json("two", "settings.json");
        Assert.True(JsonNode.DeepEquals(baseOn, two["enabledPlugins"]));
        Assert.NotNull(two["extraKnownMarketplaces"]);
        Assert.Equal("sonnet", FileIO.Str(two, "model"));
        Assert.Null(Json("three", "settings.json")["enabledPlugins"]);
        Assert.Empty(PluginShare.Problems(c));

        PluginShare.Set(false, "two", ref c);
        Assert.Null(FileIO.Str(FileIO.Obj(Json("two", "settings.json"), "env"), PluginShare.EnvVar));
        Assert.Null(c.Profile("two")?.SharePlugins);
    }

    [Fact]
    public void TestBaseAndInvalidSettingsAreRefused()
    {
        var c = Setup();
        Assert.Throws<HopperException>(() => PluginShare.Set(true, "base", ref c));
        var bad = Path.Combine(box.Root, "three", "settings.json");
        FileIO.Write("{not json", bad);
        Assert.Throws<HopperException>(() => PluginShare.Set(true, "three", ref c));
        Assert.Equal("{not json", FileIO.ReadString(bad));
    }

    [Fact]
    public void TestInstallOutsideTheRootIsReported()
    {
        var c = Setup();
        PluginShare.Set(true, "two", ref c);
        PluginShare.Sync(c);
        FileIO.Write("""{"plugins":{"a@m":[{"installPath":"/elsewhere/a"}]}}""",
            Path.Combine(box.Root, "base", "plugins", "installed_plugins.json"));
        Assert.Contains(PluginShare.Problems(c), line => line.Contains("outside", StringComparison.Ordinal));
    }

    [Fact]
    public void TestBaseStaysPutWhenProfilesAreReordered()
    {
        var c = Setup();
        PluginShare.Set(true, "two", ref c);
        c.Profiles = [c.Profiles[2], c.Profiles[1], c.Profiles[0]];
        Assert.Equal("base", PluginShare.Base(c)?.Name);
        Assert.Equal(["two"], PluginShare.Sharing(c).Select(p => p.Name));
    }

    [Fact]
    public void TestUnreadableBaseSettingsStopsTheSync()
    {
        var c = Setup();
        PluginShare.Set(true, "two", ref c);
        PluginShare.Sync(c);
        var before = Json("two", "settings.json")["enabledPlugins"];
        FileIO.Write("", Path.Combine(box.Root, "base", "settings.json"));
        Assert.Contains("not a JSON object", PluginShare.Sync(c).First());
        Assert.True(JsonNode.DeepEquals(before, Json("two", "settings.json")["enabledPlugins"]));
    }

    [Fact]
    public void TestSymlinkedSettingsStayALinkAndABackupIsKept()
    {
        var c = Setup();
        var target = Path.Combine(box.Root, "two-real.json");
        var link = Path.Combine(box.Root, "two", "settings.json");
        var original = FileIO.Read(link);
        File.Move(link, target);
        HookInstallerLaterTests.CreateFileLink(link, target);
        var backup = PluginShare.Set(true, "two", ref c, Path.Combine(box.Root, "backups"));
        Assert.NotNull(backup);
        Assert.Equal(original, FileIO.Read(backup));
        Assert.NotNull(Os.Files.LinkTarget(link));
        Assert.NotNull(FileIO.Str(FileIO.Obj(Json("two-real.json"), "env"), PluginShare.EnvVar));
        Assert.Contains(PluginShare.Sync(c), line => line.StartsWith("two:", StringComparison.Ordinal) && line.Contains("gone@m", StringComparison.Ordinal));
    }
}
