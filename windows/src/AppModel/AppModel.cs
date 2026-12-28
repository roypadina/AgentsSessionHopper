using System.Text;
using System.Text.Json;

namespace SessionHopper.App;

/// <summary>
/// What the app knows and does. It reads the engine's state folder again when a file in it changes and every two seconds, and writes the
/// user's choices back through the same files the command line uses. No network and no sign-ins: only that folder, plus a tiny <c>claude -p</c>
/// per profile whose usage is over 6 hours old, on Refresh, for an opt-in warm-up, or a cloud job the user asks for. The one exception is
/// opt-in: API-key spend, read with the profiles' own keys and an optional Anthropic Admin key.
/// Everything here is called on the windows' thread. The work is done on others, and the result comes back there.
/// </summary>
public sealed class AppModel : Observable
{
    private readonly IUiThread ui;
    private readonly List<IDisposable> timers = [];

    internal IOutside Outside { get; }
    internal Engine Engine { get; }
    public HopperEnvironment Env { get; }

    internal AppModel(HopperEnvironment env, IOutside outside, IUiThread ui, Engine? engine = null)
    {
        (Env, Outside, this.ui, Engine) = (env, outside, ui, engine ?? new Engine());
        Snapshot = new HopperSnapshot(new HopperConfig(), new(StringComparer.Ordinal), [], [], outside.Now);
    }

    // MARK: State

    /// <summary>Everything read from the state folder, as of the last look. Never change it.</summary>
    public HopperSnapshot Snapshot { get; private set; }
    public HopperConfig Config => Snapshot.Config;

    /// <summary>The state was read once. Before that every screen is empty, which means nothing.</summary>
    public bool Loaded { get; private set; }

    /// <summary>The state folder cannot be read right now; what shows is the last good look.</summary>
    public string? ReadProblem { get; private set; }

    /// <summary>"Hold every session" is on.</summary>
    public bool HoldAll { get; private set; }

    /// <summary>Profiles on the disk that are not in the list yet.</summary>
    public IReadOnlyList<Profile> Discovered { get; private set; } = [];
    internal IReadOnlyDictionary<string, List<LimitResets.Grant>> Resets { get; private set; } = new Dictionary<string, List<LimitResets.Grant>>();
    internal Warmup.Context? WarmupContext { get; private set; }
    public AppSettings Settings { get; private set; } = new();

    /// <summary>The Warm-up page is open: only then its plan is worked out.</summary>
    internal bool WantsWarmup { get; set; }

    /// <summary>Told about every look at the state, also one without news.</summary>
    internal Action<HopperSnapshot, IReadOnlyList<AlertRecord>>? Looked { get; set; }

    private sealed record State(HopperSnapshot Snapshot, bool HoldAll, List<Profile> Discovered, Dictionary<string, List<LimitResets.Grant>> Resets,
        List<AlertRecord> Alerts, Warmup.Context? Warmup, AppSettings Settings, string Key);

    private AppSettings? stored;
    private string key = "";
    private bool looking, lookAgain;

    // MARK: Work off the windows' thread

    private readonly Lock gate = new();
    private readonly Queue<Action> jobs = new();
    private bool draining;

    private const string Closing = "AgentsSessionHopper is closing.";
    private readonly ManualResetEventSlim idle = new(true);
    private int unfinished;

    /// <summary>Counts work that must not be cut off: the program ends only when all of it is done.</summary>
    private void Count(int change)
    {
        lock (gate)
        {
            unfinished += change;
            if (unfinished == 0) idle.Set();
            else idle.Reset();
        }
    }

    /// <summary>
    /// Waits until the file work and the steps that change files are done; false: not within <paramref name="limit"/>. After
    /// <see cref="Stop"/>, when nothing new starts. From any thread.
    /// </summary>
    internal bool WaitForWork(TimeSpan limit) => idle.Wait(limit);

