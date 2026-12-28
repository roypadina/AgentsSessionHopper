using System.Globalization;
using SessionHopper.Platform;

namespace SessionHopper;

public sealed record LaunchOptions
{
    /// <summary><c>-P</c>: these profiles first, the rest stay as fallbacks.</summary>
    public List<string> Prefer { get; set; } = [];
    /// <summary><c>--only</c>: nothing outside <see cref="Prefer"/>.</summary>
    public bool Only { get; set; }
    /// <summary><c>--resume &lt;id&gt;</c> (adopt) or <c>--session-id &lt;id&gt;</c> (new, <see cref="SessionIsNew"/>).</summary>
    public string? SessionID { get; set; }
    public bool SessionIsNew { get; set; }
    /// <summary><c>-c</c>: the newest resumable session in this directory.</summary>
    public bool ContinueLast { get; set; }
    /// <summary>
    /// <c>--hold &lt;profile&gt;</c>: start there whatever its usage or pause and hold the session on it (no park, no automatic move), so past the
    /// plan limit Claude Code may bill extra usage.
    /// </summary>
    public string? Hold { get; set; }
    /// <summary>Everything else goes to <c>claude</c> untouched.</summary>
    public List<string> ClaudeArgs { get; set; } = [];
}

/// <summary>
/// Runs the unmodified <c>claude</c> for one conversation and moves it to another profile when asked. The child has the terminal; Ctrl-C belongs
/// to it. A move: end the child at a turn end, then <c>claude --resume &lt;id&gt;</c> under the next profile's config dir. Moving needs every
/// profile to share one <c>projects/</c> directory (<c>profiles add</c> links it; <c>doctor</c> checks it).
/// </summary>
public sealed class Supervisor
{
    internal abstract record Outcome
    {
        private Outcome() { }

        internal sealed record Exited(int Code) : Outcome;
        internal sealed record Handoff(PendingMove Move) : Outcome;
    }

    /// <summary>As a shell reports a program that Ctrl-C or SIGTERM ended.</summary>
    private const int InterruptedExit = 128 + 2, TerminatedExit = 128 + 15;

    private readonly HopperEnvironment env;
    private readonly LaunchOptions opts;
    private readonly Action<string> say;
    private readonly ManualResetEventSlim ending = new();
    private ITerminalSignals? signals;

    /// <summary>
    /// The profile the user explicitly moved this session to: no threshold suggestion or auto-move away from it for 10 minutes (a limit or login
    /// stop or a pause still acts), so a deliberate choice is not undone a second later.
    /// </summary>
    private string? userTarget;
    private double userTargetAt;

    /// <summary>The user's own move is kept from engine moves (suggest, auto, go back up, hard) for this long, unless a limit/login stop or a pause there ends it.</summary>
    private bool UserProtected(Profile profile, Policy policy) => userTarget == profile.Name && !policy.Paused(profile.Name)
        && Within(userTargetAt, Knob("SESSIONHOPPER_USER_TARGET_GRACE", 600));

    /// <summary>
    /// <paramref name="at"/> is less than <paramref name="seconds"/> ago. A time that is still to come (the clock was set back) is an old one: nothing may
    /// wait for as long as the clock went back.
    /// </summary>
    private static bool Within(double at, double seconds) => FileIO.Now() - at is > -1 and var age && age < seconds;

    /// <summary>Profiles that refused this session with a limit or login stop the usage sample may not show, until when.</summary>
    private readonly Dictionary<string, double> blocked = new(StringComparer.Ordinal);

    /// <summary>
    /// <paramref name="order"/> without the profiles blocked for this session and those that cannot see its conversation; <paramref name="current"/> is
    /// never dropped.
    /// </summary>
    private List<Profile> Open(IReadOnlyList<Profile> order, string? current, HopperConfig config, string? on = null) =>
        Open([.. order.Where(p => p.Name == current || Apart(p) is null)], current, blocked, FileIO.Now(), config.GatewayUse, Order(config), on);

    /// <summary>Where the conversation is saved: with the profile it ran on last, before the first start with the first profile.</summary>
    private string projects = "";
    /// <summary>The conversation the session was last seen on.</summary>
    private string? conversation;
    /// <summary>Holds that conversation when it is not the one the session is named after.</summary>
    private Owner? second;

    /// <summary>Why the conversation cannot go on under <paramref name="target"/>. Together with the sign-in this decides where the session may start.</summary>
    private string? Apart(Profile target) => conversation is null || projects.Length == 0 ? null : Control.NotShared(projects, target, env.Home, conversation);

    private string? Obstacle(Profile target, out bool signedOut)
    {
        signedOut = false;
        if (Apart(target) is { } why) return why;
        signedOut = Claude.IsLoggedIn(target, env) == false;
        return signedOut ? Claude.NotLoggedIn(target, env) : null;
    }

    /// <summary>
    /// With <c>gateway manual</c>, API-key profiles go too while the launch's own order (before any blocked or logged-out profile is dropped)
    /// holds a Claude profile (<see cref="Policy.ManualFiltered"/>).
    /// </summary>
    /// <param name="on">The profile the session ran on, which the user chose, so it stays even when it is a gateway.</param>
    internal static List<Profile> Open(IReadOnlyList<Profile> order, string? current, IReadOnlyDictionary<string, double> blocked,
        double now, string gatewayUse, IReadOnlyList<Profile> launchOrder, string? on = null)
    {
        List<Profile> free = [.. order.Where(p => p.Name == current || blocked.GetValueOrDefault(p.Name) <= now)];
        return Policy.ManualFiltered(free, launchOrder, gatewayUse, keep: current ?? on);
    }

    /// <summary>This launch's own order; every profile when a name in it is unknown.</summary>
    private List<Profile> Order(HopperConfig config)
    {
        try { return config.Order(opts.Prefer, opts.Only); }
        catch (HopperException) { return config.Profiles; }
    }

    /// <summary>The profile this launch already logged as running on extra usage.</summary>
    private string? extraNoted;
    /// <summary>Status-line samples are re-read this often.</summary>
    private readonly double evalInterval;

    /// <summary>The profile <see cref="Clear"/> chose for the move that is on its way: its sign-in need not be asked for again.</summary>
    private Profile? cleared;
    /// <summary>Profiles a move could not go to, with the words for the user. Said once the terminal is ours again: a running child owns it.</summary>
    private readonly Dictionary<string, (string Why, bool SignedOut)> passedOver = new(StringComparer.Ordinal);

    public Supervisor(HopperEnvironment env, LaunchOptions options, Action<string> say)
    {
        this.env = env;
        opts = options;
        // Writing to a window that is being closed fails.
        this.say = text =>
        {
            try { say(string.Join('\n', text.Split('\n').Select(Transcripts.Printable))); }
            catch (IOException) { }
        };
        evalInterval = Math.Max(env.PollInterval * 4, 0.5);
    }

    /// <summary>Read anew at every look. One that cannot be read must not end or stop the session.</summary>
    private HopperConfig Config => HopperConfig.Known(env.Paths) ?? new();

    private static string Cwd => Directory.GetCurrentDirectory();

    private static bool EnterFolder(string dir)
    {
        try { Directory.SetCurrentDirectory(dir); return true; }
        catch (Exception e) when (FileIO.IsFileError(e)) { return false; }
    }

    private static bool IsSessionID(string id) => id.Length == 36 && Guid.TryParseExact(id, "D", out _);

