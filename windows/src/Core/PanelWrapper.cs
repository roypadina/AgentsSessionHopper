using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using SessionHopper.Platform;

namespace SessionHopper;

/// <summary>The VS Code extension runs sessionhopper with its bundled Claude and the panel's arguments.</summary>
public static class PanelWrapper
{
    public static bool IsWrapperCall(IReadOnlyList<string> args)
    {
        if (args.Count == 0 || !Path.IsPathFullyQualified(args[0])) return false;
        var name = Path.GetFileName(args[0]);
        var comparer = HopperEnvironment.VariableComparer;
        if (!comparer.Equals(name, "claude") && !comparer.Equals(name, "claude.exe")) return false;
        return Os.Processes is WindowsProcesses ? File.Exists(args[0]) : Os.Processes.Which(args[0], null) is not null;
    }

    public static (List<string> Args, Dictionary<string, string> Env) Launch(Profile profile, IReadOnlyList<string> args, HopperEnvironment env)
    {
        var variables = Profiles.Environment(profile, env.Vars);
        if (profile.IsGateway)
        {
            try { foreach (var (key, value) in Gateway.Environment(profile, Gateway.Key(profile, env))) variables[key] = value; }
            catch (Exception e) when (FileIO.IsFileError(e)) { }
        }
        Gateway.ApplyClaudeToken(ref variables, profile, env);
        variables["SESSIONHOPPER_PROFILE"] = profile.Name;
        return (profile.IsGateway ? Gateway.ModelArgs(args, profile) : [.. args], variables);
    }

    /// <summary>The panel uses the account's default model and has no explicit gateway selection.</summary>
    internal static List<Profile> Usable(HopperConfig config, HopperEnvironment env, IReadOnlySet<string>? excluding = null,
        Func<Profile, bool?>? loggedIn = null)
    {
        loggedIn ??= p => Claude.IsLoggedIn(p, env);
        var now = FileIO.Now();
        var list = config.Profiles.FindAll(p => excluding?.Contains(p.Name) != true
            && (p.IsGateway ? loggedIn(p) == true : !LoginStore.SignedOut(p.Name, env.Paths))
            && !ModelLimits.IsFull(p.Name, ModelLimits.DefaultModel, env.Paths, now));
        return Policy.ManualFiltered(list, config.Profiles, config.GatewayUse);
    }

    public static Profile? Pick(HopperConfig config, HopperEnvironment env, string? session, double now)
    {
        // Recheck on launch only. The first profile can use an environment token, so also check the actual pick.
        Claude.RecheckUnknown(config.Profiles, env);
        var refused = new HashSet<string>(StringComparer.Ordinal);
        while (Pick(Usable(config, env, refused), Policy.Load(config, env.Paths, now), EventLog.LastServed(session, env.Paths)) is { } profile)
        {
            if (profile.IsGateway || Claude.IsLoggedIn(profile, env) != false) return profile;
            refused.Add(profile.Name);
        }
        return null;
    }

    internal static Profile? Pick(IReadOnlyList<Profile> list, Policy policy, string? current) =>
        policy.Pick(list, current: current)
        ?? list.FirstOrDefault(p => !p.IsGateway && policy.WeeklyHold(p.Name) is null)
        ?? list.FirstOrDefault(p => !p.IsGateway);

    public static int Run(HopperEnvironment env, IReadOnlyList<string> args, Action<string> say)
    {
        var claude = args[0];
        var rest = args.Skip(1).ToList();
        var session = OneShot.SessionID(rest);
        var profile = Pick(HopperConfig.Load(env.Paths), env, session, FileIO.Now());
        if (profile is null) return Exec(claude, rest, env.Vars);
        if (!rest.Contains("--input-format") || !rest.Contains("stream-json"))
        {
            var (childArgs, childEnv) = Launch(profile, rest, env);
            return Exec(claude, childArgs, childEnv);
        }
        return new PanelSession(claude, rest, profile, session, env, say).Run();
    }

