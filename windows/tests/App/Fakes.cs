namespace SessionHopper.App.Tests;

/// <summary>The windows' thread of a test: what is posted runs at once, after what runs now.</summary>
public sealed class FakeUi : IUiThread
{
    private readonly Queue<Action> posted = new();
    private bool running;

    public void Post(Action action)
    {
        posted.Enqueue(action);
        if (running) return;
        running = true;
        try { while (posted.TryDequeue(out var next)) next(); }
        finally { running = false; }
    }
}

/// <summary>
/// Everything outside, made up. Time stands still until <see cref="Advance"/>, work is done at once unless <see cref="HoldWork"/>, and what the models
/// asked for is written down.
/// </summary>
public sealed class FakeOutside : IOutside
{
    private sealed class Alarm(Action close) : IDisposable
    {
        internal double At;
        internal double? Period;
        internal required Action Run;
        public void Dispose() => close();
    }

    private readonly List<Alarm> alarms = [];
    private readonly Queue<Action> held = new();

    public double Now { get; set; }

    /// <summary>Jobs wait for <see cref="Release"/>, to look at what shows meanwhile.</summary>
    public bool HoldWork { get; set; }

    public void Work(Action job)
    {
        if (HoldWork) held.Enqueue(job);
        else job();
    }

    public void Release()
    {
        HoldWork = false;
        while (held.TryDequeue(out var job)) job();
    }

    public IDisposable Every(TimeSpan period, Action tick) => Add(period.TotalSeconds, period.TotalSeconds, tick);
    public IDisposable After(TimeSpan delay, Action action) => Add(delay.TotalSeconds, null, action);

    private Alarm Add(double seconds, double? period, Action run)
    {
        Alarm alarm = null!;
        alarm = new Alarm(() => alarms.Remove(alarm)) { At = Now + seconds, Period = period, Run = run };
        alarms.Add(alarm);
        return alarm;
    }

    /// <summary>Lets time pass, with everything that is due in it, in order.</summary>
    public void Advance(double seconds)
    {
        var end = Now + seconds;
        while (alarms.Where(a => a.At <= end + 1e-6).MinBy(a => a.At) is { } next)
        {
            Now = Math.Max(Now, next.At);
            if (next.Period is double period) next.At += period;
            else alarms.Remove(next);
            next.Run();
        }
        Now = end;
    }

    public int Timers => alarms.Count;

    /// <summary>The watchers that were started, the last one last.</summary>
    public List<(Action Changed, Action Died)> Watches { get; } = [];
    public bool WatchFails { get; set; }

    private sealed class Nothing : IDisposable { public void Dispose() { } }

    public IDisposable Watch(string folder, Action changed, Action died)
    {
        if (WatchFails) throw new IOException("no watcher");
        Watches.Add((changed, died));
        return new Nothing();
    }

    public event Action<SystemMoment>? Happened;
    public void Tell(SystemMoment moment) => Happened?.Invoke(moment);

    public bool Awake { get; private set; }
    public void KeepAwake(bool on) => Awake = on;

    public SignInStart SignInStart { get; set; }
    public string? SignInRefused { get; set; }
    public void SetSignInStart(bool on)
    {
        if (SignInRefused is not null) throw new HopperException(SignInRefused);
        SignInStart = on ? SignInStart.On : SignInStart.Off;
    }

    public List<string> Did { get; } = [];
    public void OpenSignInSettings() => Did.Add("sign-in settings");

    public string Shortcut { get; private set; } = "";
    public bool ShortcutTaken { get; set; }
    public bool SetShortcut(string shortcut)
    {
        Shortcut = shortcut.Length > 0 && ShortcutTaken ? "" : shortcut;
        return shortcut.Length == 0 || !ShortcutTaken;
    }

    public event Action? ShortcutPressed;
    public void PressShortcut() => ShortcutPressed?.Invoke();

    /// <summary>Opening anything fails with this sentence.</summary>
    public string? Refuses { get; set; }

    private void Do(string what)
    {
        if (Refuses is not null) throw new HopperException(Refuses);
        Did.Add(what);
    }

    public void OpenLink(string url) => Do($"link {url}");
    public void ShowFile(string path) => Do($"file {Path.GetFileName(path)}");
    public void OpenLogin(Profile profile, HopperEnvironment env) => Do($"login {profile.Name}");
    public void Copy(string text) => Do($"copy {text}");
    public void Show(AppWindow window) => Did.Add($"show {window}");
    public void TogglePanel() => Did.Add("toggle panel");
    public void Quit() => Did.Add("quit");