    public int Run()
    {
        var config = HopperConfig.Load(env.Paths);
        if (config.Profiles.Count == 0)
        {
            say("no profiles yet. Run: sessionhopper profiles import   (or: sessionhopper profiles add <name>)");
            return 1;
        }
        // Profiles that share the base's plugins get its on/off list before claude reads it.
        PluginShare.Sync(config).ForEach(say);
        projects = Profiles.ProjectsDir(config, env.Home);
        var cwd = Cwd;

        var sessionID = opts.SessionID ?? Guid.NewGuid().ToString();
        var firstRun = opts.SessionID is null || opts.SessionIsNew;
        if (opts.ContinueLast && opts.SessionID is null)
        {
            var live = Transcripts.LiveIDs(config, env.Paths);
            if (Transcripts.List(cwd, projects, live, limit: 1).FirstOrDefault() is not { } newest)
            {
                say($"no resumable session recorded in {env.Tilde(cwd)}");
                return 1;
            }
            sessionID = newest.Id;
            firstRun = false;
        }
        // `--resume "<name>"`: the name `/resume` shows, as Claude Code itself accepts.
        if (!IsSessionID(sessionID) && !firstRun && Transcripts.Resolve(sessionID, cwd, projects, Transcripts.LiveIDs(config, env.Paths)) is { } id)
            sessionID = id;
        if (!IsSessionID(sessionID))
        {
            say($"'{sessionID}' is not a session id. List them with: sessionhopper sessions");
            return 1;
        }
        // First the lock, then the look: of two that start at the same moment one gets it. A plain `claude` has none, only its entry in the list.
        using var owner = Owner.Of(sessionID, env.Paths);
        if (owner is null || (!firstRun && Transcripts.LiveIDs(config, env.Paths).Contains(sessionID)))
        {
            say(Owner.Taken(sessionID, env));
            return 1;
        }
        if (!firstRun)
        {
            projects = config.Profiles.Select(p => Profiles.Projects(p, env.Home)).FirstOrDefault(p => Transcripts.Find(sessionID, p) is not null) ?? projects;
            // A session belongs to the directory it was recorded in; relative paths in it point there.
            // Already in its launch folder (the transcript's folder is named after it): stay, whatever the shell `cd`-ed to later.
            if (Transcripts.ResumeFolder(sessionID, projects, cwd) is { } dir)
            {
                say($"that session belongs to {env.Tilde(dir)}, continuing there");
                EnterFolder(dir);
            }
        }

        conversation = sessionID;
        var files = env.Paths.Session(sessionID);
        // Ctrl-C belongs to Claude Code. A closed window or a signal reaches the child too; we collect it, clean up and leave.
        using var taken = Os.Processes.TakeSignals(ending.Set);
        signals = taken;
        // Before `taken` is let go: after that Windows ends us at any moment when the window was closed.
        try { return Run(sessionID, firstRun, config, files); }
        catch (Exception e) when (FileIO.IsFileError(e))
        {
            say(e.Message);
            var resumeID = Conversation(files);
            if (FileIO.Try(() => Transcripts.Find(resumeID, projects)) is not null) SayHowToContinue(resumeID);
            return 1;
        }
        finally
        {
            Array.ForEach(files.All, FileIO.Remove);
            second?.Dispose();
            owner.Dispose();
        }
    }

