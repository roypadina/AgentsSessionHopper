namespace SessionHopper.App;

/// <summary>What is known about a profile's login or key.</summary>
/// <param name="Symbol">Null for "Log in…", which is a button with <see cref="LoginMenus"/> under it.</param>
/// <param name="CanLogIn">It is that button.</param>
public sealed record LoginBadge(string Text, Symbol? Symbol, Role Role, string? Tip, bool CanLogIn)
{
    /// <summary>Null: not asked yet, or no answer; nothing shows.</summary>
    internal static LoginBadge? Of(AppModel app, Profile p) => !app.LoggedIn.TryGetValue(p.Name, out var yes) ? null
        : yes ? new(p.IsGateway ? "Key found" : "Logged in", App.Symbol.CheckCircle, Role.Ready, null, false)
        : p.IsGateway ? new("No key", App.Symbol.WarningTriangle, Role.Turn, $"Remove it and add it again with its key, or run: sessionhopper profiles key {p.Name}", false)
        : new("Log in…", null, Role.Quiet, null, true);
}

internal static class LoginMenus
{
    internal static IReadOnlyList<MenuEntry> Of(AppModel app, string profile, Action<Task<Outcome>> say) => app.Config.Profile(profile) is not { } p ? [] :
    [
        new("Open in Terminal", () => say(app.OpenLogin(p))),
        new("Copy command", () => say(app.Copy(app.LoginCommand(p)))),
    ];
}

/// <summary>One profile in the list: three lines of text at the left, the login and the priority at the right.</summary>
/// <param name="Name">For the calls of the page.</param>
/// <param name="Title">The name to show, bold.</param>
/// <param name="Detail">"work · ~\.claude-work" or "openrouter · OpenRouter · pay per use".</param>
/// <param name="PriorityTip">Of <see cref="ProfilesPage.Priority"/>.</param>
public sealed record ProfileRow(string Name, string Title, string? Email, string Detail, LoginBadge? Login, string PriorityTip);

/// <summary>The list of profiles. Its order is also the fallback order. A press that fails shows in <see cref="SettingsPage.Problem"/>.</summary>
public sealed class ProfilesPage : SettingsPage
{
    private readonly PerProfile<ChoiceLine> priorities;

    internal ProfilesPage(AppModel app) : base(app, "Profiles", Symbol.People)
    {
        ChoiceOption[] numbers = [.. Enumerable.Range(1, 10).Select(i => new ChoiceOption(i, AppWords.Whole(i), Divided: i == 1))];
        priorities = new(name => new ChoiceLine(() => "Priority", () => [new(0, $"Default ({(Config.Profile(name) is { } p ? app.DefaultPriority(p) : 1)})"), .. numbers],
            () => Config.Profile(name)?.Priority ?? 0, v => app.UpdateProfile(name, p => p.Priority = v == 0 ? null : v)) { SpokenText = () => $"Priority of {Named(name)}" });
        Import = new(() => $"Import {app.Discovered.Count} Found ({string.Join(", ", app.Discovered.Select(p => p.Name))})", () => "Profiles on disk that are not in the list yet",
            () => Say(app.ImportDiscovered()));
        CheckLogins = new(() => app.CheckingLogins ? "Checking…" : "Check Logins", () => "Ask Claude Code which profiles are logged in",
            () => Say(app.CheckLogins()), () => !app.CheckingLogins);
    }

    public string Caption => "The list order is also the fallback order: drag to reorder. Lower priority numbers are preferred: Claude accounts default to 1, API-key profiles to 10. Profiles of equal priority are used in list order and don't trade places before one reaches its limit; a session moves back to a better priority as soon as one has room. Moving needs every profile to share one projects/ folder; profiles added here do.";

    public IReadOnlyList<ProfileRow> Rows => (order is null ? Config.Profiles : [.. Config.Profiles.OrderBy(p => order.IndexOf(p.Name))]).ConvertAll(p => new ProfileRow(p.Name, p.DisplayName, App.Snapshot.Emails.GetValueOrDefault(p.Name),
        $"{p.Name} · " + (p.IsGateway ? $"{Gateway.KindName(p)} · pay per use" : App.Env.Tilde(p.Dir)), LoginBadge.Of(App, p), $"Priority {App.Priority(p)}: lower is preferred"));

    /// <summary>The list at the right of a row. 0 is the default for its kind.</summary>
    public ChoiceLine Priority(string profile) => priorities[profile];

    /// <summary>Under a row's "Log in…".</summary>
    public IReadOnlyList<MenuEntry> LoginMenu(string profile) => LoginMenus.Of(App, profile, a => _ = Say(a));