    /// <summary>File work, one job after the other in the order of the presses: two changes of the same file never cross.</summary>
    private void Queue(Action job)
    {
        Count(+1);
        lock (gate)
        {
            jobs.Enqueue(job);
            if (draining) return;
            draining = true;
        }
        Outside.Work(() =>
        {
            while (true)
            {
                Action? next;
                lock (gate)
                    if (!jobs.TryDequeue(out next)) { draining = false; return; }
                next();
                Count(-1);
            }
        });
    }

    /// <summary>
    /// The one place where an error of a job ends: as a sentence for the user. An unknown one too, because a thread of its own would take the
    /// whole app down with it.
    /// </summary>
    private static string? Try(Action job)
    {
        try { job(); return null; }
        catch (Exception e) { return Sentence(e); }
    }

    internal static string Sentence(Exception e) => e is AggregateException { InnerException: { } inner } ? Sentence(inner) : e.Message;

    /// <summary>A change by the user: quick, on files. The answer comes when the screens show the new state.</summary>
    internal Task<Outcome> Act(Action job, Func<string?>? note = null)
    {
        if (stopped) return Outcome.Failed(Closing);
        var done = new TaskCompletionSource<Outcome>();
        Queue(() =>
        {
            var problem = Try(job);
            var (state, unread) = Look();
            ui.Post(() =>
            {
                Apply(state, unread);
                Tell();
                done.SetResult(new Outcome(problem, problem is null ? note?.Invoke() : null));
            });
        });
        return done.Task;
    }

    /// <summary>
    /// A long job of its own, beside the file work. <paramref name="end"/> gets its result (or nothing and the problem), sets what the screens
    /// show, and answers the problem to tell. <paramref name="changes"/>: it changes the user's files, and the program waits for it before it ends.
    /// </summary>
    internal Task<Outcome> Long<T>(Func<T> job, Func<T?, string?, string?> end, bool changes = false) where T : class
    {
        if (stopped) return Task.FromResult(new Outcome(end(null, Closing)));
        var done = new TaskCompletionSource<Outcome>();
        if (changes) Count(+1);
        Outside.Work(() =>
        {
            T? result = null;
            var failed = Try(() => result = job());
            if (changes) Count(-1);
            ui.Post(() =>
            {
                var problem = end(result, failed);
                Tell();
                Refresh();
                done.SetResult(new Outcome(problem));
            });
        });
        return done.Task;
    }

    /// <summary>Something outside that needs the windows' thread: a window, the clipboard, the shortcut.</summary>
    internal static Task<Outcome> Do(Action action) => Task.FromResult(new Outcome(Try(action)));

    /// <summary>Something outside that starts a program, which can take a while.</summary>
    internal Task<Outcome> Open(Action action) => Long(() => { action(); return ""; }, (_, problem) => problem);

    // MARK: Looking at the state folder

    /// <summary>Reads the state again. Screens hear of it only when something they show is different.</summary>
    public void Refresh()
    {
        if (stopped) return;
        if (looking) { lookAgain = true; return; }
        looking = true;
        Queue(() =>
        {
            var (state, unread) = Look();
            ui.Post(() =>
            {
                looking = false;
                Apply(state, unread);
                if (!lookAgain) return;
                lookAgain = false;
                Refresh();
            });
        });
    }

    private (State? State, string? Problem) Look()
    {
        State? state = null;
        var problem = Try(() =>
        {
            var now = Outside.Now;
            var s = HopperSnapshot.Load(Env.Paths, Env.Home, events: 200);
            s.Now = now;
            var found = Profiles.FindNew(Env.Home, s.Config);
            var resets = new Dictionary<string, List<LimitResets.Grant>>(StringComparer.Ordinal);
            foreach (var p in s.Config.Profiles) resets[p.Name] = LimitResets.Read(p, Env.Home, now);
            var warmup = WantsWarmup ? Warmup.Context.Load(Env, now) : null;
            stored ??= AppSettings.Load(Env.Paths);
            var holdAll = FileIO.Exists(Env.Paths.HoldAll);
            state = new State(s, holdAll, found, resets, Alerts.Read(Env.Paths, last: 50), warmup, stored, KeyOf(s, holdAll, found, resets, warmup));
        });
        return (state, problem);
    }

