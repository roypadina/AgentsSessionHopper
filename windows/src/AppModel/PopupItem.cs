using System.Globalization;

namespace SessionHopper.App;

/// <summary>How much a pop-up asks for attention. Always with a symbol and a word.</summary>
public enum PopupLevel { Info, Warn, Critical }

/// <summary>What a pop-up's button does.</summary>
public enum PopupRole { Move, NotNow, Hold, Ok }

/// <summary>One button. The first of a pop-up is the filled one.</summary>
/// <param name="Short">For the small shapes.</param>
public sealed record PopupButton(PopupRole Role, string Title, string Short, string Help);

/// <summary>A number drawn large next to the text: "88", "%", "used".</summary>
public sealed record PopupBadge(string Value, string Unit, string Caption)
{
    public string Spoken => $"{Value} {(Unit == "%" ? "percent" : Unit)} {Caption}";
}

/// <param name="Caption">Under the bar: "from", "to", a reset time.</param>
/// <param name="Percent">Null: no bar.</param>
public sealed record PopupAccount(string Name, string Caption, double? Percent, Symbol Symbol = Symbol.Person)
{
    /// <summary>At the right of the caption: "88% used", "at limit", or null.</summary>
    public string? Used => Percent is double p ? p >= 100 ? "at limit" : $"{AppWords.Whole(p)}% used" : null;

    /// <summary>The caption without its "(~2H)", for when both do not fit beside the name.</summary>
    public string ShortCaption => Caption.Split(" (")[0];

    /// <summary>Colour of the bar.</summary>
    public Role Role => Percent >= 95 ? Role.Fix : Percent >= 80 ? Role.Turn : Role.Ready;
}

/// <summary>Handoff's picture: something moving from one account to another, each with its usage.</summary>
/// <param name="Subject">What moves, for example the session's folder; drawn large. Null for an alert.</param>
/// <param name="Verb">Under the arrow: "moved", "suggested".</param>
/// <param name="All">Every account with its reset time when none has room, three in a row; else empty.</param>
public sealed record PopupFlow(string? Subject, PopupAccount From, PopupAccount To, string Verb, Symbol VerbSymbol, ItemList<PopupAccount> All);

/// <summary>What a pop-up says, in any shape.</summary>
/// <param name="Word">The state in capitals, as Swift keeps it: "NEAR LIMIT".</param>
/// <param name="Flow">For the Handoff shape only; the others show the text.</param>
/// <param name="Close">The one button that dismisses without deciding: a group row's ✕ and "Dismiss All" press it. Null: cannot be dismissed.</param>
public sealed record PopupContent(PopupLevel Level, Symbol Symbol, string Word, string Title, string Detail, string? Meta, PopupBadge? Badge,
    ItemList<PopupButton> Actions, PopupFlow? Flow, PopupButton? Close)
{
    /// <summary>"NEAR LIMIT" as it is shown and spoken: "Near limit".</summary>
    public string State => Word.Length == 0 ? "" : Word[..1] + Word[1..].ToLowerInvariant();
    public Role Role => Level switch { PopupLevel.Info => Role.News, PopupLevel.Warn => Role.Turn, _ => Role.Fix };

    /// <summary>For a screen reader: "Near limit, 88 percent used: Work is near its usage limit".</summary>
    public string Spoken => $"{State}{(Badge is null ? "" : $", {Badge.Spoken}")}: {Title}";

    /// <summary>The second line of a closed row in a group: a question's folders and accounts, else the detail.</summary>
    public string Summary => Flow is { Subject: { } subject } f ? $"{subject} · {f.From.Name} → {f.To.Name}" : Detail;
}