    /// <summary>A row was dragged to another place. <paramref name="index"/>: where it stands afterwards, from 0.</summary>
    public Task<Outcome> Place(string profile, int index)
    {
        return Say(Store());

        async Task<Outcome> Store()
        {
            var turn = ++turns;
            List<string> next = [.. (order ?? Config.Profiles.ConvertAll(p => p.Name)).Where(n => n != profile)];
            next.Insert(Math.Clamp(index, 0, next.Count), profile);
            order = next;
            try { return await App.PlaceProfile(profile, index); }
            finally { if (turn == turns) order = null; }
        }
    }

    /// <summary>The new order while it is being stored: a quick second step counts from it.</summary>
    private List<string>? order;
    private int turns;

    /// <summary>One place up (-1) or down (1).</summary>
    public Task<Outcome> Move(string profile, int by) => Say(App.MoveProfile(profile, by));

    /// <summary>The menu of the right button on a row. The two that open something call the given actions.</summary>
    public IReadOnlyList<MenuEntry> RowMenu(string profile, Action rename, Action remove)
    {
        var i = Config.Profiles.FindIndex(p => p.Name == profile);
        return
        [
            new("Rename…", rename),
            new("Move Up", () => _ = Move(profile, -1), Enabled: i > 0),
            new("Move Down", () => _ = Move(profile, 1), Enabled: i < Config.Profiles.Count - 1),
            MenuEntry.Separator,
            new("Remove from List…", remove),
        ];
    }

    public string AddTip => "Add Profile…";
    public string RemoveTip => "Remove from List…";

    /// <summary>Shows only while <see cref="HasFound"/>.</summary>
    public Press Import { get; }
    public bool HasFound => App.Discovered.Count > 0;
    public Press CheckLogins { get; }

    /// <summary>The question before a profile is removed, with "Remove" and "Cancel".</summary>
    public string RemoveTitle(string profile) => $"Remove {Named(profile)} from the list?";
    public string RemoveText(string profile) => Config.Profile(profile)?.IsGateway == true ? $"Its key stays in the {Words.Keychain}." : "Its folder and login stay on disk; add it again with Import.";
    public string RemoveButton => "Remove";
    public Task<Outcome> Remove(string profile) => Say(App.RemoveProfile(profile));

    /// <summary>For the rename window. Double click or Return on a row opens it too.</summary>
    public RenameModel Rename(string profile) => new(App, profile);

    /// <summary>For the window that adds a profile.</summary>
    public AddProfileModel Add() => new(App);

    internal override void Tell()
    {
        Import.Tell();
        CheckLogins.Tell();
        base.Tell();
    }
}

/// <summary>Another name to show for a profile.</summary>
public sealed class RenameModel : Observable
{
    private readonly AppModel app;
    private readonly string profile;

    internal RenameModel(AppModel app, string profile)
    {
        (this.app, this.profile) = (app, profile);
        Text = app.Config.Profile(profile)?.Label ?? "";
        Title = $"Rename {app.Config.Display(profile)}";
        Cancel = new("Cancel", "Keep the name (Esc)", () => { Finished?.Invoke(); return Outcome.Done; });
        Rename = new("Rename", "Save the name (Enter)", Save, filled: true);
    }

    public string Title { get; }
    /// <summary>Name of the field for a screen reader; <see cref="Hint"/> is the grey text in it.</summary>
    public string FieldName => "Display name";
    public string Hint => profile;
    public string Text { get; private set; }

    /// <summary>For every change of the text.</summary>
    public void Set(string text)
    {
        Text = text;
        Problem = null;
        Tell();
    }

    /// <summary>Under the field while there is no <see cref="Problem"/>.</summary>
    public string Note => $"Shown instead of {profile} everywhere. Leave it empty to show {profile}. The profile name itself, used by aliases and -P, doesn't change.";
    public string? Problem { get; private set; }
    public Press Cancel { get; }
    public Press Rename { get; }

    /// <summary>The window closes. It stays open when the name is taken.</summary>
    public event Action? Finished;

    private async Task<Outcome> Save()
    {
        var label = Text.Trim();
        var outcome = app.Config.LabelClashes(label, profile) ? new Outcome($"\"{label}\" is already another profile's name or label.")
            : await app.UpdateProfile(profile, p => p.Label = label.Length == 0 ? null : label);
        Problem = outcome.Problem;
        Tell();
        if (outcome.Worked) Finished?.Invoke();
        return outcome;
    }
}