    /// <summary>
    /// Two looks with the same key show the same. The time counts in whole minutes ("seen 5 min ago"), and what a passing second can change, a
    /// pause that ends or a window that resets, counts by itself.
    /// </summary>
    private static string KeyOf(HopperSnapshot s, bool holdAll, List<Profile> found, Dictionary<string, List<LimitResets.Grant>> resets, Warmup.Context? warmup)
    {
        var text = new StringBuilder(JsonSerializer.Serialize(s with { Now = Math.Floor(s.Now / 60) }, CoreJson.Compact.HopperSnapshot));
        text.Append(holdAll);
        foreach (var p in found) text.Append('|').Append(p.Dir);
        foreach (var p in s.Config.Profiles)
        {
            text.Append('|').Append(p.IsPaused(s.Now)).Append(s.Percent(p.Name)).Append(LimitResets.Summary(resets[p.Name], s.Now)).Append(LimitResets.Hint(resets[p.Name], s.Now));
            if (warmup is not null) text.Append(Warmup.MakeRow(warmup, p));
        }
        return text.ToString();
    }

    private void Apply(State? state, string? problem)
    {
        var news = ReadProblem != problem;
        ReadProblem = problem;
        if (state is not null)
        {
            news |= key != state.Key || Settings != state.Settings || !Loaded;
            (Snapshot, HoldAll, Discovered, Resets, WarmupContext, Settings, key) =
                (state.Snapshot, state.HoldAll, state.Discovered, state.Resets, state.Warmup, state.Settings, state.Key);
            Loaded = true;
        }
        if (news) Tell();
        if (state is null) return;
        Looked?.Invoke(state.Snapshot, state.Alerts);
        var first = firstLook;
        firstLook = null;
        first?.Invoke();
    }

    // MARK: Start and end

    /// <summary>Waits for the first look since <see cref="Start"/>.</summary>
    private Action? firstLook;
    private IDisposable? watch;
    private bool changeWaits, woke, stopped;

    /// <summary>Starts looking, and all that runs by itself. <paramref name="loaded"/> comes once, when the state is known.</summary>
    internal void Start(Action loaded)
    {
        Outside.Happened += moment => ui.Post(() => Happened(moment));
        Queue(() => Try(() => { Platform.Os.Files.MakePrivateFolder(Env.Paths.Root); EventLog.Prune(Env.Paths, days: 90); }));
        firstLook = () =>
        {
            // Warm-up first: the stale refresh is gated so it cannot take a planned slot, and it waits while a tick runs.
            TickWarmup();
            RefreshUsage(onlyStale: true);
            RefreshSpend();
            CheckLogins();
            Every(600, () => RefreshUsage(onlyStale: true));
            Every(60, TickWarmup);
            Every(Spend.PollInterval, () => RefreshSpend());
            loaded();
        };
        Every(2, Refresh);
        // The folder is there once the first look is done.
        Queue(() => ui.Post(Watch));
        Refresh();
    }

    private void Every(double seconds, Action tick) => timers.Add(Outside.Every(TimeSpan.FromSeconds(seconds), () => ui.Post(() => { if (!stopped) tick(); })));

    internal void After(double seconds, Action then) => Outside.After(TimeSpan.FromSeconds(seconds), () => ui.Post(() => { if (!stopped) then(); }));

    /// <summary>No timer and no watcher runs after this, and nothing new starts. What runs goes on: <see cref="WaitForWork"/>.</summary>
    internal void Stop()
    {
        stopped = true;
        timers.ForEach(t => t.Dispose());
        timers.Clear();
        watch?.Dispose();
        SetAwake(null);
    }