    private int Run(string sessionID, bool firstRun, HopperConfig config, SessionFiles files)
    {
        var (claudeArgs, callerSettings) = LaunchPlan.ExtractSettings(opts.ClaudeArgs);
        FileIO.Remove(files.Hold);
        FileIO.Remove(files.Current);
        // A dead supervisor's leftovers (C-05); later launches keep what was queued while a move was in flight.
        FileIO.Remove(files.Pending);
        FileIO.Remove(files.Ctl);
        FileIO.Remove(files.Guard);   // a dead supervisor's state must not arm a session that is only being reopened
        if (opts.Hold is { } hold)
        {
            if (config.Profile(hold) is null)
            {
                say($"no profile named {hold} (sessionhopper profiles)");
                return 1;
            }
            FileIO.Try(() => FileIO.Write(hold, files.Hold));
            say($"held on {hold}: no park, no automatic move. Past 100% Claude Code bills extra usage if the account allows it (sessionhopper hold off to undo)");
        }

        // Idle guard: interactive sessions only. The waiter needs a Claude Code that knows `asyncRewake`; without it the guard relaunches.
        // A terminal on stdin, and no print or stream mode: a script or SDK run would get check turns nobody reads.
        // `SESSIONHOPPER_ASSUME_TTY` (0|1) is a test knob: the test harness runs with stdin on /dev/null.
        var tty = env.Vars.TryGetValue("SESSIONHOPPER_ASSUME_TTY", out var assumed) ? assumed == "1" : Os.Processes.Terminal.InputIsTerminal;
        var interactive = tty && !claudeArgs.Exists(a => a is "-p" or "--print" or "--input-format" || a.StartsWith("--input-format=", StringComparison.Ordinal));
        bool? waiterOK = null;
        PendingMove? request = null;
        Profile? current = null;
        Profile? previous = null;   // where the session ran before the current launch
        var launches = 0;
        // Profiles whose login failed the pre-check of this move; probed again on the next move.
        var loggedOut = new HashSet<string>(StringComparer.Ordinal);
        // Profiles that keep their conversations in a folder of their own: said once.
        var toldApart = new HashSet<string>(StringComparer.Ordinal);

        // What the end of a watched launch means: the exit code to return, or null to go round again (a move or a fallback).
        int? Finish(Outcome outcome, Profile profile, string resumeID)
        {
            signals!.Child = null;
            if (outcome is Outcome.Handoff handoff)
            {
                request = handoff.Move;
                return null;
            }
            var code = ((Outcome.Exited)outcome).Code;
            // A relaunch that failed before Claude Code came up (no SessionStart): move on once, not the end of the session (PD-4).
            // Exit 1-127 only (128+n = killed by a signal, 0 = the user quit); never for the fallback itself.
            if (!ending.IsSet && launches > 1 && code is >= 1 and <= 127 && !FileIO.Exists(files.Started)
                && request?.Trigger != "fallback" && previous is { } back && (back.Name != profile.Name || request?.Trigger == "guard"))
            {
                // The guard's same-profile relaunch gets one plain retry on the same profile; the profile did nothing wrong.
                var sameProfile = request?.Trigger == "guard";
                say($"{profile.Name}: Claude Code exited at once (exit {code}); " + (sameProfile ? "trying once more" : "trying another account"));
                EventLog.Append(new HopperEvent("relaunch_failed", resumeID, Cwd, from: back.Name, to: profile.Name, trigger: request?.Trigger,
                    source: "engine", detail: $"exit {code}"), env.Paths);
                if (!sameProfile) blocked[profile.Name] = FileIO.Now() + Knob("SESSIONHOPPER_LIMIT_COOLDOWN", 3600);   // no engine pick of it meanwhile
                request = new PendingMove(sameProfile ? profile.Name : PendingMove.Anywhere, "fallback", "engine");
                return null;
            }
            if (!ending.IsSet)
            {
                var last = Conversation(files);
                var finished = Transcripts.TurnFinished(Transcripts.Find(last, projects));
                PrintSummary(last, (finished ? "ended, last turn finished" : "ended mid-turn, the last reply was cut off")
                    + (code == 0 ? "" : $" (exit {code})") + $" · on {profile.Name}"
                    + (launches > 1 ? $" · moved {launches - 1}× this run" : ""));
            }
            return code;
        }

        // A profile the user named (`--hold`, `-P`, `--only`) that is not logged in ends the launch here, saying why, instead
        // of a Claude Code that waits on its login screen. With several named, the logged-in ones still go first.
        var dead = Claude.AllNamedLoggedOut(opts.Hold is { } named ? [named] : opts.Prefer, config, env);
        if (dead.Count > 0)
        {
            dead.ForEach(p => say(Claude.NotLoggedIn(p, env)));
            return 1;
        }

        while (true)
        {
            if (ending.IsSet) return TerminatedExit;
            foreach (var (name, why) in passedOver)
            {
                if (why.SignedOut || toldApart.Add(name)) say(why.Why + ", skipping it");
                if (why.SignedOut) loggedOut.Add(name);
            }
            passedOver.Clear();
            var chosen = cleared;
            cleared = null;
            config = HopperConfig.Known(env.Paths, why => say($"{why} This session goes on with the settings it had.")) ?? config;
            // New token first: from here on a late hook of the launch before is ignored, so the conversation read next stays the one.
            var token = Conversations.Begin(files, env.Paths);
            var resumeID = Conversation(files);
            if (!Follow(files))
            {
                say(Owner.Taken(resumeID, env));
                SayHowToContinue(resumeID);
                return 1;
            }
            List<Profile> order = [.. Order(config).Where(p => !loggedOut.Contains(p.Name))];
            foreach (var p in order.ToList())
            {
                if (Apart(p) is not { } why) continue;
                order.Remove(p);
                if (toldApart.Add(p.Name)) say(why + ", skipping it");
            }
            // Done just now for a move that was looked at before the session was ended.
            if (chosen is null) Claude.RecheckSignedOut(order, env);
            var policy = Policy.Load(config, env.Paths, FileIO.Now());

            if (request?.To == PendingMove.Park)
            {
                if (Park(resumeID, current, ref request, policy, order, files) is { } code) return code;
                continue;
            }
            Profile? target = null;
            if (request is { } asked && asked.To != PendingMove.Anywhere) target = config.Profile(asked.To);
            // Held by --hold: that profile, ignoring its usage and pause.
            if (target is null && opts.Hold is { } h && Held(files) && !loggedOut.Contains(h) && !toldApart.Contains(h))
            {
                target = config.Profile(h);
                if (current?.Name == h) say($"held on {h}, staying (sessionhopper hold off lets it move)");
            }
            // Paid usage the user accepts is an extra-usage slot in `Pick` (`Policy.AllowsExtra`), so nothing falls back here.
            target ??= chosen ?? policy.Pick(Open(order, null, config), excluding: current?.Name);
            if (target is not { } profile)
            {
                if (Park(resumeID, current, ref request, policy, order, files) is { } code) return code;
                continue;
            }
            if (request is { } r && r.To != PendingMove.Anywhere && current?.Name != profile.Name && policy.HoldNote(profile.Name) is { } note)
                say($"warning: {profile.Name} is held ({note}); going there anyway because you asked for it");
            // A start or a move lands only where Claude Code's own `claude auth status` says the login works (as `doctor` checks):
            // a profile with no login has no usage sample either, and "usage unknown" must not read as room.
            if ((profile.IsGateway || current?.Name != profile.Name) && chosen?.Name != profile.Name && Obstacle(profile, out var signedOut) is { } obstacle)
            {
                if (signedOut || toldApart.Add(profile.Name)) say(obstacle + ", skipping it");
                if (signedOut) loggedOut.Add(profile.Name);
                request = new PendingMove(PendingMove.Anywhere, request?.Trigger ?? "auto", request?.Source ?? "engine");
                continue;
            }

            var pct = policy.Percent(profile.Name) is { } used ? Rounded(used) + "%" : "usage unknown";
            if (current is { } from && from.Name != profile.Name)
            {
                say($"moving to {profile.Name} ({pct}), resuming the same conversation");
                LogAlerting(new HopperEvent("switch", resumeID, Cwd, from: from.Name, to: profile.Name, trigger: request?.Trigger, source: request?.Source,
                    detail: loggedOut.Count == 0 ? null : $"skipped {string.Join(", ", loggedOut.Order(StringComparer.Ordinal))}: not logged in",
                    profiles: EventLog.Samples(config, env.Paths, FileIO.Now())));
            }
            else if (current is null)
            {
                var skipped = request is null ? policy.Skipped(order, profile) : [];
                say($"starting on {profile.Name} ({pct}{(policy.OnExtra(profile) ? ", extra usage" : "")})" + (skipped.Count == 0 ? "" : ", skipped " + string.Join(", ", skipped)));
            }

            // Moved or parked before its first prompt: Claude Code saved no conversation to resume, so start it
            // again under the same id (`--resume` would fail with "No conversation found").
            if (launches > 0 && Transcripts.Find(resumeID, projects) is null) firstRun = true;
            // Every resume runs in the launch folder, never where this process drifted (an older version's resume).
            if (!firstRun && Transcripts.ResumeFolder(resumeID, projects, Cwd, matchOnly: true) is { } dir)
            {
                say($"back to the session's launch folder {env.Tilde(dir)}");
                EnterFolder(dir);
            }
            string? prompt = null;
            var guarded = interactive && config.IdleGuard;
            var claude = Claude.Locate(env) ?? env.ClaudeBin;
            if (guarded && waiterOK is null)
            {
                // Once per run. The probe variable keeps a test double from counting this as a launch.
                var version = Shell.Run(claude, ["--version"], timeout: 5,
                    env: new Dictionary<string, string>(env.Vars, HopperEnvironment.VariableComparer) { ["SESSIONHOPPER_PROBE"] = "version" }).Stdout;
                // An unreadable version stays null: tried again at the next launch, and this one gets no waiter (checks by relaunch).
                waiterOK = Doctor.AtLeast(version.Trim(), IdleGuard.MinClaude);
                if (waiterOK != true)
                    say("idle guard: " + (waiterOK == false ? $"Claude Code is older than {IdleGuard.MinClaude}" : "could not read the Claude Code version")
                        + ", so it checks by restarting the session instead of a background hook");
            }
            var userStatusLine = StatusLineBridge.EffectiveUserStatusLine(Cwd, profile, env.Paths);
            var settings = LaunchPlan.SettingsJSON(env.SelfPath, userStatusLine, callerSettings, guardWaiter: guarded && waiterOK == true);
            List<string> args = [firstRun ? "--session-id" : "--resume", resumeID, "--settings", settings,
                .. launches == 0 ? claudeArgs : LaunchPlan.RelaunchArgs(claudeArgs)];
            if (!firstRun)
            {
                // The old one has ended. A note that stays busy counts as none; it must not end the session.
                string? Note(string path) => FileIO.Try(() => FileIO.ReadString(path));
                var cutOff = Note(files.Killed);
                // The last turn died on an API error (a limit stop) and the user moved on: pick the work back up.
                var died = FileIO.Exists(files.Interrupted) || request?.Trigger is "limit_stop" or "login_stop";
                // The transcript shows a turn that never got its reply, even if the hooks' turn state missed it.
                var last = Transcripts.LastTurn(Transcripts.Find(resumeID, projects));
                var unfinished = !last.Finished;
                // The agent was told to wind down for this move (not a park), and the user did not stop that turn himself.
                var woundDown = Note(files.Warned) == "agent" && !last.Interrupted;
                var crons = Lines(Note(files.Crons));
                // Any move or park: a self-paced /loop and wakeups die with the old process (Claude Code restores the rest).
                var schedulesOnly = crons.Length > 0;
                if (launches > 0 && (cutOff is not null || died || unfinished || woundDown || schedulesOnly))
                {
                    var quiet = cutOff is null && !died && !unfinished;
                    prompt = LaunchPlan.ContinuePrompt(Lines(cutOff)[(cutOff is { Length: > 0 } ? 1 : 0)..], limitStop: died, crons,
                        loginFailed: request?.Trigger == "login_stop", from: current?.Name ?? "", to: profile.Name, template: config.ContinuePrompt,
                        jobsStale: cutOff?.StartsWith("interrupted stale", StringComparison.Ordinal) == true,
                        windDown: woundDown && quiet, schedulesOnly: schedulesOnly && quiet && !woundDown);
                }
                // The previous relaunch owed a prompt and no turn took it: it is still owed.
                if (launches > 0 && Note(files.Owed) is { Length: > 0 } owed) prompt = owed;
            }
            // The guard's own relaunch asks the question the wake would have asked, unless another prompt is due.
            if (request?.Trigger == "guard" && prompt is null)
                prompt = IdleGuard.Text(Math.Max(1, GuardStore.Read(files).Nudges), GuardThreshold(config) / 60);
            if (prompt is not null) args.Add(prompt);
            // Pending/ctl were taken when the move fired: any here was queued while it was in flight, the next launch runs it.
            foreach (var file in files.TurnFiles) if (file != files.Pending && file != files.Ctl) FileIO.Remove(file);
            if (prompt is not null) FileIO.Try(() => FileIO.Write(prompt, files.Owed)); else FileIO.Remove(files.Owed);
            // A command line ends at 32,767 characters there. A file that cannot be written: most settings are short enough.
            if (OperatingSystem.IsWindows() && FileIO.Try(() => FileIO.Write(settings, files.Settings))) args[3] = files.Settings;

            var childEnv = LaunchPlan.ChildEnvironment(env.Vars, profile, sessionID, env, FileIO.Str(userStatusLine, "command"));
            childEnv["SESSIONHOPPER_LAUNCH"] = token;
            if (guarded) childEnv[IdleGuard.ScopeVar] = "1";
            if (ending.IsSet) return TerminatedExit;   // it came while no child ran (a move's pre-check)
            ITerminalChild child;
            try { child = Os.Processes.StartInTerminal(claude, args, childEnv, supervised: true); }
            catch (HopperException e)
            {
                if (ending.IsSet) return TerminatedExit;
                say(e.Message);
                if (Transcripts.Find(resumeID, projects) is not null) SayHowToContinue(resumeID);
                return 127;
            }
            signals!.Child = child;
            loggedOut = new(StringComparer.Ordinal);
            // A guard relaunch or a second start is not a move: the user's own earlier choice stays protected.
            if (request?.Trigger is not ("guard" or "restart"))
            {
                userTarget = request is { Trigger: "now" or "confirm" } && request.To == profile.Name ? profile.Name : null;
                userTargetAt = FileIO.Now();
            }
            if (userTarget is { } t) blocked.Remove(t);
            firstRun = false;
            launches++;
            if (request?.Trigger != "restart") previous = current;   // a second start that fails still falls back to where the move came from
            current = profile;
            projects = Profiles.Projects(profile, env.Home);
            extraNoted = null;
            WriteRecord(files, resumeID, child.Pid, profile.Name);
            if (Finish(Watch(child, profile, order, files, resumeID, projects, relaunch: launches > 1, guarded, canRestart: request?.Trigger != "restart"),
                    profile, resumeID) is { } exit) return exit;
        }
    }

    private void WriteRecord(SessionFiles files, string resumeID, int child, string profile)
    {
        var me = Environment.ProcessId;
        FileIO.Try(() => FileIO.Encode(new SessionRecord(files.Id, resumeID, me, child, profile, Cwd, FileIO.IsoNow(), Os.Processes.StartTime(me)), files.Record));
    }

    /// <summary>
    /// The session went on with another conversation (<c>/clear</c>, <c>/resume</c>, a fork): it is ours from now on, and the record names it. False:
    /// another process has that one. That was the user's doing inside Claude Code; we never start it a second time.
    /// </summary>
    private bool Follow(SessionFiles files)
    {
        var id = Conversation(files);
        if (id != conversation)
        {
            second?.Dispose();
            second = null;
            conversation = id;
            if (FileIO.Try(() => FileIO.Decode<SessionRecord>(files.Record)) is { } record)
                FileIO.Try(() => FileIO.Encode(record with { Resume = id }, files.Record));
        }
        return id == files.Id || (second ??= Owner.Of(id, env.Paths)) is not null;
    }