/// <summary>One pop-up: an engine alert or a move question.</summary>
/// <param name="Key">"ask|from" or "alert|kind|profile": one per key.</param>
/// <param name="Kind">Raw value of <see cref="AlertKind"/>, or "test": picks the style.</param>
/// <param name="AutoClose">News closes by itself after so many seconds; null: it stays until answered.</param>
public sealed record PopupItem(string Key, string Kind, PopupContent Content, double? AutoClose)
{
    /// <summary>Critical pop-ups always show the full card, never the small form.</summary>
    public bool PinnedOpen => Content.Level == PopupLevel.Critical;
}

/// <summary>Builds what the pop-ups say.</summary>
internal static class Popups
{
    private static readonly AlertKindJson Kinds = new();
    internal static string Raw(AlertKind kind) => Kinds.RawValue(kind);

    internal static readonly PopupButton Ok = new(PopupRole.Ok, "OK", "OK", "Close this alert");

    /// <summary>A profile's usage now: percent used, and when its fullest window resets.</summary>
    internal delegate (double? Percent, double? Resets) Usage(string profile);

    internal static Usage UsageOf(HopperSnapshot s) => profile =>
    {
        var window = s.Limits.GetValueOrDefault(profile)?.Blocking(s.Now)?.Window;
        return (window?.UsedPercentage, window?.ResetsAt);
    };

    /// <summary>Level, symbol and state word per kind; "test" and unknown kinds read as news.</summary>
    internal static (PopupLevel Level, Symbol Symbol, string Word) Look(string kind) => Kinds.Parse(kind) switch
    {
        AlertKind.Switched => (PopupLevel.Info, Symbol.Swap, "MOVED"),
        AlertKind.Warmup => (PopupLevel.Info, Symbol.Sunrise, "WARM-UP"),
        AlertKind.Paid => (PopupLevel.Warn, Symbol.Card, "PAID USAGE"),
        AlertKind.UsageWarning => (PopupLevel.Warn, Symbol.WarningTriangle, "NEAR LIMIT"),
        AlertKind.UsageCritical => (PopupLevel.Critical, Symbol.StopSign, "AT LIMIT"),
        AlertKind.NoRoom => (PopupLevel.Critical, Symbol.FullTray, "NO ROOM"),
        AlertKind.GuardStuck => (PopupLevel.Warn, Symbol.Hourglass, "STUCK?"),
        AlertKind.Memory => (PopupLevel.Warn, Symbol.Memory, "MEMORY"),
        _ => (PopupLevel.Info, Symbol.Bell, kind == "test" ? "TEST" : "ALERT"),
    };

    private static PopupBadge? Badge(double? p) => p is double v ? new(AppWords.Whole(v), "%", "used") : null;

    /// <summary>
    /// An engine alert. <paramref name="percent"/>: the profile's usage now, only shown for usage alerts. With <paramref name="config"/> and
    /// <paramref name="usage"/>, a move or no-room alert also carries Handoff's accounts.
    /// </summary>
    internal static PopupItem Item(AlertRecord r, double? percent, double now, HopperConfig? config = null, Usage? usage = null)
    {
        var (level, symbol, word) = Look(r.Kind);
        var kind = Kinds.Parse(r.Kind);
        PopupFlow? flow = null;
        if (config is not null && usage is not null && r.Profile != AlertSettings.EveryProfile)
        {
            if (kind == AlertKind.Switched && r.To is not null) flow = Flow(r.Profile, r.To, "moved", null, config, usage, now);
            else if (kind == AlertKind.NoRoom) flow = Flow(r.Profile, null, "no target", null, config, usage, now);
        }
        var showsUsage = kind is AlertKind.UsageWarning or AlertKind.UsageCritical && r.Profile != AlertSettings.EveryProfile;
        return new($"alert|{r.Kind}|{r.Profile}", r.Kind,
            new(level, symbol, word, r.Title, r.Body, null, showsUsage ? Badge(percent) : null, new([Ok]), flow, Ok), level == PopupLevel.Info ? 12 : null);
    }

