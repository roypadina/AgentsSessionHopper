namespace SessionHopper.App;

/// <summary>The thread of the windows. All models live on it: call them there, and what they tell comes there.</summary>
public interface IUiThread
{
    /// <summary>Runs <paramref name="action"/> on the windows' thread, soon, in the order of the calls. May be called from any thread.</summary>
    void Post(Action action);
}

/// <summary>What happens to the computer.</summary>
public enum SystemMoment { Sleep, Wake, Lock, Unlock, SessionEnding }

/// <summary>The windows the app has. The pop-ups are not among them: <see cref="PopupQueue"/> says when one shows.</summary>
public enum AppWindow { Panel, Settings, Setup, Welcome, About }

/// <summary><see cref="Blocked"/>: we asked for it, and the user switched it off in Windows' own settings (the Mac's "needs approval").</summary>
public enum SignInStart { Off, On, Blocked }

/// <summary>
/// Everything outside the models, so that tests can put their own in its place. What can fail throws <see cref="HopperException"/> with a
/// sentence for the user. The parts with a body work everywhere; the others are Windows' own and come with the app. They are called on the windows'
/// thread, except <see cref="OpenLink"/>, <see cref="ShowFile"/> and <see cref="OpenLogin"/>, which start a program and come on another one.
/// </summary>
public interface IOutside
{
    /// <summary>Seconds since 1970.</summary>
    double Now => FileIO.Now();

    /// <summary>Runs a job off the windows' thread. Several may run at once.</summary>
    void Work(Action job) => Task.Run(job);

    /// <summary>Runs <paramref name="tick"/> again and again, on any thread, until disposed.</summary>
    IDisposable Every(TimeSpan period, Action tick) => Clock.Start(period, period, tick);

    /// <summary>Runs <paramref name="action"/> once, on any thread, unless disposed before.</summary>
    IDisposable After(TimeSpan delay, Action action) => Clock.Start(delay, Timeout.InfiniteTimeSpan, action);

    /// <summary>
    /// Watches a folder with everything in it. <paramref name="changed"/> comes on any thread, often several times for one change;
    /// <paramref name="died"/> when no more will come.
    /// </summary>
    IDisposable Watch(string folder, Action changed, Action died) => new FolderWatch(folder, changed, died);

    /// <summary>Comes on any thread.</summary>
    event Action<SystemMoment>? Happened;

    /// <summary>Keeps the PC from falling asleep by itself. The screen may go dark, a closed lid still sleeps.</summary>
    void KeepAwake(bool on);

    SignInStart SignInStart { get; }
    void SetSignInStart(bool on);

    /// <summary>Windows' own page for programs that start at sign-in.</summary>
    void OpenSignInSettings();

    /// <summary>
    /// The shortcut that opens the panel from any program, as the look's recorder writes it ("Ctrl+Alt+H"); "" takes it away. False: Windows
    /// refuses it, usually because another program has it.
    /// </summary>
    bool SetShortcut(string shortcut);

    /// <summary>The shortcut was pressed. Comes on any thread.</summary>
    event Action? ShortcutPressed;

    void OpenLink(string url);

    /// <summary>Opens the file's folder with the file selected.</summary>
    void ShowFile(string path);

    /// <summary>Opens a terminal window with Claude Code's own sign-in for this profile.</summary>
    void OpenLogin(Profile profile, HopperEnvironment env) => Claude.OpenLogin(profile, env);

    void Copy(string text);

    /// <summary>Opens a window, or brings it to the front. <see cref="AppWindow.Panel"/>: opens it when it is closed, else nothing.</summary>
    void Show(AppWindow window);

    void TogglePanel();
    void Quit();

    /// <summary>The sound of an alert that wants something.</summary>
    void PlayAlert();

    /// <summary>Has the screen reader say <paramref name="text"/>.</summary>
    void Announce(string text);