    internal static int Exec(string claude, IReadOnlyList<string> args, IReadOnlyDictionary<string, string> env)
    {
        // Inheriting the handles keeps helper calls byte for byte, including redirected input and error.
        try { return Os.Processes.StartInTerminal(claude, args, env, supervised: false).Reap(block: true) ?? 1; }
        catch (HopperException) { return 127; }
    }

    public static List<string> ResumeArgs(IReadOnlyList<string> args, string session)
    {
        List<string> result = [];
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            // The last one names the message to go back to: said again after a move it would cut off all that came since.
            if (arg is "--resume" or "-r" or "--session-id" or "--resume-session-at") { i++; continue; }
            if (arg is "--continue" or "-c" or "--fork-session" ||
                arg.StartsWith("--resume=", StringComparison.Ordinal) || arg.StartsWith("--session-id=", StringComparison.Ordinal) ||
                arg.StartsWith("--resume-session-at=", StringComparison.Ordinal)) continue;
            result.Add(arg);
        }
        result.AddRange(["--resume", session]);
        return result;
    }
}

internal sealed class PanelSession
{
    private static readonly TimeSpan EndGrace = TimeSpan.FromMilliseconds(1250);
    /// <summary>The extension closes our input and ends us by force about 7 seconds later. A turn may use most of that.</summary>
    private const int TurnGrace = 4000;
    /// <summary>Claude picks a waiting message up at once. When it is silent this long nothing runs, and a move may take the message along.</summary>
    private const int PickUpGrace = 5000;
    private readonly string claude;
    private readonly IReadOnlyList<string> args;
    private readonly HopperEnvironment env;
    private readonly Action<string> say;
    private readonly Stream input, output, error;
    private readonly Func<Profile, IReadOnlyList<string>, IHiddenChild> start;
    private readonly Func<Profile, bool?> loggedIn;

    private readonly Lock gate = new();
    private Profile profile;
    private string? session;
    /// <summary>Null as long as Claude has not named the conversation, and when another process has it: then it is run, but not moved.</summary>
    private Owner? owner;
    /// <summary>False with <c>--no-session-persistence</c>: any number of such runs may use one name at the same time, and none is moved.</summary>
    private readonly bool saves;
    /// <summary>
    /// A panel that is opened again waits this long for the one before. Between turns that one ends in 0.1 seconds, in a turn after <see cref="TurnGrace"/>,
    /// and after <see cref="EndGrace"/> more by force.
    /// </summary>
    internal int OwnerPatience { get; init; } = 6000;
    private ChildPipes? child;
    private readonly HashSet<string> refused = new(StringComparer.Ordinal);
    private readonly List<(string Id, string Subtype, byte[] Line)> setup = [];
    /// <summary>With <c>--replay-user-messages</c> Claude repeats each message when it takes it up. Until then it waits here: a move must not lose it.</summary>
    private readonly List<(byte[] Line, JsonObject? Message)> unread = [];
    private readonly bool echoes;
    /// <summary>The message of the running turn, for sending it again.</summary>
    private byte[]? asked;
    private bool busy, swallowInit, swallowEcho, finished;
    /// <summary>Claude is at work: it said so itself, and a result will come. <see cref="busy"/> begins earlier, when a message is sent.</summary>
    private bool working;
    /// <summary>Since the end of a turn after which messages still waited.</summary>
    private long? pickUpSince;
    private long? stdinClosed;
    private readonly HashSet<string> swallowIDs = new(StringComparer.Ordinal);
    /// <summary>A move whose new Claude has not answered yet.</summary>
    private (string From, string Trigger, bool ReplayTurn)? switching;
    /// <summary>
    /// Claude Code skips a message whose name (<c>uuid</c>) the conversation has already. One that failed is in there too, so it is sent again under a new
    /// name; the panel only ever sees its own.
    /// </summary>
    private readonly List<(string Name, string Own)> renamed = [];
    /// <summary>What the panel gets when no Claude answers the turn that is being done again.</summary>
    private List<byte[]>? failedTurn;
    /// <summary>Profiles that had this turn: each gets it once.</summary>
    private readonly HashSet<string> tried = new(StringComparer.Ordinal);

