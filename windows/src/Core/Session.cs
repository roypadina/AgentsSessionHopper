using System.Text.Json.Serialization;
using SessionHopper.Platform;

namespace SessionHopper;

public sealed partial record SessionRecord
{
    [JsonRequired]
    public string Session { get; set; }
    [JsonRequired]
    public string Resume { get; set; }
    [JsonRequired]
    public int Pid { get; set; }
    public long? PidStart { get; set; }
    [JsonRequired]
    public int Child { get; set; }
    [JsonRequired]
    public string Profile { get; set; }
    [JsonRequired]
    public string Cwd { get; set; }
    [JsonRequired]
    public string Started { get; set; }

    [JsonConstructor]
    public SessionRecord(string session, string resume, int pid, int child, string profile, string cwd, string started, long? pidStart = null)
    {
        Session = session;
        Resume = resume;
        Pid = pid;
        PidStart = pidStart;
        Child = child;
        Profile = profile;
        Cwd = cwd;
        Started = started;
    }
}

public sealed record PendingMove
{
    [JsonRequired]
    public string To { get; set; }
    [JsonRequired]
    public string Trigger { get; set; }
    [JsonRequired]
    public string Source { get; set; }

    public PendingMove(string to, string trigger, string source)
    {
        To = to;
        Trigger = trigger;
        Source = source;
    }

    public const string Park = "park";
    public const string Anywhere = "-";
}

public sealed partial record Suggestion
{
    [JsonRequired]
    public string From { get; set; }
    public string? To { get; set; }
    public double? Percent { get; set; }
    [JsonRequired]
    public string Reason { get; set; }
    [JsonRequired]
    public bool Dismissed { get; set; }
    public string? Detail { get; set; }

    [JsonConstructor]
    public Suggestion(string from, string? to, double? percent, string reason, bool dismissed = false, string? detail = null)
    {
        From = from;
        To = to;
        Percent = percent;
        Reason = reason;
        Dismissed = dismissed;
        Detail = detail;
    }

    public const string Better = "better";

    public abstract record Plan
    {
        private Plan() { }

        public sealed record Keep : Plan;
        public sealed record Write(Suggestion Suggestion) : Plan;
        public sealed record Remove : Plan;
    }

    public static Plan PlanFor(Suggestion? old, Suggestion? next)
    {
        if (old is null) return next is null ? new Plan.Keep() : new Plan.Write(next);
        if (old.Reason is "limit" or "login") return new Plan.Keep();
        if (next is null) return new Plan.Remove();
        // Dismissing a move to the next profile covers every target.
        if (old.Dismissed && old.To is null) return new Plan.Keep();
        return old.To == next.To && old.Reason == next.Reason ? new Plan.Keep() : new Plan.Write(next);
    }
}

public sealed partial record LiveSession
{
    [JsonRequired]
    public SessionRecord Record { get; set; }
    [JsonRequired]
    public bool Busy { get; set; }
    [JsonRequired]
    public bool Held { get; set; }
    public PendingMove? Pending { get; set; }
    public Suggestion? Suggestion { get; set; }
    public double? WaitingUntil { get; set; }
    public double? StalledSince { get; set; }
    public double? PendingSince { get; set; }
    public string? WaitingOn { get; set; }
    public GuardState? GuardState { get; set; }

    [JsonIgnore]
    public string Id => Record.Session;

    [JsonConstructor]
    public LiveSession(SessionRecord record, bool busy, bool held, PendingMove? pending = null, Suggestion? suggestion = null,
        double? waitingUntil = null, double? stalledSince = null, double? pendingSince = null, string? waitingOn = null,
        GuardState? guardState = null)
    {
        Record = record;
        Busy = busy;
        Held = held;
        Pending = pending;
        Suggestion = suggestion;
        WaitingUntil = waitingUntil;
        StalledSince = stalledSince;
        PendingSince = pendingSince;
        WaitingOn = waitingOn;
        GuardState = guardState;
    }
}

public static class Sessions
{
    public static List<LiveSession> Live(StatePaths paths)
    {
        string[] files;
        try { files = Directory.GetFiles(paths.SessionsDir); }
        catch (DirectoryNotFoundException) { files = []; }
        var holdAll = FileIO.Exists(paths.HoldAll);
        return files.Where(file => Path.GetExtension(file) == ".json" && !file.EndsWith(".settings.json", StringComparison.Ordinal))
            .Select(FileIO.Decode<SessionRecord>)
            .OfType<SessionRecord>()
            .Where(record => record.Pid > 0 && Os.Processes.IsAlive(record.Pid, record.PidStart))
            .OrderBy(record => record.Started, StringComparer.Ordinal)
            .Select(record =>
            {
                var session = paths.Session(record.Session);
                var pending = FileIO.Decode<PendingMove>(session.Pending);
                var busy = FileIO.Exists(session.Busy);
                var stalled = FileIO.ReadString(session.Stalled)?.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                return new LiveSession(record, busy, holdAll || FileIO.Exists(session.Hold), pending,
                    FileIO.Decode<Suggestion>(session.Suggest),
                    Profile.ParseNumber(FileIO.ReadString(session.Waiting)),
                    Profile.ParseNumber(stalled),
                    pending is null ? null : FileIO.Modified(session.Pending),
                    pending is null ? null : busy ? "turn" : FileIO.HasContent(session.Jobs) ? "jobs" : null,
                    FileIO.Exists(session.Guard) ? GuardStore.Read(session) : null);
            }).ToList();
    }

