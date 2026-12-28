namespace SessionHopper.App.Tests;

/// <summary>
/// Swift's <c>PopoverFitTests</c>: what is left of them without a window. Not here: <c>PopoverFitMathTests</c> and the window half of
/// <c>cardLeaves</c> (the Mac's menu-bar window grows and never shrinks), <c>PopoverWidthTests</c> (they measure texts in their font: the app's).
/// </summary>
public sealed class PopoverFitTests
{
    /// <summary>An answered question leaves the panel, wherever it was answered, and the rest stays as it was.</summary>
    [Fact]
    public async Task TestPopoverContentHangsFromTopAfterCardLeavesWhileOpen()
    {
        using var w = Samples.World();
        var panel = w.App.Panel;
        var cards = panel.Profiles;
        var told = 0;
        panel.PropertyChanged += (_, _) => told++;
        Assert.True((await panel.Reply(panel.Questions[0].Id, Answer.NotNow)).Worked);
        Assert.Empty(panel.Questions);
        Assert.Equal(cards, panel.Profiles);
        Assert.True(told > 0);
    }

    [Fact]
    public async Task TestPopoverContentHangsFromTopAfterCardLeavesWhileClosed()
    {
        using var w = Samples.World();
        await w.App.Popups.Press("ask|work", PopupRole.NotNow);
        Assert.Empty(w.App.Panel.Questions);
    }
}

public sealed class PanelTests
{
    private static ProfileCard Card(SampleWorld w, string name) => w.App.Panel.Profiles.Single(c => c.Name == name);

    /// <summary>The picture <c>popover.png</c>, in words.</summary>
    [Fact]
    public void TestSamplePanel()
    {
        using var w = Samples.World();
        var panel = w.App.Panel;
        var question = Assert.Single(panel.Questions);
        Assert.Equal("work is near its usage limit (88%). Continue these 2 conversations on Personal?", question.Text);
        Assert.Equal($"2 sessions, 1 working · {w.Env.Tilde(w.Home("Code", "api"))}, {w.Env.Tilde(w.Home("Code", "app"))}", question.Detail);
        Assert.Equal(("Move to Personal at turn end", true), (question.Move, question.CanMove));
        Assert.Equal("Keep these 2 sessions on their profile: no park, no automatic move.", question.HoldTip);

        Assert.Equal([1, 1, 2], panel.Counts.Where(c => c.Count > 0).Select(c => c.Count));
        Assert.Equal("Profiles: 1 near the limit · 1 with room · 2 other", panel.CountsTip);
        Assert.Equal(new[]
        {
            ("Personal", Role.Ready, Symbol.Check, "7d 61%", "1 session"), ("work", Role.Turn, Symbol.Exclamation, "5h 88%", "2 sessions"),
            ("spare", Role.Quiet, Symbol.Question, "–", null), ("openrouter", Role.Quiet, Symbol.Dollar, "–", null),
        }, panel.Profiles.Select(c => (c.Title, c.Role, c.Symbol, c.Usage, c.Sessions)));

        var personal = Card(w, "personal");
        Assert.Equal("me@example.com", personal.Email);
        Assert.Equal("Personal (personal) · 5h 42% · 7d 61% · " + w.Model.Snapshot.Limits["personal"].Note(w.Outside.Now), personal.Tip);
        Assert.Equal("Personal, me@example.com, within its limits, 5-hour usage 42 percent, weekly 61 percent", personal.Spoken);
        Assert.Equal("No usage seen yet", Card(w, "spare").Next);
        Assert.Equal("spare, no usage data yet, 5-hour usage unknown, weekly unknown", Card(w, "spare").Spoken);
        Assert.Equal(("Pay per use", true, "openrouter, pay per use"), (Card(w, "openrouter").Next, Card(w, "openrouter").PayPerUse, Card(w, "openrouter").Spoken));
        Assert.Null(panel.Banner);
        Assert.False(panel.Empty);
    }

