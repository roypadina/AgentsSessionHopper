namespace SessionHopper.App.Tests;

/// <summary>The menu of the tray icon. Swift's items for updates, feedback, the guide and the support card are not in this app.</summary>
public sealed class StatusMenuTests
{
    [Fact]
    public void TestMenuLayout()
    {
        using var w = Samples.World();
        var menu = w.App.Tray.Menu();
        Assert.Equal(["Open", "Move All Sessions To", "Pause or Resume", "Show Hand-off Log", "-", "Settings…", "Contribute", "About AgentsSessionHopper",
            "Support on Ko-fi ☕", "-", "Quit AgentsSessionHopper"], menu.Select(m => m.Title));
        Assert.Equal("Ctrl+Q", menu[^1].Key);
        Assert.All(menu.Where(m => !m.IsSeparator), m => Assert.True(m.Run is not null || m.Items is not null));
    }

    [Fact]
    public void TestSettingsItemsOpenWindow()
    {
        using var w = Samples.World();
        Item(w.App.Tray.Menu(), "Show Hand-off Log").Run!();
        Assert.Equal("Log", w.App.Settings.Page.Title);
        Item(w.App.Tray.Menu(), "Settings…").Run!();
        Item(w.App.Tray.Menu(), "Open").Run!();
        Item(w.App.Tray.Menu(), "Quit AgentsSessionHopper").Run!();
        w.App.StartedAgain();
        w.App.Tray.Click();
        w.Outside.PressShortcut();
        Assert.Equal(["show Settings", "show Settings", "show Panel", "quit", "show Settings", "toggle panel", "toggle panel"], w.Outside.Did);
    }

    internal static MenuEntry Item(IEnumerable<MenuEntry> menu, string title) => menu.Single(m => m.Title == title);

    /// <summary>A target is off when it is paused or every session is already there; without a session the whole menu is.</summary>
    [Fact]
    public void TestMoveAllMenu()
    {
        using var w = Samples.World();
        w.Store(c => c.Profile("spare")!.PausedUntil = Profile.PausedForever);
        w.Model.Refresh();
        var all = Item(w.App.Tray.Menu(), "Move All Sessions To");
        Assert.True(all.Enabled);
        Assert.Equal(["Personal (61%)", "work (88%)", "spare (–)", "openrouter (–)"], all.Items!.Select(i => i.Title));
        Assert.Equal([true, true, false, true], all.Items!.Select(i => i.Enabled));

        using var none = Samples.Empty();
        var off = Item(none.App.Tray.Menu(), "Move All Sessions To");
        Assert.False(off.Enabled);
        Assert.Equal("No sessions running", off.Tip);
    }

    [Fact]
    public void TestPauseMenu()
    {
        using var w = Samples.World();
        MenuEntry Of(string profile) => Item(w.App.Tray.Menu(), "Pause or Resume").Items!.Single(i => i.Title.EndsWith(profile, StringComparison.Ordinal));
        Assert.Equal(["For 30 Minutes", "For 1 Hour", "For 4 Hours", "Until Its 5-Hour Reset", "Until Its Weekly Reset", "Until I Resume It"], Of("work").Items!.Select(i => i.Title));
        Assert.All(Of("work").Items!, i => Assert.True(i.Enabled));
        // No reset time is known for it yet.
        Assert.Equal([true, true, true, false, false, true], Of("spare").Items!.Select(i => i.Enabled));

        Item(Of("work").Items!, "Until Its 5-Hour Reset").Run!();
        Assert.Equal(Samples.Morning + 5400, w.Stored.Profile("work")!.PausedUntil);
        Assert.Equal("Resume work", Of("work").Title);
        Of("work").Run!();
        Assert.Null(w.Stored.Profile("work")!.PausedUntil);
    }

    /// <summary>The menu is gone when the answer comes, so the panel opens and says it.</summary>
    [Fact]
    public void TestFailureOpensThePanel()
    {
        using var w = Samples.World();
        w.Outside.Refuses = "no browser";
        Item(w.App.Tray.Menu(), "Contribute").Run!();
        Assert.Equal(["show Panel"], w.Outside.Did);
        Assert.Equal("no browser", w.App.Panel.Banner);
    }
}