    /// <summary>The move question for every session on one profile, in the same words as the panel's card.</summary>
    internal static PopupItem Item(SuggestionGroup g, HopperConfig config, Func<string, string> tilde, double now, Usage? usage = null)
    {
        usage ??= _ => (null, null);
        var s = g.Suggestion;
        var kind = Raw(AlertKind.ForQuestion(s.Reason, s.To is not null));
        var (level, symbol, word) = Look(kind);
        if (s.Reason == "login" && s.To is not null) (symbol, word) = (Symbol.PersonWarning, "LOGIN EXPIRED");
        var better = s.Reason == Suggestion.Better && s.To is not null;
        if (better) (level, symbol, word) = (PopupLevel.Info, Symbol.UpCircle, "ROOM AGAIN");
        var paused = s.Reason == "paused";
        if (paused) (symbol, word) = (Symbol.PauseCircle, "PAUSED");
        var from = config.Display(s.From);
        var to = s.To is null ? "" : config.Display(s.To);
        var what = PanelModel.These(g.Sessions.Count);
        var notNow = new PopupButton(PopupRole.NotNow, "Not now", "Not now", "Ask again later");
        List<PopupButton> actions = [notNow, new(PopupRole.Hold, "Hold", "Hold", PanelModel.HoldTip(g.Sessions.Count))];
        if (s.To is not null) actions.Insert(0, new(PopupRole.Move, $"Move to {to} at turn end", "Move", $"Continue {what} on {to} when the turn ends"));
        var title = better ? $"{to} has room again" : s.Reason switch
        {
            "login" => $"{from}'s Claude login expired",
            "limit" => $"{from} hit its usage limit",
            "paused" => $"{from} is paused",
            _ => $"{from} is near its usage limit",
        };
        var detail = better ? $"Continue {what} on {to} instead of {from} ({s.Detail ?? "fallback"})?"
            : (s.Detail is null ? "" : $"{s.Detail}. ") + (s.To is null ? "No other profile has room right now." : $"Continue {what} on {to}?");
        var flow = Flow(s.From, s.To, s.To is null ? "no target" : "suggested", PanelModel.Folders(g.Sessions, tilde), config,
            p => p == s.From ? (usage(p).Percent ?? (paused ? null : s.Percent), usage(p).Resets) : usage(p), now);
        return new($"ask|{s.From}", kind, new(level, symbol, word, title, detail, PanelModel.Detail(g.Sessions, tilde),
            better || paused ? null : Badge(s.Percent), new(actions), flow, notNow), null);
    }

    /// <summary>Handoff's accounts: the two with their usage; without a target every Claude profile with its reset time.</summary>
    private static PopupFlow Flow(string from, string? to, string verb, string? subject, HopperConfig config, Usage usage, double now)
    {
        PopupAccount Account(string p, string caption) => new(config.Display(p), caption, usage(p).Percent);
        if (to is not null) return new(subject, Account(from, "from"), Account(to, "to"), verb, Symbol.ArrowRight, new([]));
        var claude = config.Profiles.Where(p => !p.IsGateway).Select(p => p.Name).ToList();
        var next = claude.Min(p => usage(p).Resets);
        return new(subject, Account(from, "from"),
            new("No profile has room", next is double at ? $"Waiting for {ProfileLimits.ResetAt(at, now)}" : "Waiting for a reset", null, Symbol.Hourglass),
            verb, Symbol.Hourglass, new(claude.Select(p => Account(p, usage(p).Resets is double r ? ProfileLimits.ResetAt(r, now) : "–"))));
    }

    /// <summary>An open or new question already says what this usage or no-room alert would: show only the question.</summary>
    internal static bool Shadowed(string kind, string profile, IReadOnlyList<SuggestionGroup> groups) => Kinds.Parse(kind) switch
    {
        AlertKind.UsageWarning or AlertKind.UsageCritical => groups.Any(g => g.Suggestion.From == profile),
        AlertKind.NoRoom => groups.Any(g => g.Suggestion.To is null),
        _ => false,
    };

    // MARK: Sample data (Preview, pictures): fixed, no real names or folders.