    private static string[] Lines(string? text) => (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries);

    // MARK: - Watching one launch

    /// <summary>What one pass of the watch loop decided: leave it, look again at once, or sleep a poll interval first.</summary>
    private abstract record Tick
    {
        private Tick() { }

        public sealed record Out(Outcome Outcome) : Tick;
        public sealed record Again : Tick;
        public sealed record Sleep : Tick;
    }

    // Not private: the memory soak test runs this loop itself.
    internal Outcome Watch(ITerminalChild child, Profile profile, IReadOnlyList<Profile> order, SessionFiles files, string sessionID,
        string projects, bool relaunch, bool guarded, bool canRestart = false)
    {
        var launchedAt = FileIO.Now();
        var guardRun = new GuardRun();
        var reported = new HashSet<string>(StringComparer.Ordinal);
        double startDog = Knob("SESSIONHOPPER_START_WATCHDOG", 45), turnDog = Knob("SESSIONHOPPER_TURN_WATCHDOG", 90);
        var lastEval = 0.0;
        var limitHit = false;
        double? jobsSince = null;   // first tick the pending move was held by jobs alone
        double jobWait = Knob("SESSIONHOPPER_JOB_WAIT", 600), settle = Knob("SESSIONHOPPER_STOP_SETTLE", 3);
        var busyStale = Knob("SESSIONHOPPER_BUSY_STALE", 20);
        string? shown = null, transcript = null;
        double? staleChecked = null;

        // `/clear` and a fork start a new conversation in the same process.
        string? Transcript()
        {
            var id = Conversation(files);
            if (id != shown) (shown, transcript) = (id, null);
            return transcript ??= Transcripts.Find(id, projects);
        }

        // The turn is over, and nothing is about to start one.
        bool TurnOver(PendingMove move)
        {
            if (FileIO.Exists(files.Busy)) return false;
            // A wake the waiter just took is a turn about to start (its UserPromptSubmit follows in a few seconds): not a moment to move.
            if (FileIO.Modified(files.Woke) is { } woke && Within(woke, Knob("SESSIONHOPPER_GUARD_TAKE_WAIT", 30))) return false;
            // A limit or login stop is handled first (below). Not with a park queued: that one waits for the reset by itself.
            if (move.To != PendingMove.Park && (FileIO.Exists(files.Limited) || FileIO.Exists(files.LoginFailed))) return false;
            // A turn that died on an API error (StopFailure) is over even if the transcript has no reply.
            if (FileIO.Exists(files.Interrupted)) return true;
            // The user's own Stop hooks may still run after ours and send Claude Code on. One that never answers holds the move as long as a job can.
            if (Transcripts.StopHooksSince(Transcript()) is { } hooks && hooks.At >= launchedAt
                && Within(hooks.At, hooks.Sure ? jobWait : Math.Min(settle, 1))) return false;
            // The transcript agrees: the busy flag alone once let a move cut a reply off.
            return Transcripts.TurnFinished(Transcript());
        }

        bool Due(PendingMove move)
        {
            if (!TurnOver(move)) return false;
            var jobs = FileIO.HasContent(files.Jobs);
            // An empty list just written by SubagentStop: the main agent's turn on the result may be about to start.
            var settling = !jobs && FileIO.Modified(files.Jobs) is { } listed && Within(listed, settle);
            jobsSince = jobs ? jobsSince ?? Os.Processes.Uptime() : null;
            // A limit or login stop can never end its turn normally again, so it does not wait for jobs; others wait at most jobWait.
            var waitedEnough = move.Trigger is "limit_stop" or "login_stop" || (jobsSince is { } first && Os.Processes.Uptime() - first >= jobWait);
            // (A kept move waits for the new launch's SessionStart: ending it before it ran loses it.)
            return !settling && (!jobs || waitedEnough) && (!relaunch || FileIO.Exists(files.Started) || FileIO.Now() - launchedAt >= startDog);
        }

        // The way out for every move and restart. The user may have left while the old one was being ended: then nothing starts again.
        Tick HandOff(PendingMove move)
        {
            End(child, files, FileIO.Try(() => Transcript()));
            return new Tick.Out(FileIO.Try(() => FileIO.Exists(files.Leaving)) ? new Outcome.Exited(0) : new Outcome.Handoff(move));
        }

        Tick Look()
        {
            if (child.Reap(block: false) is { } code) return new Tick.Out(new Outcome.Exited(code));
            // The window closes, or the user has left: it only has to end.
            if (ending.IsSet || FileIO.Exists(files.Leaving)) return new Tick.Sleep();
            Follow(files);
            // Reported; one that never started is also started a second time, once. Nothing is printed while the child owns the terminal.
            if (relaunch)
            {
                var age = FileIO.Now() - launchedAt;
                var why = !FileIO.Exists(files.Started) && age >= startDog ? "no_session_start"
                    : FileIO.Exists(files.Owed) && age >= turnDog ? "no_turn" : null;
                if (why is not null && reported.Add(why))
                {
                    FileIO.Try(() => FileIO.Write(FormattableString.Invariant($"{Math.Floor(FileIO.Now()):0} {why}"), files.Stalled));
                    EventLog.Append(new HopperEvent("stalled", sessionID, Cwd, from: profile.Name, to: profile.Name, trigger: why, source: "engine", detail: why), env.Paths);
                    // It waits on a start-up screen for a key nobody presses. Claude Code shows its one-time notices (like the
                    // "Claude in Chrome" one) once per profile, so a second start gets past them. Not when a turn was written
                    // since the launch: then it works and only the hooks are silent.
                    if (why == "no_session_start" && canRestart && !FileIO.Exists(files.Pending) && !FileIO.Exists(files.Ctl)
                        && (Transcripts.LastTurn(Transcript()).At ?? 0) < launchedAt && Claude.Locate(env) is not null)
                    {
                        var again = HandOff(new PendingMove(profile.Name, "restart", "engine"));
                        say(FormattableString.Invariant($"Claude Code did not start within {(int)startDog} s, starting it once more"));
                        return again;
                    }
                }
                else if (why is null && FileIO.Exists(files.Stalled)) FileIO.Remove(files.Stalled);   // came up after all
            }
            // Esc fires no Stop, so busy can outlive its turn: a deciding record newer than the flag means that turn is over.
            if (FileIO.Modified(files.Busy) is { } busy && Transcript() is { } url && FileIO.Modified(url) is { } written
                && written != staleChecked && written > busy && FileIO.Now() - written >= busyStale)
            {
                staleChecked = written;
                var last = Transcripts.LastTurn(url);
                if (last.Finished && last.At > busy && FileIO.Modified(files.Busy) == busy) FileIO.Remove(files.Busy);
            }
            if (Asked(files.Ctl, files) is { } now)
            {
                if (now.To == profile.Name) Take(files.Ctl, files, now);
                else
                {
                    var queued = FileIO.Decode<PendingMove>(files.Pending);
                    var why = "recheck";
                    var move = StillWanted(now, profile, order, files) ? Clear(now, profile, files, out why) : null;
                    if (move is not null && (Gone(child, files) || !StillWanted(now, profile, order, files))) return new Tick.Again();
                    // Taken only now: a file that is busy while we look must not swallow the request.
                    if (Take(files.Ctl, files, now) is null) return new Tick.Again();
                    if (move is not null)
                    {
                        if (queued is not null) Take(files.Pending, files, queued);
                        return HandOff(move);
                    }
                    LogQueue("cancelled", now, profile.Name, sessionID, why);
                }
            }
            if (Asked(files.Pending, files) is { } p)
            {
                if (p.To == profile.Name)
                {
                    if (TurnOver(p) && Take(files.Pending, files, p) is not null)
                    {
                        FileIO.Remove(files.Warned);
                        LogQueue("cancelled", p, profile.Name, sessionID, "stale");
                    }
                }
                else if (Due(p))
                {
                    var why = "recheck";
                    if (StillWanted(p, profile, order, files) && Clear(p, profile, files, out why) is { } move)
                    {
                        // Asking for the sign-in took a while: a turn that started meanwhile is not cut, the move goes on waiting.
                        if (Gone(child, files) || !Due(p) || !StillWanted(p, profile, order, files)) return new Tick.Again();
                        // Taken: a switch or cancel from here on is for the next launch. One that landed since the read counts instead of this one.
                        if (Take(files.Pending, files, p) is null) return new Tick.Again();
                        return HandOff(move);
                    }
                    if (Take(files.Pending, files, p) is not null)
                    {
                        FileIO.Remove(files.Warned);
                        LogQueue("cancelled", p, profile.Name, sessionID, why);
                    }
                    return new Tick.Again();
                }
            }
            else jobsSince = null;
            if (FileIO.Exists(files.Limited) || FileIO.Exists(files.LoginFailed))
            {
                limitHit = true;
                OnLimit(profile, order, files, sessionID);
                return new Tick.Again();
            }
            if (Math.Abs(FileIO.Now() - lastEval) >= evalInterval)
            {
                lastEval = FileIO.Now();
                Evaluate(profile, order, files, sessionID, limitHit);
                CheckMemory(profile, sessionID);
                if (GuardTick(guardRun, child, profile, files, sessionID, projects, limitHit, guarded) is { } check) return HandOff(check);
            }
            return new Tick.Sleep();
        }

        while (true)
        {
            Tick tick;
            // A file that stays busy is looked at again on the next pass. Whatever happens here, the session itself goes on.
            try { tick = Look(); }
            catch (Exception e) when (FileIO.IsFileError(e)) { tick = new Tick.Sleep(); }
            if (tick is Tick.Out(var outcome))
            {
                // Chosen for a move that was given up again: it must not decide where a later start goes.
                if (outcome is not Outcome.Handoff { Move.Trigger: not ("guard" or "restart") }) cleared = null;
                return outcome;
            }
            if (tick is Tick.Sleep) Thread.Sleep(TimeSpan.FromSeconds(env.PollInterval));
        }
    }

