namespace SessionHopper.App;

/// <summary>
/// The app without its windows: one object per screen. The program makes it once, on the windows' thread, calls <see cref="Start"/>, and shows what
/// the objects say.
/// </summary>
public sealed class HopperApp
{
    private readonly IOutside outside;

    public HopperApp(HopperEnvironment env, IOutside outside, IUiThread ui, Engine? engine = null)
    {
        this.outside = outside;
        Model = new(env, outside, ui, engine);
        Popups = new(Model, ui);
        Tray = new(Model);
        Panel = new(Model);
        Settings = new(Model, Popups);
        Setup = new(Model);
        Welcome = new(Model);
        About = new(Model);
        Tray.Failed = Panel.Show;
        Tray.ShowLog = Panel.ShowLog = ShowLog;
        outside.ShortcutPressed += () => ui.Post(outside.TogglePanel);
    }

    public AppModel Model { get; }
    public TrayModel Tray { get; }
    public PanelModel Panel { get; }
    public PopupQueue Popups { get; }
    public SettingsModel Settings { get; }
    public SetupModel Setup { get; }
    public WelcomeModel Welcome { get; }
    public AboutModel About { get; }

    /// <summary>Reads the state for the first time and starts everything that runs by itself. The very first time it opens the welcome window.</summary>
    public void Start() => Model.Start(() =>
    {
        if (Model.Settings.Shortcut.Length > 0) Settings.General.Shortcut.Register();
        if (Model.Settings.DidShowWelcome) return;
        _ = Model.ChangeSettings(s => s with { DidShowWelcome = true });
        outside.Show(AppWindow.Welcome);
    });

    /// <summary>The user started the program while it runs: the settings open, the way in when the icon is hidden.</summary>
    public void StartedAgain() => outside.Show(AppWindow.Settings);

    /// <summary>The program ends: nothing new starts. <see cref="WaitForWork"/> before it is gone.</summary>
    public void Stop() => Model.Stop();

    /// <summary>Waits until no file of the user is half changed; false: not within <paramref name="limit"/>. From any thread.</summary>
    public bool WaitForWork(TimeSpan limit) => Model.WaitForWork(limit);

    private void ShowLog()
    {
        Settings.Go(Settings.Log);
        outside.Show(AppWindow.Settings);
    }
}
