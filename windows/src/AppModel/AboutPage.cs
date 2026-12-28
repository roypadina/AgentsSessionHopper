namespace SessionHopper.App;

/// <summary>The program for terminals and editors, and how to use it there. Windows' own words: the Mac's are about links and shell files.</summary>
public sealed class CommandLinePage : SettingsPage
{
    internal CommandLinePage(AppModel app) : base(app, "Command line", Symbol.Terminal)
    {
        Program = new("CLI", () => app.Env.SelfPath);
        ProgramCommand = new(() => $"\"{app.Env.SelfPath}\" status", app.Copy);
        SetUp = new("claude in every terminal", new Press("Open Setup…", "Turn it on or off in the setup window", () => AppModel.Do(() => app.Outside.Show(AppWindow.Setup))));
        ToolPath = new(() => SessionHopper.Setup.ShimLink(app.Env), app.Copy);
        Groups =
        [
            new("Command Line", "With \"claude in every terminal\" on, new terminals know `sessionhopper` by its name. Without it, use the whole path, as below; in PowerShell put `&` in front.", Program, ProgramCommand),
            new("Use It by Default (Optional)", "Start sessions with `sessionhopper` instead of `claude`. To make every interactive `claude` a supervised session, turn it on in setup, which first shows what it changes. The app changes your PATH and your shells' files only when you click Turn on there, and Turn off puts everything back.", SetUp),
            new("An IDE", "For an IDE that asks for a Claude binary path, use this path. The file is made when you turn on `claude` in every terminal, or with Make the file in setup. Subcommands, -p and --version still go straight to claude.", ToolPath),
        ];
    }

    public override IReadOnlyList<SettingGroup> Groups { get; }
    /// <summary>The path loses its middle when it is too long, and can be selected.</summary>
    public InfoLine Program { get; }
    public CopyLine ProgramCommand { get; }
    public ButtonsLine SetUp { get; }
    public CopyLine ToolPath { get; }
}

/// <summary>The last page of the settings. The words come from <see cref="AboutModel"/> where they are the same.</summary>
public sealed class AboutPage : SettingsPage
{
    internal AboutPage(AppModel app) : base(app, "About", Symbol.Info)
    {
        About = new("About…", "Who made it, and the links", () => Say(AppModel.Do(() => app.Outside.Show(AppWindow.About))));
        Welcome = new("Welcome Guide…", "The first-launch window", () => Say(AppModel.Do(() => app.Outside.Show(AppWindow.Welcome))));
        Support = AboutModel.SupportPress(app, Say, filled: true);
    }

    public string Name => AppWords.App;
    public string Version => $"Version {HopperInfo.Version}";
    public Press About { get; }
    public Press Welcome { get; }
    public Press Support { get; }
    public string Disclaimer => HopperInfo.Disclaimer;
}

/// <summary>The About window.</summary>
public sealed class AboutModel : Observable
{
    internal const string ContributeLink = HopperInfo.Repo + "/blob/main/CONTRIBUTING.md";
    private const string FeatureLink = HopperInfo.Repo + "/issues/new?template=feature_request.yml";

    internal AboutModel(AppModel app)
    {
        async Task<Outcome> Say(Task<Outcome> action)
        {
            var outcome = await action;
            Problem = outcome.Problem;
            Tell();
            return outcome;
        }
        Press Link(string title, string tip, string url) => new(title, tip, () => Say(app.OpenLink(url)));
        Support = SupportPress(app, Say, filled: true);
        GitHub = Link("GitHub", "Open the source code in the browser", HopperInfo.Repo);
        ReportIssue = Link("Report an issue", "Open the issues on GitHub", HopperInfo.Repo + "/issues");
        RequestFeature = Link("Request a feature", "Open the form on GitHub", FeatureLink);
        Contribute = Link("Contribute", "How to help, on GitHub", ContributeLink);
    }

    internal static Press SupportPress(AppModel app, Func<Task<Outcome>, Task<Outcome>> say, bool filled) =>
        new("Support on Ko-fi ☕", "Open Ko-fi in the browser", () => say(app.OpenLink(HopperInfo.KoFi)), filled: filled);

    public string WindowTitle => "About AgentsSessionHopper";
    public string Name => AppWords.App;
    public string Version => $"Version {HopperInfo.Version}";
    public string Text => "Profiles for Claude Code. Keep your own accounts side by side, and when one runs low, continue the conversation on another with one click.";
    public string MadeBy => "Made by Roy Padina";
    public IReadOnlyList<string> MadeByText { get; } =
    [
        $"I'm a software engineer from Israel who builds small, focused {AppWords.Tools} to fix the little annoyances in my own day — then shares them free and open source.",
        "If this app saves you time, a coffee on Ko-fi keeps the next one coming. ☕",
    ];
    public Press Support { get; }
    public Press GitHub { get; }
    /// <summary>A link of its own under the two buttons.</summary>
    public Press ReportIssue { get; }
    public string HelpTitle => "Have an idea, or want to help build it?";
    public string HelpText => "Feature requests and pull requests are welcome. Ko-fi supporters go to the front of the queue.";
    public Press RequestFeature { get; }
    public Press Contribute { get; }
    public string Disclaimer => HopperInfo.Disclaimer;
    public string Copyright => "© Roy Padina · MIT";

    /// <summary>Why a link did not open.</summary>
    public string? Problem { get; private set; }
}
