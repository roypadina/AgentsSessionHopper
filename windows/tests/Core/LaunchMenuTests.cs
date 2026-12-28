namespace SessionHopper.Tests;

public sealed class LaunchMenuTests
{
    private static readonly string[] Names = ["work", "personal"];

    [Fact]
    public void Parse()
    {
        Assert.Equal(new LaunchMenu.Choice.Wait(), LaunchMenu.Parse("", Names, canWait: true));
        Assert.Null(LaunchMenu.Parse("", Names, canWait: false));   // nothing to wait for
        Assert.Equal(new LaunchMenu.Choice.Wait(), LaunchMenu.Parse(" W\n", Names, canWait: true));
        Assert.Equal(new LaunchMenu.Choice.Force("personal"), LaunchMenu.Parse("2", Names, canWait: true));
        Assert.Equal(new LaunchMenu.Choice.Force("work"), LaunchMenu.Parse("Work", Names, canWait: false));
        Assert.Equal(new LaunchMenu.Choice.Quit(), LaunchMenu.Parse("q", Names, canWait: true));
        Assert.Null(LaunchMenu.Parse("3", Names, canWait: true));
        Assert.Null(LaunchMenu.Parse("0", Names, canWait: true));
    }

    [Fact]
    public void Lines()
    {
        var lines = LaunchMenu.Lines([("work", "5h 99%")], waitLine: null);
        Assert.DoesNotContain(lines, l => l.Contains("  w  "));   // no wait line without a known reset
        Assert.Contains(lines, l => l.Contains("1  start on work anyway") && l.Contains("5h 99%"));
        Assert.Contains(LaunchMenu.Lines([], waitLine: "wait"), l => l.Contains("  w  wait"));
    }
}
