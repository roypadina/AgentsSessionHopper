using System.Globalization;

namespace SessionHopper.App;

/// <summary>A page of the settings: its groups of lines from top to bottom. Some pages have more than lines; see their class.</summary>
public abstract class SettingsPage : Observable
{
    private protected SettingsPage(AppModel app, string title, Symbol symbol)
    {
        (App, Title, Symbol) = (app, title, symbol);
        app.PropertyChanged += (_, _) => Tell();
    }

    private protected AppModel App { get; }
    private protected HopperConfig Config => App.Config;

    /// <summary>The Claude accounts, without the API-key profiles.</summary>
    private protected IEnumerable<Profile> Claude => Config.Profiles.Where(p => !p.IsGateway);
    private protected string Named(string profile) => Config.Display(profile);

    /// <summary>In the sidebar, at the top of the page, and the window's title while it is open.</summary>
    public string Title { get; }
    public Symbol Symbol { get; }
    public virtual IReadOnlyList<SettingGroup> Groups => [];

    /// <summary>For what does not belong to one line, at the end of the page. Null after the next action that went well.</summary>
    public string? Problem { get; private protected set; }

    /// <summary>The page comes on the screen: what only it needs is read.</summary>
    internal virtual void Opened() { }
    internal virtual void Closed() { }

    private protected async Task<Outcome> Say(Task<Outcome> action)
    {
        var outcome = await action;
        Problem = outcome.Text;
        Tell();
        return outcome;
    }

    internal override void Tell()
    {
        foreach (var group in Groups)
            foreach (var line in group.Lines) line.Tell();
        base.Tell();
    }

    /// <summary>A switch for one value of <c>config.json</c>.</summary>
    private protected ToggleLine Switch(string title, Func<HopperConfig, bool> get, Action<HopperConfig, bool> set) =>
        new(title, () => get(Config), on => App.Update(c => set(c, on)));
}

/// <summary>The settings window: a sidebar with the pages, and the open one. The page stays the same while the app runs.</summary>
public sealed class SettingsModel : Observable
{
    /// <summary>The window's width, and the page's beside the sidebar.</summary>
    public const double Width = 780, PageWidth = 583;

    private readonly AppModel app;
    private bool open;

    internal SettingsModel(AppModel app, PopupQueue popups)
    {
        this.app = app;
        General = new(app);
        HandOff = new(app);
        ExtraUsage = new(app);
        Warmup = new(app);
        Prompts = new(app);
        Alerts = new(app, popups);
        Profiles = new(app);
        CommandLine = new(app);
        Log = new(app);
        About = new(app);
        Pages = [General, HandOff, ExtraUsage, Warmup, Prompts, Alerts, Profiles, CommandLine, Log, About];
        Page = General;
    }

    public GeneralPage General { get; }
    public HandOffPage HandOff { get; }
    public ExtraUsagePage ExtraUsage { get; }
    public WarmupPage Warmup { get; }
    public PromptsPage Prompts { get; }
    public AlertsPage Alerts { get; }
    public ProfilesPage Profiles { get; }
    public CommandLinePage CommandLine { get; }
    public LogPage Log { get; }
    public AboutPage About { get; }

    /// <summary>All of them, as they stand in the sidebar.</summary>
    public IReadOnlyList<SettingsPage> Pages { get; }

    /// <summary>The one that shows, or would.</summary>
    public SettingsPage Page { get; private set; }

    /// <summary>The user picked a page.</summary>
    public void Go(SettingsPage page)
    {
        if (open && page != Page) Page.Closed();
        var opens = !open || page != Page;
        Page = page;
        if (open && opens) page.Opened();
        Tell();
    }

    /// <summary>Where the window stood the last time, as <see cref="Placed"/> got it.</summary>
    public string Place => app.Settings.SettingsPlace;

    /// <summary>The window closed there.</summary>
    public void Placed(string place) => _ = app.ChangeSettings(s => s with { SettingsPlace = place });

    /// <summary>The window was opened.</summary>
    public void WindowOpened()
    {
        if (open) return;
        open = true;
        Page.Opened();
        Tell();
    }

    /// <summary>The window was closed.</summary>
    public void WindowClosed()
    {
        if (!open) return;
        open = false;
        Page.Closed();
    }
}

public sealed class GeneralPage : SettingsPage
{
    private static readonly (TrayMode Mode, string Title)[] Modes =
    [
        (TrayMode.Fullest, "Fullest profile in use"), (TrayMode.EachActive, "Each profile in use"), (TrayMode.Chosen, "Profiles I choose"), (TrayMode.Off, "Nothing"),
    ];

