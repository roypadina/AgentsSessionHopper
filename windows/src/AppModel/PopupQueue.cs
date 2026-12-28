namespace SessionHopper.App;

/// <summary>One pop-up on its own.</summary>
/// <param name="Key">For <see cref="PopupQueue.Press"/>. Another key: another pop-up, which comes in anew.</param>
/// <param name="Open">The full card; false: the small form of a Capsule or an Island.</param>
public sealed record SinglePopup(string Key, AlertStyle Shape, PopupContent Content, bool Open);

/// <summary>A row of a group.</summary>
/// <param name="CanToggle">False while every row is always open: then it has no arrow.</param>
public sealed record GroupRow(string Key, PopupContent Content, bool Open, bool CanToggle)
{
    /// <summary>For a screen reader.</summary>
    public string Spoken => $"{Content.Spoken}. {Content.Summary}";
    public string SpokenValue => Open ? "Expanded" : "Collapsed";
    public string ToggleTip => Open ? "Click to collapse" : "Click to expand";
    public string CloseName => $"Dismiss {Content.Title}";
    public double Height => PopupBlockLayout.RowHeight(Content, Open);
}

/// <summary>Two or more pop-ups as one card.</summary>
/// <param name="Title">"3 alerts": all of them, also those that do not show.</param>
/// <param name="Rows">Those that show, the newest first.</param>
/// <param name="More">How many wait under "+N more". 0: that line is not there.</param>
/// <param name="Height">Of the whole card.</param>
public sealed record GroupPopup(string Title, ItemList<GroupRow> Rows, int More, double Height)
{
    public string DismissAll => "Dismiss All";
    public string DismissAllTip => "Dismiss every alert";
    public string MoreText => $"+{More} more";
}

/// <summary>
/// Which pop-up shows, in what form, for how long. One alone shows in its style; two or more show as one group whose rows open on a click, or are
/// always open (Settings, Alerts, Alerts in a group). There is at most one window: <see cref="Single"/> or <see cref="Group"/>, or none when both
/// are null. The window tells what the pointer does and which button was pressed; everything else is decided here.
/// </summary>
public sealed class PopupQueue : Observable
{
    /// <summary>On every pop-up: the app's name, because the pop-ups of several apps look alike.</summary>
    public const string Source = AppWords.App;
    internal const string PreviewKey = "preview";

    private sealed class Entry(string key, PopupItem item, AlertStyle style, bool sound, Func<PopupRole, Task<Outcome>>? act)
    {
        internal bool Sound { get; } = sound;
        /// <summary>It was announced: once, when there is a screen for it.</summary>
        internal bool Told { get; set; }
        internal string Key { get; } = key;
        internal PopupItem Item { get; set; } = item;
        internal AlertStyle Style { get; } = style;
        internal Func<PopupRole, Task<Outcome>>? Act { get; } = act;
        /// <summary>Its time runs: from the moment it is on the screen, not under "+N more".</summary>
        internal bool Timing { get; set; }
    }

    private readonly AppModel app;
    private readonly IUiThread ui;
    private readonly List<Entry> entries = [];  // oldest first; the group shows them newest first
    private readonly PopupBlockState rows = new();
    private HashSet<string> visible = new(StringComparer.Ordinal);
    private bool renderQueued, screenWait, locked, pointer, active;
    private int pointerTurn;

    internal PopupQueue(AppModel app, IUiThread ui)
    {
        (this.app, this.ui) = (app, ui);
        app.Looked = Update;
        app.PropertyChanged += (_, _) =>
        {
            if (rows.Always != app.Settings.GroupAlwaysExpanded) ScheduleRender();
        };
        app.Outside.Happened += moment => ui.Post(() =>
        {
            if (moment is not (SystemMoment.Lock or SystemMoment.Unlock or SystemMoment.Wake)) return;
            locked = moment == SystemMoment.Lock || (locked && moment == SystemMoment.Wake);
            ScheduleRender();
        });
    }

    public SinglePopup? Single { get; private set; }
    public GroupPopup? Group { get; private set; }

    /// <summary>The button of "+N more". It calls <see cref="OpenPanel"/>.</summary>
    public string MoreButton => $"Open {AppWords.TrayTitle} Window";
    public string MoreTip => $"Open the AgentsSessionHopper {Words.MenuBarWindow}";

