namespace SessionHopper.App;

/// <summary>A paragraph of the welcome window with its sign.</summary>
public sealed record WelcomeRow(Symbol Symbol, string Title, string Text);

/// <summary>The first window: why the app exists, how to use it, how to get back in without the icon. Shown once by itself; again from Settings, About.</summary>
public sealed class WelcomeModel : Observable
{
    internal WelcomeModel(AppModel app)
    {
        OpenAtSignIn = new(app);
        Support = AboutModel.SupportPress(app, async action =>
        {
            var outcome = await action;
            Problem = outcome.Problem;
            Tell();
            return outcome;
        }, filled: false);
        SetUp = new("Set Up Profiles…", "Add your accounts, step by step", () => { Finished?.Invoke(); return AppModel.Do(() => app.Outside.Show(AppWindow.Setup)); });
        Close = new("Done", "Close this window (Enter)", () => { Finished?.Invoke(); return Outcome.Done; }, filled: true);
    }

    public string WindowTitle => "Welcome";
    public string Title => "Welcome to AgentsSessionHopper";
    public string Text => "When one of your Claude accounts hits its usage limit, your work stops mid-task. AgentsSessionHopper keeps your own accounts side by side as profiles and, when you say so, continues the same conversation on another one.";

    /// <summary>Where the Mac's words are about its menu bar, its shell and what this app does not have, these are Windows' own.</summary>
    public IReadOnlyList<WelcomeRow> Rows { get; } =
    [
        new(Symbol.TrayWindow, $"AgentsSessionHopper lives in the {Words.MenuBar}.",
            "The icon shows your fullest profile's usage. Click it for profiles, live sessions and any move waiting for you. Right-click for Settings."),
        new(Symbol.Swap, "Start Claude Code with sessionhopper.",
            "Run sessionhopper instead of claude, or let Setup make claude start it. Near a limit you are asked whether to continue on another profile. Nothing moves until you confirm."),
        new(Symbol.Lock, "Your logins stay yours.",
            "It never reads your Claude login and makes no network requests of its own (besides ntfy alerts and API-key spend you turn on) (a usage refresh or opt-in warm-up runs `claude`). Use it only with accounts that are yours."),
        new(Symbol.QuestionCircle, "Icon missing?",
            "Windows keeps new icons behind the arrow in the taskbar: drag it out to keep it in sight. Open AgentsSessionHopper again from the Start menu to get Settings."),
    ];

    public SignInLine OpenAtSignIn { get; }
    public string SupportTitle => "Free and open source";
    public string SupportText => "If AgentsSessionHopper saves you time, a coffee on Ko-fi keeps the next one coming.";
    public Press Support { get; }
    /// <summary>Closes this window and opens the setup.</summary>
    public Press SetUp { get; }
    public Press Close { get; }

    /// <summary>The window closes.</summary>
    public event Action? Finished;

    /// <summary>Why the link did not open.</summary>
    public string? Problem { get; private set; }

    /// <summary>The window comes to the front: the user may have changed the sign-in start in Windows meanwhile.</summary>
    public void WindowActivated()
    {
        OpenAtSignIn.Read();
        OpenAtSignIn.Tell();
    }
}