    /// <summary>The user ended it, or the window closed, while something here took its time.</summary>
    private bool Gone(ITerminalChild child, SessionFiles files) => ending.IsSet || FileIO.Exists(files.Leaving) || child.Reap(block: false) is not null;

    /// <summary>The request in <paramref name="path"/>. A broken one is removed: it would hold back the automatic moves for good.</summary>
    internal static PendingMove? Asked(string path, SessionFiles files)
    {
        var move = FileIO.Decode<PendingMove>(path);
        if (move is null && FileIO.Exists(path)) Take(path, files, new PendingMove("", "", ""));
        return move;
    }

    /// <summary>
    /// Takes a move out of <paramref name="path"/> and returns it. Of several processes only one can, so a cancel or a new switch in this very
    /// moment is never lost. <paramref name="decided"/>: only this one; another one goes back, unless a newer one is there already.
    /// </summary>
    /// <param name="aside">Where it goes meanwhile. Two processes must not use the same place.</param>
    internal static PendingMove? Take(string path, SessionFiles files, PendingMove? decided = null, string? aside = null)
    {
        var taken = aside ?? files.Taken;
        if (!Os.Files.Take(path, taken)) return null;
        var move = FileIO.Decode<PendingMove>(taken);
        if (decided is not null && move != decided)
        {
            if (move is not null && !FileIO.Exists(path)) Os.Files.Take(taken, path);
            move = null;
        }
        FileIO.Remove(taken);
        return move;
    }

    // MARK: - Before a move

    /// <summary>
    /// Asked while the session still runs: can this move land? The move as it will be made, or null and <paramref name="why"/>, and then the
    /// session stays where it is. After a limit or login stop nothing goes on where it is: then the next one that can take it is chosen instead.
    /// </summary>
    private PendingMove? Clear(PendingMove move, Profile profile, SessionFiles files, out string why)
    {
        cleared = null;
        why = "";
        if (!Follow(files)) { why = $"session {conversation} is open in another process"; return null; }
        if (move.To == PendingMove.Park) return move;
        if (Claude.Locate(env) is null) { why = "claude not found on PATH"; return null; }
        var config = Config;
        var skipped = new Dictionary<string, string>(StringComparer.Ordinal);

        bool Takes(Profile target)
        {
            if (Obstacle(target, out var signedOut) is not { } obstacle)
            {
                passedOver.Remove(target.Name);
                cleared = target;
                return true;
            }
            skipped[target.Name] = obstacle;
            passedOver[target.Name] = (obstacle, signedOut);
            // The engine would choose it again at once. One marked as signed out it leaves alone by itself.
            if (!LoginStore.SignedOut(target.Name, env.Paths)) blocked[target.Name] = FileIO.Now() + Knob("SESSIONHOPPER_LIMIT_COOLDOWN", 3600);
            return false;
        }

        if (move.To != PendingMove.Anywhere)
        {
            if (config.Profile(move.To) is not { } target) { why = $"unknown profile '{move.To}'"; return null; }
            if (Takes(target)) return move;
            why = skipped[target.Name];
            if (move.Trigger is not ("limit_stop" or "login_stop")) return null;
            move = move with { To = PendingMove.Anywhere };
        }
        // `--hold` keeps it where it is; that is said when it starts again.
        else if (opts.Hold is not null && Held(files)) return move;

        var order = Order(config);
        Claude.RecheckSignedOut(order, env);
        while (true)
        {
            var policy = Policy.Load(config, env.Paths, FileIO.Now());
            if (policy.Pick(Open([.. order.Where(p => !skipped.ContainsKey(p.Name))], null, config), excluding: profile.Name) is not { } next)
            {
                why = string.Join("; ", skipped.Values);
                // Nobody has room, or nothing goes on here anyway: as ever, it is parked and waits for a reset.
                return skipped.Count == 0 || move.Trigger is "limit_stop" or "login_stop" ? move : null;
            }
            if (Takes(next)) return move;
        }
    }

    /// <summary>
    /// End the child at a clean point (or now). Records what was cut off for the relaunch prompt.
    /// </summary>
    private void End(ITerminalChild child, SessionFiles files, string? transcript)
    {
        try
        {
            // Esc writes no Stop: an interrupt record newer than the busy flag means no turn runs, so nothing is cut.
            var busy = FileIO.Modified(files.Busy);  // read before the clear: `stale` below needs the time from before
            if (busy is not null && Transcripts.LastTurn(transcript) is { Interrupted: true } last && last.At > busy) FileIO.Remove(files.Busy);
            if (!Idle(files))
            {
                // A list from the last turn end while a newer turn runs may be out of date (no newer Stop/SubagentStop).
                var stale = (FileIO.Modified(files.Jobs) ?? 0) < Math.Max(busy ?? 0, FileIO.Modified(files.Interrupted) ?? 0);
                FileIO.Write((stale ? "interrupted stale\n" : "interrupted\n") + FileIO.ReadString(files.Jobs), files.Killed);
            }
        }
        // The move is taken: it goes ahead without that note.
        catch (Exception e) when (FileIO.IsFileError(e)) { }
        child.Terminate();
        for (var deadline = Environment.TickCount64 + (long)(env.KillGrace * 1000); Environment.TickCount64 < deadline; Thread.Sleep(50))
            if (child.Reap(block: false) is not null) return;
        child.Kill();
        child.Reap(block: true);
    }

    // MARK: - Own memory

    private double memoryCheckedAt;
    private bool memoryNoted;

    /// <summary>
    /// Once a minute, this process's own footprint: one that keeps growing has a leak (issue #79), which nothing else would show until the
    /// computer runs out of memory. Past the limit it says so once: an event and a "High memory use" alert.
    /// </summary>
    private void CheckMemory(Profile profile, string sessionID)
    {
        if (memoryNoted || FileIO.Now() - memoryCheckedAt < Knob("SESSIONHOPPER_MEMORY_CHECK", 60)) return;
        memoryCheckedAt = FileIO.Now();
        if (Footprint.Bytes() is not { } bytes || bytes < Knob("SESSIONHOPPER_MEMORY_LIMIT_MB", Footprint.LimitMB) * 1_048_576) return;
        memoryNoted = true;
        LogAlerting(new HopperEvent("memory", sessionID, Cwd, from: profile.Name, trigger: "memory", source: "engine", detail: Footprint.Text(bytes)));
    }

    // MARK: - Idle guard (rules in Guard.cs)

    // Fields: a struct behind a property would change a copy.
    private sealed class GuardRun
    {
        internal IdleGuard.Clock Clock;
        internal double?[] Sig = [];
        internal string? Transcript;
        /// <summary>The conversation <see cref="Transcript"/> belongs to: <c>/clear</c> and a fork start a new one in the same process.</summary>
        internal string? Conv;
        internal IdleGuard.Stamp Wake;
        internal IdleGuard.Stamp Woke;
        /// <summary>The candidate prompt was last looked up at this transcript mtime; parse again only when either changes.</summary>
        internal double? ParsedAt;
        internal GuardState.Candidate? ParsedCand;
        internal Transcripts.PromptOrigin? Origin;
    }

    /// <summary>Seconds of silence before a check, without the per-session jitter. <c>SESSIONHOPPER_GUARD_IDLE</c> (seconds) is a test knob.</summary>
    private double GuardThreshold(HopperConfig config) =>
        Knob("SESSIONHOPPER_GUARD_IDLE", Math.Max(HopperConfig.MinGuardIdleMinutes, config.GuardIdleMinutes) * 60);

