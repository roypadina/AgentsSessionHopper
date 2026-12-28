namespace SessionHopper.App;

/// <summary>One part of the ring at the top of the panel.</summary>
public sealed record RoleCount(Role Role, int Count, string Words);

/// <summary>What the user can answer to a question.</summary>
public enum Answer { Move, NotNow, Hold }

/// <summary>
/// The confirm prompt: nothing moves until the user says so (unless they opted in to moving without asking). One card per profile and question,
/// however many sessions it covers. Two equal ones look the same.
/// </summary>
/// <param name="Detail">At most two lines.</param>
/// <param name="CanMove">False: there is no other profile with room, and the first button is off.</param>
public sealed record QuestionCard(string Id, string Text, string Detail, string Move, bool CanMove, string HoldTip)
{
    public string MoveTip => "Continue there when the turn ends";
    public string NotNow => "Not now";
    public string NotNowTip => "Ask again later";
    public string Hold => "Hold";
}

/// <summary>One profile: its state, the fullest window, and the one fact that matters next. Two equal ones look the same.</summary>
/// <param name="Name">The profile, for the calls of <see cref="PanelModel"/>.</param>
/// <param name="Title">The name to show.</param>
/// <param name="PayPerUse">An API-key profile: no bar and no usage; its name takes that room, and <paramref name="Spent"/> sits at the right.</param>
/// <param name="Percent">For the bar. Null: no bar.</param>
/// <param name="Usage">"5h 88%", "7d 61%" or "–".</param>
/// <param name="Next">When it switches at this pace, when it is free again, or that it is ready.</param>
/// <param name="Resets">"1 limit reset · use by Mar 9", with <see cref="Symbol.LimitReset"/> before it.</param>
/// <param name="Hint">A line under <paramref name="Resets"/>.</param>
/// <param name="Tip">Both windows and the reset.</param>
/// <param name="Sessions">The words of its sessions button; null: no session, and the button's place stays empty.</param>
/// <param name="Spoken">The card's name for a screen reader, and <paramref name="SpokenValue"/> its value.</param>
public sealed record ProfileCard(string Name, string Title, Role Role, Symbol Symbol, bool PayPerUse, double? Percent, string Usage, string? Spent,
    string? Email, string Next, string? Resets, string? Hint, string Tip, string? Sessions, string Spoken, string SpokenValue)
{
    public string ResetsTip => "claude.ai limit resets on this account (Settings › Usage), read from Agents Monitor. Use one with /limit-reset in Claude Code.";
}

/// <summary>
/// The window at the tray icon: what needs the user, then one card per profile. Sessions sit in a menu on their profile's card and the history in
/// Settings, Log, so the window stays short.
/// </summary>
public sealed class PanelModel : Observable
{
    /// <summary>Room for the widest card: "7d 100%" and a name like "second-team".</summary>
    public const double Width = 400;
    /// <summary>Widths in a card: the name, the usage, the sessions button.</summary>
    public const double NameWidth = 83, UsageWidth = 58, SessionsWidth = 96;

    private readonly AppModel app;

    internal PanelModel(AppModel app)
    {
        this.app = app;
        Refresh = new Press(() => "Refresh usage", () => app.Refreshing ? "Refreshing usage…" : "Refresh usage now (one tiny request per profile)",
            () => Say(app.RefreshUsage()), () => !app.Refreshing);
        OpenSettings = new Press("Settings", "Settings", () => AppModel.Do(() => app.Outside.Show(AppWindow.Settings)));
        SetUp = new Press("Set Up Profiles…", "Add your Claude accounts", () => AppModel.Do(() => app.Outside.Show(AppWindow.Setup)), filled: true);
        app.PropertyChanged += (_, _) => Tell();
    }

    public string Title => AppWords.App;

    /// <summary>The ring: the profiles by state, the ones that want a look first. A count can be 0.</summary>
    public IReadOnlyList<RoleCount> Counts
    {
        get
        {
            var all = app.Config.Profiles.ConvertAll(p => p.IsGateway ? Role.Quiet : app.SeverityOf(p.Name).Role);
            (Role, string)[] parts = [(Role.Fix, "at the limit"), (Role.Turn, "near the limit"), (Role.Ready, "with room"), (Role.Quiet, "other")];
            return Array.ConvertAll(parts, x => new RoleCount(x.Item1, all.Count(r => r == x.Item1), x.Item2));
        }
    }

