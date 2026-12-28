using System.Globalization;

namespace SessionHopper.App;

/// <summary>What the icon says, the most urgent first.</summary>
public enum TraySign
{
    /// <summary>A session asks where to go on.</summary>
    Question,
    /// <summary>A profile with a live session is at its limit.</summary>
    Full,
    /// <summary>Nothing to tell.</summary>
    Plain,
}

/// <summary>The icon, as data.</summary>
/// <param name="Number">Percent to draw in the icon, 0 to 100 or above. Null: the plain icon.</param>
/// <param name="Role">Colour of the number, and of the sign where there is no number.</param>
public sealed record TrayIcon(TraySign Sign, int? Number, Role Role);

/// <summary>
/// The icon in the system tray: what it shows, says and offers. Windows shows no text beside an icon, so the fullest profile's usage is drawn in it,
/// and the profiles one by one are in the tip. It tells of a change only when <see cref="Icon"/> or <see cref="Tip"/> is another one.
/// </summary>
public sealed class TrayModel : Observable
{
    /// <summary>Longest tip Windows shows.</summary>
    public const int TipLength = 127;

    private readonly AppModel app;

    internal TrayModel(AppModel app)
    {
        this.app = app;
        (Icon, Tip, Spoken) = Now();
        app.PropertyChanged += (_, _) =>
        {
            var next = Now();
            if (next == (Icon, Tip, Spoken)) return;
            (Icon, Tip, Spoken) = next;
            Tell();
        };
    }

    public TrayIcon Icon { get; private set; }

    /// <summary>The tip under the pointer: the app's name, the profiles with their usage, and what is urgent. At most <see cref="TipLength"/> long.</summary>
    public string Tip { get; private set; }

    /// <summary>The icon's name for a screen reader.</summary>
    public string Spoken { get; private set; }

    /// <summary>The icon was clicked.</summary>
    public void Click() => app.Outside.TogglePanel();

    /// <summary>The menu of the right button, made when it opens.</summary>
    public IReadOnlyList<MenuEntry> Menu()
    {
        // The menu is gone when an answer comes, so what fails shows in the panel.
        void Say(Task<Outcome> action) => PanelMenus.Tell(action, outcome =>
        {
            Failed?.Invoke(outcome);
            app.Outside.Show(AppWindow.Panel);
        });
        return
        [
            new("Open", () => app.Outside.Show(AppWindow.Panel)),
            PanelMenus.MoveAll(app, Say),
            PanelMenus.PauseAll(app, Say),
            new("Show Hand-off Log", () => ShowLog?.Invoke()),
            MenuEntry.Separator,
            new("Settings…", () => app.Outside.Show(AppWindow.Settings), Key: "Ctrl+,"),
            new("Contribute", () => Say(app.OpenLink(AboutModel.ContributeLink))),
            new("About AgentsSessionHopper", () => app.Outside.Show(AppWindow.About)),
            new("Support on Ko-fi ☕", () => Say(app.OpenLink(HopperInfo.KoFi))),
            MenuEntry.Separator,
            new("Quit AgentsSessionHopper", app.Outside.Quit, Key: "Ctrl+Q"),
        ];
    }

    internal Action<Outcome>? Failed { get; set; }
    internal Action? ShowLog { get; set; }

    private (TrayIcon, string, string) Now()
    {
        var s = app.Snapshot;
        var mode = app.Settings.TrayMode;
        var active = s.Sessions.Select(x => x.Record.Profile).ToHashSet(StringComparer.Ordinal);
        var full = active.Any(p => (s.Percent(p) ?? 0) >= app.Config.Hard(p));
        var asks = s.NeedsAttention.Count > 0;
        var sign = asks ? TraySign.Question : full ? TraySign.Full : TraySign.Plain;
        var worst = s.WorstLivePercent;

        // The number's colour says how the profile it belongs to stands. Its own limits can differ from another one's, so a full one always wins.
        var number = mode == TrayMode.Fullest && worst is double w ? (int)Math.Round(w, MidpointRounding.AwayFromZero) : (int?)null;
        var fullest = active.FirstOrDefault(p => worst is not null && s.Percent(p) == worst);
        var role = full ? Role.Fix : number is not null ? app.SeverityOf(fullest!).Role : asks ? Role.Turn : Role.Quiet;
        if (number is not null && !full && role == Role.Quiet) role = Role.Ready;

        var shown = app.Config.Profiles.FindAll(p => mode == TrayMode.Chosen ? app.Settings.TrayProfiles.Contains(p.Name) : active.Contains(p.Name));
        return (new TrayIcon(sign, number, role), TipOf(shown, asks, full), SpokenOf(mode, shown, worst, asks, full));
    }

