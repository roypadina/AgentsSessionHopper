namespace SessionHopper.App.Tests;

// Not here: test_shapesMatchStyles (the shape is the setting itself, one type) and test_accentContrast (the colours belong to the shared look).

/// <summary>What the pop-ups say and how they stack, without any window.</summary>
public sealed class PopupTests
{
    private const double Now = 1_800_000_000;

    private static readonly HopperConfig Config = new()
    {
        Profiles = [new("work", "/w", exportConfigDir: true, label: "Work"), new("personal", "/p", exportConfigDir: true, label: "Personal")],
    };

    private static string Same(string path) => path;
    private static PopupItem Ask(SuggestionGroup g) => Popups.Item(g, Config, Same, Now);
    private static AlertRecord Record(string kind, string profile = "work") => new(kind, profile, "t", "b");

    [Fact]
    public void TestQuestionItem()
    {
        var g = Popups.SampleGroup("work", "personal");
        var item = Ask(g);
        Assert.Equal("ask|work", item.Key);
        Assert.Equal("usage-warning", item.Kind);
        Assert.Equal("Work is near its usage limit", item.Content.Title);
        Assert.Equal("Continue these 2 conversations on Personal?", item.Content.Detail);
        Assert.Equal([PopupRole.Move, PopupRole.NotNow, PopupRole.Hold], item.Content.Actions.Select(a => a.Role));
        Assert.Equal("Move to Personal at turn end", item.Content.Actions[0].Title);
        Assert.Equal("88", item.Content.Badge?.Value);
        Assert.Equal(PanelModel.Detail(g.Sessions, Same), item.Content.Meta);
        Assert.Null(item.AutoClose);

        var limit = Ask(Popups.SampleGroup("work", reason: "limit", detail: "5-hour limit reached"));
        Assert.Equal("Work hit its usage limit", limit.Content.Title);
        Assert.Equal("usage-critical", limit.Kind);
        Assert.StartsWith("5-hour limit reached. ", limit.Content.Detail);
        Assert.True(limit.PinnedOpen);

        var login = Ask(Popups.SampleGroup("work", reason: "login"));
        Assert.Equal("Work's Claude login expired", login.Content.Title);
        Assert.Equal("LOGIN EXPIRED", login.Content.Word);

        var full = Ask(Popups.SampleGroup("work", to: null, folders: "~/a"));
        Assert.Equal("no-room", full.Kind);
        Assert.Equal([PopupRole.NotNow, PopupRole.Hold], full.Content.Actions.Select(a => a.Role));  // nothing to move to: Not now is the filled one
        Assert.Equal("No other profile has room right now.", full.Content.Detail);
    }

    /// <summary>P-04: going back up says so: no "near its usage limit", no usage badge, both names and what the current slot is.</summary>
    [Fact]
    public void TestP04BetterQuestionSaysRoomAgainAndShowsNoUsage()
    {
        var g = Popups.SampleGroup("work", "personal", 0, Suggestion.Better, "pay per use", "~/a");
        var item = Ask(g);
        Assert.Equal("Personal has room again", item.Content.Title);
        Assert.Equal("Continue this conversation on Personal instead of Work (pay per use)?", item.Content.Detail);
        Assert.Null(item.Content.Badge);
        Assert.Equal("ROOM AGAIN", item.Content.Word);
        Assert.Equal("Personal has room again. Continue this conversation on Personal instead of Work (pay per use)?", PanelModel.Headline(g.Suggestion, 1, Config));
    }

    /// <summary>A pause is not a usage limit: both cards say "paused" and show no percent.</summary>
    [Fact]
    public void TestPausedQuestionSaysPausedAndShowsNoUsage()
    {
        var g = Popups.SampleGroup("work", "personal", 100, "paused", null, "~/a");
        var item = Ask(g);
        Assert.Equal("Work is paused", item.Content.Title);
        Assert.Equal("PAUSED", item.Content.Word);
        Assert.Null(item.Content.Badge);
        Assert.Null(item.Content.Flow?.From.Percent);
        Assert.Equal("Work is paused. Continue this conversation on Personal?", PanelModel.Headline(g.Suggestion, 1, Config));
    }

    [Fact]
    public void TestRecordItem()
    {
        var usage = Popups.Item(Record("usage-warning"), 87.6, Now);
        Assert.Equal([PopupRole.Ok], usage.Content.Actions.Select(a => a.Role));
        Assert.Equal("88", usage.Content.Badge?.Value);
        Assert.Null(usage.AutoClose);
        Assert.Null(Popups.Item(Record("usage-critical", "*"), 90, Now).Content.Badge);
        Assert.Null(Popups.Item(Record("paid"), 90, Now).Content.Badge);
        foreach (var kind in new[] { "switch", "warmup", "test" }) Assert.Equal(12, Popups.Item(Record(kind), null, Now).AutoClose);
        foreach (var kind in new[] { "paid", "usage-critical", "no-room" }) Assert.Null(Popups.Item(Record(kind), null, Now).AutoClose);
    }

