namespace SessionHopper.App.Tests;

/// <summary>Which pop-up shows, in what form and for how long: whole stories, with a clock of their own.</summary>
public sealed class PopupQueueTests
{
    private static void Alert(SampleWorld w, string kind, string profile = "work", bool mac = true, string? to = null, string id = "")
    {
        Alerts.Append(new AlertRecord(id.Length > 0 ? id : $"{kind}-{profile}-{w.Outside.Now}", "", kind, profile, $"{kind} title", "body", mac, false, to), w.Env.Paths);
        w.Model.Refresh();
    }

    /// <summary>A world whose two sessions ask nothing.</summary>
    private static SampleWorld Quiet()
    {
        var w = Samples.World();
        foreach (var id in new[] { Samples.App, Samples.Api }) FileIO.Remove(w.Env.Paths.Session(id).Suggest);
        w.Model.Refresh();
        Assert.Null(w.App.Popups.Single);
        return w;
    }

    [Fact]
    public void TestAQuestionComesOnceForAllItsSessions()
    {
        using var w = Samples.World();
        var p = w.App.Popups;
        Assert.Equal(("ask|work", AlertStyle.Handoff, true), (p.Single!.Key, p.Single.Shape, p.Single.Open));
        Assert.Equal("work is near its usage limit", p.Single.Content.Title);
        Assert.Equal(1, w.Outside.Sounds);
        Assert.StartsWith("Near limit: work is near its usage limit. Continue these 2 conversations", Assert.Single(w.Outside.Announced));
        w.Model.Refresh();
        Assert.Equal(1, w.Outside.Sounds);  // it is there already
        w.Outside.Advance(600);
        Assert.NotNull(p.Single);  // a question stays until it is answered
    }

    [Fact]
    public async Task TestAnAnswerClosesItAndIsForEverySession()
    {
        using var w = Samples.World();
        Assert.True((await w.App.Popups.Press("ask|work", PopupRole.Move)).Worked);
        Assert.Null(w.App.Popups.Single);
        Assert.All(w.Model.Snapshot.SessionsOn("work"), s => Assert.Equal("personal", s.Pending!.To));
        Assert.True((await w.App.Popups.Press("ask|work", PopupRole.Move)).Worked);  // pressed twice: nothing
    }

    [Fact]
    public async Task TestAFailedAnswerComesBackAndSaysWhy()
    {
        using var w = Samples.World();
        w.Store(c => c.Profile("personal")!.PausedUntil = FileIO.Now() + 1e7);
        var outcome = await w.App.Popups.Press("ask|work", PopupRole.Move);
        Assert.Equal("personal is paused (sessionhopper profiles unpause personal)", outcome.Problem);
        Assert.Equal(outcome.Problem, w.App.Popups.Single!.Content.Detail);
        w.Model.Refresh();
        Assert.Equal(outcome.Problem, w.App.Popups.Single!.Content.Detail);  // the next look does not wipe it away
        await w.App.Popups.Press("ask|work", PopupRole.NotNow);
        Assert.Null(w.App.Popups.Single);
    }

    /// <summary>A look that began before the press still has the question.</summary>
    [Fact]
    public void TestAnAnsweredQuestionDoesNotFlashUpAgain()
    {
        using var w = Samples.World();
        Assert.Equal(1, w.Outside.Sounds);
        w.Outside.HoldWork = true;
        w.Model.Refresh();
        _ = w.App.Popups.Press("ask|work", PopupRole.Move);
        w.Outside.Release();
        Assert.Null(w.App.Popups.Single);
        Assert.Equal(1, w.Outside.Sounds);
        // The next question of the same profile is a new one.
        Control.CancelMove(Samples.Api, w.Env);
        FileIO.Encode(new Suggestion("work", "personal", 88, "threshold"), w.Env.Paths.Session(Samples.Api).Suggest);
        w.Model.Refresh();
        Assert.Equal("ask|work", w.App.Popups.Single?.Key);
        Assert.Equal(2, w.Outside.Sounds);
    }

    [Fact]
    public void TestAQuestionAnsweredElsewhereOrTurnedOffCloses()
    {
        using var w = Samples.World();
        _ = w.App.Settings.General.Notifications.Set(false);
        Assert.Null(w.App.Popups.Single);
        _ = w.App.Settings.General.Notifications.Set(true);
        Assert.NotNull(w.App.Popups.Single);
        _ = w.App.Panel.Reply(w.App.Panel.Questions[0].Id, Answer.NotNow);
        Assert.Null(w.App.Popups.Single);
    }

    /// <summary>A warning that became a limit is another case: its own style, sound and announcement.</summary>
    [Fact]
    public void TestAnotherCaseShowsAnew()
    {
        using var w = Samples.World();
        w.Store(c => c.AlertStyles["usage-critical"] = "island");
        FileIO.Encode(new Suggestion("work", "personal", 99, "limit"), w.Env.Paths.Session(Samples.App).Suggest);
        FileIO.Remove(w.Env.Paths.Session(Samples.Api).Suggest);
        w.Model.Refresh();
        Assert.Equal((AlertStyle.Island, "AT LIMIT", true), (w.App.Popups.Single!.Shape, w.App.Popups.Single.Content.Word, w.App.Popups.Single.Open));
        Assert.Equal(2, w.Outside.Sounds);
    }