    internal PanelSession(string claude, IReadOnlyList<string> args, Profile profile, string? session, HopperEnvironment env, Action<string> say)
        : this(claude, args, profile, session, env, say, Console.OpenStandardInput(), Console.OpenStandardOutput(), Console.OpenStandardError(),
            (p, a) =>
            {
                var (childArgs, childEnv) = PanelWrapper.Launch(p, a, env);
                return Os.Processes.StartHidden(claude, childArgs, childEnv, folder: null);
            }, p => Claude.IsLoggedIn(p, env)) { }

    internal PanelSession(string claude, IReadOnlyList<string> args, Profile profile, string? session, HopperEnvironment env,
        Action<string> say, Stream input, Stream output, Stream error, Func<Profile, IReadOnlyList<string>, IHiddenChild> start,
        Func<Profile, bool?> loggedIn)
    {
        this.claude = claude;
        this.args = args;
        this.profile = profile;
        // Claude makes a copy of the one that is named there, and says later which.
        this.session = args.Contains("--fork-session") ? null : session;
        this.env = env;
        this.say = say;
        this.input = input;
        this.output = output;
        this.error = error;
        this.start = start;
        this.loggedIn = loggedIn;
        echoes = args.Contains("--replay-user-messages");
        saves = !LaunchPlan.SavesNothing(args);
    }

    private SessionFiles? Files => session is { } id && owner is not null ? env.Paths.Session(id) : null;
    private static string[] State(SessionFiles f) => [f.Record, f.Busy, f.Pending, f.Ctl, f.Suggest, f.SuggestShown];

    internal int Run()
    {
        if (saves && session is { } known)
        {
            for (var end = Environment.TickCount64 + OwnerPatience; (owner = Owner.Of(known, env.Paths)) is null; Thread.Sleep(100))
            {
                if (Environment.TickCount64 < end) continue;
                say(Owner.Taken(known, env));
                return 1;
            }
            // What was asked of an earlier process on this conversation is over with it.
            FileIO.Remove(env.Paths.Session(known).Pending);
            FileIO.Remove(env.Paths.Session(known).Ctl);
        }
        if (!Spawn(args, profile))
        {
            owner?.Dispose();
            return 127;
        }
        try
        {
            Publish();
            Log("run", from: null, profile.Name, session is null ? "start" : "resume");
            StartThread(PumpStdin);
            var nextIdleCheck = Environment.TickCount64 + 2000;
            while (child is { } current)
            {
                List<byte[]> held = [];
                var swapped = false;
                long? endAsked = null;
                while (!swapped)
                {
                    var hasLine = current.Output.TryTake(out var line, 100);
                    if (hasLine)
                    {
                        swapped = Handle(line!, held) || child != current;
                    }
                    else if (current.Output.IsCompleted && current.Process.HasExited)
                        break;
                    if (swapped) continue;

                    var now = Environment.TickCount64;
                    long? closed;
                    double grace;
                    lock (gate) (closed, grace) = (stdinClosed, busy ? TurnGrace : EndGrace.TotalMilliseconds);
                    if (closed is { } at && now - Math.Max(at, current.Started) >= grace && !current.Process.HasExited)
                    {
                        if (endAsked is null) { current.Process.Terminate(); endAsked = now; }
                        else if (now - endAsked >= EndGrace.TotalMilliseconds) current.KillLeftovers();
                    }
                    // The primary process can exit with descendants still holding the pipes open.
                    if (current.Process.HasExited && !current.Output.IsCompleted) current.KillLeftovers();
                    if (now < nextIdleCheck) continue;
                    nextIdleCheck = now + 2000;
                    if (!hasLine && closed is null && !current.Process.HasExited) swapped = TurnEnd() || child != current;
                }
                if (swapped) continue;
                foreach (var line in held) Emit(line);
                foreach (var line in failedTurn ?? []) Emit(line);
                if (switching is not null && session is { } id) SayResume(id);
                return current.Process.Wait() ?? 1;
            }
            return 127;
        }
        finally
        {
            lock (gate) finished = true;
            child?.End();
            if (Files is { } f) Array.ForEach(State(f), FileIO.Remove);
            owner?.Dispose();
        }
    }