    private readonly PerProfile<ToggleLine> picked;
    private readonly ButtonsLine removeKey;
    private readonly InfoLine spendChecked;

    internal GeneralPage(AppModel app) : base(app, "General", Symbol.Gear)
    {
        OpenAtSignIn = new(app);
        Notifications = new("Notify me when a session should move", () => app.Settings.NotificationsEnabled, on => app.ChangeSettings(s => s with { NotificationsEnabled = on }));
        IdleGuard = Switch("Idle guard", c => c.IdleGuard, (c, on) => c.IdleGuard = on);
        IdleMinutes = new("Check an idle session after", () => Config.GuardIdleMinutes, v => app.Update(c => c.GuardIdleMinutes = v),
            v => $"{((int)v).ToString(CultureInfo.InvariantCulture)} min", HopperConfig.MinGuardIdleMinutes, HopperConfig.MaxGuardIdleMinutes)
        {
            EnabledWhen = () => Config.IdleGuard,
        };
        TrayUsage = new("Usage in the icon", Array.ConvertAll(Modes, m => new ChoiceOption((int)m.Mode, m.Title)), () => (int)app.Settings.TrayMode,
            v => app.ChangeSettings(s => s with { TrayMode = (TrayMode)v })) { Radio = true };
        picked = new(name => new ToggleLine(() => Named(name), () => app.Settings.TrayProfiles.Contains(name), on => app.ChangeSettings(s => s with
        {
            TrayProfiles = [.. s.TrayProfiles.Where(n => n != name), .. on ? [name] : Array.Empty<string>()],
        })));
        Shortcut = new(app);

        ShowSpend = new("Show what API-key profiles spent", () => app.Settings.ShowSpend, async on =>
        {
            var outcome = await app.ChangeSettings(s => s with { ShowSpend = on });
            app.RefreshSpend(force: true);
            return outcome;
        });
        FieldLine? field = null;
        AdminKey = field = new FieldLine("Anthropic Admin key", () => "sk-ant-admin…", _ => Outcome.Done, SaveKey)
        {
            Secret = true,
            Button = new Press("Save", $"Keep the key in the {Words.Keychain}", () => field!.Submit(), () => field!.Text.Length > 0),
        };
        async Task<Outcome> SaveKey()
        {
            var key = field!.Text;
            if (key.Length == 0) return default;
            field.Text = "";
            return await app.SetAdminKey(key);
        }
        removeKey = new("Anthropic Admin key", new Press("Remove", $"Delete the key from the {Words.Keychain}", () => app.SetAdminKey(null)));
        spendChecked = new("", () => app.SpendCheckedAt is not double at ? ""
            : $"Checked {AppWords.Local(at).ToString("t", CultureInfo.CurrentCulture)}" + (app.SpendErrors.Count == 0 ? "" : ": " + string.Join("; ", app.SpendErrors)))
        {
            WarningWhen = () => app.SpendErrors.Count > 0,
        };
        Setup = new("Profiles, logins and shell", new Press("Run Setup Again…", "Open the setup window", () => AppModel.Do(() => app.Outside.Show(AppWindow.Setup))));

        Groups =
        [
            new(null, (string?)null, OpenAtSignIn, Notifications),
            new("Idle Guard", "Wakes a session that sits idle with unfinished work. The agent ends it with `sessionhopper guard done`. Turning it off and the idle time apply at once, turning it on from a session's next start or move; each check is one turn.",
                IdleGuard, IdleMinutes),
            new(AppWords.TrayTitle, "\"In use\" means a session runs on it now. The icon has room for one number: the profiles one by one are in its tip, for each profile in use or the ones you choose. Give a profile a short label in Profiles to choose its name there.",
                () => [TrayUsage, .. app.Settings.TrayMode == TrayMode.Chosen ? Config.Profiles.Select(p => picked[p.Name]) : []]),
            new("Keyboard Shortcut", (string?)null, Shortcut),
            new("API-Key Spend", $"Every 15 minutes, on the profile's row in the {Words.MenuBarWindow}. OpenRouter: today and this month (UTC), read with the profile's own key. Anthropic API: the last 30 days, actual cost up to yesterday 00:00 UTC plus an estimate for yesterday and today from token counts; this needs an Admin key of the key's organization (Claude Console → Settings → Admin keys), kept in the {Words.Keychain} and sent only to api.anthropic.com.",
                SpendLines),
            // The Mac's text also names what this app does not have: the update check, usage data and bug reports.
            new("Setup", "AgentsSessionHopper makes no network requests of its own (besides ntfy alerts and API-key spend you turn on) and never reads your Claude login. Usage comes from what Claude Code shows its own status line; a profile not seen for 6 hours (or every profile, on Refresh) is checked with one tiny `claude -p` on Haiku, a small request on that account; opt-in warm-up sends the same.",
                Setup),
        ];
    }

