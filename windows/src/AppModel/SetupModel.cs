namespace SessionHopper.App;

/// <summary>One step of the setup: what it does, in words, and what the last press did. It runs only on a press.</summary>
public class SetupStep : Observable
{
    private readonly Func<bool> done;

    internal SetupStep(int number, string title, string text, Func<bool>? done = null) => (Number, Title, Text, this.done) = (number, title, text, done ?? (() => false));

    public int Number { get; }
    public string Title { get; }
    /// <summary>Grey text under the title, with <c>`code`</c> between back quotes.</summary>
    public string Text { get; }
    /// <summary>The number becomes a check mark.</summary>
    public bool Done => done();

    /// <summary>It works on something that takes seconds: a wheel turns, its buttons are off.</summary>
    public bool Busy { get; internal set; }

    /// <summary>What the last press did, line by line, in a box to select from. Empty: no box.</summary>
    public IReadOnlyList<string> Result { get; internal set; } = [];

    /// <summary>Why the last press did not work.</summary>
    public string? Problem { get; internal set; }

    /// <summary>A long press: the wheel, then its lines or its problem.</summary>
    /// <param name="changes">As in <see cref="AppModel.Long"/>.</param>
    internal async Task<Outcome> Run(AppModel app, Func<List<string>> job, bool changes = false)
    {
        if (Busy) return default;
        Busy = true;
        Tell();
        return await app.Long(job, (lines, problem) =>
        {
            (Busy, Result, Problem) = (false, lines ?? [], problem);
            Tell();
            return problem;
        }, changes);
    }

    internal async Task<Outcome> Say(Task<Outcome> action)
    {
        var outcome = await action;
        Problem = outcome.Text;
        Tell();
        return outcome;
    }
}

/// <summary>
/// Step 3, the wrapper: <c>claude</c> in every new terminal starts AgentsSessionHopper. It first says what it would change on this computer, then
/// there is one button on and one button off.
/// </summary>
public sealed class ShellStep : SetupStep
{
    private readonly AppModel app;
    private ShellPlan? plan;

    internal ShellStep(AppModel app, Func<bool> done) : base(3, "Make `claude` use AgentsSessionHopper",
        "Every new terminal then starts AgentsSessionHopper when you type `claude`. Only sessions started this way can move; restart open ones once. Without it, start sessions with `sessionhopper`.", done)
    {
        this.app = app;
        TurnOn = new(() => plan is { On: true } ? "Add What Is Missing" : "Turn on", () => "Make these changes", () => Change(app.Engine.InstallShell),
            () => !Busy && plan is not null && (!plan.On || plan.Changes.Count > 0), filled: true);
        TurnOff = new("Turn off", "Put everything back as it was", () => Change(app.Engine.RemoveShell), () => !Busy && plan is { On: true });
    }

    internal bool On => plan is { On: true };

    /// <summary>"Set up" (with a check mark), "Not set up", or "Looking at your terminals…" until the answer is there, which takes about a second.</summary>
    public string Status => plan is null ? Problem is null ? "Looking at your terminals…" : "Not known" : plan.On ? "Set up" : "Not set up";

    /// <summary>What <see cref="TurnOn"/> would change, a sentence per place. Empty when there is nothing to change.</summary>
    public IReadOnlyList<string> Changes => plan?.Changes ?? [];

    /// <summary>Each terminal by name, what <c>claude</c> starts there now and afterwards, and why when it cannot be changed.</summary>
    public IReadOnlyList<ShellFind> Shells => plan?.Shells ?? [];

    /// <summary>What to know before pressing.</summary>
    public IReadOnlyList<string> Notes => plan?.Notes ?? [];
    public Press TurnOn { get; }
    /// <summary>Shows only while it is on.</summary>
    public Press TurnOff { get; }

    /// <summary>Looks at the terminals again.</summary>
    internal Task<Outcome> LookAgain() => app.Long(() => app.Engine.PlanShell(app.Env), (p, problem) =>
    {
        plan = p;
        Problem = problem;
        Tell();
        return problem;
    });

    private async Task<Outcome> Change(Func<HopperEnvironment, List<string>> change)
    {
        var outcome = await Run(app, () => change(app.Env), changes: true);
        // A failed one can have changed something too, and what is true now is what counts. Its reason stays.
        await LookAgain();
        if (outcome.Problem is not null) Problem = outcome.Problem;
        Tell();
        return outcome;
    }

    internal override void Tell()
    {
        TurnOn.Tell();
        TurnOff.Tell();
        base.Tell();
    }
}

/// <summary>A profile in step 1.</summary>
public sealed record SetupProfile(string Name, string Title, string Folder, LoginBadge? Login);

/// <summary>A profile in step 2 with its two buttons.</summary>
public sealed record ShareRow(string Name, string Title, Press Preview, Press Share);

/// <summary>A line of step 6: a sign and the sentence. <paramref name="Warning"/>: in the warning colour.</summary>
public sealed record CheckRow(string Text, bool Warning);