    [Fact]
    public void TestHeadlines()
    {
        var c = new HopperConfig { Profiles = [new("a", "/a", true, label: "Work"), new("b", "/b", true, label: "Home")] };
        string Say(string reason, string? to = "b", double? percent = null, string? detail = null, int count = 1) => PanelModel.Headline(new Suggestion("a", to, percent, reason, detail), count, c);
        Assert.Equal("Work's Claude login expired. Continue this conversation on Home?", Say("login"));
        Assert.Equal("Work hit its usage limit (5-hour limit). Continue these 3 conversations on Home?", Say("limit", detail: "5-hour limit", count: 3));
        Assert.Equal("Work hit its usage limit. No other profile has room right now.", Say("limit", to: null));
        Assert.Equal("Work is paused. Continue this conversation on Home?", Say("paused", percent: 100));
        Assert.Equal("Work is near its usage limit (88%). Continue this conversation on Home?", Say("threshold", percent: 87.5));
        Assert.Equal("Work is near its usage limit. Continue this conversation on Home?", Say("threshold"));
        Assert.Equal("Home has room again. Continue this conversation on Home instead of Work (fallback)?", Say(Suggestion.Better));
        Assert.Equal("Work is near its usage limit. No other profile has room right now.", Say(Suggestion.Better, to: null));
    }

    [Fact]
    public void TestDetails()
    {
        static string Same(string p) => p;
        LiveSession S(string folder, bool busy) => new(new SessionRecord(folder, "a", folder), busy);
        Assert.Equal("~/x · working", PanelModel.Detail([S("~/x", true)], Same));
        Assert.Equal("~/x · idle", PanelModel.Detail([S("~/x", false)], Same));
        Assert.Equal("3 sessions · ~/a, ~/b", PanelModel.Detail([S("~/b", false), S("~/a", false), S("~/b", false)], Same));
    }

    /// <summary>The one line that matters next: every case, in the order the Mac asks.</summary>
    [Fact]
    public void TestOutlook()
    {
        using var w = Samples.World();
        var now = w.Outside.Now;
        string Next(string profile, Action<HopperConfig>? change = null)
        {
            if (change is not null) w.Store(change);
            w.Model.Refresh();
            return Card(w, profile).Next;
        }
        string At(double epoch) => ProfileLimits.ResetAt(epoch, now);
        // A session runs there: 61% in the first half of a week reaches the threshold before the reset, 30% does not.
        Assert.StartsWith("At this pace: switch to work ≈ ", Next("personal"));
        w.SetLimits("personal", 10, 30);
        Assert.Equal($"Lasts until {At(now + 300_000)}", Next("personal"));
        w.SetLimits("personal", 42, 61);
        // Past the first threshold the next event is a full plan, at 97%.
        var full = w.Model.Snapshot.Limits["work"].Reaches(97, now)!.Value;
        Assert.Equal($"At this pace: full ≈ {ProfileLimits.Clock(full, now)}", Next("work"));
        // Below it: a move, to the one the policy picks.
        w.SetLimits("work", 80, 30, fiveResets: 5400);
        var at = LimitStore.Read("work", w.Env.Paths)!.Reaches(85, now)!.Value;
        Assert.Equal($"At this pace: switch to Personal ≈ {ProfileLimits.Clock(at, now)}", Next("work"));
        // Nobody to move to: it runs on until it is full.
        w.SetLimits("personal", 98);
        w.SetLimits("spare", 98);
        Assert.StartsWith("At this pace: full ≈ ", Next("work", c => c.GatewayUse = "manual"));
        Assert.Equal($"Full · {At(now + 7200)}", Next("spare"));
        w.SetLimits("spare", 90);
        Assert.Equal($"Near its limit · {At(now + 7200)}", Next("spare"));
        w.SetLimits("spare", 5, age: 1200);
        Assert.Equal("Ready · seen 20 min ago", Next("spare"));
        // No reset time: only that it has room.
        LimitStore.Write(new ProfileLimits(new LimitWindow(10, null), null, now), "work", w.Env.Paths);
        Assert.Equal("Has room", Next("work"));
        // The weekly hold comes before all of that.
        w.SetLimits("spare", 5, 92);
        Assert.Equal($"Held: weekly 92% ≥ 90% · resets {ProfileLimits.Clock(now + 300_000, now)}", Next("spare", c => c.WeeklyBlockThreshold = 90));
        FileIO.Touch(LoginStore.Url("spare", w.Env.Paths));
        Assert.Equal("Not logged in", Next("spare"));
        Assert.Equal($"Paused until {ProfileLimits.Clock(now + 1800, now)}", Next("spare", c => c.Profile("spare")!.PausedUntil = now + 1800));
        Assert.Equal("Paused until you resume it", Next("spare", c => c.Profile("spare")!.PausedUntil = Profile.PausedForever));
        Assert.Equal((Role.Quiet, Symbol.Pause), (Card(w, "spare").Role, Card(w, "spare").Symbol));
        // A paused API key shows the pause, not the dollar.
        Next("openrouter", c => c.Profile("openrouter")!.PausedUntil = Profile.PausedForever);
        Assert.Equal(Symbol.Pause, Card(w, "openrouter").Symbol);
    }