    public override IReadOnlyList<SettingGroup> Groups { get; }
    public SignInLine OpenAtSignIn { get; }
    public ToggleLine Notifications { get; }
    public ToggleLine IdleGuard { get; }
    public StepperLine IdleMinutes { get; }

    /// <summary>The values are <see cref="TrayMode"/>. With "Profiles I choose" a switch per profile follows.</summary>
    public ChoiceLine TrayUsage { get; }
    public ShortcutLine Shortcut { get; }
    public ToggleLine ShowSpend { get; }

    /// <summary>Shows while no key is stored; else a line with "Remove".</summary>
    public FieldLine AdminKey { get; }
    public ButtonsLine Setup { get; }

    private IEnumerable<SettingLine> SpendLines()
    {
        yield return ShowSpend;
        if (!App.Settings.ShowSpend) yield break;
        yield return App.HasAdminKey ? removeKey : AdminKey;
        if (App.SpendCheckedAt is not null) yield return spendChecked;
    }

    internal override void Opened() => _ = App.LookForSecrets();
    internal override void Tell()
    {
        OpenAtSignIn.Read();
        base.Tell();
    }
}

/// <summary>The switch that has the app start at sign-in, here and in the welcome window.</summary>
public sealed class SignInLine : SettingLine
{
    private readonly AppModel app;
    private SignInStart state;

    internal SignInLine(AppModel app) : base(() => AppWords.OpenAtSignIn)
    {
        this.app = app;
        OpenSettings = new("Allow in Startup Apps…", "Open Windows Settings", () => AppModel.Do(app.Outside.OpenSignInSettings));
        Read();
    }

    /// <summary>What Windows says now; the user may change it there at any time.</summary>
    internal void Read() => state = app.Outside.SignInStart;

    public bool On => state == SignInStart.On;

    /// <summary>The user switched it off in Windows' own settings, where only the user can switch it on again: show <see cref="OpenSettings"/>.</summary>
    public bool Blocked => state == SignInStart.Blocked;
    public Press OpenSettings { get; }

    public Task<Outcome> Set(bool on)
    {
        var outcome = AppModel.Do(() => app.Outside.SetSignInStart(on));
        Read();
        return Keep(outcome);
    }
}

/// <summary>The shortcut that opens the panel from any program.</summary>
public sealed class ShortcutLine : SettingLine
{
    private readonly AppModel app;

    internal ShortcutLine(AppModel app) : base(() => $"Open the {Words.MenuBarWindow}")
    {
        this.app = app;
        CaptionText = () => "Esc cancels, Delete removes. Works from any app.";
    }

    private static string Taken => $"Another app or {AppWords.System} already uses this shortcut. Record a different one.";

    /// <summary>"Ctrl+Alt+H", or "" for none.</summary>
    public string Value => app.Settings.Shortcut;

    /// <summary>
    /// The recorder starts (true) or ends (false) reading keys. Meanwhile the shortcut is off, so that pressing it again records it instead of
    /// opening the panel.
    /// </summary>
    public void Recording(bool on)
    {
        if (on) app.Outside.SetShortcut("");
        else Register();
    }

    /// <summary>Takes a new shortcut, "" for none. It is kept also when Windows refuses it, and the answer says so.</summary>
    public async Task<Outcome> Set(string shortcut)
    {
        if (shortcut.Length > 0 && !shortcut.Split('+').SkipLast(1).Any(m => m is "Ctrl" or "Alt" or "Win"))
            return await Keep(Outcome.Failed($"Use {AppWords.Modifiers} with the key."));
        var outcome = await app.ChangeSettings(s => s with { Shortcut = shortcut });
        if (!outcome.Worked) return await Keep(Task.FromResult(outcome));
        return Register();
    }

    /// <summary>Hands the stored shortcut to Windows.</summary>
    internal Outcome Register()
    {
        var outcome = new Outcome(app.Outside.SetShortcut(Value) ? null : Taken);
        Problem = outcome.Problem;
        Tell();
        return outcome;
    }
}