/// <summary>The setup: profiles, then history, terminals, plugin, checks. All steps stand on one page; each says what it changes and runs only on a press.</summary>
public sealed class SetupModel : Observable
{
    private readonly AppModel app;
    private readonly PerProfile<(Press Preview, Press Share)> shares;
    private IReadOnlyDictionary<string, bool> plugins = new Dictionary<string, bool>();
    private IReadOnlyList<Doctor.Check> checks = [];
    private bool toolFile;

    internal SetupModel(AppModel app)
    {
        this.app = app;
        Profiles = new(1, "Your profiles", "One Claude Code folder per account. Log each one in with Claude Code's own login.");
        History = new(2, "Share history between profiles", "A conversation can only continue on another profile if they share Claude Code's history folder. Also shared: todo lists, /rewind checkpoints, CLAUDE.md, agents, commands, skills, and Claude Code's list of running sessions (messaging across accounts). Existing folders are moved to a backup and merged, never deleted. Quit sessions on a profile first.");
        Shell = new(app, () => Shell!.On);
        Tools = new(4, "JetBrains and other tools (optional)", "Tools that ask for a Claude binary path get a program that behaves like `claude` but is supervised. For the VS Code side panel, set the extension's Claude Process Wrapper to the sessionhopper command.",
            () => toolFile);
        Plugin = new(5, "Teach Claude about it", $"Installs the agents-session-hopper skill from github.com/{Setup.Marketplace} into every profile, with Claude Code's own `claude plugin install`. Claude then knows which account it is on, how to switch or hold, and how to pick work back up after a move.");
        Checks = new(6, "Check everything", "Runs the same checks as `sessionhopper doctor`.");
        Steps = [Profiles, History, Shell, Tools, Plugin, Checks];

        UseThese = new("Use these", "Add these profiles to the list", async () =>
        {
            var outcome = await Profiles.Say(app.ImportDiscovered());
            _ = app.CheckLogins();
            return outcome;
        });
        shares = new(name => (
            new Press("Preview", "Show what would change, change nothing", () => Share(name, dryRun: true), () => !History.Busy),
            new Press(() => $"Share with {First?.DisplayName}", () => "Share the history folder now", () => Share(name, dryRun: false), () => !History.Busy)));
        MakeTool = new(() => toolFile ? "Made" : "Make the file", () => "Make the program at this path", () => Tools.Run(app, () =>
        {
            var said = app.Engine.PlaceShim(app.Env);
            toolFile = true;
            return [said];
        }, changes: true), () => !toolFile && !Tools.Busy);
        CopyTool = new("Copy", "Copy the path", () => Tools.Say(app.Copy(ToolPath)));
        CheckPlugin = new("Check", "See which profiles have it", () => AskPlugins(install: false), () => !Plugin.Busy);
        InstallPlugin = new("Install in every profile", "Run the install for every profile", () => AskPlugins(install: true), () => !Plugin.Busy);
        RunChecks = new("Run the checks", "Look for setup problems", async () =>
        {
            IReadOnlyList<Doctor.Check> found = [];
            var outcome = await Checks.Run(app, () => { found = app.Engine.RunDoctor(app.Env); return []; });
            checks = found;
            Tell();
            return outcome;
        }, () => !Checks.Busy);
        Close = new("Done", "Close this window (Enter)", () => { Finished?.Invoke(); return Outcome.Done; }, filled: true);
        app.PropertyChanged += (_, _) => Tell();
    }

    public string WindowTitle => "Setup";
    public string Title => "Profiles for Claude Code";
    public string Text => "Keep your own Claude accounts side by side, one Claude Code profile each. When one runs low, you are asked whether to continue the conversation on another. Nothing moves until you confirm.";

    /// <summary>Four sentences in a card, each with its sign. The Mac's also name shared MCP logins, bug reports and usage data, which this app does not have.</summary>
    public IReadOnlyList<(Symbol Symbol, string Text)> Promises { get; } =
    [
        (Symbol.Check, "Starts the official, unmodified `claude`, one config folder per account."),
        (Symbol.Check, "Never reads your Claude login; it keeps only secrets you give it."),
        (Symbol.Check, "Makes no network requests of its own (besides ntfy alerts and API-key spend, if you turn them on). Usage comes from Claude Code's status line, or a tiny `claude -p` refresh (one small request on that account; opt-in warm-up sends the same)."),
        (Symbol.PersonCheck, "Use it only with accounts that are yours, never shared with anyone."),
    ];

    /// <summary>All six, in order: titles, texts, results. What else each one shows is below.</summary>
    public IReadOnlyList<SetupStep> Steps { get; }

    // MARK: Step 1

    public SetupStep Profiles { get; }
    public IReadOnlyList<SetupProfile> ProfileRows => app.Config.Profiles.ConvertAll(p => new SetupProfile(p.Name, p.DisplayName, app.Env.Tilde(p.Dir), LoginBadge.Of(app, p)));