    [Fact]
    public void TestLimitResetsLine()
    {
        using var w = Samples.World();
        var body = """{\"cedar_ember\":{\"grants\":[{\"label\":\"x\",\"resets_left\":2,\"usable_now\":true}]}}""";
        FileIO.Write("{\"fetched_at\":" + (long)w.Outside.Now + ",\"body\":\"" + body + "\"}", LimitResets.File(w.Home(".claude"), w.Env.Home));
        w.Model.Refresh();
        Assert.Equal(("2 limit resets", LimitResets.HintText), (Card(w, "personal").Resets, Card(w, "personal").Hint));
        Assert.EndsWith(", 2 limit resets, " + LimitResets.HintText, Card(w, "personal").SpokenValue);
        Assert.Null(Card(w, "openrouter").Resets);  // an API key has none
    }

    [Fact]
    public async Task TestAnswersAreForEverySessionOfTheCard()
    {
        using var w = Samples.World();
        var panel = w.App.Panel;
        await panel.Reply(panel.Questions[0].Id, Answer.Move);
        Assert.Empty(panel.Questions);
        foreach (var id in new[] { Samples.App, Samples.Api }) Assert.Equal("personal", FileIO.Decode<PendingMove>(w.Env.Paths.Session(id).Pending)!.To);
        Assert.Null(FileIO.Decode<PendingMove>(w.Env.Paths.Session(Samples.Site).Pending));

        using var held = Samples.World();
        await held.App.Panel.Reply(held.App.Panel.Questions[0].Id, Answer.Hold);
        Assert.Empty(held.App.Panel.Questions);
        Assert.Equal([true, true, false], held.Model.Snapshot.Sessions.Select(s => s.Held));
        Assert.True((await held.App.Panel.Reply("gone", Answer.Move)).Worked);  // answered elsewhere meanwhile
    }

    [Fact]
    public void TestSessionsMenu()
    {
        using var w = Samples.World();
        var panel = w.App.Panel;
        Assert.Empty(panel.SessionsMenu("spare"));
        var menu = panel.SessionsMenu("work");
        Assert.Equal(["Move All 2 To", "-", $"{w.Env.Tilde(w.Home("Code", "app"))} · working · 1a2b3c4d", $"{w.Env.Tilde(w.Home("Code", "api"))} · idle · 3c4d5e6f"], menu.Select(m => m.Title));
        Assert.Equal(["Personal (61%)", "spare (–)", "openrouter (–)"], menu[0].Items!.Select(m => m.Title));
        Assert.Equal(["Move to Personal (61%)", "Move to spare (–)", "Move to openrouter (–)", "-", "Hold"], menu[2].Items!.Select(m => m.Title));
        Assert.Equal("Move It To", panel.SessionsMenu("personal")[0].Title);

        menu[2].Items![1].Run!();
        var session = panel.SessionsMenu("work")[2];
        Assert.EndsWith(" · working · moves to spare at turn end · 1a2b3c4d", session.Title);
        Assert.Equal("Cancel Move", session.Items![3].Title);
        session.Items![3].Run!();
        panel.SessionsMenu("work")[2].Items![^1].Run!();
        session = panel.SessionsMenu("work")[2];
        Assert.EndsWith(" · working · held · 1a2b3c4d", session.Title);
        Assert.Equal(("Release Hold", true), (session.Items![^1].Title, session.Items![^1].Enabled));

        // "Hold every session" holds it too, and only Settings turns that off.
        FileIO.Touch(w.Env.Paths.HoldAll);
        w.Model.Refresh();
        Assert.False(panel.SessionsMenu("work")[2].Items![^1].Enabled);
        Assert.Equal("Hold every session is on. Turn it off in Settings > Hand-off.", panel.SessionsMenu("work")[2].Items![^1].Tip);

        var files = w.Env.Paths.Session(Samples.App);
        FileIO.Encode(new PendingMove(PendingMove.Park, "park", "engine"), files.Pending);
        FileIO.Write((w.Outside.Now + 600).ToString(System.Globalization.CultureInfo.InvariantCulture), files.Waiting);
        w.Model.Refresh();
        Assert.Contains($" · held · parked, waits for a reset until {ProfileLimits.Clock(w.Outside.Now + 600, w.Outside.Now)} · parks at turn end · ", panel.SessionsMenu("work")[2].Title);
        FileIO.Encode(new PendingMove(PendingMove.Anywhere, "confirm", "cli"), files.Pending);
        w.Model.Refresh();
        Assert.Contains(" · moves to next at turn end · ", panel.SessionsMenu("work")[2].Title);
    }