public sealed class HandOffPage : SettingsPage
{
    private readonly PerProfile<ChoiceLine> weekly;
    private readonly PerProfile<(ToggleLine Own, StepperLine Suggest, StepperLine Hard)> own;

    internal HandOffPage(AppModel app) : base(app, "Hand-off", Symbol.Swap)
    {
        MoveWithoutAsking = Switch("Move without asking", c => c.AutoMove, (c, on) => c.AutoMove = on);
        HoldEverySession = new("Hold every session", () => app.HoldAll, app.SetHoldAll);
        SuggestAt = Percent("Suggest a move at", () => Config.SuggestThreshold, v => app.Update(c => c.SuggestThreshold = v), 50, 95);
        FullAt = Percent("Plan counts as full at", () => Config.HardThreshold, v => app.Update(c => c.HardThreshold = v), 80, 100);
        WeeklyHold = Switch("Hold accounts at a weekly limit", c => c.WeeklyBlockThreshold < 100, (c, on) => c.WeeklyBlockThreshold = on ? 90 : 100);
        HoldFrom = Percent("Hold from", () => Config.WeeklyBlockThreshold, v => app.Update(c => c.WeeklyBlockThreshold = v), 50, 99, indented: true);

        ChoiceOption[] choices = [new(0, "Same as above"), new(100, "Never hold"), .. new[] { 70, 75, 80, 85, 90, 95 }.Select((v, i) => new ChoiceOption(v, $"From {v}%", Divided: i == 0))];
        weekly = new(name => new ChoiceLine(() => $"{Named(name)}: weekly hold", choices, () => (int)(Config.Profile(name)?.WeeklyBlockThreshold ?? 0),
            v => app.UpdateProfile(name, p => p.WeeklyBlockThreshold = v == 0 ? null : v)));
        own = new(name => (
            // On: starts from the values above. Off: back to them.
            new ToggleLine(() => $"{Named(name)}: own thresholds", () => HasOwn(Config.Profile(name)), on => app.Update(c =>
            {
                if (c.Profile(name) is not { } p) return;
                p.SuggestThreshold = on ? c.SuggestThreshold : null;
                p.HardThreshold = on ? c.HardThreshold : null;
            })),
            Percent("Suggest a move at", () => Config.Suggest(name), v => app.UpdateProfile(name, p => p.SuggestThreshold = v), 50, 95, indented: true),
            Percent("Plan counts as full at", () => Config.Hard(name), v => app.UpdateProfile(name, p => p.HardThreshold = v), 80, 100, indented: true)));

        Groups =
        [
            new(null, "Off by default. When on, a session past the threshold moves to the next profile with room at the end of its current turn, without a prompt. Every move is still written to the log. Use it only with accounts that are all yours.",
                MoveWithoutAsking),
            new(null, "A held session stays on its profile: no park, no automatic move.", HoldEverySession),
            new("Thresholds", "Share of an account's 5-hour or weekly limit. From the first one you are asked to move to an account with room. Past the second the plan counts as full: the session moves on, uses the account's extra usage if allowed, or ends at its next turn end.",
                SuggestAt, FullAt),
            new("Weekly Hold", "An account whose weekly usage is at or above this is held: no move, new session or hop picks it until its weekly window resets. A move you choose yourself still goes ahead, with a warning. Sessions already running there keep running.",
                () => [WeeklyHold, .. WeeklyHold.On ? [HoldFrom] : Array.Empty<SettingLine>(), .. Claude.Select(p => weekly[p.Name])]),
            new("Per Account", "An account with its own thresholds is measured against them; the others use the values above.",
                () => Claude.SelectMany(p => own[p.Name] is var o && HasOwn(p) ? new SettingLine[] { o.Own, o.Suggest, o.Hard } : [o.Own])),
        ];
    }

    public override IReadOnlyList<SettingGroup> Groups { get; }
    public ToggleLine MoveWithoutAsking { get; }
    public ToggleLine HoldEverySession { get; }
    public StepperLine SuggestAt { get; }
    public StepperLine FullAt { get; }
    public ToggleLine WeeklyHold { get; }
    /// <summary>Shows only while <see cref="WeeklyHold"/> is on.</summary>
    public StepperLine HoldFrom { get; }

    private static bool HasOwn(Profile? p) => p?.SuggestThreshold is not null || p?.HardThreshold is not null;

    private static StepperLine Percent(string title, Func<double> get, Func<double, Task<Outcome>> set, double least, double most, bool indented = false) =>
        new(title, get, set, v => $"{((int)v).ToString(CultureInfo.InvariantCulture)}%", least, most) { Indented = indented };
}

