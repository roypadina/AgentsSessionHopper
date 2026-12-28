
using System.Text.Json.Nodes;

namespace SessionHopper.App.Tests;

/// <summary>Every page of the settings: which lines show, what a change stores, and what is refused.</summary>
public sealed class SettingsTests
{
    private static string[] Titles(SettingsPage page, int group) => [.. page.Groups[group].Lines.Select(l => l.Title)];
    private static T Line<T>(SettingsPage page, string title) where T : SettingLine =>
        page.Groups.SelectMany(g => g.Lines).OfType<T>().First(l => l.Title == title);

    [Fact]
    public void TestPagesInOrder()
    {
        using var w = Samples.World();
        var s = w.App.Settings;
        Assert.Equal(["General", "Hand-off", "Extra Usage", "Warm-up", "Prompts", "Alerts", "Profiles", "Command line", "Log", "About"], s.Pages.Select(p => p.Title));
        Assert.Same(s.General, s.Page);
        s.WindowOpened();
        s.Go(s.Log);
        s.WindowClosed();
        s.WindowOpened();
        Assert.Same(s.Log, s.Page);  // it stays while the app runs
    }

    /// <summary>Every line can be told of a change, and none of them throws, with and without profiles.</summary>
    [Fact]
    public void TestEveryPageReads()
    {
        foreach (var world in new[] { Samples.World(), Samples.Empty() })
            using (world)
                foreach (var page in world.App.Settings.Pages)
                {
                    page.Opened();
                    page.Tell();
                    foreach (var line in page.Groups.SelectMany(g => g.Lines))
                    {
                        Assert.NotNull(line.Spoken);
                        Assert.Null(line.Problem);
                    }
                    page.Closed();
                }
    }

    // MARK: General

    [Fact]
    public async Task TestIdleGuard()
    {
        using var w = Samples.World();
        var g = w.App.Settings.General;
        Assert.Equal(("20 min", true), (g.IdleMinutes.Text, g.IdleMinutes.Enabled));
        Assert.True((await g.IdleMinutes.Set(21)).Worked);
        await g.IdleGuard.Set(false);
        Assert.Equal((21, false), (w.Stored.GuardIdleMinutes, w.Stored.IdleGuard));
        Assert.False(g.IdleMinutes.Enabled);
        await g.IdleMinutes.Set(1);
        Assert.Equal(2, w.Stored.GuardIdleMinutes);  // never below what the engine takes
    }

    /// <summary>A line keeps its object, so that a screen can keep its control; profiles to pick show only for "Profiles I choose".</summary>
    [Fact]
    public async Task TestTrayChoice()
    {
        using var w = Samples.World();
        var g = w.App.Settings.General;
        Assert.Equal(["Fullest profile in use", "Each profile in use", "Profiles I choose", "Nothing"], g.TrayUsage.Options.Select(o => o.Text));
        Assert.Single(g.Groups[2].Lines);
        await g.TrayUsage.Set((int)TrayMode.Chosen);
        Assert.Equal(["Usage in the icon", "Personal", "work", "spare", "openrouter"], Titles(g, 2));
        var work = Line<ToggleLine>(g, "work");
        await work.Set(true);
        await Line<ToggleLine>(g, "Personal").Set(true);
        Assert.Same(work, Line<ToggleLine>(g, "work"));
        Assert.Equal(["work", "personal"], w.Model.Settings.TrayProfiles);
        await work.Set(false);
        Assert.Equal(["personal"], w.Model.Settings.TrayProfiles);
        Assert.False(work.On);
    }

    [Fact]
    public async Task TestOpenAtSignIn()
    {
        using var w = Samples.World();
        var line = w.App.Settings.General.OpenAtSignIn;
        Assert.True((await line.Set(true)).Worked);
        Assert.True(line.On && !line.Blocked);
        w.Outside.SignInStart = SignInStart.Blocked;  // switched off in Windows' own settings
        w.App.Settings.General.Tell();
        Assert.True(!line.On && line.Blocked);
        await line.OpenSettings.Run();
        Assert.Equal(["sign-in settings"], w.Outside.Did);
        w.Outside.SignInRefused = "Windows did not store it";
        Assert.Equal("Windows did not store it", (await line.Set(true)).Problem);
        Assert.Equal("Windows did not store it", line.Problem);
    }