    public int Sounds { get; private set; }
    public void PlayAlert() => Sounds++;
    public List<string> Announced { get; } = [];
    public void Announce(string text) => Announced.Add(text);
    public double? ScreenRoom { get; set; } = 1000;
}

/// <summary>The engine without programs and network: it answers what a test or a picture wants.</summary>
public sealed class FakeEngine : Engine
{
    public bool Found { get; set; } = true;
    public Dictionary<string, bool?> Logins { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> RefreshFailures { get; } = new(StringComparer.Ordinal);
    public Warmup.TickResult Tick { get; set; } = new();
    public Exception? TickFails { get; set; }
    public string? CloudFails { get; set; }
    public SpendResult Spend { get; set; } = new([], [], []);
    public int? NtfyStatus { get; set; } = 200;
    public Dictionary<string, bool?> Plugins { get; } = new(StringComparer.Ordinal);
    public string? PluginFails { get; set; }
    public List<Doctor.Check> Checks { get; set; } = [];
    public ShellPlan Plan { get; set; } = new(false, [], [], []);
    public string? ShellFails { get; set; }
    public string? ShareFails { get; set; }

    /// <summary>What was asked for, in order.</summary>
    public List<string> Calls { get; } = [];

    private void Note(string call) { lock (Calls) Calls.Add(call); }

    public override bool ClaudeFound(HopperEnvironment env) => Found;
    public override bool? IsLoggedIn(Profile profile, HopperEnvironment env) => Logins.GetValueOrDefault(profile.Name);

    public override (List<string> Lines, bool Ok) RefreshUsage(Profile profile, HopperEnvironment env)
    {
        Note($"refresh {profile.Name}");
        return RefreshFailures.TryGetValue(profile.Name, out var why) ? ([why], false) : ([$"{profile.Name}: 5h 1%"], true);
    }

    public override Warmup.TickResult TickWarmup(HopperEnvironment env)
    {
        Note("tick");
        return TickFails is null ? Tick : throw TickFails;
    }

    public override void ChangeCloudJob(Profile profile, int? time, HopperEnvironment env)
    {
        Note($"cloud {profile.Name} {time?.ToString() ?? "off"}");
        if (CloudFails is not null) throw new HopperException(CloudFails);
    }

    public override SpendResult FetchSpend(IReadOnlyList<Profile> profiles, HopperEnvironment env, double now)
    {
        Note($"spend {string.Join(",", profiles.Select(p => p.Name))}");
        return Spend;
    }

    public override int? SendNtfy(AlertRecord record, HopperEnvironment env) { Note($"ntfy {record.Kind}"); return NtfyStatus; }
    public override bool? PluginInstalled(Profile profile, HopperEnvironment env) => Plugins.GetValueOrDefault(profile.Name);

    public override string InstallPlugin(Profile profile, HopperEnvironment env)
    {
        if (PluginFails is not null) throw new HopperException(PluginFails);
        Plugins[profile.Name] = true;
        return $"{profile.Name}: installed";
    }

    public override List<Doctor.Check> RunDoctor(HopperEnvironment env) => Checks;
    public override ShellPlan PlanShell(HopperEnvironment env) { Note("plan"); return Plan; }

    public override List<string> InstallShell(HopperEnvironment env)
    {
        Note("install");
        if (ShellFails is not null) throw new HopperException(ShellFails);
        Plan = Plan with { On = true, Changes = [] };
        return ["Command Prompt: claude starts AgentsSessionHopper."];
    }

    public override List<string> RemoveShell(HopperEnvironment env)
    {
        Note("remove");
        if (ShellFails is not null) throw new HopperException(ShellFails);
        Plan = Plan with { On = false };
        return ["Everything is back as it was."];
    }

    public override string PlaceShim(HopperEnvironment env) { Note("shim"); return "made"; }

    public override List<string> Share(Profile profile, Profile first, bool dryRun)
    {
        Note($"share {profile.Name} with {first.Name}{(dryRun ? " (dry)" : "")}");
        return ShareFails is null ? ["projects: linked"] : throw new HopperException(ShareFails);
    }

    public override void RunOnWake(HopperEnvironment env) => Note("on wake");
}
