using System.ComponentModel;
using System.Globalization;
using System.Media;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using PadinaDesign;
using SessionHopper.App.Screens;

namespace SessionHopper.App;

internal sealed class Desktop : IOutside, IDisposable
{
    private readonly Application application;
    private readonly Action stopTaking;
    private readonly HopperApp app;
    private readonly DesktopMessages messages;
    private readonly WindowsDesktop windows;
    private readonly Tray tray;
    private readonly PopupWindows popups;
    private readonly Dictionary<AppWindow, PDWindow> opened = [];
    private PDPanelWindow? panel;
    private PDWindow? waiting;
    private bool background, stopped, sleeping, locked;

    internal Desktop(Application application, HopperEnvironment env, string executable, bool background, Action stopTaking)
    {
        (this.application, this.background, this.stopTaking) = (application, background, stopTaking);
        windows = new WindowsDesktop(executable);
        var ui = new UiThread(application.Dispatcher);
        app = new HopperApp(env, this, ui);
        messages = new DesktopMessages();
        tray = new Tray(app.Tray);
        messages.Happened += SystemChanged;
        messages.ShortcutPressed += () => ShortcutPressed?.Invoke();
        // Let the library's NotifyIcon process the Explorer broadcast before we reapply the tray icon.
        messages.TaskbarChanged += recreated => application.Dispatcher.BeginInvoke(
            () => tray.TaskbarChanged(recreated), DispatcherPriority.Background);
        popups = new PopupWindows(app.Popups);
    }

    internal void Start()
    {
        if (background) app.Model.PropertyChanged += FirstLook;
        app.Start();
    }

    private void FirstLook(object? sender, PropertyChangedEventArgs e)
    {
        if (!app.Model.Loaded) return;
        app.Model.PropertyChanged -= FirstLook;
        // HopperApp asks for Welcome at the end of this first read.
        application.Dispatcher.BeginInvoke(() => background = false);
    }

    internal void StartedAgain()
    {
        if (stopped) waiting?.Bring();
        else app.StartedAgain();
    }

    public void Show(AppWindow kind)
    {
        if (stopped) return;
        if (kind == AppWindow.Welcome && background)
            return;
        if (kind == AppWindow.Panel)
        {
            ShowPanel();
            return;
        }

        panel?.Close();
        if (!opened.TryGetValue(kind, out var window))
        {
            window = kind switch
            {
                AppWindow.Settings => Settings(),
                AppWindow.Setup => Setup(),
                AppWindow.Welcome => Welcome(),
                AppWindow.About => new PDWindow(app.About.WindowTitle, AboutWindowView.Make(app.About), 400),
                _ => throw new ArgumentOutOfRangeException(nameof(kind)),
            };
            opened.Add(kind, window);
            window.Closed += (_, _) => opened.Remove(kind);
        }
        window.Bring();
    }

    private PDWindow Settings()
    {
        var model = app.Settings;
        var window = new PDWindow(model.Page.Title, SettingsView.Make(model), SettingsModel.Width, 660);
        if (Place() is Rect bounds)
        {
            var desktop = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
            if (desktop.Contains(bounds.TopLeft))
            {
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                (window.Left, window.Top) = (bounds.Left, bounds.Top);
                (window.Width, window.Height) = (bounds.Width, bounds.Height);
            }
        }

        Rect? Place()
        {
            try { return model.Place.Length > 0 && Rect.Parse(model.Place) is { Width: > 0, Height: > 0 } place ? place : null; }
            catch (Exception e) when (e is FormatException or InvalidOperationException or ArgumentException) { return null; }
        }

        void PageChanged(object? sender, PropertyChangedEventArgs e) => window.Title = model.Page.Title;

        window.Loaded += (_, _) =>
        {
            model.PropertyChanged += PageChanged;
            model.WindowOpened();
            window.Title = model.Page.Title;
        };
        window.Unloaded += (_, _) => model.PropertyChanged -= PageChanged;
        // A closed window has no bounds any more.
        window.Closing += (_, _) =>
        {
            var place = window.RestoreBounds;
            if (!place.IsEmpty) model.Placed(place.ToString(CultureInfo.InvariantCulture));
        };
        window.Closed += (_, _) => model.WindowClosed();
        return window;
    }

    private PDWindow Setup()
    {
        var model = app.Setup;
        var window = new PDWindow(model.WindowTitle, SetupView.Make(model), 560, 680, resizes: false);
        model.Finished += window.Close;
        window.Closed += (_, _) => model.Finished -= window.Close;
        model.WindowOpened();
        return window;
    }