    [Fact]
    public async Task TestShortcut()
    {
        using var w = Samples.World();
        var line = w.App.Settings.General.Shortcut;
        Assert.True((await line.Set("Ctrl+Alt+H")).Worked);
        Assert.Equal(("Ctrl+Alt+H", "Ctrl+Alt+H"), (line.Value, w.Outside.Shortcut));
        line.Recording(true);
        Assert.Equal("", w.Outside.Shortcut);  // so that pressing it again records it
        line.Recording(false);
        Assert.Equal("Ctrl+Alt+H", w.Outside.Shortcut);
        Assert.StartsWith("Use ", (await line.Set("Shift+H")).Problem);
        Assert.Equal("Ctrl+Alt+H", line.Value);
        w.Outside.ShortcutTaken = true;
        Assert.EndsWith("already uses this shortcut. Record a different one.", (await line.Set("Win+H")).Problem);
        Assert.Equal("Win+H", line.Value);
        w.Outside.ShortcutTaken = false;
        Assert.True((await line.Set("")).Worked);
        Assert.Equal(("", (string?)null), (line.Value, line.Problem));
    }

    [Fact]
    public async Task TestSpendAndItsKey()
    {
        using var w = Samples.World();
        var g = w.App.Settings.General;
        w.App.Settings.WindowOpened();
        Assert.Single(g.Groups[4].Lines);
        w.Engine.Spend = new([], [], ["Anthropic API profiles need an Admin key"]);
        await g.ShowSpend.Set(true);
        Assert.Equal(["Show what API-key profiles spent", "Anthropic Admin key", ""], Titles(g, 4));
        var said = (InfoLine)g.Groups[4].Lines[2];
        Assert.StartsWith("Checked ", said.Text);
        Assert.EndsWith(": Anthropic API profiles need an Admin key", said.Text);
        Assert.True(said.Warning);

        Assert.False(g.AdminKey.Button!.Enabled);
        await g.AdminKey.Set("sk-ant-api03-wrong");
        Assert.Equal("that is not an Anthropic Admin key (it starts with sk-ant-admin)", (await g.AdminKey.Button.Run()).Problem);
        Assert.Equal("that is not an Anthropic Admin key (it starts with sk-ant-admin)", g.AdminKey.Problem);
        await g.AdminKey.Set("sk-ant-admin01-abc");
        Assert.True((await g.AdminKey.Submit()).Worked);  // Return does the same
        Assert.Equal("", g.AdminKey.Text);
        Assert.Equal("sk-ant-admin01-abc", Spend.AdminKey(w.Env.Paths));
        var remove = Assert.IsType<ButtonsLine>(g.Groups[4].Lines[1]);
        await remove.Buttons[0].Run();
        Assert.Null(Spend.AdminKey(w.Env.Paths));
        Assert.Same(g.AdminKey, g.Groups[4].Lines[1]);
        Assert.Equal(3, w.Engine.Calls.Count(c => c == "spend openrouter"));  // on, then a new key and no key ask again at once
    }

    // MARK: Hand-off

