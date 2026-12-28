namespace SessionHopper.Tests;

public sealed class AlertStyleTests
{
    [Fact]
    public void TestDefaultLadder()
    {
        var config = new HopperConfig();
        Assert.Equal(AlertStyle.Handoff, config.AlertStyle("switch"));
        Assert.Equal(AlertStyle.Island, config.AlertStyle("warmup"));
        Assert.Equal(AlertStyle.Capsule, config.AlertStyle("paid"));
        Assert.Equal(AlertStyle.Handoff, config.AlertStyle("usage-warning"));
        Assert.Equal(AlertStyle.Handoff, config.AlertStyle("usage-critical"));
        Assert.Equal(AlertStyle.Handoff, config.AlertStyle("no-room"));
        Assert.Equal(AlertStyle.Handoff, config.AlertStyle("test"));
        Assert.Equal(AlertStyle.Handoff, config.AlertStyle("bogus"));
    }

    [Fact]
    public void TestQuestionKind()
    {
        Assert.Equal(AlertKind.UsageWarning, AlertKind.ForQuestion("threshold", true));
        Assert.Equal(AlertKind.UsageCritical, AlertKind.ForQuestion("limit", true));
        Assert.Equal(AlertKind.UsageCritical, AlertKind.ForQuestion("login", true));
        Assert.Equal(AlertKind.NoRoom, AlertKind.ForQuestion("threshold", false));
        Assert.Equal(AlertKind.NoRoom, AlertKind.ForQuestion("limit", false));
    }

    [Fact]
    public void TestOldConfigLoadsWithLadder()
    {
        var config = HopperConfig.Decode("""{"profiles":[{"name":"a","dir":"/a","exportConfigDir":true}]}"""u8.ToArray());
        Assert.Equal("a", Assert.Single(config.Profiles).Name);
        Assert.Empty(config.AlertStyles);
        Assert.Equal(AlertStyle.Handoff, config.AlertStyle("usage-warning"));
    }

    [Fact]
    public void TestWrongTypeKeepsProfiles()
    {
        var config = HopperConfig.Decode("""{"profiles":[{"name":"a","dir":"/a","exportConfigDir":true}],"alertStyles":"island"}"""u8.ToArray());
        Assert.Equal("a", Assert.Single(config.Profiles).Name);
        Assert.Empty(config.AlertStyles);
    }

    [Fact]
    public void TestUnknownValuesFallBack()
    {
        var config = HopperConfig.Decode("""{"alertStyles":{"usage-warning":"hairline","no-room":"classic","bogus":"capsule"}}"""u8.ToArray());
        Assert.Equal(AlertStyle.Hairline, config.AlertStyle("usage-warning"));
        Assert.Equal(AlertStyle.Handoff, config.AlertStyle("no-room"));
        Assert.Equal(AlertStyle.Handoff, config.AlertStyle("switch"));
    }
}

public sealed class AlertStyleFileTests
{
    [Fact]
    public void TestRoundTripAsObject()
    {
        using var sandbox = new ValuesSandbox();
        var paths = sandbox.Env.Paths;
        new HopperConfig { AlertStyles = new() { ["switch"] = "hairline" } }.Save(paths);
        Assert.Equal(AlertStyle.Hairline, HopperConfig.Load(paths).AlertStyle("switch"));
        var obj = FileIO.Obj(FileIO.JsonObject(FileIO.Read(paths.Config)), "alertStyles");
        Assert.NotNull(obj);
        Assert.Single(obj);
        Assert.Equal("hairline", FileIO.Str(obj, "switch"));
    }
}
