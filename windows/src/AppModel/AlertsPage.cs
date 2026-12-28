namespace SessionHopper.App;

/// <summary>Which alerts go where, a pop-up here or ntfy, per profile and kind; and how the pop-ups look.</summary>
public sealed class AlertsPage : SettingsPage
{
    /// <summary>News first, then by how much it needs you.</summary>
    internal static readonly AlertKind[] Order =
    [
        AlertKind.Switched, AlertKind.Warmup, AlertKind.Paid, AlertKind.GuardStuck, AlertKind.Memory, AlertKind.UsageWarning, AlertKind.UsageCritical, AlertKind.NoRoom,
    ];

    private readonly PopupQueue popups;
    private readonly PerProfile<SettingGroup> perProfile;
    private readonly SettingGroup ntfy, styles;

    internal AlertsPage(AppModel app, PopupQueue popups) : base(app, "Alerts", Symbol.Bell)
    {
        this.popups = popups;
        Server = new("Server", () => "https://ntfy.sh", _ => Apply());
        Topic = new("Topic", () => "none: ntfy off", _ => Apply());
        Token = new("Access token", () => !app.HasNtfyToken ? "optional"
            : Config.Alerts.NtfyTokenFits ? $"stored in the {Words.Keychain}" : $"stored for {Config.Alerts.NtfyTokenServer} only", _ => Outcome.Done, StoreToken) { Secret = true };
        Test = new("Test", new Press("Send Test Alert", $"One alert to {Words.TheComputer} and to ntfy", SendTest));

        GroupRows = new("Alerts in a group", [new(0, "Click to expand"), new(1, "Always expanded")], () => app.Settings.GroupAlwaysExpanded ? 1 : 0,
            v => app.ChangeSettings(s => s with { GroupAlwaysExpanded = v == 1 }))
        {
            Button = new("Preview", "Show three sample alerts as one group", () => { popups.PreviewGroup(); return Outcome.Done; }),
        };
        Styles = Array.ConvertAll(Order, kind => new ChoiceLine(Label(kind), Array.ConvertAll(Enum.GetValues<AlertStyle>(), s => new ChoiceOption((int)s, s.ToString())),
            () => (int)StyleOf(kind), v => ChangeStyles(c => new(c.AlertStyles, StringComparer.Ordinal) { [Popups.Raw(kind)] = new AlertStyleJson().RawValue((AlertStyle)v) }))
        {
            Button = new("Preview", "Show a sample of this alert in its style", () => { popups.Preview(kind, StyleOf(kind)); return Outcome.Done; }),
        });
        Restore = new("", new Press("Restore Defaults", "Every case back to its own style", () => ChangeStyles(_ => new(StringComparer.Ordinal)),
            () => Order.Any(k => StyleOf(k) != k.DefaultStyle)));

        ntfy = new("ntfy", $"Alerts can also go to your phone through ntfy (ntfy.sh or your own server): the only requests the app sends by itself besides API-key spend, and only while a topic is set. Clear the topic to turn ntfy off. Press {AppWords.Return} to store the token in the {Words.Keychain}.",
            Server, Topic, Token, Test);
        styles = new("Pop-up Style", $"Handoff shows the session and the accounts it moves between, with their usage; with no room, every reset time. Hairline is a flat card, Capsule a one-line pill and Island a small tab {(Words.Computer == "PC" ? "at the top edge of the screen" : "under the menu bar")}. Capsule and Island stay small until you point at or click them; critical alerts always open fully. The question whether to move a session uses the style of its case. Two or more alerts at once arrive as one group: click a row to open it (or keep every row open), and at-limit and no-room rows start open. Moved, warm-up and test alerts close by themselves after 12 seconds.",
            () => [GroupRows, .. Styles, Restore]);
        perProfile = new(MakeRules);
    }

    /// <summary>ntfy, the pop-up styles, then one group of boxes for all profiles and one for each.</summary>
    public override IReadOnlyList<SettingGroup> Groups => [ntfy, styles, perProfile[AlertSettings.EveryProfile], .. Config.Profiles.Select(p => perProfile[p.Name])];

    /// <summary>These two are stored as you type, as soon as both make sense.</summary>
    public FieldLine Server { get; }
    public FieldLine Topic { get; }

    /// <summary>Return stores it.</summary>
    public FieldLine Token { get; }

    /// <summary>Its note says how the last test went.</summary>
    public ButtonsLine Test { get; }
    public ChoiceLine GroupRows { get; }

    /// <summary>One line per kind of alert, each with a "Preview" button. The values are <see cref="AlertStyle"/>.</summary>
    public IReadOnlyList<ChoiceLine> Styles { get; }
    public ButtonsLine Restore { get; }

    private AlertStyle StyleOf(AlertKind kind) => Config.AlertStyle(Popups.Raw(kind));