    [Fact]
    public async Task TestThresholds()
    {
        using var w = Samples.World();
        var h = w.App.Settings.HandOff;
        Assert.Equal(("85%", "97%"), (h.SuggestAt.Text, h.FullAt.Text));
        await h.FullAt.Set(90);
        var refused = await h.SuggestAt.Set(92);
        Assert.Equal("thresholds must satisfy 0 < suggest (92) < hard (90) <= 100", refused.Problem);
        Assert.Equal((refused.Problem, "85%"), (h.SuggestAt.Problem, h.SuggestAt.Text));  // the value is the stored one again
        Assert.True((await h.SuggestAt.Set(80)).Worked);
        Assert.Null(h.SuggestAt.Problem);
        Assert.Equal((80, 90), (w.Stored.SuggestThreshold, w.Stored.HardThreshold));
        await h.MoveWithoutAsking.Set(true);
        await h.HoldEverySession.Set(true);
        Assert.True(w.Stored.AutoMove && h.HoldEverySession.On && w.Model.Snapshot.Sessions.TrueForAll(s => s.Held));
        await h.HoldEverySession.Set(false);
        Assert.False(FileIO.Exists(w.Env.Paths.HoldAll));
    }

    [Fact]
    public async Task TestWeeklyHold()
    {
        using var w = Samples.World();
        var h = w.App.Settings.HandOff;
        Assert.Equal(["Hold accounts at a weekly limit", "Personal: weekly hold", "work: weekly hold", "spare: weekly hold"], Titles(h, 3));
        await h.WeeklyHold.Set(true);
        Assert.Equal((90, "90%"), (w.Stored.WeeklyBlockThreshold, h.HoldFrom.Text));
        Assert.Same(h.HoldFrom, h.Groups[3].Lines[1]);
        Assert.True(h.HoldFrom.Indented);
        var work = Line<ChoiceLine>(h, "work: weekly hold");
        Assert.Equal(["Same as above", "Never hold", "From 70%", "From 75%", "From 80%", "From 85%", "From 90%", "From 95%"], work.Options.Select(o => o.Text));
        Assert.True(work.Options[2].Divided);
        foreach (var (value, stored) in new (int, double?)[] { (100, 100), (75, 75), (0, null) })
        {
            await work.Set(value);
            Assert.Equal((stored, value), (w.Stored.Profile("work")!.WeeklyBlockThreshold, work.Value));
        }
        await h.WeeklyHold.Set(false);
        Assert.Equal(100, w.Stored.WeeklyBlockThreshold);
    }

    [Fact]
    public async Task TestOwnThresholds()
    {
        using var w = Samples.World();
        var h = w.App.Settings.HandOff;
        var own = Line<ToggleLine>(h, "work: own thresholds");
        await own.Set(true);
        Assert.Equal((85, 97), (w.Stored.Profile("work")!.SuggestThreshold, w.Stored.Profile("work")!.HardThreshold));
        Assert.Equal(["Personal: own thresholds", "work: own thresholds", "Suggest a move at", "Plan counts as full at", "spare: own thresholds"], Titles(h, 4));
        var suggest = (StepperLine)h.Groups[4].Lines[2];
        await suggest.Set(70);
        Assert.Equal((70, 85), (w.Stored.Profile("work")!.SuggestThreshold, w.Stored.SuggestThreshold));
        await own.Set(false);
        Assert.Null(w.Stored.Profile("work")!.SuggestThreshold);
        Assert.Equal(3, h.Groups[4].Lines.Count);
    }

    // MARK: Extra usage

    [Fact]
    public async Task TestExtraUsage()
    {
        using var w = Samples.World();
        var e = w.App.Settings.ExtraUsage;
        var work = Line<ChoiceLine>(e, "work");
        Assert.Equal((0, 5), (work.Value, Line<ChoiceLine>(e, "spare").Value));
        string Order() => string.Join(" | ", e.Groups[1].Lines.Cast<InfoLine>().Select(l => $"{l.Title} {l.Text}"));
        Assert.Equal("1. Personal plan | 2. work plan | 3. spare plan | 4. spare extra usage | 5. openrouter API key", Order());
        ExtraStore.MarkSpent("work", w.Outside.Now + 9999, w.Env.Paths);
        await work.Set(2);
        Assert.Equal((true, 2), (w.Stored.Profile("work")!.ExtraUsage, w.Stored.Profile("work")!.ExtraPriority));
        Assert.Null(ExtraStore.SpentUntil("work", w.Env.Paths, w.Outside.Now));  // a fresh choice forgets "used up"
        Assert.Equal("1. Personal plan | 2. work plan | 3. spare plan | 4. work extra usage | 5. spare extra usage | 6. openrouter API key", Order());
        await work.Set(5);
        Assert.Null(w.Stored.Profile("work")!.ExtraPriority);  // the normal one is not written down
        await work.Set(0);
        Assert.Equal((false, 0), (w.Stored.Profile("work")!.ExtraUsage, work.Value));
        Assert.EndsWith("room.", e.Groups[1].Caption);
        await w.Model.Update(c => c.GatewayUse = "manual");
        Assert.EndsWith("API-key profiles are used only when you choose them.", e.Groups[1].Caption);
    }