    internal static SuggestionGroup SampleGroup(string from = "Work", string? to = "Personal", double percent = 88, string reason = "threshold",
        string? detail = null, params string[] folders)
    {
        if (folders.Length == 0) folders = ["~/Code/app", "~/Code/api"];
        return new(new Suggestion(from, to, percent, reason, detail),
            [.. folders.Select((cwd, i) => new LiveSession(new SessionRecord($"s{i}", from, cwd), busy: i == 0))]);
    }

    internal static AlertRecord SampleRecord(AlertKind kind)
    {
        var (title, body) = kind switch
        {
            AlertKind.Switched => ("Work → Personal", "Work hit its usage limit. Sessions continue on Personal. More moves off Work stay quiet until 17:40."),
            AlertKind.Warmup => ("Warm-up: Personal", "Personal: started its 5-hour window at 07:00, so it resets at 12:00."),
            AlertKind.Paid => ("Work → OpenRouter (pay per use)", "A session now runs on OpenRouter, billed per token. More moves there stay quiet for 10 minutes."),
            AlertKind.UsageWarning => ("Work: 88% of its 5-hour limit", "Work passed 85% of its 5-hour usage, resets 17:40."),
            AlertKind.UsageCritical => ("Work: 97% of its 5-hour limit", "Work passed 97% of its 5-hour usage, resets 17:40."),
            AlertKind.NoRoom => ("No profile has room", "A session stopped: every profile is full. More of these stay quiet until 17:40."),
            AlertKind.GuardStuck => ("app may be stuck", "The idle guard checked this session 3 times and got no answer. It stops checking until you send a new request."),
            _ => ("app: high memory use", $"This session's sessionhopper process holds 1.2 GB; a healthy one stays under 50 MB. Restart the session to free it and please report it ({Words.ReportABug})."),
        };
        return new(Raw(kind), "Work", title, body, kind == AlertKind.Switched ? "Personal" : null);
    }

    /// <summary>Six made-up profiles, so that no-room shows a full grid.</summary>
    internal static readonly HopperConfig SampleConfig = new()
    {
        Profiles = [.. new[] { "Work", "Personal", "Team", "Research", "Client", "Backup" }.Select(n => new Profile(n, "/" + n, exportConfigDir: true))],
    };

    /// <summary>Work at <paramref name="work"/>%, Personal at 12%, the rest at 40% (all at 100% when <paramref name="full"/>), each resetting at a fixed time today.</summary>
    internal static Usage SampleUsage(double work, double now, bool full = false)
    {
        var midnight = new DateTimeOffset(AppWords.Local(now).Date).ToUnixTimeSeconds();
        return p =>
        {
            var hours = p switch { "Personal" => 17 + 10 / 60.0, "Team" => 16 + 40 / 60.0, "Research" => 18 + 5 / 60.0, "Client" => 16 + 25 / 60.0, "Backup" => 19.5, _ => 16 };
            return (full ? 100 : p switch { "Work" => work, "Personal" => 12, _ => 40 }, midnight + Math.Round(hours * 3600));
        };
    }

    /// <summary>What a kind most often looks like: the move question for usage and no-room cases, the alert for the rest.</summary>
    internal static PopupItem Sample(AlertKind kind, double now)
    {
        static string Same(string path) => path;
        return kind switch
        {
            AlertKind.UsageWarning => Item(SampleGroup(), SampleConfig, Same, now, SampleUsage(88, now)),
            AlertKind.UsageCritical => Item(SampleGroup(percent: 100, reason: "limit", detail: "5-hour limit reached"), SampleConfig, Same, now, SampleUsage(100, now)),
            AlertKind.NoRoom => Item(SampleGroup(to: null, percent: 100, reason: "limit"), SampleConfig, Same, now, SampleUsage(100, now, full: true)),
            _ => Item(SampleRecord(kind), null, now, SampleConfig, SampleUsage(96, now)),
        };
    }
}