    private void Watch()
    {
        if (stopped) return;
        watch?.Dispose();
        watch = null;
        // Without a watcher the timer still finds everything, only later.
        if (Try(() => watch = Outside.Watch(Env.Paths.Root, () => ui.Post(Changed), () => ui.Post(() => { After(1, Watch); Refresh(); }))) is not null) After(10, Watch);
    }

    /// <summary>A running session writes several files at once: one look for all of them.</summary>
    private void Changed()
    {
        if (changeWaits || stopped) return;
        changeWaits = true;
        After(0.2, () => { changeWaits = false; Refresh(); });
    }

    private void Happened(SystemMoment moment)
    {
        switch (moment)
        {
            case SystemMoment.Sleep:
                woke = false;
                break;
            case SystemMoment.Wake when !woke:
                // Windows tells of one wake twice, the second time when the user comes, and the user's command must run once.
                woke = true;
                Watch();
                Refresh();
                // Give the network and other programs 10 s to come back before the command runs.
                After(10, () => Long(() => { Engine.RunOnWake(Env); return ""; }, (_, problem) => WakeProblem = problem));
                // Warm-up catches up after sleep: a planned send that came due while asleep still sends inside its interval.
                After(15, TickWarmup);
                break;
            case SystemMoment.SessionEnding:
                Stop();
                break;
        }
    }

    /// <summary>Why the user's on-wake command could not be started the last time.</summary>
    private string? WakeProblem { get; set; }
    private string? WarmupProblem { get; set; }

    /// <summary>Something that runs by itself does not work. Nobody pressed anything, so the panel says it.</summary>
    internal string? BackgroundProblem => ReadProblem ?? WarmupProblem ?? WakeProblem;

    // MARK: The app's own settings

    /// <summary>Changes and stores the app's own choices.</summary>
    internal Task<Outcome> ChangeSettings(Func<AppSettings, AppSettings> change) => Act(() =>
    {
        var next = change(stored ??= AppSettings.Load(Env.Paths));
        next.Save(Env.Paths);
        stored = next;
    });

    // MARK: API-key spend (opt-in)

    /// <summary>Profile name to amount and period ("$1.23", "last 30 days"); kept only after a passing failure.</summary>
    internal IReadOnlyDictionary<string, Spend.Line> SpendLines { get; private set; } = new Dictionary<string, Spend.Line>();

    /// <summary>Why the last check left some profile without a number.</summary>
    internal IReadOnlyList<string> SpendErrors { get; private set; } = [];
    internal double? SpendCheckedAt { get; private set; }
    private bool spendRunning, spendAgain;
    /// <summary>Start of the last check: the poll and the 60 s floor count from it, so a slow check does not skip a tick.</summary>
    private double? spendStartedAt;

    /// <summary>
    /// Reads spend when the user turned it on; <paramref name="force"/> (Refresh, Settings) still waits 60 s between checks.
    /// <paramref name="rerun"/>: a check already running runs again after it (an Admin key saved or removed).
    /// </summary>
    internal void RefreshSpend(bool force = false, bool rerun = false)
    {
        if (!Settings.ShowSpend)
        {
            (SpendLines, SpendErrors, SpendCheckedAt, spendStartedAt) = (new Dictionary<string, Spend.Line>(), [], null, null);
            Tell();
            return;
        }
        var profiles = Config.Profiles.FindAll(p => p.Kind == Gateway.Anthropic || p.Kind == Gateway.OpenRouter);
        if (profiles.Count == 0) return;
        if (spendRunning) { spendAgain |= rerun; return; }
        var now = Outside.Now;
        if (spendStartedAt is double last && now - last < (force ? 60 : Spend.PollInterval - 30)) return;
        spendRunning = true;
        spendStartedAt = now;
        Long(() => Engine.FetchSpend(profiles, Env, now), (r, problem) =>
        {
            spendRunning = false;
            if (!Settings.ShowSpend) { RefreshSpend(); return null; }  // turned off meanwhile: clear, don't show
            if (r is not null)
            {
                var lines = new Dictionary<string, Spend.Line>(r.Lines, StringComparer.Ordinal);
                foreach (var (name, line) in SpendLines)
                    if (r.Keep.Contains(name)) lines.TryAdd(name, line);
                (SpendLines, SpendErrors) = (lines, r.Errors);
            }
            else SpendErrors = [problem!];
            SpendCheckedAt = Outside.Now;
            if (spendAgain)
            {
                spendAgain = false;
                spendStartedAt = null;
                RefreshSpend(force: true);
            }
            return null;
        });
    }