    // MARK: Warm-up

    [Fact]
    public async Task TestWarmupLines()
    {
        using var w = Samples.World();
        var p = w.App.Settings.Warmup;
        w.App.Settings.WindowOpened();
        w.App.Settings.Go(p);
        Assert.Equal(["Planned start", "When", "Lead time", "Until a day is learned, send at a set time", "Send at", "Learned", "Also when a window resets while I work"], Titles(p, 1));
        Assert.Equal(("2 h", "Still learning, sending at 07:00", 420), (p.Lead.Text, p.Learned.Text, p.SendAt.Minutes));
        await p.UntilLearned.Set(false);
        Assert.Equal("Still learning, nothing sent yet", p.Learned.Text);
        Assert.DoesNotContain("Send at", Titles(p, 1));
        await p.Lead.Set(90);
        Assert.Equal(("1 h 30 min", 90), (p.Lead.Text, w.Stored.Warmup.LeadMinutes));

        await p.Mode.Set(1);
        Assert.Equal(["Planned start", "When", "Send at", "On", "Also when a window resets while I work"], Titles(p, 1));
        await p.SendAt.Set(6 * 60 + 5);
        Assert.Equal(("fixed", "06:05"), (w.Stored.Warmup.Mode, w.Stored.Warmup.Time));
        Assert.Equal(7, p.Days.Days.Count(d => d.On));
        await p.Days.Set(1, false);
        await p.Days.Set(7, false);
        Assert.Equal([2, 3, 4, 5, 6], w.Stored.Warmup.Days!);
        await p.Days.Set(1, true);
        await p.Days.Set(7, true);
        Assert.Null(w.Stored.Warmup.Days);

        await p.Delivery.Set(1);
        Assert.Equal(["Planned start", "My scheduled job runs at", "On", "Also when a window resets while I work", "Keep doing that with my scheduled job"], Titles(p, 1));
        await p.FollowResets.Set(false);
        Assert.Equal(4, Titles(p, 1).Length);
        await p.Delivery.Set(2);
        Assert.Equal(("both", 2), (w.Stored.Warmup.Delivery, p.Delivery.Value));
        await p.MostPerDay.Set(9);
        Assert.Equal(Warmup.HardCap, w.Stored.Warmup.MaxPerDay);
    }

    [Fact]
    public async Task TestWarmupPerAccount()
    {
        using var w = Samples.World();
        var p = w.App.Settings.Warmup;
        w.App.Settings.WindowOpened();
        w.App.Settings.Go(p);
        Assert.Equal(["Personal", "Cloud job", "work", "Cloud job", "spare", "Cloud job"], Titles(p, 2));
        var spare = Line<ChoiceLine>(p, "spare");
        Assert.Equal(("Off", 2, "Warm-up for spare"), (spare.Caption, spare.Value, spare.Spoken));
        var row = Warmup.MakeRow(Warmup.Context.Load(w.Env, w.Outside.Now), w.Stored.Profile("work")!);
        Assert.Equal(row.Verdict == "wait" ? $"Next {Warmup.Clock(row.Until!.Value, w.Outside.Now)}" : char.ToUpperInvariant(row.Why[0]) + row.Why[1..], Line<ChoiceLine>(p, "work").Caption);
        await spare.Set(1);
        Assert.True(w.Stored.Profile("spare")!.Warmup!.Enabled);
        Assert.NotEqual("Off", spare.Caption);
        await spare.Set(0);
        Assert.Null(w.Stored.Profile("spare")!.Warmup);  // nothing left to keep
        // The plan is worked out only while the page is open.
        w.App.Settings.WindowClosed();
        w.Model.Refresh();
        Assert.Null(w.Model.WarmupContext);
    }