    // MARK: Claude to extension

    private bool Handle(byte[] line, List<byte[]> held)
    {
        if (line[^1] != (byte)'\n')
        {
            if (held.Count == 0) Emit(line);
            else held.Add(line);
            return false;
        }
        foreach (var (name, own) in renamed) line = Replaced(line, name, own);
        var obj = FileIO.JsonObject(line);
        var type = FileIO.Str(obj, "type");
        if (type == "control_response" && FileIO.Obj(obj, "response") is { } response &&
            FileIO.Str(response, "request_id") is { } id && swallowIDs.Remove(id))
        {
            // This one comes before the conversation is loaded, so for a turn that is done again it proves nothing.
            if (swallowIDs.Count == 0 && switching is { ReplayTurn: false }) ConfirmMove();
            return false;
        }
        var init = type == "system" && FileIO.Str(obj, "subtype") == "init";
        var message = type == "user" && IsMessage(obj);
        lock (gate)
        {
            // Each of these belongs to a turn, also to one Claude started by itself. A subagent in the background goes on without one.
            var works = init || (type is "assistant" or "stream_event" && FileIO.Str(obj, "parent_tool_use_id") is null)
                || (type == "command_lifecycle" && FileIO.Str(obj, "state") == "started");
            if (works) working = true;
            if (works || message) TurnRuns();
            else if (pickUpSince is not null) pickUpSince = Environment.TickCount64;
            if (type == "command_lifecycle" && FileIO.Str(obj, "state") is "completed" or "cancelled" or "discarded" or "refused") Over(FileIO.Str(obj, "command_uuid"));
        }
        if (type != "control_response") ConfirmMove();
        if (init)
        {
            lock (gate)
                if (FileIO.Str(obj, "session_id") is { } announced && announced != session) GoOnWith(announced);
            if (swallowInit) { swallowInit = false; return false; }
        }
        if (message)
        {
            lock (gate)
            {
                if (swallowEcho) { swallowEcho = false; return false; }
                TakenUp(line, obj!);
            }
            // Also behind the news of a limit, where Claude Code writes it: the panel gets it now, since the one of the next profile is swallowed.
            Emit(line);
            return false;
        }

        if (type == "rate_limit_event" && FileIO.Obj(obj, "rate_limit_info") is { } info)
        {
            if (!profile.IsGateway && OneShot.Limits(info, FileIO.Now()) is { } limits)
            {
                FileIO.Try(() => LimitStore.Write(limits, profile.Name, env.Paths));
                Alerts.Usage(profile.Name, env);
            }
            if (FileIO.Str(info, "status") == "rejected") { held.Add(line); return false; }
        }
        if (type != "result")
        {
            if (held.Count == 0) Emit(line);
            else held.Add(line);
            return false;
        }

        var now = FileIO.Now();
        var attempt = new OneShot.Attempt();
        foreach (var previous in held) attempt.Read(Encoding.UTF8.GetString(previous), now);
        attempt.Read(Encoding.UTF8.GetString(line), now);
        var failure = OneShot.Classify(attempt, now);
        string? trigger = null;
        if (failure is OneShot.Failure.Limit or OneShot.Failure.Credits or OneShot.Failure.Login)
        {
            OneShot.MarkFull(profile, failure, attempt, env.Paths, now);
            trigger = failure is OneShot.Failure.Login ? "login" : failure is OneShot.Failure.Credits ? "credits" : "limit";
        }

        if (trigger is not null)
        {
            tried.Add(profile.Name);
            bool canReplay;
            lock (gate) canReplay = asked is not null || unread.Count > 0;
            if (canReplay && MoveAfterFailure(trigger, replayTurn: true))
            {
                failedTurn = [.. held, line];
                return true;
            }
        }

        failedTurn = null;
        foreach (var previous in held) Emit(previous);
        held.Clear();
        Emit(line);
        bool answered;
        lock (gate)
        {
            answered = asked is null && unread.Count == 0;
            // Several messages can be answered in one turn. An older Claude Code names the last one only.
            var ids = FileIO.Arr(obj, "user_message_uuids")?.Select(i => i is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).ToList() ?? [];
            ids.Add(FileIO.Str(obj, "user_message_uuid"));
            unread.RemoveAll(m => FileIO.Str(m.Message, "uuid") is { } id && ids.Contains(id));
            asked = null;
            working = false;
            if (unread.Count > 0) pickUpSince = Environment.TickCount64;
            else TurnIsOver();
        }
        if (trigger is not null)
        {
            // A turn Claude started by itself: there is no message to send again.
            if (answered && MoveAfterFailure(trigger, replayTurn: false)) return true;
            say($"{profile.Name} cannot go on ({trigger}) and {(saves ? "no profile has room" : "this run is not saved, so it cannot move")}");
        }
        tried.Clear();
        return TurnEnd();
    }