    /// <summary>An Admin key is stored. Known after <see cref="LookForSecrets"/>.</summary>
    internal bool HasAdminKey { get; private set; }
    internal bool HasNtfyToken { get; private set; }

    /// <summary>Asks the secret store what is there, never showing it.</summary>
    internal Task<Outcome> LookForSecrets() => Act(ReadSecrets);

    private void ReadSecrets()
    {
        var (admin, token) = (Spend.AdminKey(Env.Paths) is not null, Try(() => Gateway.Key(Alerts.TokenEntry, Env)) is null);
        ui.Post(() => (HasAdminKey, HasNtfyToken) = (admin, token));
    }

    /// <summary>Stores the Admin key, or removes it (null).</summary>
    internal async Task<Outcome> SetAdminKey(string? value)
    {
        var outcome = await Act(() =>
        {
            if (value is not null) Spend.StoreAdminKey(value, Env.Paths);
            else
            {
                Spend.DeleteAdminKey(Env.Paths);
                if (Spend.AdminKey(Env.Paths) is not null) throw new HopperException("the key could not be removed; try again");
            }
            ReadSecrets();
        });
        if (!outcome.Worked) return outcome;
        spendStartedAt = null;
        RefreshSpend(force: true, rerun: true);
        return outcome;
    }

    internal Task<Outcome> StoreNtfyToken(string token) => Act(() => { Gateway.StoreKey(token, Alerts.TokenEntry, Env); ReadSecrets(); });

    // MARK: Usage

    /// <summary>A refresh of the usage runs.</summary>
    public bool Refreshing { get; private set; }

    /// <summary>Profile to its last automatic refresh, so one that never reports (logged out, offline) is not tried every 10 minutes.</summary>
    private readonly Dictionary<string, double> tried = new(StringComparer.Ordinal);

    /// <summary>Fresh usage from Claude itself: every Claude profile, or only those with no sample in 6 hours.</summary>
    internal Task<Outcome> RefreshUsage(bool onlyStale = false)
    {
        if (!onlyStale) RefreshSpend(force: true);
        if (Refreshing || warming) return Outcome.Done;
        var now = Outside.Now;
        var profiles = onlyStale ? UsageRefresh.Due(Config, Snapshot.Limits, now, tried) : Config.Profiles.FindAll(p => !p.IsGateway);
        if (profiles.Count == 0) return Outcome.Done;
        Refreshing = true;
        Tell();
        return Long(() =>
        {
            var chosen = onlyStale ? Warmup.GateProbes(profiles, Env, now) : profiles;
            // One by one, so that the lines of those that did not answer are known.
            var failed = chosen.Select(p => Engine.RefreshUsage(p, Env)).Where(r => !r.Ok).SelectMany(r => r.Lines).Distinct().ToList();
            return Tuple.Create(chosen, failed);
        }, (r, problem) =>
        {
            Refreshing = false;
            foreach (var p in r?.Item1 ?? []) tried[p.Name] = now;
            // Nobody asked for the automatic one: the profile's card says what it knows.
            return onlyStale ? null : problem ?? (r!.Item2.Count > 0 ? string.Join("\n", r.Item2) : null);
        });
    }

    // MARK: Warm-up (opt-in)

    /// <summary>A warm-up pass runs. Its own flag, so the Refresh button does not flicker every minute; the two never overlap.</summary>
    private bool warming;