    [Fact]
    public async Task TestCloudJobs()
    {
        using var w = Samples.World();
        var p = w.App.Settings.Warmup;
        var job = p.Groups[2].Lines.OfType<CloudJobLine>().ElementAt(1);
        Assert.Equal("Cloud job for work", job.Spoken);
        Press Button(string title) => job.Buttons.Single(b => b.Title == title);
        await Button("Create cloud job…").Run();
        Assert.Equal(420, job.Time);  // the profile's own time, else six
        Assert.Equal(["Create", "Cancel"], job.Buttons.Select(b => b.Title));
        await Button("Cancel").Run();
        Assert.Null(job.Time);
        await Button("Create cloud job…").Run();
        job.SetTime(390);
        w.Outside.HoldWork = true;
        var making = Button("Create").Run();
        Assert.Equal((true, "Working…", 0), (job.Busy, job.Text, job.Buttons.Count));
        w.Store(c => c.Profile("work")!.Warmup = new WarmupSettings { CloudJobId = "trig_1", ScheduledTime = "06:30" });
        w.Outside.Release();
        Assert.True((await making).Worked);
        Assert.Equal(["cloud work 390"], w.Engine.Calls);
        Assert.Equal("Cloud job 06:30", job.Text);
        w.Engine.CloudFails = "claude.ai did not answer";
        Assert.Equal("claude.ai did not answer", (await Button("Turn off").Run()).Problem);
        Assert.Equal("claude.ai did not answer", job.Problem);
        Assert.False(job.Busy);
    }

    // MARK: Prompts

    [Fact]
    public async Task TestContinuePrompt()
    {
        using var w = Samples.World();
        var p = w.App.Settings.Prompts.ContinuePrompt;
        Assert.Equal((LaunchPlan.DefaultContinuePrompt, "Built-in"), (p.Text, p.Note));
        var (reset, save) = (p.Buttons[0], p.Buttons[1]);
        Assert.False(save.Enabled);
        await p.Set("go on");
        Assert.True(save.Enabled);
        Assert.Null(w.Stored.ContinuePrompt);  // only with Save
        await save.Run();
        Assert.Equal(("go on", "Your own", false), (w.Stored.ContinuePrompt, p.Note, save.Enabled));
        await reset.Run();
        Assert.Equal((null, LaunchPlan.DefaultContinuePrompt, "Built-in"), (w.Stored.ContinuePrompt, p.Text, p.Note));
        await p.Set("x");
        await p.Set(LaunchPlan.DefaultContinuePrompt);
        Assert.False(save.Enabled);
    }

    [Fact]
    public async Task TestSessionRules()
    {
        using var w = Samples.World();
        var r = w.App.Settings.Prompts.SessionRules;
        Assert.False(r.Buttons[1].Enabled);
        await r.Set("Be brief.");
        Assert.Equal("Be brief.", w.Stored.SessionRules);  // with every change
        await r.Buttons[0].Run();
        Assert.Equal("Be brief.\n" + PromptsPage.Example, w.Stored.SessionRules);
        await r.Buttons[1].Run();
        Assert.Equal(("", (string?)null), (r.Text, w.Stored.SessionRules));
        await r.Set("  \n");
        Assert.Null(w.Stored.SessionRules);
        await r.Buttons[0].Run();
        Assert.StartsWith("  \n\n", r.Text);
    }

    // MARK: Alerts