    // MARK: What the window tells

    /// <summary>
    /// The pointer came over the pop-up, or left it. Leaving counts after 0.3 s, so a pass across the edge does not flicker. While it is there a
    /// small pop-up is open, nothing closes by itself, and one pop-up never turns into a group or back.
    /// </summary>
    public void Pointer(bool inside)
    {
        var turn = ++pointerTurn;
        if (inside) SetPointer(true);
        else app.After(0.3, () => { if (turn == pointerTurn) SetPointer(false); });
    }

    private void SetPointer(bool inside)
    {
        if (pointer == inside) return;
        pointer = inside;
        ScheduleRender();
    }

    /// <summary>True: the pop-up was clicked, or got the keyboard. False: the user clicked somewhere else. It keeps a small pop-up open.</summary>
    public void Activate(bool on)
    {
        if (active == on) return;
        active = on;
        ScheduleRender();
    }

    /// <summary>
    /// A button: the pop-up or its row closes, then its action runs. When that does not work, the pop-up comes back and says why in its detail.
    /// </summary>
    public async Task<Outcome> Press(string key, PopupRole role)
    {
        if (entries.Find(e => e.Key == key) is not { } entry) return default;
        failures.Remove(key);
        Dismiss(key);
        if (entry.Act is null) return default;
        answering.Add(key);
        var outcome = await entry.Act(role);
        answering.Remove(key);
        if (outcome.Problem is not { } problem) return outcome;
        failures[key] = problem;
        Open(entry.Item with { Content = entry.Item.Content with { Detail = problem } }, entry.Style, sound: true, entry.Act);
        return outcome;
    }

    private readonly Dictionary<string, string> failures = new(StringComparer.Ordinal);
    /// <summary>Questions whose answer is being written: a look that began before still has them, and they must not come back for it.</summary>
    private readonly HashSet<string> answering = new(StringComparer.Ordinal);

    /// <summary>A click on a row of the group: it opens or closes.</summary>
    public void Toggle(string key)
    {
        if (rows.Always || Rows().Find(r => r.Id == key) is not { } row) return;
        rows.Toggle(row);
        ScheduleRender();
    }

    /// <summary>"Dismiss All": presses every pop-up's own way to close (alerts: OK, questions: Not now), also of those under "+N more".</summary>
    public void DismissAll()
    {
        foreach (var (key, role) in Closes(Rows())) _ = Press(key, role);
    }

    /// <summary>A row without one is left alone.</summary>
    internal static List<(string Key, PopupRole Role)> Closes(IEnumerable<PopupBlockRow> rows) =>
        [.. rows.Where(r => r.Content.Close is not null).Select(r => (r.Id, r.Content.Close!.Role))];

    /// <summary>The button of "+N more".</summary>
    public void OpenPanel() => app.Outside.Show(AppWindow.Panel);

    // MARK: Previews (Settings, Alerts)

    /// <summary>A preview of one style is open: a change of the style shows it again.</summary>
    internal bool IsPreviewShowing => entries.Exists(e => e.Key == PreviewKey);
    internal AlertKind LastPreview { get; private set; } = AlertKind.Switched;

    /// <summary>A sample of <paramref name="kind"/> whose buttons only close it. With other pop-ups open it joins their group, as a real alert would.</summary>
    internal void Preview(AlertKind kind, AlertStyle style, bool sound = true)
    {
        ClosePreviews();
        LastPreview = kind;
        Open(Popups.Sample(kind, app.Outside.Now) with { Key = PreviewKey, AutoClose = null }, style, sound, null);
    }

    /// <summary>Three samples as a group, whose buttons only close their row.</summary>
    internal void PreviewGroup()
    {
        ClosePreviews();
        foreach (var kind in new[] { AlertKind.NoRoom, AlertKind.UsageWarning, AlertKind.Switched })
            Open(Popups.Sample(kind, app.Outside.Now) with { Key = $"{PreviewKey}|{Popups.Raw(kind)}", AutoClose = null }, kind.DefaultStyle,
                sound: kind == AlertKind.NoRoom, null);  // one sound for the three
    }

    private void ClosePreviews()
    {
        foreach (var key in entries.Select(e => e.Key).Where(k => k.StartsWith(PreviewKey, StringComparison.Ordinal)).ToList()) Dismiss(key);
    }