    private PDWindow Welcome()
    {
        var model = app.Welcome;
        var window = new PDWindow(model.WindowTitle, WelcomeView.Make(model), 480);
        model.Finished += window.Close;
        window.Activated += (_, _) => model.WindowActivated();
        window.Closed += (_, _) => model.Finished -= window.Close;
        return window;
    }

    private void ShowPanel()
    {
        if (panel is not null) return;
        var content = PanelView.Make(app.Panel);
        var window = new PDPanelWindow(PanelModel.Width, SystemParameters.WorkArea.Height)
        {
            Content = content,
            Fits = true,
        };
        panel = window;
        window.Closed += (_, _) =>
        {
            panel = null;
            tray.PanelClosed();
        };
        window.ShowAtTray();
        if (window.IsActive) content.Focus();
    }

    public void TogglePanel()
    {
        if (stopped) return;
        if (panel is { } open) open.Close();
        else ShowPanel();
    }

    private const string Finishing = "Changes to your files are being finished.";

    /// <summary>The user signs out or shuts down. False: files are still being changed, and Windows has to wait or ask the user.</summary>
    internal bool SessionEnding()
    {
        Happened?.Invoke(SystemMoment.SessionEnding);
        Stop();
        // Windows takes a program that does not answer within 5 s for a stuck one.
        if (app.WaitForWork(TimeSpan.FromSeconds(3)))
        {
            stopTaking();
            return true;
        }
        QuitWhenDone();
        WindowsDesktop.BlockSignOut(waiting!, Finishing);
        return false;
    }

    public void Quit()
    {
        if (stopped) return;
        Stop();
        // Nearly always there is nothing to wait for, and then no window flashes up.
        if (app.WaitForWork(TimeSpan.FromSeconds(0.5))) End();
        else QuitWhenDone();
    }

    /// <summary>Without a limit, because ending in between can leave a profile without its conversations. The window says what it waits for.</summary>
    private async void QuitWhenDone()
    {
        if (waiting is not null) return;
        waiting = new PDWindow(PDLook.AppName, new PDSetupSheet("Closing in a moment",
            Finishing + " AgentsSessionHopper closes by itself as soon as that is done.", null, []), 420);
        waiting.Closing += (_, e) => e.Cancel = true;  // Shutdown closes it all the same
        waiting.Bring();
        await Task.Run(() => app.WaitForWork(Timeout.InfiniteTimeSpan));
        End();
    }

    private void End()
    {
        stopTaking();
        application.Shutdown();
    }

    private void Stop()
    {
        if (stopped) return;
        stopped = true;
        app.Model.PropertyChanged -= FirstLook;
        // Before the model stops: Settings still stores where it stood.
        CloseWindows();
        app.Stop();
    }

    private void CloseWindows()
    {
        popups.Dispose();
        panel?.Close();
        foreach (var window in opened.Values.ToArray()) window.Close();
    }

    private void SystemChanged(SystemMoment moment)
    {
        if (moment is SystemMoment.Sleep or SystemMoment.Wake) sleeping = moment == SystemMoment.Sleep;
        if (moment is SystemMoment.Lock or SystemMoment.Unlock) locked = moment == SystemMoment.Lock;
        Happened?.Invoke(moment);
    }

    public event Action<SystemMoment>? Happened;
    public event Action? ShortcutPressed;

    public SignInStart SignInStart => windows.SignInStart;
    public void SetSignInStart(bool on) => windows.SetSignInStart(on);
    public void OpenSignInSettings() => WindowsDesktop.OpenSignInSettings();
    public bool SetShortcut(string shortcut) => messages.SetShortcut(shortcut);
    public void KeepAwake(bool on) => WindowsDesktop.KeepAwake(on);
    public void OpenLink(string url) => WindowsDesktop.OpenLink(url);
    public void ShowFile(string path) => WindowsDesktop.ShowFile(path);
    public void Copy(string text) => WindowsDesktop.Copy(text);
    public void PlayAlert() => SystemSounds.Exclamation.Play();
    public void Announce(string text) => messages.Announce(text);
    public double? ScreenRoom => sleeping || locked ? null : WindowsDesktop.ScreenRoom;

    public void Dispose()
    {
        Stop();
        tray.Dispose();
        messages.Dispose();
    }
}