    [Fact]
    public void TestAlertsOfBeforeTheStartAreNoNews()
    {
        using var w = Samples.World();
        using var second = new SampleWorld(Samples.Morning);
        Alerts.Append(new AlertRecord("old", "", "paid", "work", "t", "b", true, false), second.Env.Paths);
        second.Model.Refresh();
        Assert.Null(second.App.Popups.Single);
        Alert(second, "paid");
        Assert.Equal("paid title", second.App.Popups.Single!.Content.Title);
    }

    [Fact]
    public void TestAnAlertAQuestionAlreadySaysStaysAway()
    {
        using var w = Samples.World();
        Alert(w, "usage-warning");
        Alert(w, "usage-critical", "personal", mac: false);  // not wanted on this computer
        Assert.Equal("ask|work", w.App.Popups.Single!.Key);

        // The other way round: the alert is there first, and the question takes its place.
        using var later = Quiet();
        Alert(later, "usage-warning");
        Assert.Equal("alert|usage-warning|work", later.App.Popups.Single!.Key);
        Assert.Equal("88", later.App.Popups.Single.Content.Badge!.Value);
        FileIO.Encode(new Suggestion("work", "personal", 88, "threshold"), later.Env.Paths.Session(Samples.App).Suggest);
        later.Model.Refresh();
        Assert.Equal("ask|work", later.App.Popups.Single!.Key);
    }

    /// <summary>News closes after 12 seconds, not while the pointer is there or it was clicked: then three seconds later.</summary>
    [Fact]
    public void TestNewsClosesByItself()
    {
        using var w = Quiet();
        Alert(w, "warmup");
        var p = w.App.Popups;
        Assert.Equal((AlertStyle.Island, false), (p.Single!.Shape, p.Single.Open));
        Assert.Equal(0, w.Outside.Sounds - 1);  // news has no sound; the one is the question's from before
        w.Outside.Advance(11);
        p.Pointer(true);
        Assert.True(p.Single!.Open);
        w.Outside.Advance(5);
        Assert.NotNull(p.Single);
        p.Pointer(false);
        w.Outside.Advance(0.2);
        Assert.True(p.Single!.Open);  // leaving counts after 0.3 s
        w.Outside.Advance(0.2);
        Assert.False(p.Single!.Open);
        p.Activate(true);
        Assert.True(p.Single!.Open);  // a click keeps it open too
        w.Outside.Advance(10);
        p.Activate(false);
        w.Outside.Advance(3.1);
        Assert.Null(p.Single);
    }

    [Fact]
    public void TestAPassAcrossTheEdgeDoesNotFlicker()
    {
        using var w = Quiet();
        Alert(w, "paid");
        var p = w.App.Popups;
        p.Pointer(true);
        p.Pointer(false);
        w.Outside.Advance(0.1);
        p.Pointer(true);
        w.Outside.Advance(1);
        Assert.True(p.Single!.Open);
    }

    [Fact]
    public async Task TestTwoBecomeAGroupAndBack()
    {
        using var w = Quiet();
        var p = w.App.Popups;
        Alert(w, "paid", "openrouter");
        Alert(w, "no-room", "work");
        Assert.Null(p.Single);
        Assert.Equal("2 alerts", p.Group!.Title);
        Assert.Equal(["no-room title", "paid title"], p.Group.Rows.Select(r => r.Content.Title));  // the newest first
        Assert.Equal([true, false], p.Group.Rows.Select(r => r.Open));  // no room is urgent
        var height = p.Group.Height;
        p.Toggle("alert|paid|openrouter");
        Assert.True(p.Group.Rows[1].Open);
        Assert.True(p.Group.Height > height);
        Assert.Equal(("Expanded", "Click to collapse", "Dismiss paid title"), (p.Group.Rows[1].SpokenValue, p.Group.Rows[1].ToggleTip, p.Group.Rows[1].CloseName));
        await p.Press("alert|no-room|work", PopupRole.Ok);
        Assert.Equal("alert|paid|openrouter", p.Single!.Key);
        Assert.Null(p.Group);
    }

    /// <summary>Under the pointer the window keeps its form; it changes when the pointer has left.</summary>
    [Fact]
    public void TestTheFormHoldsUnderThePointer()
    {
        using var w = Quiet();
        var p = w.App.Popups;
        Alert(w, "paid", "openrouter");
        p.Pointer(true);
        Alert(w, "no-room");
        Assert.Equal("alert|paid|openrouter", p.Single!.Key);
        p.Pointer(false);
        w.Outside.Advance(0.4);
        Assert.Equal(2, p.Group!.Rows.Count);
        p.Pointer(true);
        _ = p.Press("alert|paid|openrouter", PopupRole.Ok);
        Assert.Equal("1 alert", p.Group!.Title);
        p.Pointer(false);
        w.Outside.Advance(0.4);
        Assert.NotNull(p.Single);
    }

