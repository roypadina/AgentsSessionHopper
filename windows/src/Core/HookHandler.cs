using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using SessionHopper.Platform;
using System.Text.Json.Nodes;

namespace SessionHopper;

public static class HookHandler
{
    public const string AgentNotice =
        "[sessionhopper] The user asked to continue this conversation on another of their Claude accounts. "
        + "The move happens when this turn ends and no background work is left, with nothing lost. Get to a "
        + "clean stopping point: finish the step you are on, do not start new subagents or background jobs, let "
        + "the ones already running finish, then end your turn. The session resumes on the other account by "
        + "itself. Do not mention this unless the user asks.";

    internal static readonly HashSet<string> LoginErrors = new(StringComparer.Ordinal)
    {
        "authentication_failed", "oauth_org_not_allowed", "account_on_hold",
    };

    public static string? Handle(byte[] input, HopperEnvironment env, string? installedProfile)
    {
        try
        {
            return HandleEvent(input, env, installedProfile);
        }
        catch (Exception)
        {
            // Claude Code must be able to keep going even when the hook failed.
            return null;
        }
    }

    private static string? HandleEvent(byte[] input, HopperEnvironment env, string? installedProfile)
    {
        var ev = FileIO.JsonObject(input);
        if (FileIO.Str(ev, "hook_event_name") is not { } name) return null;
        if (env.CurrentSessionID is not { } poolId)
        {
            if (installedProfile is not null && name == "StopFailure" && FileIO.Str(ev, "error") == "rate_limit")
                EventLog.Append(new HopperEvent("limit", session: FileIO.Str(ev, "session_id"), cwd: FileIO.Str(ev, "cwd"),
                    from: installedProfile, trigger: "limit", source: "hook", detail: FileIO.Str(ev, "error_details")), env.Paths);
            return null;
        }
        // The copy injected with --settings does the work in a supervised session.
        if (installedProfile is not null) return null;

        var files = env.Paths.Session(poolId);
        var token = env.Vars.GetValueOrDefault("SESSIONHOPPER_LAUNCH");
        if (Conversations.IsOver(files, token)) return null;
        var conversation = Conversations.Of(files);
        var sid = FileIO.Str(ev, "session_id");
        var guarded = env.Vars.GetValueOrDefault(IdleGuard.ScopeVar) == "1";
        if (name == "SessionStart")
        {
            var source = FileIO.Str(ev, "source");
            // `/resume` inside Claude Code goes on with another conversation, `--resume` with the same one. `/fork` starts a copy in the background,
            // a process of its own, which may later be started again with `--resume`: that one is not followed.
            var moved = sid is not null && source switch
            {
                "clear" => true,
                "fork" or "resume" when sid != conversation => FileIO.Decode<SessionRecord>(files.Record) is not { Child: > 0 } || FromOurs(files),
                _ => false,
            };
            if (!Conversations.Follow(files, env.Paths, token, moved ? sid : null)) return null;
            if (moved)
            {
                // A new conversation has no request yet.
                if (guarded)
                    GuardStore.Update(files, env.Paths, (ref GuardState state) =>
                        state = new GuardState { Off = state.Off, Since = FileIO.Now() });
            }
            return SessionContext(env);
        }
        var agent = FileIO.Str(ev, "agent_id");
        if (sid is not null && sid != conversation)
        {
            // A nested Claude process may have inherited our environment. From our own one it means that its new conversation could not be written down.
            // The end of one says nothing about where the session is: that of the conversation just left can come after the start of the next.
            if (agent is not null || !FromOurs(files)
                || (name != "SessionEnd" && !Conversations.Follow(files, env.Paths, token, sid))) return null;
        }
        switch (name)
        {
            case "UserPromptSubmit":
                FileIO.Touch(files.Busy);
                FileIO.Remove(files.Interrupted);
                FileIO.Remove(files.Owed);
                // A guard check does not count as user work for warm-up.
                if (!(FileIO.Str(ev, "prompt") ?? "").StartsWith("<task-notification>\n<summary>Stop hook feedback", StringComparison.Ordinal))
                    Warmup.RecordPrompt(env, interactive: true, profile: env.Vars.GetValueOrDefault("SESSIONHOPPER_PROFILE"));
                if (guarded && agent is null) GuardPrompt(files, ev!, env);
                return agent is null ? Notice(files, name) : null;
            case "PostToolUse":
                return agent is null ? Notice(files, name) : null;
            case "Stop":
                SaveJobs(files, Transcripts.Objects(FileIO.Arr(ev, "background_tasks")) ?? [],
                    keepEmpty: false, skipAgent: false, agent);
                SaveCrons(files, Transcripts.Objects(FileIO.Arr(ev, "session_crons")) ?? []);
                FileIO.Remove(files.Interrupted);
                FileIO.Remove(files.Busy);
                break;
            case "SubagentStop":
                // Older Claude Code versions omit these lists. Keep the last reported lists in that case.
                if (Transcripts.Objects(FileIO.Arr(ev, "background_tasks")) is { } tasks)
                    SaveJobs(files, tasks, keepEmpty: true, skipAgent: true, agent);
                if (Transcripts.Objects(FileIO.Arr(ev, "session_crons")) is { } crons)
                    SaveCrons(files, crons);
                break;
            case "StopFailure":
                FileIO.Touch(files.Interrupted);
                var error = FileIO.Str(ev, "error");
                if (error == "rate_limit")
                    FileIO.Try(() => FileIO.Write(FileIO.Str(ev, "error_details") ?? "rate_limit", files.Limited));
                else if (error is not null && LoginErrors.Contains(error))
                    FileIO.Try(() => FileIO.Write(error, files.LoginFailed));
                // The supervisor may move as soon as busy is gone. Publish the stop first.
                FileIO.Remove(files.Busy);
                break;
            // Not when we ended it ("other"), and not at /clear and /resume.
            case "SessionEnd" when FileIO.Str(ev, "reason") is "prompt_input_exit" or "logout":
                FileIO.Touch(files.Leaving);
                break;
        }
        return null;
    }