/// <summary>Extra usage per account, and the order sessions use plans, extra usage and API keys in.</summary>
public sealed class ExtraUsagePage : SettingsPage
{
    private readonly PerProfile<ChoiceLine> allowed;

    internal ExtraUsagePage(AppModel app) : base(app, "Extra Usage", Symbol.Card)
    {
        ChoiceOption[] choices = [new(0, "Not allowed"), .. Enumerable.Range(1, 10).Select(i => new ChoiceOption(i, $"Allowed, priority {i}", Divided: i == 1))];
        allowed = new(name => new ChoiceLine(() => Named(name), choices,
            () => Config.Profile(name) is { } p && Policy.AllowsExtra(p) ? Policy.ExtraPriority(p) : 0,
            v => app.Update(c =>
            {
                if (c.Profile(name) is not { } p) return;
                p.ExtraUsage = v != 0;
                ExtraStore.Clear(name, app.Env.Paths);  // a fresh choice forgets an earlier "used up"
                if (v != 0) p.ExtraPriority = v == SessionHopper.Policy.DefaultExtraPriority ? null : v;
            })) { SpokenText = () => $"Extra usage of {Named(name)}" });
        Groups =
        [
            new("Extra Usage", "Allowed: once the account's plan is full, sessions may go on with its paid extra usage. Turn extra usage on in that account's Claude settings too. Lower priority numbers are used first; plans are 1 and API keys 10 by default. Not allowed: the session moves on or ends at its next turn end. A usage-limit stop marks extra usage used up until the plan resets.",
                () => Claude.Select(p => allowed[p.Name])),
            new("Order of Use", () => Config.GatewayUse == "manual" && Config.Profiles.Exists(p => p.IsGateway)
                ? "Sessions use the first entry with room. API-key profiles are used only when you choose them." : "Sessions use the first entry with room.", Order),
        ];
    }

    public override IReadOnlyList<SettingGroup> Groups { get; }
    private Policy Policy => new(Config, new(StringComparer.Ordinal), 0);

    private readonly List<InfoLine> places = [];
    private List<(Slot Slot, int Priority)> order = [];

    /// <summary>Lines by place, not by profile: a new order only changes their words.</summary>
    private IEnumerable<SettingLine> Order()
    {
        order = Policy.UseOrder(Config.Profiles);
        while (places.Count < order.Count)
        {
            var i = places.Count;
            Slot? At() => i < order.Count ? order[i].Slot : null;
            places.Add(new InfoLine(() => $"{i + 1}. {At()?.Profile.DisplayName}", () => At() is not { } s ? "" : s.Extra ? "extra usage" : s.Profile.IsGateway ? "API key" : "plan"));
        }
        return places.Take(order.Count);
    }
}

public sealed class LogPage : SettingsPage
{
    internal LogPage(AppModel app) : base(app, "Log", Symbol.List) =>
        Reveal = new(AppWords.ShowFile, "Show the log file", () => Say(app.Open(() => app.Outside.ShowFile(app.Env.Paths.Events))));

    /// <summary>One row of the table. The title of each column stands in <see cref="Columns"/>.</summary>
    public sealed record Row(string Time, string Event, string FromTo, string Why, string Folder);

    /// <summary>Titles and widths; 0 takes what is left. A folder that is too long loses its beginning.</summary>
    public static IReadOnlyList<(string Title, double Width)> Columns { get; } = [("Time", 90), ("Event", 55), ("From → to", 120), ("Why", 110), ("Folder", 0)];

    /// <summary>The last 200 hand-offs, the newest first.</summary>
    public IReadOnlyList<Row> Rows => [.. Enumerable.Reverse(App.Snapshot.Events).Select(e => new Row(AppWords.EventTime(e.Ts, App.Snapshot.Now), e.Type,
        string.Join(" → ", new[] { e.From, e.To }.OfType<string>()), string.Join(", ", new[] { e.Trigger, e.Source }.OfType<string>()),
        e.Cwd is null ? "" : App.Env.Tilde(e.Cwd)))];

    public string EmptyTitle => "No Hand-offs Yet";
    public string EmptyText => "Suggestions, moves and parked sessions show up here.";
    public string Footer => $"{App.Snapshot.Events.Count.ToString(CultureInfo.InvariantCulture)} entries · {Path.GetFileName(App.Env.Paths.Events)}";
    public Press Reveal { get; }
}