    [Fact]
    public async Task TestAlwaysExpanded()
    {
        using var w = Quiet();
        Alert(w, "paid", "openrouter");
        Alert(w, "memory");
        await w.App.Settings.Alerts.GroupRows.Set(1);
        Assert.All(w.App.Popups.Group!.Rows, r => Assert.True(r.Open && !r.CanToggle));
        w.App.Popups.Toggle("alert|memory|work");
        Assert.All(w.App.Popups.Group!.Rows, r => Assert.True(r.Open));
    }

    /// <summary>What waits under "+N more" does not count its seconds, and "Dismiss All" takes it along.</summary>
    [Fact]
    public void TestTheRestWaitsUnderMore()
    {
        using var w = Quiet();
        var p = w.App.Popups;
        Alert(w, "warmup", "personal");
        for (var i = 0; i < 5; i++) Alert(w, "paid", $"p{i}");
        Assert.Equal((5, 1, "+1 more"), (p.Group!.Rows.Count, p.Group.More, p.Group.MoreText));
        w.Outside.Advance(13);
        Assert.Equal("6 alerts", p.Group!.Title);  // its time ran out under "+1 more": it starts again when it shows
        _ = p.Press("alert|paid|p4", PopupRole.Ok);
        Assert.Contains(p.Group!.Rows, r => r.Key == "alert|warmup|personal");
        w.Outside.Advance(13);
        Assert.DoesNotContain(p.Group!.Rows, r => r.Key == "alert|warmup|personal");
        p.DismissAll();
        Assert.Null(p.Group);
        Assert.Null(p.Single);
        p.OpenPanel();
        Assert.Equal("show Panel", w.Outside.Did[^1]);
    }

    [Fact]
    public void TestAShortScreenShowsFewer()
    {
        using var w = Quiet();
        w.Outside.ScreenRoom = 380;
        for (var i = 0; i < 4; i++) Alert(w, "paid", $"p{i}");
        var g = w.App.Popups.Group!;
        Assert.Equal(4, g.Rows.Count + g.More);
        Assert.True(g.More > 0 && g.Height <= 380 - 24);
    }

    /// <summary>Right after waking there may be no screen, and nobody sees a locked one: alerts wait and are not lost.</summary>
    [Fact]
    public void TestWithoutAScreenAlertsWait()
    {
        using var w = Quiet();
        var (sounds, said) = (w.Outside.Sounds, w.Outside.Announced.Count);
        w.Outside.ScreenRoom = null;
        Alert(w, "paid");
        Assert.Null(w.App.Popups.Single);
        Assert.Equal((sounds, said), (w.Outside.Sounds, w.Outside.Announced.Count));
        w.Outside.ScreenRoom = 1000;
        w.Outside.Advance(31);
        Assert.NotNull(w.App.Popups.Single);
        Assert.Equal((sounds + 1, said + 1), (w.Outside.Sounds, w.Outside.Announced.Count));
        _ = w.App.Popups.Press("alert|paid|work", PopupRole.Ok);

        w.Outside.Tell(SystemMoment.Lock);
        Alert(w, "warmup");
        w.Outside.Advance(60);
        Assert.Null(w.App.Popups.Single);
        w.Outside.Tell(SystemMoment.Unlock);
        Assert.NotNull(w.App.Popups.Single);
        w.Outside.Advance(13);
        Assert.Null(w.App.Popups.Single);
    }

    [Fact]
    public async Task TestPreviews()
    {
        using var w = Quiet();
        var (p, alerts) = (w.App.Popups, w.App.Settings.Alerts);
        var paid = alerts.Styles.Single(s => s.Title == "Paid usage started");
        await paid.Button!.Run();
        Assert.Equal((PopupQueue.PreviewKey, AlertStyle.Capsule, false), (p.Single!.Key, p.Single.Shape, p.Single.Open));
        var sounds = w.Outside.Sounds;
        await paid.Set((int)AlertStyle.Hairline);  // an open preview follows, silently
        Assert.Equal((AlertStyle.Hairline, true), (p.Single!.Shape, p.Single.Open));
        Assert.Equal(sounds, w.Outside.Sounds);
        await alerts.Restore.Buttons[0].Run();
        Assert.Equal(AlertStyle.Capsule, p.Single!.Shape);
        await alerts.GroupRows.Button!.Run();
        Assert.Equal(["Moved", "Near limit", "No room"], p.Group!.Rows.Select(r => r.Content.State));
        Assert.Equal(sounds + 1, w.Outside.Sounds);  // one for the three
        w.Outside.Advance(60);
        Assert.NotNull(p.Group);  // a preview stays
        p.DismissAll();
        Assert.Null(p.Group);
        Assert.Equal(3, w.Model.Snapshot.Sessions.Count(s => s.Pending is null));  // its buttons only close it
        await paid.Set((int)AlertStyle.Island);
        Assert.Null(p.Single);  // no preview open: none comes
    }
}