    /// <summary>The Claude Code we started runs this hook, not one that it started itself.</summary>
    private static bool FromOurs(SessionFiles files) => FileIO.Decode<SessionRecord>(files.Record)?.Child == Os.Processes.Parent;

    private static void SaveJobs(SessionFiles files, JsonObject[] tasks, bool keepEmpty, bool skipAgent, string? agent)
    {
        var running = tasks.Where(task => (FileIO.Str(task, "status") ?? "running") is "running" or "pending")
            .Where(task => (!skipAgent || FileIO.Str(task, "id") != agent) && !IsPluginMonitor(task))
            .Select(Describe);
        var jobs = string.Concat(running);
        // An empty job file gives the supervisor time to observe a continuation.
        if (jobs.Length == 0 && !keepEmpty) FileIO.Remove(files.Jobs);
        else FileIO.Try(() => FileIO.Write(jobs, files.Jobs));
    }

    private static void SaveCrons(SessionFiles files, JsonObject[] crons)
    {
        if (crons.Length == 0) FileIO.Remove(files.Crons);
        else FileIO.Try(() => FileIO.Write(string.Concat(crons.Select(DescribeCron)), files.Crons));
    }

    internal static void GuardPrompt(SessionFiles files, JsonObject ev, HopperEnvironment env)
    {
        FileIO.Remove(files.Wake);
        FileIO.Remove(files.Woke);
        var prompt = FileIO.Str(ev, "prompt") ?? "";
        if (prompt.StartsWith("[sessionhopper]", StringComparison.Ordinal) || prompt.StartsWith("<task-notification>", StringComparison.Ordinal))
            return;

        // Only the supervisor can tell from the transcript whether a prompt is a new request.
        var candidate = new GuardState.Candidate(FileIO.Str(ev, "prompt_id"), FileIO.Now());
        GuardStore.Update(files, env.Paths, (ref GuardState state) => state.CandidatePrompt = candidate);
    }