    [Fact]
    public void TestShadowed()
    {
        SuggestionGroup[] ask = [Popups.SampleGroup("work")], full = [Popups.SampleGroup("work", to: null)];
        Assert.True(Popups.Shadowed("usage-warning", "work", ask));
        Assert.True(Popups.Shadowed("usage-critical", "work", ask));
        Assert.True(Popups.Shadowed("no-room", "*", full));
        Assert.False(Popups.Shadowed("no-room", "*", ask));
        Assert.False(Popups.Shadowed("usage-warning", "personal", ask));
        Assert.False(Popups.Shadowed("paid", "work", ask));
        Assert.False(Popups.Shadowed("switch", "work", ask));
    }

    // MARK: Group

    private static List<PopupBlockRow> Rows(int n)
    {
        AlertKind[] kinds = [AlertKind.Switched, AlertKind.UsageWarning, AlertKind.NoRoom, AlertKind.Paid, AlertKind.Warmup, AlertKind.UsageCritical];
        return [.. Enumerable.Range(0, n).Select(i => Popups.Sample(kinds[i % kinds.Length], Now)).Select((p, i) => new PopupBlockRow($"r{i}", p.Content, p.PinnedOpen))];
    }

    /// <summary>One pop-up stays the single window; two or more are the group. Under the pointer the form holds until it leaves.</summary>
    [Fact]
    public void TestSingleItemUsesSinglePanel()
    {
        Assert.Null(PopupQueue.Mode(0, null));
        Assert.False(PopupQueue.Mode(1, null));
        Assert.True(PopupQueue.Mode(2, null));
        Assert.False(PopupQueue.Mode(1, (Group: true, Held: false)));  // back to single once alone
        Assert.False(PopupQueue.Mode(3, (Group: false, Held: true)));  // never turns into the group under the pointer
        Assert.True(PopupQueue.Mode(1, (Group: true, Held: true)));
        Assert.Null(PopupQueue.Mode(0, (Group: true, Held: true)));  // nothing left: closes even under the pointer
    }

    /// <summary>A held single pop-up whose item is gone gives way: never a dead window over a live alert.</summary>
    [Fact]
    public void TestHeldSingleGoneGivesWay()
    {
        Assert.Equal("a", PopupQueue.SingleKey("a", true, ["a", "b"]));
        Assert.Equal("b", PopupQueue.SingleKey("a", true, ["b"]));
        Assert.Equal("b", PopupQueue.SingleKey("a", false, ["b", "a"]));
        Assert.Equal("c", PopupQueue.SingleKey(null, false, ["c"]));
    }

    /// <summary>A row's open or closed state goes with it: the same key back later starts as new.</summary>
    [Fact]
    public void TestBlockStateForgetsClosedRows()
    {
        var limit = new PopupBlockRow("ask|work", Popups.Sample(AlertKind.UsageCritical, Now).Content, Urgent: true);
        var s = new PopupBlockState();
        s.Toggle(limit);
        Assert.False(s.IsOpen(limit));
        s.Keep(new HashSet<string>());
        Assert.True(s.IsOpen(limit));
    }

    /// <summary>At most 5 rows, the rest under "+N more"; fewer when the screen is short, never fewer than one.</summary>
    [Fact]
    public void TestBlockRowsAndOverflow()
    {
        var content = Rows(8).ConvertAll(r => r.Content);
        Assert.Equal(5, PopupBlockLayout.Shown(content, 10_000));
        Assert.Equal(3, PopupBlockLayout.Shown(content[..3], 10_000));
        Assert.Equal(1, PopupBlockLayout.Shown(content, 100));
        var closed = content.ConvertAll(c => (c, false));
        Assert.Equal(40 + 5 * 57 + 45, PopupBlockLayout.Height(closed, 5));  // header, 5 rows, +N more
        Assert.Equal(40 + 2 * 57 + 6, PopupBlockLayout.Height(closed[..2], 2));  // no +N more when all show

        var group = Samples.Group(7);
        Assert.Equal("7 alerts", group.Title);
        Assert.Equal(5, group.Rows.Count);
        Assert.Equal("+2 more", group.MoreText);
    }