    public string CountsTip => "Profiles: " + string.Join(" · ", Counts.Where(c => c.Count > 0).Select(c => $"{c.Count} {c.Words}"));

    /// <summary>Ctrl+R. Off while a refresh runs. The title is for a screen reader.</summary>
    public Press Refresh { get; }

    /// <summary>Ctrl+,</summary>
    public Press OpenSettings { get; }

    /// <summary>Tip and spoken name of the menu button.</summary>
    public string MoreTip => "More";

    /// <summary>The items of the tray icon's menu, for people who never right-click. Settings has its own button beside it.</summary>
    public IReadOnlyList<MenuEntry> MoreMenu() =>
    [
        PanelMenus.MoveAll(app, Answer),
        PanelMenus.PauseAll(app, Answer),
        new("Show Hand-off Log", () => ShowLog?.Invoke()),
        MenuEntry.Separator,
        new("Contribute", () => Answer(app.OpenLink(AboutModel.ContributeLink))),
        new("About AgentsSessionHopper", () => app.Outside.Show(AppWindow.About)),
        new("Support on Ko-fi ☕", () => Answer(app.OpenLink(HopperInfo.KoFi))),
        MenuEntry.Separator,
        new("Quit AgentsSessionHopper", app.Outside.Quit, Key: "Ctrl+Q"),
    ];

    internal Action? ShowLog { get; set; }

    /// <summary>
    /// What the last action in this window or in the tray's menu has to say, as many lines as it takes: why it did not work, or a warning. Null
    /// after the next one that went well. Also what does not work by itself.
    /// </summary>
    public string? Banner => said ?? app.BackgroundProblem;
    private string? said;

    /// <summary>The questions, one card each, above the profiles.</summary>
    public IReadOnlyList<QuestionCard> Questions => app.Snapshot.AttentionGroups.ConvertAll(Question);

    /// <summary>An answer to a question, for every session on its card.</summary>
    public Task<Outcome> Reply(string questionId, Answer answer) =>
        app.Snapshot.AttentionGroups.Find(g => g.Id == questionId) is not { } group ? Outcome.Done : Say(answer switch
        {
            App.Answer.Move => app.ConfirmMove(group),
            App.Answer.Hold => app.Hold(group),
            _ => app.NotNow(group),
        });

    /// <summary>There is no profile: "No profiles yet" (with <see cref="Symbol.People"/>) and <see cref="SetUp"/> stand in their place.</summary>
    public bool Empty => app.Loaded && app.Config.Profiles.Count == 0;
    public string EmptyText => "No profiles yet";
    public Press SetUp { get; }

    /// <summary>One card per profile, in the list's order.</summary>
    public IReadOnlyList<ProfileCard> Profiles => app.Config.Profiles.ConvertAll(Card);

    /// <summary>The menu of the right button on a card.</summary>
    public IReadOnlyList<MenuEntry> CardMenu(string profile) => app.Config.Profile(profile) is { } p ? [PanelMenus.PauseOne(app, p, Answer)] : [];

    /// <summary>The menu of a card's sessions button: all of them at once, then each with its moves and its hold.</summary>
    public IReadOnlyList<MenuEntry> SessionsMenu(string profile)
    {
        var s = app.Snapshot;
        var sessions = s.SessionsOn(profile);
        if (sessions.Count == 0) return [];
        var others = app.Config.Profiles.FindAll(p => p.Name != profile);
        List<MenuEntry> To(string prefix, Func<Profile, Task<Outcome>> move) =>
            others.ConvertAll(p => new MenuEntry(prefix + PanelMenus.WithUsage(app, p), () => Answer(move(p)), Enabled: !p.IsPaused(s.Now)));
        return
        [
            new(sessions.Count == 1 ? "Move It To" : $"Move All {sessions.Count} To", Items: To("", p => app.MoveAll(profile, p.Name))),
            MenuEntry.Separator,
            .. sessions.Select(session => new MenuEntry(SessionTitle(session), Items:
            [
                .. To("Move to ", p => app.Move(session, p.Name)),
                .. session.Pending is null ? Array.Empty<MenuEntry>() : [new("Cancel Move", () => Answer(app.CancelMove(session)))],
                MenuEntry.Separator,
                // "Hold every session" holds it too and only Settings turns that off, so releasing one here would do nothing.
                new(session.Held ? "Release Hold" : "Hold", () => Answer(app.Hold(session, !session.Held)), Enabled: !(session.Held && app.HoldAll),
                    Tip: session.Held && app.HoldAll ? "Hold every session is on. Turn it off in Settings > Hand-off." : null),
            ])),
        ];
    }