    private void TurnRuns()
    {
        pickUpSince = null;
        if (!busy && Files is { } f) FileIO.Touch(f.Busy);
        busy = true;
    }

    /// <summary>Claude took a message up. It is known by its id, else by its text; an older extension sends none, and then it is the first that waits.</summary>
    private void TakenUp(byte[] line, JsonObject echo)
    {
        var id = FileIO.Str(echo, "uuid");
        var at = unread.FindIndex(m => id is not null && FileIO.Str(m.Message, "uuid") == id);
        if (at < 0) at = unread.FindIndex(m => JsonNode.DeepEquals(FileIO.Obj(m.Message, "message"), FileIO.Obj(echo, "message")));
        if (at < 0 && unread.Count > 0 && FileIO.Str(unread[0].Message, "uuid") is null) at = 0;
        // Not one of ours: another session wrote to this one.
        asked = at < 0 ? line : unread[at].Line;
        if (at >= 0) unread.RemoveAt(at);
    }

    /// <summary>Claude is through with a message. It says so also of one that it never repeats, as when a hook refuses it, and of one that it skips.</summary>
    private void Over(string? id)
    {
        unread.RemoveAll(m => id is not null && FileIO.Str(m.Message, "uuid") == id);
        if (!echoes || working || unread.Count > 0) return;
        // No turn began for it, so no result will come.
        asked = null;
        TurnIsOver();
    }

    /// <summary>
    /// Claude names the conversation it is on: a new one, a copy, or another one than before. Its files and what waits in them go along. The record
    /// of the one before is ours to remove.
    /// </summary>
    private void GoOnWith(string id)
    {
        var (before, held) = (Files, owner);
        session = id;
        owner = saves ? Owner.Of(id, env.Paths) : null;
        if (before is { } old)
        {
            if (Files is { } f)
                foreach (var (from, to) in new[] { (old.Pending, f.Pending), (old.Ctl, f.Ctl), (old.Hold, f.Hold), (old.Suggest, f.Suggest) })
                    FileIO.Try(() => Os.Files.Take(from, to));
            Array.ForEach(State(old), FileIO.Remove);
        }
        held?.Dispose();
        if (busy && Files is { } now) FileIO.Touch(now.Busy);
        Publish();
    }

    private void TurnIsOver()
    {
        busy = false;
        pickUpSince = null;
        if (Files is { } f) FileIO.Remove(f.Busy);
    }

    /// <summary>What the user wrote; results of tools are of type <c>user</c> too.</summary>
    private static bool IsMessage(JsonObject? obj) => FileIO.Str(obj, "parent_tool_use_id") is null
        && FileIO.Arr(FileIO.Obj(obj, "message"), "content")?.OfType<JsonObject>().Any(b => FileIO.Str(b, "type") == "tool_result") != true;

    private bool MoveAfterFailure(string trigger, bool replayTurn)
    {
        if (!saves) return false;
        while (NextProfile([.. tried, profile.Name]) is { } next)
        {
            if (Move(next, trigger, replayTurn)) return true;
            if (!refused.Contains(next.Name)) break;
        }
        return false;
    }

    /// <summary>One that cannot be read must not end the conversation.</summary>
    private HopperConfig Config => HopperConfig.Known(env.Paths) ?? new();