    /// <summary>
    /// Height of the free part (without the taskbar) of the screen the pop-ups are on, or would open on: the one with the pointer. Null: no
    /// screen now, for example right after waking.
    /// </summary>
    double? ScreenRoom { get; }
}

/// <summary>What the engine does by starting programs or asking the network. Tests put their own in its place.</summary>
public class Engine
{
    public virtual bool ClaudeFound(HopperEnvironment env) => Claude.Locate(env) is not null;
    public virtual bool? IsLoggedIn(Profile profile, HopperEnvironment env) => Claude.IsLoggedIn(profile, env);

    public virtual (List<string> Lines, bool Ok) RefreshUsage(Profile profile, HopperEnvironment env)
    {
        using var stop = new Terminator(handleSignals: false);
        return UsageRefresh.Run([profile], env, stop);
    }

    public virtual Warmup.TickResult TickWarmup(HopperEnvironment env)
    {
        using var stop = new Terminator(handleSignals: false);
        return Warmup.Tick(env, stop);
    }

    /// <param name="time">Minutes since midnight to make one, null to turn it off.</param>
    public virtual void ChangeCloudJob(Profile profile, int? time, HopperEnvironment env)
    {
        using var stop = new Terminator(handleSignals: false);
        if (time is int at) CloudJob.Create(profile, at, days: null, "both", replace: false, env, stop, source: "menu");
        else CloudJob.Off(profile, env, stop, source: "menu");
    }

    public virtual SpendResult FetchSpend(IReadOnlyList<Profile> profiles, HopperEnvironment env, double now) =>
        SpendFetch.Run(profiles, env, DateTimeOffset.UnixEpoch.AddSeconds(now));

    public virtual int? SendNtfy(AlertRecord record, HopperEnvironment env) => Alerts.SendNtfy(record, env);
    public virtual bool? PluginInstalled(Profile profile, HopperEnvironment env) => Setup.PluginInstalled(profile, env);
    public virtual string InstallPlugin(Profile profile, HopperEnvironment env) => Setup.InstallPlugin(profile, env);
    public virtual List<Doctor.Check> RunDoctor(HopperEnvironment env) => Doctor.Run(env);
    public virtual ShellPlan PlanShell(HopperEnvironment env) => Setup.PlanShell(env);
    public virtual List<string> InstallShell(HopperEnvironment env) => Setup.InstallShell(env);
    public virtual List<string> RemoveShell(HopperEnvironment env) => Setup.RemoveShell(env);
    public virtual string PlaceShim(HopperEnvironment env) => Setup.LinkShim(env.SelfPath, env.Home);
    public virtual List<string> Share(Profile profile, Profile first, bool dryRun) => Setup.Share(profile, first, dryRun);
    public virtual void RunOnWake(HopperEnvironment env) => EventLog.Wake(env.Paths);
}

internal static class Clock
{
    internal static IDisposable Start(TimeSpan first, TimeSpan period, Action tick)
    {
        Timer? timer = null;
        // The callback holds on to its timer: nobody else has to, and one that is collected never fires.
        timer = new Timer(_ => { tick(); GC.KeepAlive(timer); }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        timer.Change(first, period);
        return timer;
    }
}

/// <summary>Tells when something in a folder changed. Files whose name starts with a dot are locks and do not count.</summary>
internal sealed class FolderWatch : IDisposable
{
    private readonly FileSystemWatcher watcher;

    internal FolderWatch(string folder, Action changed, Action died)
    {
        watcher = new FileSystemWatcher(folder)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
        };
        FileSystemEventHandler told = (_, e) => { if (!Path.GetFileName(e.Name ?? "").StartsWith('.')) changed(); };
        watcher.Changed += told;
        watcher.Created += told;
        watcher.Deleted += told;
        watcher.Renamed += (_, e) => told(watcher, e);
        // Too many changes at once, or the folder itself is gone: a new watcher is the answer to both.
        watcher.Error += (_, _) => died();
        watcher.EnableRaisingEvents = true;
    }

    public void Dispose() => watcher.Dispose();
}