    private string TipOf(List<Profile> shown, bool asks, bool full)
    {
        var top = AppWords.App;
        var end = (asks ? "\nA session needs you" : "") + (full ? "\nA profile is full" : "");
        var names = shown.ConvertAll(p => p.DisplayName);
        string Item(Profile p, string name) => $"{name} {AppWords.Percent(app.Snapshot.Percent(p.Name))}";
        string Join(IEnumerable<string> items) => string.Join(" · ", items) is { Length: > 0 } text ? "\n" + text : "";

        var tip = top + Join(shown.Select(p => Item(p, p.DisplayName))) + end;
        if (tip.Length <= TipLength) return tip;
        var brief = shown.ConvertAll(p => Item(p, ShortName(p.DisplayName, names)));
        for (var count = brief.Count; count > 0; count--)
        {
            tip = top + Join([.. brief.Take(count), .. count < brief.Count ? [$"+{brief.Count - count} more"] : Array.Empty<string>()]) + end;
            if (tip.Length <= TipLength) return tip;
        }
        return top + end;
    }

    private string SpokenOf(TrayMode mode, List<Profile> shown, double? worst, bool asks, bool full)
    {
        var text = AppWords.App;
        if (mode is TrayMode.EachActive or TrayMode.Chosen)
            text += string.Concat(shown.Select(p => $", {p.DisplayName} {(app.Snapshot.Percent(p.Name) is double v ? AppWords.Whole(v) + " percent" : "unknown")}"));
        else if (worst is double p) text += $", fullest profile {AppWords.Whole(p)} percent";
        return text + (asks ? ", a session needs you" : "") + (full ? ", a profile is full" : "");
    }

    /// <summary>1 to 6 characters: the shortest start of <paramref name="name"/> no other name in <paramref name="names"/> begins with.</summary>
    internal static string ShortName(string name, IReadOnlyList<string> names)
    {
        var parts = new StringInfo(name);
        string Start(int n) => parts.SubstringByTextElements(0, Math.Min(n, parts.LengthInTextElements));
        if (parts.LengthInTextElements == 0) return name;
        for (var n = 1; n <= 6; n++)
            if (!names.Any(other => other != name && other.StartsWith(Start(n), StringComparison.OrdinalIgnoreCase))) return Start(n);
        return Start(6);
    }
}

/// <summary>The menus that both the tray icon and the panel have.</summary>
internal static class PanelMenus
{
    internal static readonly (string Title, string Spec)[] Pauses =
    [
        ("For 30 Minutes", "30m"), ("For 1 Hour", "1h"), ("For 4 Hours", "4h"),
        ("Until Its 5-Hour Reset", "5h-reset"), ("Until Its Weekly Reset", "weekly-reset"), ("Until I Resume It", "forever"),
    ];

    /// <summary>Waits for an action of a menu and hands on what the user has to know.</summary>
    internal static async void Tell(Task<Outcome> action, Action<Outcome> say)
    {
        var outcome = await action;
        if (outcome.Text is not null) say(outcome);
    }

    internal static string WithUsage(AppModel app, Profile p) => $"{p.DisplayName} ({AppWords.Percent(app.Snapshot.Percent(p.Name))})";

    /// <summary>Moves every live session to one profile at its turn end.</summary>
    internal static MenuEntry MoveAll(AppModel app, Action<Task<Outcome>> say)
    {
        var sessions = app.Snapshot.Sessions;
        return new("Move All Sessions To", Enabled: sessions.Count > 0,
            Tip: sessions.Count == 0 ? "No sessions running" : "Each session moves when its current turn ends",
            Items: app.Config.Profiles.ConvertAll(p => new MenuEntry(WithUsage(app, p), () => say(app.MoveAll(p.Name)),
                Enabled: !p.IsPaused(app.Snapshot.Now) && sessions.Exists(s => s.Record.Profile != p.Name))));
    }

    internal static MenuEntry PauseAll(AppModel app, Action<Task<Outcome>> say) =>
        new("Pause or Resume", Items: app.Config.Profiles.ConvertAll(p => PauseOne(app, p, say)));

    /// <summary>Pauses a profile (it counts as full: nothing lands there, its sessions move off at turn end), or uses it again.</summary>
    internal static MenuEntry PauseOne(AppModel app, Profile p, Action<Task<Outcome>> say)
    {
        var s = app.Snapshot;
        if (p.IsPaused(s.Now)) return new($"Resume {p.DisplayName}", () => say(app.Pause(p.Name, null)));
        return new($"Pause {p.DisplayName}", Items: Array.ConvertAll(Pauses, c => new MenuEntry(c.Title, () => say(app.Pause(p.Name, c.Spec)),
            Enabled: Profile.PauseEnd(c.Spec, s.Limits.GetValueOrDefault(p.Name), s.Now) is not null)));
    }
}