    [Fact]
    public void TestRulesTypedAndCleared()
    {
        using var w = Samples.World();
        var rules = w.App.Settings.Prompts.SessionRules;
        w.Outside.HoldWork = true;
        _ = rules.Set("always push to main");
        _ = rules.Buttons[1].Run();
        w.Outside.Release();
        Assert.Equal("", rules.Text);
        Assert.Null(w.Stored.SessionRules);
    }

    [Fact]
    public async Task TestNtfyIsStoredWhenItMakesSense()
    {
        using var w = Samples.World();
        var a = w.App.Settings.Alerts;
        var ntfyBox = Line<ChecksLine>(a, "No profile has room").Boxes[^1];
        Assert.False(ntfyBox.Enabled);
        Assert.StartsWith("Not saved yet: a topic", (await a.Topic.Set("my topic")).Problem);
        Assert.Null(w.Stored.Alerts.NtfyTopic);
        Assert.True((await a.Topic.Set("my-topic")).Worked);
        Assert.Equal(("https://ntfy.sh", "my-topic"), (w.Stored.Alerts.NtfyServer, w.Stored.Alerts.NtfyTopic));
        Assert.Null(a.Topic.Problem);
        Assert.True(ntfyBox.Enabled);
        Assert.StartsWith("Not saved yet: the server", (await a.Server.Set("ntfy.example.com")).Problem);
        await a.Server.Set("https://ntfy.example.com/");
        Assert.Equal("https://ntfy.example.com", w.Stored.Alerts.NtfyServer);
        await a.Topic.Set("");
        Assert.False(w.Stored.Alerts.NtfyOn);
    }

    /// <summary>A letter typed and taken back before the first save is done: what the field shows is what is stored.</summary>
    [Fact]
    public void TestATopicTypedAndTakenBack()
    {
        using var w = Samples.World();
        w.Store(c => c.Alerts.NtfyTopic = "abc");
        w.Model.Refresh();
        var topic = w.App.Settings.Alerts.Topic;
        w.Outside.HoldWork = true;
        _ = topic.Set("abcd");
        _ = topic.Set("abc");
        w.Outside.Release();
        Assert.Equal("abc", w.Stored.Alerts.NtfyTopic);
        w.Outside.HoldWork = true;
        _ = topic.Set("");
        _ = topic.Set("x");
        _ = topic.Set("");
        w.Outside.Release();
        Assert.Null(w.Stored.Alerts.NtfyTopic);
        w.Outside.HoldWork = true;
        _ = topic.Set("x");
        _ = topic.Set("");
        w.Outside.Release();
        Assert.Null(w.Stored.Alerts.NtfyTopic);
    }

    [Fact]
    public async Task TestNtfyToken()
    {
        using var w = Samples.World();
        var a = w.App.Settings.Alerts;
        w.App.Settings.WindowOpened();
        w.App.Settings.Go(a);
        Assert.Equal("optional", a.Token.Hint);
        await a.Token.Set("tk 1");
        Assert.NotNull((await a.Token.Submit()).Problem);
        Assert.Equal("tk 1", a.Token.Text);
        await a.Token.Set("tk_1");
        Assert.True((await a.Token.Submit()).Worked);
        Assert.Equal(("", $"stored in the {Words.Keychain}", "Token stored"), (a.Token.Text, a.Token.Hint, a.Test.Note));
        Assert.Equal("tk_1", Gateway.Key(Alerts.TokenEntry, w.Env));
    }

    [Fact]
    public async Task TestAlert()
    {
        using var w = Samples.World();
        var a = w.App.Settings.Alerts;
        await a.Test.Buttons[0].Run();
        Assert.Equal("Pop-up shown; ntfy is not set up", a.Test.Note);
        Assert.Contains(w.App.Popups.Group!.Rows, r => r.Key == "alert|test|*");
        await a.Topic.Set("my-topic");
        foreach (var (status, says) in new (int?, string)[] { (200, "ntfy: sent"), (403, "ntfy: refused (HTTP 403)"), (null, "ntfy: no answer") })
        {
            w.Engine.NtfyStatus = status;
            await a.Test.Buttons[0].Run();
            Assert.Equal(says, a.Test.Note);
        }
    }

