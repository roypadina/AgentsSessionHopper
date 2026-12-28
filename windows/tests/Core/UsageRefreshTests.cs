namespace SessionHopper.Tests;

public sealed class UsageRefreshTests
{
    [Fact]
    public void TestDueIsMissingOrOldClaudeSamplesOnly()
    {
        var config = new HopperConfig
        {
            Profiles = [
                new("fresh", "first", true),
                new("old", "second", true),
                new("none", "third", true),
                new("or", "fourth", true, Gateway.OpenRouter),
            ],
        };
        const double now = 1_000_000;
        ProfileLimits Sample(double age) => new(null, new LimitWindow(97, now + 86400), now - age);

        var due = UsageRefresh.Due(config, new Dictionary<string, ProfileLimits>
        {
            ["fresh"] = Sample(3600), ["old"] = Sample(3 * 86400),
        }, now);
        Assert.Equal(["old", "none"], due.Select(profile => profile.Name));

        var tried = UsageRefresh.Due(config, new Dictionary<string, ProfileLimits>
        {
            ["fresh"] = Sample(3600),
        }, now, new Dictionary<string, double> { ["none"] = now - 600, ["old"] = now - 7 * 3600 });
        Assert.Equal(["old"], tried.Select(profile => profile.Name));
    }
}