    public static LiveSession? Find(string id, StatePaths paths) =>
        Live(paths).Find(session => session.Record.Session == id || session.Record.Resume == id ||
            session.Record.Session.StartsWith(id, StringComparison.Ordinal));
}

/// <summary>
/// The right to run one conversation, held by the supervisor or the VS Code panel from before anything is started until all is cleaned up. Only its
/// holder may remove the files of that session. Windows lets go of it when the holder dies, however it dies.
/// </summary>
internal sealed class Owner : IDisposable
{
    private readonly IDisposable? held;
    private readonly string path;
    private bool over;
    private Owner(IDisposable? held, string path) => (this.held, this.path) = (held, path);

    /// <summary>Null: another one runs that conversation.</summary>
    internal static Owner? Of(string conversation, StatePaths paths)
    {
        var path = paths.Session(conversation).Lock;
        IDisposable? held;
        // A lock that cannot be made says nothing about anybody else. Claude Code must start with a broken state folder too.
        try { held = Os.Files.TryLock(path); }
        catch (Exception e) when (FileIO.IsFileError(e)) { return new(null, path); }
        return held is null ? null : new(held, path);
    }

    /// <summary>On Windows nobody can remove the file of a lock that somebody else has got meanwhile.</summary>
    public void Dispose()
    {
        // Once only: the file may be the next holder's by now.
        if (over) return;
        over = true;
        held?.Dispose();
        FileIO.Remove(path);
    }

    /// <summary>Where it is open, as far as the record of its holder says, and what to do.</summary>
    internal static string Taken(string conversation, HopperEnvironment env)
    {
        var where = "";
        if (Sessions.Live(env.Paths).Find(s => s.Record.Session == conversation || s.Record.Resume == conversation)?.Record is { } record)
        {
            var config = HopperConfig.Known(env.Paths);
            var title = config?.Profile(record.Profile) is { } profile ? Transcripts.CachedTitle(conversation, Profiles.Projects(profile, env.Home)) : null;
            where = Transcripts.Printable($" ({(title is null ? "" : $"\"{title}\", ")}folder {env.Tilde(record.Cwd)}, profile {config?.Display(record.Profile) ?? record.Profile})");
        }
        return $"session {conversation} is open in another process{where}. Go on there, or end it there and open it here again.";
    }
}

/// <summary>
/// Which conversation a session is on. It keeps the name it was started under; <c>/clear</c>, <c>/resume</c> and a fork go on with another one in
/// the same process, and only a hook tells. Everything that writes or reads this goes through here.
/// </summary>
internal static class Conversations
{
    internal const string LockName = ".conversation.lock";

    internal static string Of(SessionFiles files) => FileIO.ReadString(files.Current) ?? files.Id;

    /// <summary>
    /// A new launch: from here on a hook of the one before changes nothing. Under the lock of <see cref="Follow"/>, so one that has looked at the
    /// token already is let through first. Read <see cref="Of"/> after this.
    /// </summary>
    internal static string Begin(SessionFiles files, StatePaths paths) => Alerts.Locked(paths, () =>
    {
        var token = Guid.NewGuid().ToString().ToUpperInvariant();
        if (!FileIO.Try(() => FileIO.Write(token, files.Launch))) FileIO.Remove(files.Launch);   // no file = check skipped
        return token;
    }, LockName);

    /// <summary>A hook of the launch with <paramref name="token"/> says that it is up, and on <paramref name="id"/> when that is another conversation. False: that launch is over.</summary>
    internal static bool Follow(SessionFiles files, StatePaths paths, string? token, string? id) => Alerts.Locked(paths, () =>
    {
        if (IsOver(files, token)) return false;
        if (id is not null) FileIO.Try(() => FileIO.Write(id, files.Current));
        FileIO.Touch(files.Started);
        return true;
    }, LockName);

    /// <summary>A hook from an earlier launch cannot change this launch's state.</summary>
    internal static bool IsOver(SessionFiles files, string? token) => token is not null && FileIO.ReadString(files.Launch) is { } live && token != live;
}

public static class Control
{
    private static void LogQueue(string type, LiveSession session, PendingMove move, string source, HopperEnvironment env, string? detail = null) =>
        EventLog.Append(new HopperEvent(type, session.Record.Resume, session.Record.Cwd, session.Record.Profile,
            move.To, move.Trigger, source, detail), env.Paths);