    // MARK: What shows (Swift: Notifier)

    /// <summary>Alerts already in the log when the app started are not news.</summary>
    private HashSet<string>? seen;
    /// <summary>The kind each open question was shown as.</summary>
    private readonly Dictionary<string, string> openKinds = new(StringComparer.Ordinal);

    /// <summary>After every look at the state: shows what is new, brings open questions up to date and closes those that went away.</summary>
    private void Update(HopperSnapshot s, IReadOnlyList<AlertRecord> alerts)
    {
        var config = s.Config;
        // One question per profile, not one per session.
        var groups = app.Settings.NotificationsEnabled ? s.AttentionGroups.DistinctBy(g => g.Suggestion.From, StringComparer.Ordinal).ToList() : [];
        var usage = Popups.UsageOf(s);

        // Alerts the engine decided on: per profile and kind, one per event however many sessions moved.
        var fresh = seen is null ? [] : alerts.Where(a => !seen.Contains(a.Id)).ToList();
        seen ??= new(StringComparer.Ordinal);
        seen.UnionWith(alerts.Select(a => a.Id));
        foreach (var r in fresh)
            if (r.Mac && !Popups.Shadowed(r.Kind, r.Profile, groups))
                Open(Popups.Item(r, s.Percent(r.Profile), s.Now, config, usage), config.AlertStyle(r.Kind), sound: true, null);

        var asked = groups.Select(g => $"ask|{g.Suggestion.From}").ToHashSet(StringComparer.Ordinal);
        foreach (var key in entries.Select(e => e.Key).ToList())
        {
            var parts = key.Split('|');
            // An alert a question now says better; a question answered in the panel, moved on, or turned off.
            if (parts is ["alert", var kind, var profile] && Popups.Shadowed(kind, profile, groups)) Dismiss(key);
            if (parts[0] == "ask" && !asked.Contains(key)) Dismiss(key);
        }
        foreach (var key in failures.Keys.Where(k => !asked.Contains(k)).ToList()) failures.Remove(key);

        foreach (var g in groups)
        {
            var item = Popups.Item(g, config, app.Env.Tilde, s.Now, usage);
            if (answering.Contains(item.Key)) continue;
            if (failures.TryGetValue(item.Key, out var problem)) item = item with { Content = item.Content with { Detail = problem } };
            var from = g.Suggestion.From;
            // Another case now (warning, then limit): its own style, sound and announcement.
            if (entries.Exists(e => e.Key == item.Key) && openKinds.GetValueOrDefault(item.Key) != item.Kind) Dismiss(item.Key);
            openKinds[item.Key] = item.Kind;
            Open(item, config.AlertStyle(item.Kind), sound: true, role =>
            {
                // The group as it is when pressed: the button answers for every session asking now.
                if (app.Snapshot.AttentionGroups.Find(x => x.Suggestion.From == from) is not { } now) return Outcome.Done;
                return role switch
                {
                    PopupRole.Move => app.ConfirmMove(now),
                    PopupRole.NotNow => app.NotNow(now),
                    PopupRole.Hold => app.Hold(now),
                    _ => Outcome.Done,
                };
            });
        }
    }

    // MARK: The queue

    /// <summary>A key that is open gets the new content in place: no sound and no announcement, because open questions come again with every look.</summary>
    private void Open(PopupItem item, AlertStyle style, bool sound, Func<PopupRole, Task<Outcome>>? act)
    {
        if (entries.Find(e => e.Key == item.Key) is { } open)
        {
            if (open.Item == item) return;
            open.Item = item;
            ScheduleRender();
            return;
        }
        entries.Add(new Entry(item.Key, item, style, sound && item.Content.Level != PopupLevel.Info, act));
        ScheduleRender();
    }

    private void Dismiss(string key)
    {
        if (entries.RemoveAll(e => e.Key == key) == 0) return;
        rows.Keep(entries.Select(e => e.Key).ToHashSet(StringComparer.Ordinal));  // a key back later starts as new
        ScheduleRender();
    }

    private List<PopupBlockRow> Rows() => [.. Enumerable.Reverse(entries).Select(e => new PopupBlockRow(e.Key, e.Item.Content, e.Item.PinnedOpen))];