    /// <summary>One warm-up pass. Never at the same time as the usage refresh; a busy minute is simply skipped.</summary>
    internal void TickWarmup()
    {
        if (!Config.WarmupOn)
        {
            SetAwake(null);
            WarmupProblem = null;
            return;
        }
        if (Refreshing || warming) return;
        warming = true;
        Long(() => Engine.TickWarmup(Env), (r, problem) =>
        {
            warming = false;
            WarmupProblem = problem;
            SetAwake(r?.AwakeUntil);
            return problem;
        });
    }

    private bool awake;

    /// <summary>Awake while a warm-up send is due within 30 minutes, so that falling asleep does not skip it.</summary>
    private void SetAwake(double? until)
    {
        if (awake == until is not null) return;
        awake = until is not null;
        Try(() => Outside.KeepAwake(awake));
    }

    private readonly HashSet<string> cloudBusy = new(StringComparer.Ordinal);

    /// <summary>A cloud job of this profile is being made or turned off, which takes a minute or more.</summary>
    internal bool CloudBusy(string name) => cloudBusy.Contains(name);

    /// <summary>Makes (<paramref name="time"/>, minutes since midnight) or turns off (null) a profile's claude.ai scheduled job.</summary>
    internal Task<Outcome> CloudJob(string name, int? time)
    {
        if (Config.Profile(name) is not { } p || !cloudBusy.Add(name)) return Outcome.Done;
        Tell();
        return Long(() => { Engine.ChangeCloudJob(p, time, Env); return ""; }, (_, problem) => { cloudBusy.Remove(name); return problem; });
    }

    // MARK: Actions (same files as the command line)

    internal Task<Outcome> Move(LiveSession session, string to) =>
        Act(() => Control.RequestMove(session.Record.Session, to, now: false, source: "menu", Env), () => HeldNote(to));

    /// <summary>Every live session not already on <paramref name="to"/> moves there at its turn end. Held sessions too: the user asked for it by name.</summary>
    internal Task<Outcome> MoveAll(string to) => MoveEach(Snapshot.Sessions.FindAll(s => s.Record.Profile != to), to);

    /// <summary>Every live session on <paramref name="from"/> moves to <paramref name="to"/> at its turn end.</summary>
    internal Task<Outcome> MoveAll(string from, string to) => MoveEach(Snapshot.SessionsOn(from), to);

    private Task<Outcome> MoveEach(List<LiveSession> sessions, string to) => Act(() =>
    {
        foreach (var s in sessions) Control.RequestMove(s.Record.Session, to, now: false, source: "menu", Env);
    }, () => HeldNote(to));

    /// <summary>A move the user chose by name goes ahead on an account held at its weekly limit; say so.</summary>
    private string? HeldNote(string to) =>
        new Policy(Config, Snapshot.Limits, Snapshot.Now).HoldNote(to) is { } note ? $"{Config.Display(to)}: {note}. The move goes ahead because you asked for it." : null;

    /// <param name="spec">As <see cref="Profile.PauseEnd"/> reads it ("30m", "forever", "5h-reset"); null: in use again.</param>
    internal Task<Outcome> Pause(string name, string? spec)
    {
        var until = spec is null ? null : Profile.PauseEnd(spec, Snapshot.Limits.GetValueOrDefault(name), Outside.Now);
        if (spec is not null && until is null) return Outcome.Failed($"{Config.Display(name)}: no reset time known yet; refresh its usage first");
        return UpdateProfile(name, p => p.PausedUntil = until);
    }

    internal Task<Outcome> CancelMove(LiveSession session) => Act(() => Control.CancelMove(session.Record.Session, Env));
    internal Task<Outcome> Hold(LiveSession session, bool on) => Act(() => Control.SetHold(session.Record.Session, on, Env));
    internal Task<Outcome> SetHoldAll(bool on) => Act(() =>
    {
        Control.SetHold(null, on, Env);
        // The engine sets and removes this file without telling of an error.
        if (FileIO.Exists(Env.Paths.HoldAll) != on) throw new HopperException("could not change the hold; try again");
    });