public enum ProfileKind { Claude, OpenRouter, Anthropic, Gateway }

/// <summary>
/// A new profile: a Claude account (a folder next to ~/.claude with the history shared; the login runs in Claude Code's own flow) or an API key
/// (pay per use). First a form; after a Claude account was made, its login.
/// </summary>
public sealed class AddProfileModel : Observable
{
    private readonly AppModel app;
    private readonly SettingGroup kinds, claudeName, keyForm, modelNames;
    private readonly Press cancel, create, add, openLogin, copyLogin, done;
    private Profile? created;

    internal AddProfileModel(AppModel app)
    {
        this.app = app;
        Kind = new("Kind",
        [
            new(0, "Claude account"), new(1, "OpenRouter key (pay per use)"), new(2, "Anthropic API key (pay per use)"),
            new(3, "Other gateway, e.g. LiteLLM for an OpenAI key (pay per use)"),
        ], () => (int)kind, v => { Pick((ProfileKind)v); return Outcome.Done; }) { Radio = true };
        FieldLine Field(string title, Func<string>? hint = null, bool secret = false) => new(title, hint ?? (() => ""), _ => { Tell(); return Outcome.Done; }) { Secret = secret };
        Name = Field("Name (e.g. work)");
        KeyName = Field("Name");
        Url = Field("Gateway URL", () => "http://localhost:4000");
        Key = Field("API key", () => kind == ProfileKind.OpenRouter ? "sk-or-v1-…" : kind == ProfileKind.Anthropic ? "sk-ant-api03-…" : "gateway key", secret: true);
        Resets = new("Credit resets", [new(0, "Daily"), new(1, "Weekly"), new(2, "Monthly")], () => resets, v => { resets = v; return Outcome.Done; });
        (Opus, Sonnet, Haiku) = (Field("Opus"), Field("Sonnet"), Field("Haiku"));
        Share = new("Share my setup (CLAUDE.md, agents, commands, skills; settings are copied)", () => share, on => { share = on; return Outcome.Done; });

        kinds = new(null, (string?)null, Kind);
        claudeName = new(null, (string?)null, Name);
        keyForm = new(null, (string?)null, () => kind == ProfileKind.Gateway ? [KeyName, Url, Key, Resets] : [KeyName, Key, Resets]);
        modelNames = new("", (string?)null, Opus, Sonnet, Haiku);

        cancel = new("Cancel", "Add nothing (Esc)", Finish);
        create = new("Create", "Make the profile's folder (Enter)", Create, () => Profiles.IsValidName(Name.Text.Trim()), filled: true);
        add = new("Add", "Add the profile (Enter)", AddKey, () => Profiles.IsValidName(KeyName.Text.Trim()) && Key.Text.Trim().Length > 0
            && (kind != ProfileKind.Gateway || Gateway.ValidURL(Url.Text.Trim())), filled: true);
        openLogin = new("Open in Terminal", "Run the login in Terminal", () => Say(app.OpenLogin(created!)));
        copyLogin = new("Copy command", "Copy the login command", () => Say(app.Copy(app.LoginCommand(created!))));
        done = new("Done", "Close and check the login (Enter)", () => { _ = app.CheckLogins(); return Finish(); }, filled: true);
        GetKey = new("Get a key", "Open it in the browser", () => Say(app.OpenLink(kind == ProfileKind.Anthropic ? "https://platform.claude.com/settings/keys" : "https://openrouter.ai/keys")));
    }

    private ProfileKind kind = ProfileKind.Claude;
    private bool share = true;
    private int resets;

    public string Title => "Add a profile";

    /// <summary>The form, from top to bottom; empty once the profile was made.</summary>
    public IReadOnlyList<SettingGroup> Groups => created is not null ? [] : kind == ProfileKind.Claude ? [kinds, claudeName] : HasModelNames ? [kinds, keyForm, modelNames] : [kinds, keyForm];

    /// <summary>Title of the group with <see cref="Opus"/>, <see cref="Sonnet"/> and <see cref="Haiku"/>, whose own title is empty.</summary>
    public string ModelNamesTitle => kind == ProfileKind.OpenRouter ? "Model names on OpenRouter" : "Model names on the gateway (empty = Claude's own)";
    private bool HasModelNames => kind is ProfileKind.OpenRouter or ProfileKind.Gateway;

    /// <summary>The form is long: the window has a height of its own and scrolls, title and buttons stay.</summary>
    public bool Long => created is null && HasModelNames;