    /// <summary>One pass for all that happens at once: closing and showing again in one look never flickers.</summary>
    private void ScheduleRender()
    {
        if (renderQueued) return;
        renderQueued = true;
        ui.Post(() => { renderQueued = false; Render(); });
    }

    /// <summary>
    /// One pop-up alone is a single one (false), more are a group (true), none is null. Under the pointer the window keeps its form; it changes once
    /// the pointer leaves.
    /// </summary>
    internal static bool? Mode(int count, (bool Group, bool Held)? current) => count == 0 ? null : current is { Held: true } c ? c.Group : count > 1;

    /// <summary>The pop-up a single window shows: the one under the pointer while it is still open, else the oldest.</summary>
    internal static string SingleKey(string? shown, bool held, IReadOnlyList<string> keys) => shown is not null && held && keys.Contains(shown) ? shown : keys[0];

    private void Render()
    {
        rows.Always = app.Settings.GroupAlwaysExpanded;
        var room = locked ? null : app.Outside.ScreenRoom;
        if (entries.Count > 0 && room is null)
        {
            // No screen, for example right after waking: what is open stays, the rest waits for one. A locked screen tells when it is back.
            if (screenWait || locked) return;
            screenWait = true;
            app.After(30, () => { screenWait = false; ScheduleRender(); });
            return;
        }
        var isOpen = Single is not null || Group is not null;
        // A held single pop-up that is gone cannot stay.
        var keeps = Single is null || entries.Exists(e => e.Key == Single.Key);
        var form = Mode(entries.Count, isOpen && keeps ? (Group is not null, pointer) : null);
        var before = (Single, Group);
        if (form is null)
        {
            (Single, Group) = (null, null);
            visible.Clear();
        }
        else if (form == false)
        {
            var key = SingleKey(Single?.Key, pointer, entries.ConvertAll(e => e.Key));
            if (Single?.Key != key) LetGo();
            var e = entries.Find(x => x.Key == key)!;
            var always = PopupLayout.Geometry(e.Style, e.Item.Content).Collapsed is null;
            (Single, Group) = (new SinglePopup(key, e.Style, e.Item.Content, always || pointer || active || e.Item.PinnedOpen), null);
            visible = new([key], StringComparer.Ordinal);
        }
        else
        {
            if (Group is null) LetGo();
            var all = Rows();
            var shown = PopupBlockLayout.Shown(all.ConvertAll(r => r.Content), room!.Value - 2 * PopupLayout.Margin);
            var height = PopupBlockLayout.Height(all.ConvertAll(r => (r.Content, rows.IsOpen(r))), shown);
            (Single, Group) = (null, new GroupPopup(TitleOf(all.Count), new(all.Take(shown).Select(r => new GroupRow(r.Id, r.Content, rows.IsOpen(r), !rows.Always))),
                all.Count - shown, height));
            visible = all.Take(shown).Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        }
        if (form is null) LetGo();
        foreach (var e in entries)
        {
            if (e.Timing || !visible.Contains(e.Key) || e.Item.AutoClose is not double seconds) continue;
            e.Timing = true;
            CloseLater(e, seconds);
        }
        if (before != (Single, Group)) Tell();
        foreach (var e in entries.FindAll(e => !e.Told))
        {
            e.Told = true;
            // The pop-up never takes the keyboard, so a screen reader has to be told.
            var c = e.Item.Content;
            app.Outside.Announce($"{c.State}: {c.Title}. {c.Detail}");
            if (e.Sound) app.Outside.PlayAlert();
        }
    }

    /// <summary>Another window comes, or none: nobody points at it yet.</summary>
    private void LetGo()
    {
        (pointer, active) = (false, false);
        pointerTurn++;
    }

    internal static string TitleOf(int count) => count == 1 ? "1 alert" : $"{count} alerts";

    /// <summary>
    /// News closes on its own, counting only while it is on the screen, and not while the pointer is over the window or it was clicked: a row that
    /// leaves would move the others under the pointer.
    /// </summary>
    private void CloseLater(Entry e, double seconds) => app.After(seconds, () =>
    {
        // By the entry itself: one with the same key that came later has its own time.
        if (!entries.Contains(e)) return;
        if (!visible.Contains(e.Key)) e.Timing = false;  // under "+N more": starts again when it shows
        else if (pointer || active || locked) CloseLater(e, 3);
        else Dismiss(e.Key);
    });
}