    internal static string Label(AlertKind kind) => kind switch
    {
        AlertKind.UsageWarning => "Usage warning, or asks to move",
        AlertKind.UsageCritical => "Limit hit or login expired",
        AlertKind.GuardStuck => "Session may be stuck (idle guard)",
        _ => kind.Label,
    };

    /// <summary>An open preview is shown again with the new choice, silently.</summary>
    private async Task<Outcome> ChangeStyles(Func<HopperConfig, Dictionary<string, string>> change)
    {
        var outcome = await App.Update(c => c.AlertStyles = change(c));
        if (outcome.Worked && popups.IsPreviewShowing) popups.Preview(popups.LastPreview, StyleOf(popups.LastPreview), sound: false);
        return outcome;
    }

    private SettingGroup MakeRules(string name)
    {
        var every = name == AlertSettings.EveryProfile;
        var lines = new Dictionary<AlertKind, ChecksLine>();
        ChecksLine Line(AlertKind kind)
        {
            AlertSettings.Effective Now() => Config.Alerts.GetEffective(name, kind);
            ToggleLine Box(string title, Func<bool> get, Action<AlertSettings, bool> set, Func<bool>? enabled = null) =>
                new(title, get, on => App.Update(c => set(c.Alerts, on))) { EnabledWhen = enabled, SpokenText = () => $"{kind.Label}: {title}" };
            // The two channels last, so that their boxes stand under each other down the page.
            var boxes = new List<ToggleLine>
            {
                Box(Words.Computer, () => Now().Mac, (a, on) => a.Set(name, kind, mac: on)),
                Box("ntfy", () => Now().Ntfy, (a, on) => a.Set(name, kind, ntfy: on), () => Config.Alerts.NtfyOn),
            };
            if (kind is AlertKind.UsageWarning or AlertKind.UsageCritical)
                boxes.Insert(0, Box("Only with a session here", () => Now().ActiveOnly, (a, on) => a.Set(name, kind, activeOnly: on)));
            return new(kind.Label, boxes);
        }
        return new(() => every ? "All Profiles" : Named(name),
            () => every ? $"Changing a box here sets it for every profile; a profile's own box overrides it. ntfy boxes are off until a topic is set above. Many sessions moving off one profile at once give one alert, then it stays quiet until that profile frees up. \"Only with a session here\": usage alerts only while a session on {Words.ThisComputer} runs on that profile." : null,
            () => AlertKind.Kinds(Config.Profile(name)?.IsGateway).Select(k => lines.TryGetValue(k, out var line) ? line : lines[k] = Line(k)));
    }

    /// <summary>Applies as you type: an empty topic turns ntfy off; a half-typed address or topic is not stored yet.</summary>
    private Task<Outcome> Apply()
    {
        // Always stored, also when it equals Config: that is the last look, and an older text can still be on its way to the file.
        var topic = Topic.Text.Trim();
        if (topic.Length == 0) return App.Update(c => c.Alerts.NtfyTopic = null);
        // An empty server means the one the field shows.
        var url = Server.Text.Trim() is { Length: > 0 } typed ? typed : "https://ntfy.sh";
        if (!Gateway.ValidURL(url)) return Outcome.Failed("Not saved yet: the server is an http(s) address.");
        if (!Alerts.ValidTopic(topic)) return Outcome.Failed("Not saved yet: a topic has only letters, digits, - and _, at most 64.");
        var root = url.EndsWith('/') ? url[..^1] : url;
        return App.Update(c => (c.Alerts.NtfyServer, c.Alerts.NtfyTopic) = (root, topic));
    }

    private async Task<Outcome> StoreToken()
    {
        if (Token.Text.Length == 0) return default;
        var outcome = await App.StoreNtfyToken(Token.Text);
        if (!outcome.Worked) return outcome;
        Token.Text = "";
        Test.Note = "Token stored";
        return outcome;
    }

    private async Task<Outcome> SendTest()
    {
        AlertRecord? record = null;
        var outcome = await App.Act(() => record = Alerts.Test(App.Env));
        if (!outcome.Worked) return outcome;
        if (!record!.Ntfy) { Test.Note = "Pop-up shown; ntfy is not set up"; return outcome; }
        Test.Note = "Sending…";
        Test.Tell();
        return await App.Long(() => Tuple.Create(App.Engine.SendNtfy(record, App.Env)), (r, problem) =>
        {
            Test.Note = problem is not null ? null : r!.Item1 is not int status ? "ntfy: no answer" : status is >= 200 and < 300 ? "ntfy: sent" : $"ntfy: refused (HTTP {status})";
            return problem;
        });
    }

    internal override void Opened()
    {
        Server.Text = Config.Alerts.NtfyServer ?? "";
        Topic.Text = Config.Alerts.NtfyTopic ?? "";
        _ = App.LookForSecrets();
    }
}