    /// <summary>The words of what happened before the window opened, for example in the tray's menu.</summary>
    internal void Show(Outcome outcome)
    {
        said = outcome.Text;
        Tell();
    }

    private async Task<Outcome> Say(Task<Outcome> action)
    {
        var outcome = await action;
        Show(outcome);
        return outcome;
    }

    private void Answer(Task<Outcome> action) => _ = Say(action);

    internal override void Tell()
    {
        Refresh.Tell();
        base.Tell();
    }

    // MARK: Words

    private QuestionCard Question(SuggestionGroup group)
    {
        var to = group.Suggestion.To;
        return new(group.Id, Headline(group.Suggestion, group.Sessions.Count, app.Config), Detail(group.Sessions, app.Env.Tilde),
            to is null ? "Move at turn end" : $"Move to {app.Config.Display(to)} at turn end", to is not null, HoldTip(group.Sessions.Count));
    }

    internal static string HoldTip(int sessions) => sessions == 1 ? "Keep this session on its profile: no park, no automatic move."
        : $"Keep these {sessions} sessions on their profile: no park, no automatic move.";

    internal static string These(int sessions) => sessions == 1 ? "this conversation" : $"these {sessions} conversations";

    /// <summary>One session: its folder and state. Several: how many work, then their folders. Also the pop-up's third line.</summary>
    internal static string Detail(IReadOnlyList<LiveSession> s, Func<string, string> tilde)
    {
        if (s.Count == 1) return $"{tilde(s[0].Record.Cwd)} · {(s[0].Busy ? "working" : "idle")}";
        var busy = s.Count(x => x.Busy);
        return $"{s.Count} sessions" + (busy > 0 ? $", {busy} working" : "") + " · " + Folders(s, tilde);
    }

    internal static string Folders(IReadOnlyList<LiveSession> s, Func<string, string> tilde) =>
        string.Join(", ", s.Select(x => tilde(x.Record.Cwd)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));

    internal static string Headline(Suggestion s, int count, HopperConfig config)
    {
        var from = config.Display(s.From);
        var to = s.To is null ? null : config.Display(s.To);
        if (s.Reason == Suggestion.Better && to is not null) return $"{to} has room again. Continue {These(count)} on {to} instead of {from} ({s.Detail ?? "fallback"})?";
        var head = s.Reason switch
        {
            "login" => $"{from}'s Claude login expired.",
            "limit" => $"{from} hit its usage limit{(s.Detail is null ? "" : $" ({s.Detail})")}.",
            "paused" => $"{from} is paused.",
            _ => $"{from} is near its usage limit{(s.Percent is double p ? $" ({AppWords.Whole(p)}%)" : "")}.",
        };
        return head + (to is null ? " No other profile has room right now." : $" Continue {These(count)} on {to}?");
    }

    private ProfileCard Card(Profile p)
    {
        var s = app.Snapshot;
        var limits = s.Limits.GetValueOrDefault(p.Name);
        var window = limits?.Blocking(s.Now);
        double? Live(LimitWindow? w) => w is not null && w.IsLive(s.Now) ? w.UsedPercentage : null;
        double? five = Live(limits?.FiveHour), week = Live(limits?.SevenDay);
        var sessions = s.SessionsOn(p.Name).Count;
        var severity = app.SeverityOf(p.Name);
        var next = Outlook(p, limits, sessions > 0);
        var grants = app.Resets.GetValueOrDefault(p.Name) ?? [];
        string? resets = LimitResets.Summary(grants, s.Now), hint = LimitResets.Hint(grants, s.Now);
        var spend = p.IsGateway ? app.SpendLines.GetValueOrDefault(p.Name) : null;
        var email = s.Emails.GetValueOrDefault(p.Name);
        string?[] tip = [p.DisplayName == p.Name ? p.Name : $"{p.DisplayName} ({p.Name})", five is null ? null : $"5h {AppWords.Percent(five)}",
            week is null ? null : $"7d {AppWords.Percent(week)}", limits?.Note(s.Now)];
        static string Said(double? v) => v is double x ? AppWords.Whole(x) + " percent" : "unknown";
        return new(p.Name, p.DisplayName, p.IsGateway ? Role.Quiet : severity.Role, p.IsGateway && severity != Severity.Paused ? Symbol.Dollar : severity.Symbol,
            p.IsGateway, window?.Window.UsedPercentage, window is { } w ? $"{w.Name} {AppWords.Percent(w.Window.UsedPercentage)}" : "–", spend?.Amount, email,
            next, resets, hint, string.Join(" · ", tip.Where(t => !string.IsNullOrEmpty(t))),
            sessions == 0 ? null : SessionsWords(sessions),
            p.IsGateway ? $"{p.DisplayName}, pay per use" + (spend is null ? "" : $", spent {spend.Amount} {spend.Period}")
                : $"{p.DisplayName}, {(email is null ? "" : email + ", ")}{severity.Spoken}, 5-hour usage {Said(five)}, weekly {Said(week)}",
            string.Join(", ", new[] { next, resets, hint }.Where(t => t is not null)));
    }