    /// <summary>Instead of the rows, when there is no profile and none was found. Else null.</summary>
    public string? NothingFound => app.Loaded && app.Config.Profiles.Count == 0 && app.Discovered.Count == 0 ? "No Claude Code profile found yet. Add one, or run `claude` once first." : null;

    /// <summary>"Found: default (~\.claude)", with <see cref="UseThese"/> beside it. Null: none.</summary>
    public string? Found => app.Discovered.Count == 0 ? null : "Found: " + string.Join(", ", app.Discovered.Select(p => $"{p.Name} ({app.Env.Tilde(p.Dir)})"));
    public Press UseThese { get; }
    public IReadOnlyList<MenuEntry> LoginMenu(string profile) => LoginMenus.Of(app, profile, a => _ = Profiles.Say(a));
    public string AddTitle => "Add Profile…";
    public string AddTip => "Add an account or an API key";
    /// <summary>For the window that adds a profile.</summary>
    public AddProfileModel Add() => new(app);

    // MARK: Step 2

    /// <summary>Its result says what was, or would be, linked and moved.</summary>
    public SetupStep History { get; }
    private Profile? First => app.Config.Profiles.FirstOrDefault();
    public IReadOnlyList<ShareRow> ShareRows => [.. app.Config.Profiles.Skip(1).Select(p => new ShareRow(p.Name, p.DisplayName, shares[p.Name].Preview, shares[p.Name].Share))];

    private Task<Outcome> Share(string name, bool dryRun)
    {
        if (First is not { } first || app.Config.Profile(name) is not { } p) return Outcome.Done;
        return History.Run(app, () => [dryRun ? $"{p.DisplayName}, would do:" : $"{p.DisplayName}:", .. app.Engine.Share(p, first, dryRun)], changes: !dryRun);
    }

    // MARK: Step 3 to 6

    public ShellStep Shell { get; }

    public SetupStep Tools { get; }
    /// <summary>The path to give such a tool, to select or copy.</summary>
    public string ToolPath => Setup.ShimLink(app.Env);
    public Press MakeTool { get; }
    public Press CopyTool { get; }

    public SetupStep Plugin { get; }
    /// <summary>Every profile, and whether the plugin is in it: a filled check mark or an empty circle.</summary>
    public IReadOnlyList<(string Title, bool Has)> PluginRows => app.Config.Profiles.ConvertAll(p => (p.DisplayName, plugins.GetValueOrDefault(p.Name)));
    public Press CheckPlugin { get; }
    public Press InstallPlugin { get; }

    /// <summary><c>claude plugin …</c> takes seconds per profile.</summary>
    private Task<Outcome> AskPlugins(bool install)
    {
        var profiles = app.Config.Profiles.ToList();
        return Plugin.Run(app, () =>
        {
            var state = new Dictionary<string, bool>(StringComparer.Ordinal);
            var (log, failed) = (new List<string>(), new List<string>());
            foreach (var p in profiles)
            {
                if (install && app.Engine.PluginInstalled(p, app.Env) != true)
                {
                    try { log.Add(app.Engine.InstallPlugin(p, app.Env)); }
                    catch (HopperException e) { failed.Add(e.Message); }
                }
                if (app.Engine.PluginInstalled(p, app.Env) is bool has) state[p.Name] = has;
            }
            plugins = state;
            if (failed.Count > 0) throw new HopperException(string.Join("\n", log.Concat(failed.Distinct())));
            if (!install && state.Count == 0 && profiles.Count > 0) throw new HopperException("Claude Code did not say which profiles have it.");
            return !install ? [] : log.Count == 0 ? ["The skill is in every profile."] : log;
        });
    }

    public SetupStep Checks { get; }
    public Press RunChecks { get; }
    public IReadOnlyList<CheckRow> CheckRows => [.. checks.Select(c => new CheckRow((c.Level switch
    {
        Doctor.Level.Ok => "✓ ",
        Doctor.Level.Info => "· ",
        Doctor.Level.Warn => "! ",
        _ => "✗ ",
    }) + c.Message, c.Level is Doctor.Level.Warn or Doctor.Level.Fail))];

    // MARK: The end of the page

    public string Tip => "Tip: want a hard stop at your plan limit? Turn off extra usage in your Claude account settings. Claude Code then stops at the limit, and you are asked whether to continue on another profile.";
    public string Disclaimer => HopperInfo.Disclaimer;
    public Press Close { get; }

    /// <summary>The window closes.</summary>
    public event Action? Finished;

    /// <summary>The window was opened: what is true now is read.</summary>
    public void WindowOpened()
    {
        app.Refresh();
        _ = Shell.LookAgain();
        _ = app.Long(() => FileIO.Exists(ToolPath) ? "yes" : "", (there, _) => { toolFile = there is "yes"; return null; });
    }

    internal override void Tell()
    {
        foreach (var step in Steps) step.Tell();
        foreach (var press in new[] { UseThese, MakeTool, CheckPlugin, InstallPlugin, RunChecks }) press.Tell();
        foreach (var row in ShareRows) { row.Preview.Tell(); row.Share.Tell(); }
        base.Tell();
    }
}