    /// <summary>The values are <see cref="ProfileKind"/>.</summary>
    public ChoiceLine Kind { get; }
    public FieldLine Name { get; }
    public FieldLine KeyName { get; }
    public FieldLine Url { get; }
    public FieldLine Key { get; }
    public ChoiceLine Resets { get; }
    public FieldLine Opus { get; }
    public FieldLine Sonnet { get; }
    public FieldLine Haiku { get; }

    /// <summary>Under the form for a Claude account, in this order: the folder, the box to tick, a note. Null for the others.</summary>
    public string? Folder => IsClaudeForm ? $"Folder: {app.Env.Tilde(Path.Combine(app.Env.Home, $".claude-{(Name.Text.Trim() is { Length: > 0 } n ? n : "<name>")}"))}" : null;
    public ToggleLine? Share { get => IsClaudeForm ? field : null; }
    public string? HistoryNote => IsClaudeForm ? "Conversation history (projects/) is always shared, so sessions can move between profiles." : null;
    private bool IsClaudeForm => created is null && kind == ProfileKind.Claude;

    /// <summary>Under the form for a key. Null for a Claude account.</summary>
    public string? KeyNote => created is null && kind != ProfileKind.Claude
        ? $"Used only when no Claude profile has room (priority 10). The key is stored in your {Words.Keychain} and handed only to Claude Code runs on this profile (and, with API-key spend on, an OpenRouter key also to OpenRouter's key-usage endpoint)." : null;

    /// <summary>A link under it, null for a gateway and a Claude account.</summary>
    public Press? GetKey { get => created is null && kind is ProfileKind.OpenRouter or ProfileKind.Anthropic ? field : null; }

    /// <summary>The Claude profile was made: this text, then <see cref="LoginCommand"/> in a typewriter font, to select. Null before.</summary>
    public string? CreatedText => created is null ? null
        : $"Created {app.Env.Tilde(created.Dir)}. Now log it in with the Claude account you want here. Login happens in Claude Code's own flow; this app never sees it.";
    public string? LoginCommand => created is null ? null : app.LoginCommand(created);

    /// <summary>Why the last press did not work.</summary>
    public string? Problem { get; private set; }

    /// <summary>From left to right. The filled one is for Enter, "Cancel" for Esc.</summary>
    public IReadOnlyList<Press> Buttons => created is not null ? [openLogin, copyLogin, done] : [cancel, kind == ProfileKind.Claude ? create : add];

    /// <summary>The window closes.</summary>
    public event Action? Finished;

    private static string IdOf(ProfileKind k) => k switch { ProfileKind.Anthropic => Gateway.Anthropic, ProfileKind.Gateway => Gateway.Custom, _ => Gateway.OpenRouter };

    private void Pick(ProfileKind next)
    {
        if (next == kind) return;
        if (next != ProfileKind.Claude && (KeyName.Text.Length == 0 || KeyName.Text == IdOf(kind))) KeyName.Text = IdOf(next);
        kind = next;
        (Opus.Text, Sonnet.Text, Haiku.Text) = next == ProfileKind.OpenRouter ? ("anthropic/claude-opus-5", "anthropic/claude-sonnet-5", "anthropic/claude-haiku-4.5") : ("", "", "");
        Problem = null;
        Tell();
    }

    private Task<Outcome> Finish()
    {
        Finished?.Invoke();
        return Outcome.Done;
    }

    private async Task<Outcome> Create()
    {
        var name = Name.Text.Trim();
        var outcome = await Say(app.AddProfile(name, share));
        if (outcome.Worked) created = app.Config.Profile(name);
        Tell();
        return outcome;
    }

    private async Task<Outcome> AddKey()
    {
        var models = new Dictionary<string, string>(StringComparer.Ordinal);
        if (HasModelNames)
            foreach (var (alias, field) in new[] { ("opus", Opus), ("sonnet", Sonnet), ("haiku", Haiku) })
                if (!string.IsNullOrWhiteSpace(field.Text)) models[alias] = field.Text;
        var outcome = await Say(app.AddGateway(KeyName.Text.Trim(), IdOf(kind), Url.Text, Key.Text, models, resets switch { 1 => "weekly", 2 => "monthly", _ => "daily" }));
        if (outcome.Worked) Finished?.Invoke();
        return outcome;
    }

    private async Task<Outcome> Say(Task<Outcome> action)
    {
        var outcome = await action;
        Problem = outcome.Text;
        Tell();
        return outcome;
    }

    internal override void Tell()
    {
        foreach (var g in Groups)
            foreach (var line in g.Lines) line.Tell();
        foreach (var b in Buttons) b.Tell();
        base.Tell();
    }
}