    /// <summary>"Dismiss All" runs every row's close (alerts: OK, questions: Not now); a row without one is left alone.</summary>
    [Fact]
    public void TestDismissAllRunsEveryClose()
    {
        var rows = Rows(8);
        Assert.All(rows, r => Assert.NotNull(r.Content.Close));
        Assert.Equal(PopupRole.Ok, rows[0].Content.Close!.Role);
        Assert.Equal(PopupRole.NotNow, Popups.Sample(AlertKind.UsageWarning, Now).Content.Close!.Role);  // a question: never Hold or Move
        rows[3] = rows[3] with { Content = rows[3].Content with { Close = null } };
        var ran = PopupQueue.Closes(rows);
        Assert.Equal(7, ran.Count);
        Assert.DoesNotContain(ran, c => c.Key == "r3");
        Assert.Contains(ran, c => c.Key == "r7");
    }

    /// <summary>A click opens a row and closes the one opened before; a second click closes it.</summary>
    [Fact]
    public void TestAccordion()
    {
        var rows = Rows(3).ConvertAll(r => r with { Urgent = false });
        var s = new PopupBlockState();
        bool[] Open() => [.. rows.Select(s.IsOpen)];
        Assert.Equal([false, false, false], Open());
        s.Toggle(rows[0]);
        Assert.Equal([true, false, false], Open());
        s.Toggle(rows[1]);
        Assert.Equal([false, true, false], Open());
        s.Toggle(rows[1]);
        Assert.Equal([false, false, false], Open());
        s.Toggle(rows[2]);
        s.Keep(new HashSet<string> { "r0" });
        Assert.False(s.IsOpen(rows[2]));  // a row that left forgets it was open
    }

    /// <summary>At-limit and no-room rows start open and close on their own click; "Always expanded" opens every row.</summary>
    [Fact]
    public void TestUrgentStartsExpanded()
    {
        PopupBlockRow Row(string id, AlertKind kind) => new(id, Popups.Sample(kind, Now).Content, Popups.Sample(kind, Now).PinnedOpen);
        PopupBlockRow warn = Row("w", AlertKind.UsageWarning), limit = Row("l", AlertKind.UsageCritical), full = Row("n", AlertKind.NoRoom);
        PopupBlockRow[] all = [warn, limit, full];
        Assert.True(limit.Urgent && full.Urgent && !warn.Urgent);
        var s = new PopupBlockState();
        Assert.Equal([false, true, true], all.Select(s.IsOpen));
        s.Toggle(warn);
        Assert.Equal([true, true, true], all.Select(s.IsOpen));  // opening a row never closes an urgent one
        s.Toggle(limit);
        Assert.False(s.IsOpen(limit));
        s.Toggle(limit);
        Assert.True(s.IsOpen(limit));
        Assert.All(all, r => Assert.True(new PopupBlockState { Always = true }.IsOpen(r)));
        s.Toggle(limit);
        s.Always = true;
        Assert.True(s.IsOpen(limit));  // a row closed before opens again
    }

    /// <summary>The group fits the free screen with every shown row open, its top fixed.</summary>
    [Fact]
    public void TestBlockFitsVisibleFrame()
    {
        var worst = Samples.AllPopups().Select(p => p.Item.Content).ToList();
        foreach (var free in new PopupRect[] { new(0, 0, 1440, 875), new(0, 40, 1280, 560), new(100, 0, 800, 380) })
        {
            var room = free.Height - 2 * PopupLayout.Margin;
            var shown = PopupBlockLayout.Shown(worst, room);
            var open = PopupBlockLayout.Height(worst.ConvertAll(c => (c, true)), shown);
            Assert.True(open <= room);
            foreach (var height in new[] { PopupBlockLayout.Height(worst.ConvertAll(c => (c, false)), shown), open })
            {
                var f = PopupBlockLayout.Place(height, free);
                Assert.True(f.X >= free.X && f.X + f.Width <= free.X + free.Width && f.Bottom <= free.Bottom);
                Assert.Equal(free.Y + PopupLayout.Margin, f.Y);
                Assert.Equal(free.MiddleX, f.MiddleX);
            }
        }
    }