    /// <summary>Kinds, their words and default styles are the engine's, as Swift wrote them down.</summary>
    [Fact]
    public async Task TestAlertKindsAndStyles()
    {
        using var w = Samples.World();
        var a = w.App.Settings.Alerts;
        var kinds = JsonNode.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "vectors", "alert_style.json")))!["kinds"]!.AsArray();
        Assert.Equal(kinds.Select(k => k!["label"]!.GetValue<string>()), a.Groups[2].Lines.Select(l => l.Title));
        for (var i = 0; i < kinds.Count; i++)
            Assert.Equal(kinds.Single(k => k!["name"]!.GetValue<string>() == Popups.Raw(AlertsPage.Order[i]))!["default_style"]!.GetValue<string>(),
                ((AlertStyle)a.Styles[i].Value).ToString().ToLowerInvariant());
        Assert.Equal(["Hairline", "Capsule", "Island", "Handoff"], a.Styles[0].Options.Select(o => o.Text));
        Assert.False(a.Restore.Buttons[0].Enabled);
        await a.Styles[0].Set((int)AlertStyle.Hairline);
        Assert.Equal("hairline", w.Stored.AlertStyles["switch"]);
        Assert.True(a.Restore.Buttons[0].Enabled);
        await a.Restore.Buttons[0].Run();
        Assert.Empty(w.Stored.AlertStyles);
    }

    [Fact]
    public async Task TestAlertBoxes()
    {
        using var w = Samples.World();
        var a = w.App.Settings.Alerts;
        Assert.Equal(["ntfy", "Pop-up Style", "All Profiles", "Personal", "work", "spare", "openrouter"], a.Groups.Select(g => g.Title));
        Assert.Equal(["Paid usage started"], a.Groups[6].Lines.Select(l => l.Title));  // all an API key can tell
        ChecksLine Row(int group, string title) => (ChecksLine)a.Groups[group].Lines.Single(l => l.Title == title);
        Assert.Equal(["Only with a session here", Words.Computer, "ntfy"], Row(2, "Usage warning").Boxes.Select(b => b.Title));
        Assert.Equal([Words.Computer, "ntfy"], Row(2, "High memory use").Boxes.Select(b => b.Title));
        await Row(4, "Usage warning").Boxes[1].Set(true);
        Assert.True(w.Stored.Alerts.GetEffective("work", AlertKind.UsageWarning).Mac);
        Assert.False(w.Stored.Alerts.GetEffective("spare", AlertKind.UsageWarning).Mac);
        await Row(2, "Usage warning").Boxes[1].Set(false);  // for all: a profile's own box gives way
        Assert.False(Row(4, "Usage warning").Boxes[1].On);
        await Row(2, "Usage warning").Boxes[0].Set(false);
        Assert.False(w.Stored.Alerts.GetEffective("spare", AlertKind.UsageWarning).ActiveOnly);
    }

    // MARK: Command line, Log, About

    /// <summary>The names on the pages, also those for a screen reader, are the ones the profiles have now.</summary>
    [Fact]
    public async Task TestNamesFollowARename()
    {
        using var w = Samples.World();
        var s = w.App.Settings;
        string?[] Titles() => [.. s.Alerts.Groups.Select(g => g.Title)];
        string[] Spoken() => [s.Profiles.Priority("work").Spoken, s.ExtraUsage.Groups[0].Lines[1].Spoken, .. s.Warmup.Groups[2].Lines.Skip(2).Take(2).Select(l => l.Spoken)];
        Assert.Contains("work", Titles());
        Assert.Equal(["Priority of work", "Extra usage of work", "Warm-up for work", "Cloud job for work"], Spoken());
        // The two names change places.
        Assert.True((await w.Model.UpdateProfile("personal", p => p.Label = "Old")).Worked);
        Assert.True((await w.Model.UpdateProfile("work", p => p.Label = "Personal")).Worked);
        Assert.True((await w.Model.UpdateProfile("personal", p => p.Label = "Work")).Worked);
        Assert.Equal(["ntfy", "Pop-up Style", "All Profiles", "Work", "Personal", "spare", "openrouter"], Titles());
        Assert.Equal(["Priority of Personal", "Extra usage of Personal", "Warm-up for Personal", "Cloud job for Personal"], Spoken());
    }

    /// <summary>A list shows the choice while it is being stored, so that the next key counts from it, and goes back when it was refused.</summary>
    [Fact]
    public void TestAChoiceShowsWhileItIsStored()
    {
        using var w = Samples.World();
        var priority = w.App.Settings.Profiles.Priority("work");
        w.Outside.HoldWork = true;
        _ = priority.Set(1);
        Assert.Equal(1, priority.Value);
        _ = priority.Set(2);
        var shown = new List<int>();
        priority.PropertyChanged += (_, _) => shown.Add(priority.Value);
        w.Model.Tell();
        w.Outside.Release();
        Assert.All(shown, v => Assert.Equal(2, v));  // also after the first of the two was stored
        Assert.Equal((2, 2), (priority.Value, w.Stored.Profile("work")!.Priority));

        w.Store(c => c.Profiles.RemoveAll(p => p.Name == "work"));
        w.Outside.HoldWork = true;
        _ = priority.Set(5);
        Assert.Equal(5, priority.Value);
        w.Outside.Release();
        Assert.Equal((0, "unknown profile 'work'"), (priority.Value, priority.Problem));
    }

    [Fact]
    public async Task TestCommandLine()
    {
        using var w = Samples.World();
        var c = w.App.Settings.CommandLine;
        await c.ProgramCommand.Copy.Run();
        await c.SetUp.Buttons[0].Run();
        Assert.Equal([$"copy \"{w.Env.SelfPath}\" status", "show Setup"], w.Outside.Did);
        w.Outside.Refuses = "the clipboard is in use";
        Assert.Equal("the clipboard is in use", (await c.ToolPath.Copy.Run()).Problem);
        Assert.Equal("the clipboard is in use", c.ToolPath.Copy.Problem);
    }

    [Fact]
    public async Task TestLog()
    {
        using var w = Samples.World();
        var log = w.App.Settings.Log;
        Assert.Equal(["park", "suggest", "switch", "limit"], log.Rows.Select(r => r.Event));
        Assert.Equal(new LogPage.Row("09:00", "switch", "spare → personal", "confirm, menu", w.Env.Tilde(w.Home("Code", "api"))), log.Rows[2]);
        Assert.Equal("4 entries · events.jsonl", log.Footer);
        w.Outside.Now += 86_400;
        w.Model.Refresh();
        Assert.Equal(AppWords.Local(Samples.Morning - 3600).ToString("MMM d HH':'mm"), log.Rows[0].Time);
        Assert.Equal("not a time", AppWords.EventTime("not a time", 0));
        await log.Reveal.Run();
        Assert.Equal(["file events.jsonl"], w.Outside.Did);
        w.Outside.Refuses = "no such folder";
        await log.Reveal.Run();
        Assert.Equal("no such folder", log.Problem);
    }

    [Fact]
    public async Task TestAbout()
    {
        using var w = Samples.World();
        var a = w.App.Settings.About;
        await a.About.Run();
        await a.Welcome.Run();
        await a.Support.Run();
        await w.App.About.ReportIssue.Run();
        Assert.Equal(["show About", "show Welcome", "link https://ko-fi.com/roypadina", "link https://github.com/roypadina/AgentsSessionHopper/issues"], w.Outside.Did);
        Assert.Equal($"Version {HopperInfo.Version}", a.Version);
        w.Outside.Refuses = "no browser";
        await w.App.About.GitHub.Run();
        Assert.Equal("no browser", w.App.About.Problem);
    }
}