    // One answer for every session of a card.
    internal Task<Outcome> ConfirmMove(SuggestionGroup group) => Act(() =>
    {
        foreach (var s in group.Sessions) Control.RequestMove(s.Record.Session, group.Suggestion.To, now: false, source: "menu", Env);
    });

    internal Task<Outcome> NotNow(SuggestionGroup group) => Act(() =>
    {
        foreach (var s in group.Sessions) Control.Dismiss(s.Record.Session, Env);
    });

    internal Task<Outcome> Hold(SuggestionGroup group) => Act(() =>
    {
        foreach (var s in group.Sessions) Control.SetHold(s.Record.Session, true, Env);
        foreach (var s in group.Sessions) Control.Dismiss(s.Record.Session, Env);
    });

    // MARK: Settings

    /// <summary>Changes <c>config.json</c>: reads it fresh, changes it, stores it. What the engine refuses comes back as its sentence, and nothing is stored.</summary>
    internal Task<Outcome> Update(Action<HopperConfig> change) => Act(() =>
    {
        var config = HopperConfig.Load(Env.Paths);
        change(config);
        config.Save(Env.Paths);
    });

    internal Task<Outcome> UpdateProfile(string name, Action<Profile> change) => Update(c => change(Known(c, name)));

    private static Profile Known(HopperConfig config, string name) => config.Profile(name) ?? throw new HopperException($"unknown profile '{name}'");

    internal Task<Outcome> MoveProfile(string name, int by) => Update(c =>
    {
        var from = c.Profiles.IndexOf(Known(c, name));
        var to = Math.Clamp(from + by, 0, c.Profiles.Count - 1);
        (c.Profiles[from], c.Profiles[to]) = (c.Profiles[to], c.Profiles[from]);
    });

    /// <summary>Puts a profile at a place of the list; the order is the fallback order.</summary>
    internal Task<Outcome> PlaceProfile(string name, int index) => Update(c =>
    {
        var profile = Known(c, name);
        c.Profiles.Remove(profile);
        c.Profiles.Insert(Math.Clamp(index, 0, c.Profiles.Count), profile);
    });

    // MARK: Profiles and logins

    /// <summary>Logged in or not, per profile. A profile that is not in it was not asked yet, or Claude Code did not answer.</summary>
    internal IReadOnlyDictionary<string, bool> LoggedIn { get; private set; } = new Dictionary<string, bool>();
    internal bool CheckingLogins { get; private set; }

    /// <summary>Takes the profiles found on the disk into the list. One whose name is taken stays out, and the answer says so.</summary>
    internal Task<Outcome> ImportDiscovered()
    {
        var found = Discovered;
        string? removed = null;
        return Act(() =>
        {
            var config = HopperConfig.Load(Env.Paths);
            var refused = new List<string>();
            foreach (var p in found)
            {
                if (Profiles.NameClash(p.Name, config) is { } clash) refused.Add($"profile '{clash}' exists");
                else config.Profiles.Add(p);
            }
            removed = config.Save(Env.Paths);
            if (refused.Count > 0) throw new HopperException(string.Join("; ", removed is null ? refused : [.. refused, removed]));
        }, () => removed);
    }

    /// <summary>Makes the folder (history linked to the first profile) and adds it. The login is a separate step the user takes.</summary>
    internal Task<Outcome> AddProfile(string name, bool shareSetup)
    {
        string? removed = null;
        return Act(() =>
        {
            var config = HopperConfig.Load(Env.Paths);
            if (Profiles.NameClash(name, config) is { } clash) throw new HopperException($"profile '{clash}' exists");
            var dir = Path.Combine(Env.Home, $".claude-{name}");
            Profiles.Create(name, dir, config.Profiles.FirstOrDefault(), Env.Home, shareSetup, Env.Paths);
            config.Profiles.Add(new Profile(name, dir, exportConfigDir: true));
            removed = config.Save(Env.Paths);
        }, () => removed);
    }