    /// <summary>One pop-up hangs under the top of the free screen, an Island from its edge, both in the middle with their clear margin.</summary>
    [Fact]
    public void TestSinglePlaces()
    {
        var c = Popups.Sample(AlertKind.Paid, Now).Content;
        var free = new PopupRect(100, 40, 1200, 800);
        Assert.Equal(new PopupRect(700 - 280, 52, 560, 184), PopupLayout.Place(AlertStyle.Hairline, c, free));
        Assert.Equal(new PopupRect(700 - 368, 52, 736, 204), PopupLayout.Place(AlertStyle.Capsule, c, free));
        Assert.Equal(new PopupRect(700 - 328, 40, 656, 200), PopupLayout.Place(AlertStyle.Island, c, free));
        Assert.Equal(new PopupSize(680, 56), PopupLayout.Geometry(AlertStyle.Capsule, c).Collapsed);
        Assert.Equal(new PopupSize(600, 40), PopupLayout.Geometry(AlertStyle.Island, c).Collapsed);
        Assert.Null(PopupLayout.Geometry(AlertStyle.Hairline, c).Collapsed);
        // Without accounts Handoff has a line of text instead, or nothing.
        Assert.Equal(96 + 43, PopupLayout.Geometry(AlertStyle.Handoff, c).Open.Height);
        Assert.Equal(96 + 18, PopupLayout.Geometry(AlertStyle.Handoff, c with { Meta = "m", Actions = new([]) }).Open.Height);
    }

    /// <summary>Every kind has a line in the settings and a sample of its own.</summary>
    [Fact]
    public void TestSamplesCoverEveryKind()
    {
        Assert.Equal(Enum.GetValues<AlertKind>().ToHashSet(), AlertsPage.Order.ToHashSet());
        foreach (var kind in Enum.GetValues<AlertKind>())
        {
            Assert.NotEmpty(AlertsPage.Label(kind));
            Assert.Equal(Popups.Raw(kind), Popups.Sample(kind, Now).Kind);
        }
    }

    /// <summary>Handoff's accounts: the question's two with their usage, no room's every profile and its reset, a move alert's target.</summary>
    [Fact]
    public void TestHandoffFlow()
    {
        PopupItem Sample(AlertKind kind) => Popups.Sample(kind, Samples.Morning);
        var ask = Sample(AlertKind.UsageWarning).Content.Flow!;
        Assert.Equal(("Work", "Personal"), (ask.From.Name, ask.To.Name));
        Assert.Equal((88, 12), (ask.From.Percent, ask.To.Percent));
        Assert.Equal("suggested", ask.Verb);
        Assert.Equal("~/Code/api, ~/Code/app", ask.Subject);

        var full = Sample(AlertKind.NoRoom).Content.Flow!;
        Assert.Equal("no target", full.Verb);
        Assert.Null(full.To.Percent);  // a wait tile, no bar
        Assert.StartsWith("Waiting for reset at 16:00", full.To.Caption);
        Assert.Equal(["Work", "Personal", "Team", "Research", "Client", "Backup"], full.All.Select(a => a.Name));
        Assert.StartsWith("reset at 17:10", full.All[1].Caption);
        Assert.Equal("reset at 17:10", full.All[1].ShortCaption);

        var moved = Sample(AlertKind.Switched).Content.Flow!;
        Assert.Equal(("Work", "Personal", "moved"), (moved.From.Name, moved.To.Name, moved.Verb));
        Assert.Null(Sample(AlertKind.Warmup).Content.Flow);
        Assert.Null(Popups.Item(Popups.SampleRecord(AlertKind.Switched), null, Now).Content.Flow);  // no usage given: Handoff shows the text only
        double Height(AlertKind kind) => PopupLayout.Geometry(AlertStyle.Handoff, Sample(kind).Content).Open.Height;
        Assert.Equal(Height(AlertKind.UsageWarning) + 10 + 2 * 33 + 6, Height(AlertKind.NoRoom));  // two rows of accounts
    }

    /// <summary>The states in words, as shown and spoken.</summary>
    [Fact]
    public void TestStateWords() =>
        Assert.Equal(["Near limit", "Warm-up", "Stuck?"], new[] { AlertKind.UsageWarning, AlertKind.Warmup, AlertKind.GuardStuck }.Select(k => Popups.Sample(k, Now).Content.State));

    /// <summary>What the tiles and the closed rows say.</summary>
    [Fact]
    public void TestAccountAndRowWords()
    {
        Assert.Equal(["88% used", "at limit", null], new double?[] { 87.6, 100, null }.Select(p => new PopupAccount("a", "from", p).Used));
        Assert.Equal([Role.Ready, Role.Turn, Role.Fix, Role.Ready], new double?[] { 79.9, 80, 95, null }.Select(p => new PopupAccount("a", "", p).Role));
        var ask = Popups.Sample(AlertKind.UsageWarning, Now).Content;
        Assert.Equal("~/Code/api, ~/Code/app · Work → Personal", ask.Summary);
        Assert.Equal("Near limit, 88 percent used: Work is near its usage limit", ask.Spoken);
        var moved = Popups.Sample(AlertKind.Switched, Now).Content;
        Assert.Equal(moved.Detail, moved.Summary);  // the title already says the move
        Assert.Equal("Moved: Work → Personal", moved.Spoken);
    }
}