    internal static string SessionsWords(int count) => $"{count} session{(count == 1 ? "" : "s")}";

    /// <param name="active">The profile has live sessions, so it is spending and a pace means something.</param>
    private string Outlook(Profile p, ProfileLimits? limits, bool active)
    {
        var (s, c) = (app.Snapshot, app.Config);
        var now = s.Now;
        if (p.PausedUntil is double until && until > now) return until >= Profile.PausedForever ? "Paused until you resume it" : $"Paused until {app.Clock(until)}";
        if (s.SignedOut.Contains(p.Name)) return "Not logged in";
        if (new Policy(c, s.Limits, now).HoldNote(p.Name) is { } held) return held;
        if (p.IsGateway) return "Pay per use" + (app.SpendLines.GetValueOrDefault(p.Name) is { } spend ? " · " + spend.Period : "");
        if (limits is null) return "No usage seen yet";
        var text = "Ready";
        if (limits.Percent(now) is double percent)
        {
            var resets = limits.Blocking(now)?.Window.ResetsAt is double r ? ProfileLimits.ResetAt(r, now) : null;
            if (percent >= c.Hard(p.Name)) text = limits.FreeAt(c.Hard(p.Name), now) is double free ? $"Full · {ProfileLimits.ResetAt(free, now)}" : "Full";
            else
            {
                // Past the suggest threshold the session already stayed (held, asked, or no room), so the next event is full. Extra usage elsewhere
                // is no plan to switch to. With no profile to switch to it runs on until the hard threshold.
                var slot = active && percent < c.Suggest(p.Name)
                    ? new Policy(c, s.Limits, now, signedOut: [.. s.SignedOut]).PickSlot(c.Profiles, excluding: p.Name) : null;
                var to = slot is { Extra: false } ? slot.Profile : null;
                if (active && limits.Reaches(to is null ? c.Hard(p.Name) : c.Suggest(p.Name), now) is double at)
                    text = "At this pace: " + (to is null ? "full" : $"switch to {to.DisplayName}") + (at <= now ? " soon" : $" ≈ {app.Clock(at)}");
                else if (active) text = resets is null ? "Has room" : $"Lasts until {resets}";
                else if (percent >= c.Suggest(p.Name)) text = "Near its limit" + (resets is null ? "" : $" · {resets}");
            }
        }
        if (now - limits.SampledAt >= ProfileLimits.StaleAfter) text += $" · seen {ProfileLimits.Age(now - limits.SampledAt)} ago";
        return text;
    }

    /// <summary>"~/Code/app · working · 1a2b3c4d": the id tells apart sessions in one folder and matches <c>status</c>.</summary>
    private string SessionTitle(LiveSession session)
    {
        var parts = new List<string>();
        if (app.Snapshot.Names.TryGetValue(session.Id, out var name)) parts.Add(name);
        parts.Add(app.Env.Tilde(session.Record.Cwd));
        parts.Add(session.Busy ? "working" : "idle");
        if (session.Held) parts.Add("held");
        if (session.WaitingUntil is double t) parts.Add($"parked, waits for a reset until {app.Clock(t)}");
        if (session.Pending is { } move)
            parts.Add(move.To == PendingMove.Park ? "parks at turn end" : $"moves to {(move.To == PendingMove.Anywhere ? "next" : app.Config.Display(move.To))} at turn end");
        parts.Add(session.Id.Length > 8 ? session.Id[..8] : session.Id);
        return string.Join(" · ", parts);
    }
}