    private static bool WaiterAlive(SessionFiles f) => FileIO.ReadString(f.Waiter)?.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [var id, var token]
        && int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) && FileIO.IsAlive(pid) && token == FileIO.ReadString(f.Launch);

    /// <summary>One look at the idle guard per evaluation. Returns a move to the same profile when the fallback relaunch is due.</summary>
    private PendingMove? GuardTick(GuardRun g, ITerminalChild child, Profile profile, SessionFiles f, string sessionID, string projects, bool limitHit, bool guarded)
    {
        var now = FileIO.Now();
        var config = Config;
        var active = guarded && config.IdleGuard;
        // An untaken wake goes when a turn or a move is about to start, or the guard went off (a claimed one is Claude Code's now).
        if (FileIO.Exists(f.Wake) && (!active || FileIO.Exists(f.Busy) || FileIO.Exists(f.Pending) || FileIO.Exists(f.Ctl))) FileIO.Remove(f.Wake);
        if (!active) return null;
        var conv = Conversation(f);
        if (g.Transcript is null || g.Conv != conv)
        {
            g.Conv = conv;
            g.Transcript = Transcripts.Find(conv, projects);
            g.ParsedAt = null;
        }
        var written = g.Transcript is { } url ? FileIO.Modified(url) : null;
        double?[] sig = [written, .. new[] { f.Busy, f.Jobs, f.Crons, f.Guard, f.Owed, f.Pending }.Select(FileIO.Modified)];
        var up = Os.Processes.Uptime();
        var idle = g.Clock.Idle(up, now, changed: !sig.SequenceEqual(g.Sig));
        g.Sig = sig;
        var @base = GuardThreshold(config);
        var threshold = @base + IdleGuard.Jitter(sessionID, Knob("SESSIONHOPPER_GUARD_JITTER", IdleGuard.JitterMax(@base)));

        var st = GuardStore.Read(f);
        // Which prompt is a new request? Only the transcript knows: cron and /loop fires look typed to the hook.
        // No prompt id = a Claude Code too old to say, treated as a request. A record not found is not a request (dropped after a while).
        if (st.CandidatePrompt is { } c)
        {
            if (written != g.ParsedAt || c != g.ParsedCand)
            {
                g.ParsedAt = written;
                g.ParsedCand = c;
                g.Origin = c.PromptId is { } id ? Transcripts.GetPromptOrigin(g.Transcript, id) : null;
            }
            var arm = c.PromptId is null || g.Origin is Transcripts.PromptOrigin.Human or Transcripts.PromptOrigin.Peer;
            if (arm || g.Origin is not null || now - c.Time >= threshold)
            {
                st = GuardStore.Update(f, env.Paths, (ref GuardState s) =>
                {
                    if (s.CandidatePrompt != c) return;
                    s.CandidatePrompt = null;
                    // A `guard done|wait` after the prompt wins over it.
                    if (arm && c.Time > s.Since) s = s with { State = GuardState.Phase.Armed, Nudges = 0, Relaunched = false, Note = null, Since = now };
                });
            }
        }
        if (st.Off) FileIO.Remove(f.Wake);
        if (st.State != GuardState.Phase.Armed || st.Off || FileIO.Exists(f.Busy) || FileIO.HasContent(f.Jobs) || FileIO.HasContent(f.Crons)) return null;
        // Ages on the uptime clock: a closed lid must not make a fresh wake look untaken.
        var takeWait = Knob("SESSIONHOPPER_GUARD_TAKE_WAIT", 30);
        var wakeAge = g.Wake.Age(FileIO.Exists(f.Wake), up);
        var wokeAge = g.Woke.Age(FileIO.Exists(f.Woke), up);
        // Cheap checks first: Policy and the transcript only when something is due (a wake still waiting for its waiter is not).
        if (wakeAge < takeWait || wokeAge < threshold) return null;
        if (wakeAge is null && wokeAge is null && idle < threshold) return null;

        var policy = Policy.Load(config, env.Paths, now);
        var last = Transcripts.LastTurn(g.Transcript);
        var spacing = Knob("SESSIONHOPPER_GUARD_SPACING", 30);
        var facts = new IdleGuard.Facts
        {
            // A turn that died on an API error (StopFailure) is over even though its transcript has no reply: stuck work, worth a check.
            Busy = !last.Finished && !FileIO.Exists(f.Interrupted),
            UserStopped = last.Interrupted,
            MoveMachinery = limitHit || new[] { f.Pending, f.Ctl, f.Waiting, f.Limited, f.LoginFailed }.Any(FileIO.Exists)
                || FileIO.Decode<Suggestion>(f.Suggest) is { Dismissed: false },
            Held = Held(f) || policy.Paused(profile.Name),
            CostBlocked = profile.IsGateway || policy.OnExtra(profile) || (policy.Percent(profile.Name) ?? 0) >= config.Suggest(profile.Name),
            Idle = idle,
            Threshold = threshold,
            Nudges = st.Nudges,
            MaxNudges = (int)Knob("SESSIONHOPPER_GUARD_NUDGES", IdleGuard.MaxNudges),
            Woke = wokeAge is not null,
            WokeAge = wokeAge,
            WakeAge = wakeAge,
            TakeWait = takeWait,
            WaiterAlive = WaiterAlive(f),
            CanRelaunch = g.Transcript is not null && FileIO.Exists(f.Started) && !st.Relaunched,
            SpacingOK = !(now - FileIO.Modified(env.Paths.GuardLast) < spacing),
        };

        void Log(string type, string detail)
        {
            var e = new HopperEvent(type, sessionID, Cwd, from: profile.Name, trigger: "guard", source: "engine", detail: detail);
            if (type == "guard_giveup") LogAlerting(e); else EventLog.Append(e, env.Paths);
        }
        switch (IdleGuard.Decide(facts))
        {
            case IdleGuard.Decision.GiveUp:
                GuardStore.Update(f, env.Paths, (ref GuardState s) => s = s with { State = GuardState.Phase.Gaveup, Since = now });
                Log("guard_giveup", wokeAge is not null ? "a check was held by Claude Code and never delivered" : $"{st.Nudges} checks, no answer");
                break;
            case IdleGuard.Decision.DropWake:
                FileIO.Remove(f.Wake);
                g.Clock.Reset(up);
                break;
            case IdleGuard.Decision.Wake:
                if (!GuardStore.ClaimSpacing(env.Paths, spacing, now)) break;
                FileIO.Try(() => FileIO.Write(IdleGuard.Text(st.Nudges + 1, threshold / 60), f.Wake));
                GuardStore.Update(f, env.Paths, (ref GuardState s) => s.Nudges++);
                g.Clock.Reset(up);
                Log("guard_nudge", "wake");
                break;
            case IdleGuard.Decision.Relaunch:
                if (Claude.Locate(env) is null || !GuardStore.ClaimSpacing(env.Paths, spacing, now)) break;
                // A wake nobody took was already counted as this check.
                var counted = wakeAge is not null;
                FileIO.Remove(f.Wake);
                GuardStore.Update(f, env.Paths, (ref GuardState s) => s = s with { Nudges = s.Nudges + (counted ? 0 : 1), Relaunched = true });
                Log("guard_nudge", "relaunch");
                return new PendingMove(profile.Name, "guard", "engine");
        }
        return null;
    }

    private void LogQueue(string type, PendingMove move, string from, string sessionID, string? detail = null) =>
        EventLog.Append(new HopperEvent(type, sessionID, Cwd, from, move.To, move.Trigger, move.Source, detail), env.Paths);

    private double Knob(string name, double fallback) =>
        double.TryParse(env.Vars.GetValueOrDefault(name), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : fallback;

    private static bool Idle(SessionFiles files) => !FileIO.Exists(files.Busy) && !FileIO.HasContent(files.Jobs);

    /// <summary>The conversation the session is in now. A file that stays busy means the one it was in when we last looked.</summary>
    private string Conversation(SessionFiles files) => FileIO.Try(() => Conversations.Of(files)) ?? conversation ?? files.Id;

    /// <summary>A finished turn that was not an Esc: only that shows the profile works again.</summary>
    private bool TurnServed(string id) =>
        Transcripts.LastTurn(Transcripts.Find(id, projects)) is { Finished: true, Interrupted: false };

    private bool Held(SessionFiles files) => FileIO.Exists(env.Paths.HoldAll) || FileIO.Exists(files.Hold);

    /// <summary>
    /// The engine queued this move by itself, maybe long ago, and <see cref="Evaluate"/> asks nothing while a move waits: its reason must still
    /// hold when it is about to run (the target may have filled up, the user may hold the session). The user's own moves and limit stops always run.
    /// </summary>
    private bool StillWanted(PendingMove move, Profile profile, IReadOnlyList<Profile> order, SessionFiles files)
    {
        if (move is { Source: "engine", Trigger: "auto" or "paused" or "park" or "hard" } && Held(files)) return false;
        if (move is not { Source: "engine", Trigger: "auto" or "paused" } || move.To is PendingMove.Anywhere or PendingMove.Park) return true;
        var config = Config;
        var policy = Policy.Load(config, env.Paths, FileIO.Now());
        return !UserProtected(profile, policy)
            && policy.Evaluate(profile, Open(order, profile.Name, config), Held(files)) is Decision.AutoMove auto && auto.To == move.To;
    }

    private void Evaluate(Profile profile, IReadOnlyList<Profile> order, SessionFiles f, string sessionID, bool limitHit)
    {
        // The PC may have travelled: .NET keeps the time zone of the start.
        TimeZoneInfo.ClearCachedData();
        var config = Config;
        var policy = Policy.Load(config, env.Paths, FileIO.Now());
        var pending = FileIO.Exists(f.Pending);
        var decision = policy.Evaluate(profile, Open(order, profile.Name, config), Held(f));
        // A turn that completed here shows the profile works again.
        if (blocked.ContainsKey(profile.Name) && !FileIO.Exists(f.Busy) && !FileIO.Exists(f.Interrupted) && TurnServed(Conversation(f))) blocked.Remove(profile.Name);
        // Past the plan limit on extra usage this profile allows: say so once per launch, whatever is asked next.
        if (policy.OnExtra(profile) && extraNoted != profile.Name)
        {
            extraNoted = profile.Name;
            LogAlerting(new HopperEvent("extra", sessionID, Cwd, from: profile.Name, to: profile.Name, trigger: "extra", source: "engine",
                profiles: EventLog.Samples(config, env.Paths, policy.Now)));
        }
        if (policy.IsUrgent(decision, profile) && !FileIO.Exists(f.Ctl) && !(UserProtected(profile, policy) && decision is Decision.AutoMove))
        {
            PendingMove? urgent = decision switch
            {
                Decision.AutoMove hard => new(hard.To, "hard", "engine"),
                Decision.Park when !limitHit => new(PendingMove.Park, "park", "engine"),
                _ => null,
            };
            if (urgent is not null)
            {
                FileIO.Try(() => FileIO.Encode(urgent, f.Ctl));
                return;
            }
        }
        void Queue(string to, string trigger)
        {
            var move = new PendingMove(to, policy.Paused(profile.Name) ? "paused" : trigger, "engine");
            FileIO.Try(() => FileIO.Encode(move, f.Pending));
            LogQueue("queued", move, profile.Name, sessionID);
        }
        switch (decision)
        {
            case Decision.None:
                // What was asked no longer holds (the target filled up, usage dropped): take the question back.
                if (!pending && Suggestion.PlanFor(FileIO.Decode<Suggestion>(f.Suggest), null) is Suggestion.Plan.Remove)
                {
                    FileIO.Remove(f.Suggest);
                    FileIO.Remove(f.SuggestShown);
                }
                break;
            case Decision.Suggest suggest:
                // A pause outranks the user's earlier move onto this profile.
                var paused = policy.Paused(profile.Name);
                if (pending || UserProtected(profile, policy)) return;
                var better = !paused && policy.IsBetter(suggest.To, profile, order);
                var next = new Suggestion(profile.Name, suggest.To, suggest.Percent, paused ? "paused" : better ? Suggestion.Better : "threshold",
                    detail: better ? policy.SlotKind(profile) : null);
                if (Suggestion.PlanFor(FileIO.Decode<Suggestion>(f.Suggest), next) is not Suggestion.Plan.Write) return;
                FileIO.Remove(f.SuggestShown);
                FileIO.Try(() => FileIO.Encode(next, f.Suggest));
                EventLog.Append(new HopperEvent("suggest", sessionID, Cwd, from: profile.Name, to: suggest.To, trigger: "threshold", source: "engine",
                    profiles: EventLog.Samples(config, env.Paths, policy.Now)), env.Paths);
                break;
            case Decision.AutoMove auto:
                if (pending || UserProtected(profile, policy)) return;
                Queue(auto.To, "auto");
                FileIO.Remove(f.Suggest);
                break;
            case Decision.Park:
                // Not after a limit stop: nothing is billed while Claude Code is stopped, so ask instead.
                if (!pending && !limitHit) Queue(PendingMove.Park, "park");
                break;
        }
    }

    /// <summary>
    /// StopFailure with <c>rate_limit</c>, or a login error (this profile cannot run): the turn already ended. Move if the user confirmed or
    /// opted in, else ask.
    /// </summary>
    private void OnLimit(Profile profile, IReadOnlyList<Profile> order, SessionFiles f, string sessionID)
    {
        var login = !FileIO.Exists(f.Limited);
        var (kind, stop) = login ? ("login", "login_stop") : ("limit", "limit_stop");
        var detail = FileIO.ReadString(login ? f.LoginFailed : f.Limited);
        // Everything that can fail on a busy file comes before the stop is taken off the list.
        var config = Config;
        var policy = Policy.Load(config, env.Paths, FileIO.Now());
        FileIO.Remove(f.Limited);
        FileIO.Remove(f.LoginFailed);
        // A limit stop on extra usage the profile allows: the account has none left (or has it off) until its reset.
        // A model's own limit (Claude Code names the model) says nothing about the account's extra usage.
        var modelOnly = new[] { "opus", "sonnet", "haiku", "fable" }.Any(m => (detail ?? "").Contains(m, StringComparison.OrdinalIgnoreCase));
        if (!login && !modelOnly && policy.ExtraRoom(profile))
        {
            var (until, untilText) = Alerts.QuietUntil(Alerts.BlockedUntil(policy.Limits.GetValueOrDefault(profile.Name), config.Hard(profile.Name), policy.Now), policy.Now);
            ExtraStore.MarkSpent(profile.Name, until, env.Paths);
            say($"{profile.Name}: extra usage is spent or off, not using it again {untilText}");
            policy = Policy.Load(config, env.Paths, policy.Now);
        }
        var samples = EventLog.Samples(config, env.Paths, policy.Now);
        EventLog.Append(new HopperEvent(kind, sessionID, Cwd, from: profile.Name, trigger: kind, source: "hook", detail: detail, profiles: samples), env.Paths);
        // Blocked until the profile's next known reset, at most LIMIT_COOLDOWN: the sample may not show this limit.
        var limits = policy.Limits.GetValueOrDefault(profile.Name);
        var reset = new[] { limits?.FiveHour, limits?.SevenDay }.Where(w => w?.IsLive(policy.Now) == true).Min(w => w!.ResetsAt);
        blocked[profile.Name] = Math.Min(reset ?? double.PositiveInfinity, policy.Now + Knob("SESSIONHOPPER_LIMIT_COOLDOWN", 3600));
        if (userTarget == profile.Name) userTarget = null;
        var old = FileIO.Decode<PendingMove>(f.Pending);
        // Only the user's own move keeps its target: the engine picks again below, with what this stop just showed.
        if (old is not null && old.To != PendingMove.Park && old.Source != "engine")
        {
            var again = old with { Trigger = stop };
            FileIO.Try(() => FileIO.Encode(again, f.Pending));
            LogQueue("queued", again, profile.Name, sessionID, "retagged");
            return;
        }
        // Only an engine move is left here (a retag returned above): log its drop so the log has no dangling `queued`.
        if (old is not null) LogQueue("cancelled", old, profile.Name, sessionID, "limit");
        var to = policy.Pick(Open(order, null, config), excluding: profile.Name);
        if (config.AutoMove && !Held(f) && to is not null)
        {
            var move = new PendingMove(to.Name, stop, "engine");
            FileIO.Try(() => FileIO.Encode(move, f.Pending));
            LogQueue("queued", move, profile.Name, sessionID);
        }
        else
        {
            FileIO.Remove(f.Pending);
            FileIO.Remove(f.SuggestShown);
            // Which limit it was (e.g. a model's own limit, fixable with /model): Claude Code's words, when it gave any.
            FileIO.Try(() => FileIO.Encode(new Suggestion(profile.Name, to?.Name, policy.Percent(profile.Name), kind,
                detail: login || detail == "rate_limit" ? null : detail), f.Suggest));
            EventLog.Append(new HopperEvent("suggest", sessionID, Cwd, from: profile.Name, to: to?.Name, trigger: kind, source: "engine", profiles: samples), env.Paths);
        }
    }

    /// <summary>Logs a move or park and lets <see cref="Alerts"/> decide whether it is news.</summary>
    private void LogAlerting(HopperEvent e)
    {
        EventLog.Append(e, env.Paths);
        Alerts.Event(e, env);
    }

    // MARK: - Nowhere to run

    /// <summary>
    /// Nowhere to run without paid usage. With <c>WaitForReset</c> and a known reset, waits for it (Ctrl-C stops the wait) and returns null with
    /// <paramref name="request"/> set to carry on there, or to a move the user confirms meanwhile; otherwise the exit code.
    /// </summary>
    private int? Park(string sessionID, Profile? from, ref PendingMove? request, Policy policy, IReadOnlyList<Profile> order, SessionFiles files)
    {
        var config = policy.Config;
        // Moving to another profile needs the user's OK unless they opted in: else wait for this one.
        IReadOnlyList<Profile> candidates = config.AutoMove || from is null ? order : [.. order.Where(p => p.Name == from.Name)];
        // Only the gateways go (`manual`): the profile a limit stop blocked is exactly the one whose reset this waits for.
        var asked = Order(config);
        (Profile Profile, double At)? next = config.WaitForReset
            && policy.NextRoom(Policy.ManualFiltered(candidates, asked, config.GatewayUse, keep: from?.Name)) is { } room ? (room.Profile, room.At + env.ResetSlack) : null;
        // Somewhere else could take it (another plan, or extra usage allowed elsewhere) but moving needs the user's OK:
        // ask, one card per profile. A confirmed move ends the wait below.
        if (from is not null && !config.AutoMove && policy.Pick(Open(order, null, config), excluding: from.Name) is { } to)
            FileIO.Try(() => FileIO.Encode(new Suggestion(from.Name, to.Name, policy.Percent(from.Name), "threshold"), files.Suggest));
        LogAlerting(new HopperEvent("park", sessionID, Cwd, from: from?.Name, to: next?.Profile.Name, trigger: request?.Trigger ?? "launch",
            source: request?.Source ?? "engine",
            detail: next is { } n ? $"waiting for a reset, continues on {n.Profile.Name} after {ProfileLimits.ResetAt(n.At)}" : null,
            profiles: EventLog.Samples(config, env.Paths, policy.Now)));
        if (from is not null && request?.Trigger == "paused") say($"parked: {from.Name} is paused and no other profile has room");
        else if (from is not null && request?.Trigger == "park")
            say(FormattableString.Invariant($"parked: {from.Name} reached {(int)config.Hard(from.Name)}% and ") + (from.ExtraUsage == false ? "its extra usage is not allowed" : "\"park before paid usage\" is on"));
        else if (from is not null) say("parked: no other profile has room");
        // `asked`: this launch's whole order; a profile missing from `order` failed its login check in this launch.
        else if (asked.Find(p => !p.IsGateway) is { } first
            && asked.TrueForAll(p => p.IsGateway || policy.SignedOut.Contains(p.Name) || !order.Any(o => o.Name == p.Name)))
            say($"no profile is logged in, so nothing starts. Log one in: sessionhopper login {first.Name}");
        else say(FormattableString.Invariant($"no profile with room (all at {(int)config.HardThreshold}%+ of a window); not starting, so nothing runs into paid usage"));
        foreach (var p in order)
            say($"  {Pad(p.Name)} " + (policy.SignedOut.Contains(p.Name) ? $"not logged in (sessionhopper login {p.Name})"
                : ProfileLimits.Label(policy.Limits.GetValueOrDefault(p.Name), policy.Now) + (policy.HoldNote(p.Name) is { } note ? $" · {note}" : "")));
        List<string> names = [.. order.Where(p => !policy.Paused(p.Name) && !policy.SignedOut.Contains(p.Name)).Select(p => p.Name)];
        // A launch at a terminal: let the person choose instead of only waiting or giving up (when there is a choice).
        var menu = from is null && LaunchMenu.Interactive(env.Vars) && (names.Count > 0 || next is not null);
        if (menu)
        {
            LaunchMenu.Lines([.. names.Select(p => (p, config.Profile(p)?.IsGateway == true ? "pay per use"
                    : ProfileLimits.Label(policy.Limits.GetValueOrDefault(p), policy.Now) + "; may bill extra usage"))],
                next is { } w ? $"wait for a reset: continues on {w.Profile.Name} after {ProfileLimits.ResetAt(w.At)}, nothing billed meanwhile" : null).ForEach(say);
        }

        // The menu's answer as the next request; null = keep waiting. `Quit` = stop.
        (PendingMove? Request, bool Quit)? Answer()
        {
            if (!menu || LaunchMenu.ReadLine(block: false) is not { } line) return null;
            switch (LaunchMenu.Parse(line, names, canWait: next is not null))
            {
                case LaunchMenu.Choice.Wait:
                    say("waiting");
                    return null;
                case LaunchMenu.Choice.Quit:
                    return (null, true);
                case LaunchMenu.Choice.Force(var name):
                    FileIO.Try(() => FileIO.Write(name, files.Hold));
                    say($"starting on {name} and holding it there: no park, no automatic move (sessionhopper hold off to undo)");
                    return (new PendingMove(name, "now", "cli"), false);
                default:
                    say($"type w, a number from 1 to {names.Count}, or q");
                    return null;
            }
        }

        // No Claude Code runs to own Ctrl-C.
        signals!.Waiting = true;
        try
        {
            if (next is { } wait)
            {
                if (menu) say("waiting for the reset; type another choice any time");
                else
                {
                    say($"waiting for a reset: continues on {wait.Profile.Name} after {ProfileLimits.ResetAt(wait.At)}. Nothing runs meanwhile, so nothing is billed.");
                    say($"Ctrl-C stops waiting (continue later: sessionhopper --resume {sessionID}). To move it now instead: sessionhopper switch <profile> --session {files.Id}");
                }
                WriteRecord(files, sessionID, 0, from?.Name ?? wait.Profile.Name);
                FileIO.Try(() => FileIO.Write(SwiftNumber(wait.At), files.Waiting));
                var rechecked = FileIO.Now();

                // One look while parked: `Go` true = carry on with `Request`; false = stop waiting; null = sleep and look again.
                (bool? Go, PendingMove? Request) Look()
                {
                    // A login made meanwhile counts: the marked profiles are checked again once a minute.
                    if (FileIO.Now() - rechecked >= 60)
                    {
                        rechecked = FileIO.Now();
                        Claude.RecheckSignedOut(candidates, env);
                    }
                    if ((Take(files.Ctl, files) ?? Take(files.Pending, files)) is { } move)
                    {
                        FileIO.Remove(files.Pending);
                        return (true, move);
                    }
                    if (Answer() is { } a) return a.Quit ? (false, null) : (true, a.Request);
                    var c = Config;
                    var p = Policy.Load(c, env.Paths, FileIO.Now() - env.ResetSlack);
                    if (p.Pick(Open(candidates, null, c, on: from?.Name)) is { } free)
                    {
                        say($"{free.Name} has room again, resuming");
                        return (true, new PendingMove(free.Name, "wait", "engine"));
                    }
                    return (p.NextRoom(Policy.ManualFiltered(candidates, asked, c.GatewayUse, keep: from?.Name)) is null ? false : null, null);
                }

                while (!ending.IsSet)
                {
                    try
                    {
                        var (go, move) = Look();
                        if (go == true)
                        {
                            request = move;
                            return null;
                        }
                        if (go == false) break;
                        CheckMemory(from ?? wait.Profile, sessionID);
                    }
                    // A file that stays busy: a session parked for hours looks again.
                    catch (Exception e) when (FileIO.IsFileError(e)) { }
                    ending.Wait(TimeSpan.FromSeconds(evalInterval));
                }
            }
            else if (menu)
            {
                while (!ending.IsSet)
                {
                    if (Answer() is not { } a)
                    {
                        ending.Wait(200);
                        continue;
                    }
                    if (a.Quit) break;
                    request = a.Request;
                    return null;
                }
            }
            if (ending.IsSet) return signals.Interrupted ? InterruptedExit : TerminatedExit;
        }
        finally
        {
            signals.Waiting = false;
            FileIO.Remove(files.Waiting);
        }
        PrintSummary(sessionID, "parked" + (from is null ? "" : $" · last on {from.Name}"), resume: false);
        SayHowToContinue(sessionID);
        if (opts.Hold is null && (from?.Name ?? order.FirstOrDefault()?.Name) is { } hint)
            say($"to force and hold it on {hint}, ignoring limits (may bill extra usage):  sessionhopper --resume {sessionID} --hold {hint}");
        return 2;
    }

    private void SayHowToContinue(string sessionID)
    {
        say($"session kept. Continue later:  sessionhopper --resume {sessionID}");
        say($"or on a chosen profile now:     sessionhopper -P <profile> --resume {sessionID}");
    }

    /// <summary>As Swift writes a number: never without a point.</summary>
    private static string SwiftNumber(double value) => value.ToString(value == Math.Floor(value) ? "0.0" : "R", CultureInfo.InvariantCulture);

    private static string Rounded(double percent) => Math.Round(percent, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture);

    private static string Pad(string text) => text.Length > 10 ? text[..10] : text.PadRight(10);

    /// <summary>
    /// Printed as the session ends, after Claude Code's own resume hint: what the session is, not just its id. Nothing when there is no
    /// transcript (no prompt was sent, so there is nothing to resume).
    /// </summary>
    private void PrintSummary(string id, string status, bool resume = true)
    {
        if (Transcripts.Find(id, projects) is not { } url) return;
        var s = Transcripts.Summarize(url);
        List<string> lines = ["session summary"];
        void Row(string key, string? value) { if (value is not null) lines.Add("  " + Pad(key) + value); }
        static string? Time(DateTimeOffset? date) => date?.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        Row("name", s.Name);
        Row("about", s.About);
        for (var i = 0; i < s.Recent.Count; i++) Row(i == 0 ? "recent" : "", "· " + s.Recent[i]);
        Row("status", status);
        Row("started", Time(s.Started));
        Row("last used", Time(s.LastActive));
        Row("folder", env.Tilde(Cwd));
        Row("id", id);
        if (resume) Row("resume", $"sessionhopper --resume {id}");
        say(string.Join('\n', lines));
    }
}