    /// <summary>
    /// Why <paramref name="conversation"/> cannot go on under <paramref name="to"/>: that profile keeps its conversations in a folder of its own.
    /// Null: it can, or nothing is saved yet, and it starts anew there.
    /// </summary>
    /// <param name="projects">Where the session saves it now (<see cref="Profiles.Projects"/>).</param>
    internal static string? NotShared(string projects, Profile to, string home, string conversation) =>
        Os.Files.Same(projects, Profiles.Projects(to, home)) || Transcripts.Find(conversation, projects) is null ? null
            : $"{to.Name}: does not share this session's history (projects/), so the session cannot go on there (see: sessionhopper doctor)";

    public static LiveSession RequestMove(string id, string? to, bool now, string source, HopperEnvironment env)
    {
        var session = Sessions.Find(id, env.Paths) ?? throw new HopperException($"no live session {id} (see: sessionhopper status)");
        var config = HopperConfig.Load(env.Paths);
        if (to is not null)
        {
            var target = config.Profile(to) ?? throw new HopperException($"unknown profile '{to}'");
            if (to == session.Record.Profile) throw new HopperException($"session already runs on {to}");
            if (config.Profile(session.Record.Profile) is { } from
                && NotShared(Profiles.Projects(from, env.Home), target, env.Home, Conversations.Of(env.Paths.Session(session.Record.Session))) is { } apart)
                throw new HopperException(apart);
            if (target.IsPaused(FileIO.Now())) throw new HopperException($"{to} is paused (sessionhopper profiles unpause {to})");
        }

        var move = new PendingMove(to ?? PendingMove.Anywhere, now ? "now" : "confirm", source);
        var files = env.Paths.Session(session.Record.Session);
        if (!now)
        {
            if (session.Pending is { } old && old != move) LogQueue("cancelled", session, old, source, env, "replaced");
            LogQueue("queued", session, move, source, env);
        }
        FileIO.Encode(move, now ? files.Ctl : files.Pending);
        FileIO.Remove(files.Suggest);
        return session;
    }

    public static PendingMove? CancelMove(string id, HopperEnvironment env)
    {
        var session = Sessions.Find(id, env.Paths) ?? throw new HopperException($"no live session {id}");
        if (session.Pending is not { } pending) return null;
        var files = env.Paths.Session(session.Record.Session);
        TakeBack(files, pending);
        LogQueue("cancelled", session, pending, "cli", env, "user");
        var to = pending.To is PendingMove.Park or PendingMove.Anywhere ? null : pending.To;
        FileIO.Try(() => FileIO.Encode(new Suggestion(session.Record.Profile, to, null, "threshold", dismissed: true), files.Suggest));
        return pending;
    }

    /// <summary>
    /// Takes a queued move back, or says why not: of us and the session only one can take it, and one that the session has got goes ahead.
    /// </summary>
    internal static void TakeBack(SessionFiles files, PendingMove seen)
    {
        try
        {
            if (!Os.Files.Take(files.Pending, files.Cancelled))
                throw new HopperException($"too late to cancel: the {(seen.To == PendingMove.Park ? "park" : "move")} has already begun");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new HopperException($"not cancelled, try again: {e.Message}"); }
        FileIO.Remove(files.Cancelled);
        FileIO.Remove(files.Warned);
    }

    public static void Dismiss(string id, HopperEnvironment env)
    {
        var session = Sessions.Find(id, env.Paths);
        if (session?.Suggestion is not { } suggestion) return;
        FileIO.Try(() => FileIO.Encode(suggestion with { Dismissed = true }, env.Paths.Session(session.Record.Session).Suggest));
    }

    public static void SetHold(string? id, bool on, HopperEnvironment env)
    {
        var path = env.Paths.HoldAll;
        if (id is not null)
        {
            var session = Sessions.Find(id, env.Paths) ?? throw new HopperException($"no live session {id}");
            var files = env.Paths.Session(session.Record.Session);
            path = files.Hold;
            if (on)
            {
                // The hold first: the engine may be looking at this very moment, and what it queues before it sees the hold is then dropped here or
                // when it would run (Supervisor.StillWanted). Confirmed moves survive a hold.
                FileIO.Write("", path);
                if (FileIO.Decode<PendingMove>(files.Pending) is { Trigger: "park" or "auto" or "paused" } pending
                    && Supervisor.Take(files.Pending, files, pending, files.Cancelled) is not null)
                {
                    FileIO.Remove(files.Warned);
                    LogQueue("cancelled", session, pending, "cli", env, "hold");
                }
                return;
            }
        }
        // Not `Touch`: whoever is told "held" relies on it.
        if (on) FileIO.Write("", path);
        else Os.Files.Remove(path);
    }
}