public sealed class TrayTests
{
    [Fact]
    public void TestTheIconSaysTheMostUrgentFirst()
    {
        using var w = Samples.World();
        Assert.Equal(new TrayIcon(TraySign.Question, 88, Role.Turn), w.App.Tray.Icon);
        foreach (var id in new[] { Samples.App, Samples.Api }) FileIO.Remove(w.Env.Paths.Session(id).Suggest);
        w.Model.Refresh();
        Assert.Equal(new TrayIcon(TraySign.Plain, 88, Role.Turn), w.App.Tray.Icon);
        w.SetLimits("work", 97.4);
        w.Model.Refresh();
        Assert.Equal(new TrayIcon(TraySign.Full, 97, Role.Fix), w.App.Tray.Icon);
        w.SetLimits("work", 10);
        w.Model.Refresh();
        Assert.Equal(new TrayIcon(TraySign.Plain, 61, Role.Ready), w.App.Tray.Icon);
    }

    /// <summary>A profile with a lower limit of its own can be full while another one has the higher number.</summary>
    [Fact]
    public void TestAFullProfileWinsOverAHigherNumber()
    {
        using var w = Samples.World();
        w.Store(c => (c.Profile("personal")!.SuggestThreshold, c.Profile("personal")!.HardThreshold) = (50, 60));
        w.Model.Refresh();
        Assert.Equal((88, Role.Fix), (w.App.Tray.Icon.Number!.Value, w.App.Tray.Icon.Role));
        Assert.EndsWith("a profile is full", w.App.Tray.Spoken);
    }

    [Fact]
    public async Task TestEachWayToShowUsage()
    {
        using var w = Samples.World();
        var usage = w.App.Settings.General.TrayUsage;
        Assert.Equal("AgentsSessionHopper\nPersonal 61% · work 88%\nA session needs you", w.App.Tray.Tip);
        Assert.Equal("AgentsSessionHopper, fullest profile 88 percent, a session needs you", w.App.Tray.Spoken);
        await usage.Set((int)TrayMode.EachActive);
        Assert.Null(w.App.Tray.Icon.Number);
        Assert.Equal(Role.Turn, w.App.Tray.Icon.Role);
        Assert.Equal("AgentsSessionHopper, Personal 61 percent, work 88 percent, a session needs you", w.App.Tray.Spoken);
        await usage.Set((int)TrayMode.Chosen);
        Assert.Equal("AgentsSessionHopper\nA session needs you", w.App.Tray.Tip);
        await ((ToggleLine)w.App.Settings.General.Groups[2].Lines.Single(l => l.Title == "spare")).Set(true);
        Assert.Equal("AgentsSessionHopper\nspare –\nA session needs you", w.App.Tray.Tip);
        Assert.Equal("AgentsSessionHopper, spare unknown, a session needs you", w.App.Tray.Spoken);
        await usage.Set((int)TrayMode.Off);
        Assert.Null(w.App.Tray.Icon.Number);
        Assert.Contains("work 88%", w.App.Tray.Tip);  // the profiles are always in the tip
    }

    [Fact]
    public void TestALongTipIsCutToWhatWindowsShows()
    {
        using var w = Samples.World();
        w.Store(c =>
        {
            for (var i = 0; i < 40; i++) c.Profiles.Add(new($"customer-{i:00}-with-a-long-name", w.Home($".claude-{i}"), true));
        });
        for (var i = 0; i < 40; i++) w.AddSession($"s{i:00}", $"customer-{i:00}-with-a-long-name", w.Home("x"));
        w.Model.Refresh();
        Assert.True(w.App.Tray.Tip.Length <= TrayModel.TipLength);
        Assert.Matches(@"\+\d+ more\nA session needs you\z", w.App.Tray.Tip);
    }

    [Fact]
    public void TestShortNames()
    {
        Assert.Equal("P", TrayModel.ShortName("Personal", ["Personal", "work"]));
        Assert.Equal("wor", TrayModel.ShortName("work", ["work", "Wohnung"]));
        Assert.Equal("custom", TrayModel.ShortName("customer-1", ["customer-1", "customer-2"]));
        Assert.Equal("ab", TrayModel.ShortName("ab", ["ab", "abc"]));
        Assert.Equal("", TrayModel.ShortName("", [""]));
    }

    /// <summary>It tells only when the icon or the tip is another one: Windows redraws it each time.</summary>
    [Fact]
    public async Task TestTellsOnlyOfAChange()
    {
        using var w = Samples.World();
        var told = 0;
        w.App.Tray.PropertyChanged += (_, _) => told++;
        await w.App.Settings.HandOff.MoveWithoutAsking.Set(true);
        Assert.Equal(0, told);
        w.SetLimits("work", 90);
        w.Model.Refresh();
        Assert.Equal(1, told);
    }
}