    /// <summary>An API-key profile (OpenRouter, Anthropic API or another gateway) in the first Claude profile's folder, so the history is shared.</summary>
    internal async Task<Outcome> AddGateway(string name, string kind, string? baseURL, string key, Dictionary<string, string> models, string resets)
    {
        var outcome = await Act(() =>
        {
            var config = HopperConfig.Load(Env.Paths);
            if (!Profiles.IsValidName(name)) throw new HopperException("profile names use letters, digits, - and _");
            if (Profiles.NameClash(name, config) is { } clash) throw new HopperException($"profile '{clash}' exists");
            var first = config.Profiles.Find(p => !p.IsGateway) ?? throw new HopperException("add a Claude profile first");
            var url = baseURL?.Trim();
            if (kind == Gateway.Custom && (url is null || !Gateway.ValidURL(url))) throw new HopperException("enter the gateway's http(s) URL");
            var profile = new Profile(name, first.Dir, first.ExportConfigDir, kind, models: models.Count == 0 ? null : models,
                baseURL: kind == Gateway.Custom ? url : null, resets: resets == "daily" ? null : resets);
            Gateway.StoreKey(key, profile, Env);
            config.Profiles.Add(profile);
            config.Save(Env.Paths);
        });
        if (outcome.Worked) _ = CheckLogins();
        return outcome;
    }

    /// <summary>Off the list only: the folder, its login and any stored key stay.</summary>
    internal Task<Outcome> RemoveProfile(string name) => Update(c => c.Profiles.RemoveAll(p => p.Name == name));

    /// <summary>The default for its kind (Claude 1, API keys 10), without its own number.</summary>
    internal int DefaultPriority(Profile p) => Priority(p with { Priority = null });
    internal int Priority(Profile p) => new Policy(Config, new(StringComparer.Ordinal), 0).Priority(p);

    /// <summary>Asks Claude Code which profiles are logged in.</summary>
    internal Task<Outcome> CheckLogins()
    {
        if (CheckingLogins) return Outcome.Done;
        CheckingLogins = true;
        Tell();
        var profiles = Config.Profiles.ToList();
        return Long(() =>
        {
            // All at the same time: one answer takes most of a second on Windows.
            var answers = profiles.AsParallel().WithDegreeOfParallelism(Math.Clamp(profiles.Count, 1, 16)).Select(p =>
            {
                bool? answer = null;
                var why = Try(() => answer = Engine.IsLoggedIn(p, Env));
                return (p.Name, Answer: answer, Why: why);
            }).ToList();
            return Tuple.Create(answers, profiles.Exists(p => !p.IsGateway) && !Engine.ClaudeFound(Env) ? "claude not found on PATH" : answers.Find(a => a.Why is not null).Why);
        }, (r, problem) =>
        {
            CheckingLogins = false;
            if (r is null) return problem;
            var known = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var (name, answer, _) in r.Item1)
                if (answer is bool yes) known[name] = yes;
            LoggedIn = known;
            return r.Item2;
        });
    }

    internal string LoginCommand(Profile p) => Profiles.LoginCommand(p, Env.Tilde);
    internal Task<Outcome> OpenLogin(Profile p) => Open(() => Outside.OpenLogin(p, Env));
    internal Task<Outcome> Copy(string text) => Do(() => Outside.Copy(text));
    internal Task<Outcome> OpenLink(string url) => Open(() => Outside.OpenLink(url));

    // MARK: For the screens

    internal Severity SeverityOf(string profile)
    {
        if (Config.Profile(profile)?.IsPaused(Snapshot.Now) == true) return Severity.Paused;
        if (Snapshot.Percent(profile) is not double p) return Severity.Unknown;
        return p >= Config.Hard(profile) ? Severity.Full : p >= Config.Suggest(profile) ? Severity.Near : Severity.Ok;
    }

    internal string Clock(double epoch) => ProfileLimits.Clock(epoch, Snapshot.Now);
}