    private bool TurnEnd()
    {
        // A file that is busy is looked at again in 2 seconds. It must not end the conversation.
        try { return AtTurnEnd(); }
        catch (Exception e) when (FileIO.IsFileError(e)) { return false; }
    }

    private bool AtTurnEnd()
    {
        SessionFiles f;
        lock (gate)
        {
            if (pickUpSince is { } since && Environment.TickCount64 - since >= PickUpGrace) TurnIsOver();
            if (busy || switching is not null || child is null || Files is not { } files) return false;
            f = files;
        }
        var config = Config;
        var cur = profile;
        var (now, queued) = (Supervisor.Asked(f.Ctl, f), Supervisor.Asked(f.Pending, f));
        if ((now ?? queued) is { } request)
        {
            var path = now is null ? f.Pending : f.Ctl;
            var to = request.To == PendingMove.Anywhere ? NextProfile([cur.Name]) : config.Profile(request.To);
            if (Supervisor.Take(path, f, request) is null || to is null || to.Name == cur.Name) return false;
            if (Move(to, request.Trigger, replayTurn: false))
            {
                // The one that was queued before "move now" is replaced by it.
                if (now is not null && queued is not null) Supervisor.Take(f.Pending, f, queued);
                return true;
            }
            if (child is not null && !refused.Contains(to.Name) && !FileIO.Exists(path)) FileIO.Try(() => FileIO.Encode(request, path));
            return false;
        }

        var held = FileIO.Exists(f.Hold) || FileIO.Exists(env.Paths.HoldAll);
        var order = PanelWrapper.Usable(config, env, refused, loggedIn);
        var policy = Policy.Load(config, env.Paths, FileIO.Now());
        switch (policy.Evaluate(cur, order, held))
        {
            case Decision.AutoMove(var target, _) when config.Profile(target) is { } to:
                return Move(to, "auto", replayTurn: false);
            case Decision.Suggest(var target, var percent):
                var old = FileIO.Decode<Suggestion>(f.Suggest);
                // Dismissing a suggestion without a target covers every profile.
                if (old?.Dismissed != true || (old.To is not null && old.To != target))
                {
                    var paused = policy.Paused(cur.Name);
                    var better = !paused && policy.IsBetter(target, cur, order);
                    FileIO.Try(() => FileIO.Encode(new Suggestion(cur.Name, target, percent,
                        paused ? "paused" : better ? Suggestion.Better : "threshold", detail: better ? policy.SlotKind(cur) : null), f.Suggest));
                }
                break;
        }
        return false;
    }

    private Profile? NextProfile(HashSet<string> excluding)
    {
        var config = Config;
        return Policy.Load(config, env.Paths, FileIO.Now()).Pick(PanelWrapper.Usable(config, env, excluding.Union(refused).ToHashSet(StringComparer.Ordinal), loggedIn));
    }

    // MARK: Moving

    private bool Move(Profile to, string trigger, bool replayTurn)
    {
        if (!to.IsGateway && loggedIn(to) == false)
        {
            refused.Add(to.Name);
            say(Claude.NotLoggedIn(to, env) + ", not moving there");
            return false;
        }
        if (!Profiles.SamePath(Projects(profile), Projects(to)))
        {
            refused.Add(to.Name);
            say($"{to.Name}: projects/ is not shared with {profile.Name}, not moving there");
            return false;
        }

        lock (gate)
        {
            if (session is not { } id || owner is null || child is not { } old || (!replayTurn && busy)) return false;
            var from = profile.Name;
            old.End();
            child = null;
            if (!Spawn(PanelWrapper.ResumeArgs(args, id), to))
            {
                SayResume(id);
                return false;
            }
            profile = to;
            switching = (from, trigger, replayTurn);
            swallowIDs.Clear();
            swallowInit = replayTurn;
            // One it had not taken up yet was not repeated to the panel either: that echo passes.
            swallowEcho = replayTurn && echoes && asked is not null;
            foreach (var (requestId, _, line) in setup)
            {
                swallowIDs.Add(requestId);
                child!.Send(line);
            }
            working = false;
            if (replayTurn && asked is not null) child!.Send(Anew(asked, FileIO.JsonObject(asked)));
            // The old one had not taken these up: they end with it. After a limit it may have begun with one, and failed again.
            foreach (var (line, message) in unread) child!.Send(replayTurn ? Anew(line, message) : line);
            if (unread.Count > 0) TurnRuns();
            if (stdinClosed is not null) child!.CloseInput();
            if (Files is { } f) FileIO.Remove(f.Suggest);
            return true;
        }

        string Projects(Profile p) => Path.Combine(p.ExportConfigDir ? p.Dir : Path.Combine(env.Home, ".claude"), "projects");
    }