    public static int GuardWait(byte[] input, HopperEnvironment env)
    {
        try
        {
            if (env.Vars.GetValueOrDefault(IdleGuard.ScopeVar) != "1" || env.CurrentSessionID is not { } poolId
                || FileIO.JsonObject(input) is not { } ev || ev.ContainsKey("agent_id")) return 0;

            var files = env.Paths.Session(poolId);
            var token = env.Vars.GetValueOrDefault("SESSIONHOPPER_LAUNCH") ?? "";
            bool Current() => FileIO.ReadString(files.Launch) == token && FileIO.Exists(files.Record);
            if (!Current() || FileIO.Decode<SessionRecord>(files.Record) is not { } record) return 0;
            if (FileIO.Str(ev, "hook_event_name") != "SessionStart" && FileIO.Str(ev, "session_id") is { } id
                && id != Conversations.Of(files)) return 0;

            var me = FormattableString.Invariant($"{Environment.ProcessId} {token}");
            var parentAlive = Os.Processes.WatchParent();
            FileIO.Try(() => FileIO.Write(me, files.Waiter));
            // The supervisor may have cleaned up between the check and registration.
            if (!FileIO.Exists(files.Record))
            {
                FileIO.Remove(files.Waiter);
                return 0;
            }

            var poll = double.TryParse(env.Vars.GetValueOrDefault("SESSIONHOPPER_GUARD_POLL"),
                NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ? seconds : 1;
            while (FileIO.ReadString(files.Waiter) == me && Current() && FileIO.IsAlive(record.Pid, record.PidStart) && parentAlive())
            {
                // Read before claiming: a racing UserPromptSubmit can delete the claimed file.
                if (!FileIO.Exists(files.Busy) && FileIO.ReadString(files.Wake) is { } text && Os.Files.Take(files.Wake, files.Woke))
                {
                    Console.Error.Write(text);
                    return 2;
                }
                Thread.Sleep(TimeSpan.FromSeconds(poll));
            }
        }
        catch (Exception)
        {
            // A failed waiter must leave Claude Code alone.
        }
        return 0;
    }

    // A declared monitor restarts on resume. A tool invocation of the same script with its own arguments is still work.
    internal static bool IsPluginMonitor(JsonObject task)
    {
        if (FileIO.Str(task, "type") != "monitor" || FileIO.Str(task, "command") is not { } command) return false;
        foreach (Match path in MonitorPath.Matches(command))
        {
            var nativePath = path.Groups["path"].Value.Replace('\\', Path.DirectorySeparatorChar)
                .Replace('/', Path.DirectorySeparatorChar);
            for (var root = Path.GetDirectoryName(nativePath); !string.IsNullOrEmpty(root); root = Path.GetDirectoryName(root))
            {
                var manifest = Path.Combine(root, "monitors", "monitors.json");
                if (Os.Files.Read(manifest) is not { } data) continue;
                JsonArray? declared;
                try { declared = JsonNode.Parse(data) as JsonArray; }
                catch (JsonException) { return false; }
                return Transcripts.Objects(declared)?.Any(item => MatchesMonitor(command, FileIO.Str(item, "command"), root)) == true;
            }
        }
        return false;
    }

    private static readonly Regex MonitorPath = new("""
        (?:\A|[\s=])(?:(?<quote>["'])(?<path>(?:[a-zA-Z]:[/\\]|[/\\])[^\r\n]*?)\k<quote>|(?<path>(?:[a-zA-Z]:[/\\]|[/\\])[^\s"']*))
        """, RegexOptions.CultureInvariant);

    private static bool MatchesMonitor(string command, string? declared, string root)
    {
        if (declared is null) return false;
        const string placeholder = "${CLAUDE_PLUGIN_ROOT}";
        var expanded = declared.Replace(placeholder, root, StringComparison.Ordinal);
        if (expanded == command) return true;

        // Allow either separator within the expanded script path. Keep the rest of the command exact.
        var start = declared.IndexOf(placeholder, StringComparison.Ordinal);
        if (start < 0 || expanded.Length != command.Length) return false;
        var end = start + root.Length;
        var quote = start > 0 && declared[start - 1] is '\'' or '"' ? declared[start - 1] : (char?)null;
        while (end < expanded.Length && (quote is { } q ? expanded[end] != q : !char.IsWhiteSpace(expanded[end]))) end++;
        return expanded.AsSpan(0, start).SequenceEqual(command.AsSpan(0, start))
            && expanded[start..end].Replace('\\', '/') == command[start..end].Replace('\\', '/')
            && expanded.AsSpan(end).SequenceEqual(command.AsSpan(end));
    }

    internal static string Describe(JsonObject task)
    {
        var kind = FileIO.Str(task, "type") ?? "task";
        var what = FileIO.Str(task, "description") ?? FileIO.Str(task, "command") ?? FileIO.Str(task, "agent_type") ?? "";
        var id = FileIO.Str(task, "id") ?? "";
        return string.Join(' ', new[] { kind, id, "-", ShortDescription(what) }.Where(part => part.Length > 0)) + "\n";
    }

    internal static string? SessionContext(HopperEnvironment env)
    {
        if (env.Vars.GetValueOrDefault("SESSIONHOPPER_PROFILE") is not { } profile
            || HopperConfig.Known(env.Paths) is not { } config) return null;
        var order = string.Join(", ", config.Profiles.Select(p => p.Name));
        var text = $"This session runs under AgentsSessionHopper on profile {profile} (profiles in order: {order}). "
            + "Near a usage limit it may move to another of the user's own Claude accounts; the conversation continues there. "
            + "For usage, switching or holding, use the sessionhopper skill or run `" + Words.Command + " help`.";
        if (env.Vars.GetValueOrDefault(IdleGuard.ScopeVar) == "1")
        {
            text += " When all the work is finished, run `" + Words.Command + " guard done \"<what you finished>\"` before you end your turn. "
                + "Run `guard wait \"<what you need>\"` only when the user must answer or act, never for a pause you chose yourself. "
                + "Otherwise the guard may ask whether work is left.";
        }
        if (config.SessionRules?.Trim() is { Length: > 0 } rules)
            text += "\n\nThe user's rules for sessions under AgentsSessionHopper:\n" + rules;
        return new JsonObject { ["hookSpecificOutput"] = Context("SessionStart", text) }.ToJsonString(CoreJson.Compact.Options);
    }

    internal static string DescribeCron(JsonObject cron)
    {
        var schedule = FileIO.Str(cron, "schedule") ?? "?";
        var prompt = ShortDescription(FileIO.Str(cron, "prompt") ?? "");
        return $"{schedule}{(FileIO.Bool(cron, "recurring") == true ? " (recurring)" : "")} - {prompt}\n";
    }

    internal static string? Notice(SessionFiles files, string @event)
    {
        var output = new JsonObject();
        if (FileIO.Decode<PendingMove>(files.Pending) is { } pending && !FileIO.Exists(files.Warned))
        {
            // A wind-down notice to the agent owes a continue prompt. A park notice is for the user.
            FileIO.Try(() => FileIO.Write(pending.To == PendingMove.Park ? "user" : "agent", files.Warned));
            if (pending.To == PendingMove.Park)
            {
                output["systemMessage"] = pending.Trigger == "paused"
                    ? "[sessionhopper] This account is paused and no other has room: the session ends when this turn ends. Resume it later or on another profile."
                    : "[sessionhopper] This account is past its limit threshold: the session ends when this turn ends, so it does not run into paid usage. Resume it later or on another profile.";
            }
            else
            {
                output["hookSpecificOutput"] = Context(@event, AgentNotice);
                var target = pending.To == PendingMove.Anywhere ? "the next profile with room" : pending.To;
                output["systemMessage"] = $"[sessionhopper] This conversation moves to {target} when this turn ends.";
            }
        }
        else if (FileIO.Decode<Suggestion>(files.Suggest) is { Dismissed: false } suggestion && !FileIO.Exists(files.SuggestShown))
        {
            FileIO.Touch(files.SuggestShown);
            output["systemMessage"] = SuggestionText(suggestion) + " To continue this conversation there when the turn ends, run: ! sessionhopper switch";
        }
        return output.Count == 0 ? null : output.ToJsonString(CoreJson.Compact.Options);
    }

    public static string SuggestionText(Suggestion suggestion)
    {
        if (suggestion.Reason == Suggestion.Better && suggestion.To is { } to)
            return $"[sessionhopper] {to} has room again. This session runs on {suggestion.From} ({suggestion.Detail ?? "fallback"}).";

        var percent = suggestion.Percent is { } value
            ? " (" + Math.Round(value, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture) + "%)" : "";
        var head = suggestion.Reason switch
        {
            "login" => $"{suggestion.From} can't run: its Claude login expired (sessionhopper login {suggestion.From}).",
            "limit" => $"{suggestion.From} hit its usage limit{(suggestion.Detail is { } detail ? $" ({detail})" : "")}.",
            "paused" => $"{suggestion.From} is paused.",
            _ => $"{suggestion.From} is near its usage limit{percent}.",
        };
        return "[sessionhopper] " + head + (suggestion.To is { } target ? $" {target} has room." : "");
    }

    private static JsonObject Context(string name, string text) => new()
    {
        ["hookEventName"] = name,
        ["additionalContext"] = text,
    };

    private static string ShortDescription(string text)
    {
        var characters = new StringInfo(Transcripts.CollapseWhitespace(text));
        return characters.LengthInTextElements <= 160 ? characters.String : characters.SubstringByTextElements(0, 160);
    }
}