    /// <summary>A move onto an account held at its weekly limit goes ahead, with a word about it that the next action takes away.</summary>
    [Fact]
    public void TestAMoveToAHeldAccountSaysSo()
    {
        using var w = Samples.World();
        w.Store(c => c.WeeklyBlockThreshold = 60);
        w.Model.Refresh();
        w.App.Panel.SessionsMenu("work")[0].Items![0].Run!();
        Assert.Equal($"Personal: Held: weekly 61% ≥ 60% · resets {ProfileLimits.Clock(w.Outside.Now + 300_000, w.Outside.Now)}. The move goes ahead because you asked for it.", w.App.Panel.Banner);
        Assert.All(w.Model.Snapshot.SessionsOn("work"), s => Assert.Equal("personal", s.Pending!.To));
        w.App.Panel.SessionsMenu("work")[2].Items!.Single(i => i.Title == "Cancel Move").Run!();
        Assert.Null(w.App.Panel.Banner);
    }

    [Fact]
    public void TestFailuresShowInTheBanner()
    {
        using var w = Samples.World();
        var menu = w.App.Panel.SessionsMenu("work");
        FileIO.Remove(w.Env.Paths.Session(Samples.App).Record);
        menu[2].Items![0].Run!();
        Assert.Equal($"no live session {Samples.App} (see: sessionhopper status)", w.App.Panel.Banner);
        // Pausing until a reset nobody knows yet: the menu has it off, but the state can change under an open menu.
        var pause = w.App.Panel.CardMenu("personal")[0].Items![3];
        FileIO.Remove(w.Env.Paths.Limits("personal"));
        w.Model.Refresh();
        pause.Run!();
        Assert.Equal("Personal: no reset time known yet; refresh its usage first", w.App.Panel.Banner);
        Assert.Null(w.Stored.Profile("personal")!.PausedUntil);
    }

    [Fact]
    public async Task TestRefreshAsksEveryClaudeProfileAndSaysWhoDidNotAnswer()
    {
        using var w = Samples.World();
        w.Engine.RefreshFailures["spare"] = "spare: not logged in";
        var refresh = w.App.Panel.Refresh;
        Assert.Equal("Refresh usage now (one tiny request per profile)", refresh.Tip);
        w.Outside.HoldWork = true;
        var running = refresh.Run();
        Assert.Equal(("Refreshing usage…", false), (refresh.Tip, refresh.Enabled));
        w.Outside.Release();
        Assert.Equal("spare: not logged in", (await running).Problem);
        Assert.Equal(["refresh personal", "refresh work", "refresh spare"], w.Engine.Calls);
        Assert.Equal("spare: not logged in", w.App.Panel.Banner);
        Assert.True(refresh.Enabled);
        w.Engine.RefreshFailures.Clear();
        Assert.True((await refresh.Run()).Worked);
        Assert.Null(w.App.Panel.Banner);
    }

    [Fact]
    public async Task TestWithoutProfilesItOffersTheSetup()
    {
        using var w = Samples.Empty();
        Assert.True(w.App.Panel.Empty);
        await w.App.Panel.SetUp.Run();
        await w.App.Panel.OpenSettings.Run();
        Assert.Equal(["show Setup", "show Settings"], w.Outside.Did);
    }

    [Fact]
    public void TestSpendStandsWhereUsageDoes()
    {
        using var w = Samples.World();
        w.Engine.Spend = new(new() { ["openrouter"] = Spend.OpenRouterLine(0.5, 1.234) }, [], []);
        _ = w.App.Settings.General.ShowSpend.Set(true);
        var card = Card(w, "openrouter");
        Assert.Equal(("$1.23", "Pay per use · this month · $0.50 today", "openrouter, pay per use, spent $1.23 this month · $0.50 today"), (card.Spent, card.Next, card.Spoken));
    }
}