    private byte[] Anew(byte[] line, JsonObject? message)
    {
        if (FileIO.Str(message, "uuid") is not { Length: > 0 } own) return line;
        var name = Guid.NewGuid().ToString();
        renamed.Add((name, own));
        return Replaced(line, own, name);
    }

    /// <summary>Latin-1 keeps every byte as it is.</summary>
    private static byte[] Replaced(byte[] line, string from, string to) =>
        line.AsSpan().IndexOf(Encoding.UTF8.GetBytes(from)) < 0 ? line
            : Encoding.Latin1.GetBytes(Encoding.Latin1.GetString(line).Replace(from, to, StringComparison.Ordinal));

    private bool Spawn(IReadOnlyList<string> childArgs, Profile target)
    {
        try { child = new ChildPipes(start(target, childArgs), error); return true; }
        catch (HopperException e) { say($"cannot run {claude}: {e.Message}"); return false; }
    }

    private void ConfirmMove()
    {
        if (switching is not { } move) return;
        switching = null;
        lock (gate) Publish();
        Log("switch", move.From, profile.Name, move.Trigger);
        say($"moved this conversation from {move.From} to {profile.Name} ({move.Trigger})");
    }

    private void SayResume(string id) => say($"session kept. Continue later:  sessionhopper --resume {id}");

    // MARK: Extension to Claude

    private void PumpStdin()
    {
        try
        {
            foreach (var line in Lines(input))
            {
                var obj = FileIO.JsonObject(line);
                lock (gate)
                {
                    if (finished || child is null) return;
                    if (FileIO.Str(obj, "type") == "user" && line[^1] == (byte)'\n')
                    {
                        if (echoes) unread.Add((line, obj)); else asked = line;
                        busy = true;
                        if (Files is { } f) FileIO.Touch(f.Busy);
                        child.Send(line);
                        continue;
                    }
                    Remember(line, obj);
                    // The user takes a waiting message back, or stops one: Claude may know it under its new name.
                    var request = FileIO.Obj(obj, "request");
                    var subtype = FileIO.Str(request, "subtype");
                    if (subtype == "cancel_async_message" && FileIO.Str(request, "message_uuid") is { } id)
                        unread.RemoveAll(m => FileIO.Str(m.Message, "uuid") == id);
                    var named = line;
                    if (subtype is "cancel_async_message" or "interrupt")
                        for (var i = renamed.Count - 1; i >= 0; i--) named = Replaced(named, renamed[i].Own, renamed[i].Name);
                    child.Send(named);
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        finally
        {
            lock (gate)
            {
                stdinClosed = Environment.TickCount64;
                if (!finished) child?.CloseInput();
            }
        }
    }

    private void Remember(byte[] line, JsonObject? obj)
    {
        if (FileIO.Str(obj, "type") != "control_request" || FileIO.Str(obj, "request_id") is not { } id ||
            FileIO.Str(FileIO.Obj(obj, "request"), "subtype") is not { } subtype ||
            (subtype != "initialize" && !subtype.StartsWith("set_", StringComparison.Ordinal)) || line[^1] != (byte)'\n')
            return;
        if (subtype != "initialize") setup.RemoveAll(item => item.Subtype == subtype);
        setup.Add((id, subtype, line));
    }

    // MARK: State

    private void Emit(byte[] line)
    {
        output.Write(line);
        output.Flush();
    }

    private void Publish()
    {
        if (session is not { } id || Files is not { } f || child is not { } current) return;
        var pid = Environment.ProcessId;
        FileIO.Try(() => FileIO.Encode(new SessionRecord(id, id, pid, current.Process.Pid, profile.Name,
            Environment.CurrentDirectory, FileIO.IsoNow(), Os.Processes.StartTime(pid)), f.Record));
    }

    private void Log(string type, string? from, string? to, string trigger)
    {
        var e = new HopperEvent(type, session, Environment.CurrentDirectory, from, to, trigger, "vscode",
            profiles: type == "switch" ? EventLog.Samples(Config, env.Paths, FileIO.Now()) : null);
        EventLog.Append(e, env.Paths);
        Alerts.Event(e, env);
    }

    // Both readers stay independent of the protocol loop, which can wait for Claude to end.
    private sealed class ChildPipes
    {
        internal IHiddenChild Process { get; }
        internal long Started { get; } = Environment.TickCount64;
        internal BlockingCollection<byte[]> Output { get; } = new(64);
        private readonly BlockingCollection<byte[]> input = new();
        private readonly CancellationTokenSource discard = new();
        private readonly Thread reader, writer, errors;
        private bool killed;

        internal ChildPipes(IHiddenChild process, Stream error)
        {
            Process = process;
            reader = StartThread(() =>
            {
                try
                {
                    foreach (var line in Lines(process.Output, discard.Token)) Output.Add(line, discard.Token);
                }
                catch (OperationCanceledException)
                {
                    try { process.Output.CopyTo(Stream.Null); }
                    catch (IOException) { }
                }
                catch (IOException) { }
                finally { Output.CompleteAdding(); }
            });
            errors = StartThread(() =>
            {
                try
                {
                    var buffer = new byte[8192];
                    while (process.Error.Read(buffer) is > 0 and var length)
                    {
                        try { error.Write(buffer, 0, length); error.Flush(); }
                        catch (IOException) { error = Stream.Null; }
                    }
                }
                catch (IOException) { }
            });
            writer = StartThread(() =>
            {
                try
                {
                    foreach (var line in input.GetConsumingEnumerable()) process.Input.Write(line);
                }
                catch (Exception e) when (e is IOException or ObjectDisposedException) { }
                finally
                {
                    try { process.Input.Dispose(); }
                    catch (IOException) { }
                }
            });
        }

        internal void Send(byte[] line) => input.Add(line);
        internal void CloseInput() => input.CompleteAdding();

        internal void KillLeftovers()
        {
            if (killed) return;
            killed = true;
            Process.Kill();
        }

        internal void End()
        {
            // Discard retired stdout while draining it. A full pipe can keep Claude from handling the end request.
            discard.Cancel();
            var running = !Process.HasExited;
            if (running) Process.Terminate();
            CloseInput();
            if (running && Process.Wait(EndGrace) is null) KillLeftovers();
            if (!reader.Join(50) || !errors.Join(50) || !writer.Join(50)) KillLeftovers();
            Process.Wait();
            reader.Join();
            errors.Join();
            writer.Join();
            Process.Dispose();
            Output.Dispose();
            input.Dispose();
            discard.Dispose();
        }
    }

    private static Thread StartThread(ThreadStart work)
    {
        var thread = new Thread(work) { IsBackground = true };
        thread.Start();
        return thread;
    }

    /// <summary>Keep stream bytes, including CRLF and the final fragment if the writer stops mid-line.</summary>
    private static IEnumerable<byte[]> Lines(Stream stream, CancellationToken stop = default)
    {
        var buffer = new byte[8192];
        using var pending = new MemoryStream();
        while (true)
        {
            stop.ThrowIfCancellationRequested();
            var count = stream.Read(buffer);
            if (count == 0) break;
            for (var start = 0; start < count;)
            {
                var newline = Array.IndexOf(buffer, (byte)'\n', start, count - start);
                var end = newline < 0 ? count : newline + 1;
                pending.Write(buffer, start, end - start);
                start = end;
                if (newline < 0) continue;
                yield return pending.ToArray();
                pending.SetLength(0);
            }
        }
        if (pending.Length > 0) yield return pending.ToArray();
    }
}
