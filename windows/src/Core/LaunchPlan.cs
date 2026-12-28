using System.Text.Json.Nodes;

namespace SessionHopper;

/// <summary>How the unmodified <c>claude</c> is started for a supervised session. Pure functions.</summary>
public static class LaunchPlan
{
    /// <summary>Hook events the engine listens to (https://code.claude.com/docs/en/hooks).</summary>
    public static readonly string[] HookEvents = ["SessionStart", "UserPromptSubmit", "PostToolUse", "Stop", "SubagentStop", "StopFailure"];

    /// <summary>On Windows also the end: a move takes longer there, and a session the user leaves meanwhile must not be started again.</summary>
    private static readonly string[] WindowsHookEvents = [.. HookEvents, "SessionEnd"];

    /// <summary>
    /// Passed with <c>--settings</c>, which ranks above user, project and local settings for this session only; hook arrays merge with the
    /// user's own hooks instead of replacing them (https://code.claude.com/docs/en/settings, "Settings precedence"). Our status line replaces
    /// the user's for the session and runs theirs itself (see <see cref="StatusLineBridge"/>). On Windows the text goes to
    /// <see cref="SessionFiles.Settings"/> and the path is passed: a command line there ends at 32,767 characters.
    /// </summary>
    /// <param name="caller">Settings passed to us with <c>--settings</c> (see <see cref="ExtractSettings"/>); merged in, not passed twice.</param>
    /// <param name="guardWaiter">Also the idle guard's <c>asyncRewake</c> waiter on Stop and SessionStart (<see cref="HookHandler.GuardWait"/>).</param>
    public static string SettingsJSON(string selfPath, JsonObject? userStatusLine, JsonObject? caller = null, bool guardWaiter = false) =>
        SettingsJSON(selfPath, userStatusLine, caller, guardWaiter, OperatingSystem.IsWindows());

    /// <param name="windows">
    /// Hooks as program and arguments, which need no shell and take any path. The status line knows only a command text, for Git Bash or
    /// PowerShell: there our bare name, found through the PATH of <see cref="ChildEnvironment(IReadOnlyDictionary{string, string}, Profile, string, HopperEnvironment, string?)"/>.
    /// </param>
    internal static string SettingsJSON(string selfPath, JsonObject? userStatusLine, JsonObject? caller, bool guardWaiter, bool windows)
    {
        var bin = FileIO.ShellQuote(selfPath);
        JsonObject Command(params string[] args) => windows
            ? new() { ["type"] = "command", ["command"] = selfPath, ["args"] = new JsonArray([.. args.Select(a => (JsonNode)a)]) }
            : new() { ["type"] = "command", ["command"] = $"{bin} {string.Join(' ', args)}" };

        var obj = (JsonObject?)caller?.DeepClone() ?? [];
        var hooks = (JsonObject?)FileIO.Obj(obj, "hooks")?.DeepClone() ?? [];
        foreach (var ev in windows ? WindowsHookEvents : HookEvents)
        {
            var list = (JsonArray?)FileIO.Arr(hooks, ev)?.DeepClone() ?? [];
            void Add(JsonObject hook, int timeout)
            {
                hook["timeout"] = timeout;
                list.Add((JsonNode)new JsonObject { ["hooks"] = new JsonArray(hook) });
            }
            // Claude Code waits this long for a SessionEnd hook that hangs before it ends.
            Add(Command("hook"), ev == "SessionEnd" ? 3 : 10);
            if (guardWaiter && ev is "Stop" or "SessionStart")
            {
                // Claude Code kills the waiter at `timeout` (silently); each Stop starts a new one.
                var waiter = Command("hook", "--guard-wait");
                waiter["asyncRewake"] = true;
                Add(waiter, IdleGuard.WaiterTimeout);
            }
            hooks[ev] = list;
        }
        var statusLine = new JsonObject { ["type"] = "command", ["command"] = windows ? "sessionhopper statusline" : $"{bin} statusline" };
        foreach (var key in new[] { "padding", "refreshInterval", "hideVimModeIndicator" })
            if (userStatusLine != null && userStatusLine.TryGetPropertyValue(key, out var value)) statusLine[key] = value?.DeepClone();
        obj["hooks"] = hooks;
        // shortcut: a caller's own statusLine is replaced, not chained; chain it if a tool ever sends one.
        obj["statusLine"] = statusLine;
        return FileIO.Sorted(obj);
    }

    /// <summary>
    /// Takes <c>--settings &lt;json or file&gt;</c> out of the caller's args. Claude Code reads only one of several <c>--settings</c> flags
    /// (which one changed across versions), so ours absorbs theirs: cmux passes its hooks this way. A value that is neither a JSON object nor
    /// a readable JSON file stays in the args.
    /// </summary>
    public static (List<string> Args, JsonObject? Settings) ExtractSettings(IReadOnlyList<string> args)
    {
        const string flag = "--settings";
        var rest = new List<string>();
        JsonObject? merged = null;
        for (var i = 0; i < args.Count; i++)
        {
            string? value = null;
            if (args[i] == flag && i + 1 < args.Count) value = args[i + 1];
            else if (args[i].StartsWith(flag + "=", StringComparison.Ordinal)) value = args[i][(flag.Length + 1)..];
            if (value == null || (FileIO.JsonObject(value) ?? FromFile(value)) is not { } obj) { rest.Add(args[i]); continue; }
            merged ??= [];
            var hooks = (JsonObject?)FileIO.Obj(merged, "hooks")?.DeepClone() ?? [];
            foreach (var ev in FileIO.Obj(obj, "hooks")?.Select(p => p.Key).ToList() ?? [])
            {
                var list = (JsonArray?)FileIO.Arr(hooks, ev)?.DeepClone() ?? [];
                foreach (var item in FileIO.Arr(FileIO.Obj(obj, "hooks"), ev) ?? []) list.Add(item?.DeepClone());
                hooks[ev] = list;
            }
            foreach (var (key, item) in obj) merged[key] = item?.DeepClone();
            if (hooks.Count > 0) merged["hooks"] = hooks;
            if (args[i] == flag) i++;
        }
        return (rest, merged);
    }

    /// <summary>Null also for a text that cannot be the name of a file.</summary>
    private static JsonObject? FromFile(string path)
    {
        try { return path.Length == 0 ? null : FileIO.JsonObject(FileIO.Read(Path.GetFullPath(Gateway.Expand(path)))); }
        catch (Exception e) when (FileIO.IsFileError(e) || e is ArgumentException or NotSupportedException) { return null; }
    }

    // Flags of Claude Code (https://code.claude.com/docs/en/cli-reference): with a value, which may be optional; with all the words up to the next flag;
    // without one.
    private static readonly HashSet<string> OneValue = new(StringComparer.Ordinal)
    {
        "--advisor", "--agent", "--agents", "--append-subagent-system-prompt", "--append-subagent-system-prompt-file", "--append-system-prompt",
        "--append-system-prompt-file", "--autocompact", "--correlation-id", "--debug", "-d", "--debug-file", "--effort", "--environment", "--exec",
        "--fallback-model", "--from-pr", "--input-format", "--instruction-dirs", "--json-schema", "--managed-settings", "--max-budget-usd", "--max-turns", "--metadata", "--model", "--name", "-n",
        "--output-format", "--permission-mode", "--permission-prompt-tool", "--permission-prompts", "--plugin-dir", "--plugin-url", "--ref",
        "--remote-control", "--rc", "--remote-control-session-name-prefix", "--resume", "-r", "--resume-session-at", "--session-id", "--setting-sources",
        "--settings", "--system-prompt", "--system-prompt-file", "--system-prompt-snapshot", "--teammate-mode", "--teleport", "--worktree", "-w",
    };
    private static readonly HashSet<string> ManyValues = new(StringComparer.Ordinal)
    {
        "--add-dir", "--allowedTools", "--allowed-tools", "--betas", "--channels", "--dangerously-load-development-channels", "--disallowedTools",
        "--disallowed-tools", "--file", "--mcp-config", "--tools",
    };
    private static readonly HashSet<string> NoValue = new(StringComparer.Ordinal)
    {
        "--allow-account-switch", "--allow-dangerously-skip-permissions", "--ax-screen-reader", "--bare", "--chrome", "--continue", "-c",
        "--dangerously-skip-permissions", "--disable-slash-commands", "--enable-auto-mode", "--exclude-dynamic-system-prompt-sections", "--fork-session",
        "--forward-subagent-text", "--ide", "--include-hook-events", "--include-partial-messages", "--init", "--maintenance", "--no-chrome",
        "--no-session-persistence", "--print", "-p", "--brief", "--desktop", "--replay-user-messages", "--restricted", "--safe-mode",
        "--strict-mcp-config", "--tmux", "--verbose",
    };

    /// <summary>
    /// The first prompt (<c>sessionhopper "fix the tests" --model opus</c>) belongs to the first launch only: a relaunch resumes the conversation, so
    /// sending it again would replay the task. It is every word that is not the value of a flag. No flag is ever dropped.
    /// </summary>
    // shortcut: behind a flag these lists do not know, one word counts as its value and several words as the prompt.
    public static List<string> RelaunchArgs(IReadOnlyList<string> args)
    {
        var rest = new List<string>();
        var flag = "";
        foreach (var arg in args)
        {
            // Everything behind it is the prompt, also what looks like a flag.
            if (arg == "--") break;
            if (arg.StartsWith('-') && !(OneValue.Contains(flag) && arg.Any(char.IsWhiteSpace)))
            {
                rest.Add(arg);
                flag = arg;
                continue;
            }
            var many = ManyValues.Contains(flag);
            if (many || OneValue.Contains(flag) || (flag.Length > 0 && !NoValue.Contains(flag) && !flag.Contains('=') && !arg.Any(char.IsWhiteSpace))) rest.Add(arg);
            if (!many) flag = "";
        }
        return rest;
    }

    /// <summary><see cref="OneValue"/> flags that also stand alone: a flag behind them is not their value.</summary>
    private static readonly HashSet<string> OptionalValue = new(StringComparer.Ordinal)
    {
        "--debug", "-d", "--from-pr", "--prompt-suggestions", "--remote-control", "--rc", "--resume", "-r", "--teleport", "--worktree", "-w",
    };

    /// <summary>
    /// Claude writes no conversation of this run, so nobody can damage or resume it. It takes this one spelling only; as the value of another flag or
    /// in the prompt it is just a word.
    /// </summary>
    public static bool SavesNothing(IReadOnlyList<string> args)
    {
        var isValue = false;
        foreach (var arg in args)
        {
            if (isValue) { isValue = false; continue; }
            if (arg == "--") return false;
            if (arg == "--no-session-persistence") return true;
            isValue = ManyValues.Contains(arg) || (OneValue.Contains(arg) && !OptionalValue.Contains(arg));
        }
        return false;
    }

    /// <summary>
    /// Variables Claude Code sets for its own child processes. Cleared so a session started from inside another Claude Code session behaves
    /// like one started from a plain terminal.
    /// </summary>
    public static readonly string[] Scrubbed =
    [
        "CLAUDECODE", "CLAUDE_CODE", "CLAUDE_CODE_ENTRYPOINT", "CLAUDE_CODE_SESSION_ID", "CLAUDE_CODE_PARENT_SESSION_ID",
        "CLAUDE_CODE_CHILD_SESSION", "CLAUDE_CODE_BRIDGE_SESSION_ID", "CLAUDE_CODE_EXECPATH", "CLAUDE_CODE_SSE_PORT",
    ];

    public static Dictionary<string, string> ChildEnvironment(IReadOnlyDictionary<string, string> @base, Profile profile,
        string sessionID, HopperEnvironment env, string? userStatusCommand) =>
        ChildEnvironment(@base, profile, sessionID, env, userStatusCommand, OperatingSystem.IsWindows());

    internal static Dictionary<string, string> ChildEnvironment(IReadOnlyDictionary<string, string> @base, Profile profile,
        string sessionID, HopperEnvironment env, string? userStatusCommand, bool windows)
    {
        var e = new Dictionary<string, string>(Profiles.Environment(profile, @base), windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var k in Scrubbed) e.Remove(k);
        // The supervisor checks the key before it launches a gateway profile (`Claude.IsLoggedIn`).
        if (profile.IsGateway)
        {
            try { foreach (var (k, v) in Gateway.Environment(profile, Gateway.Key(profile, env))) e[k] = v; }
            catch (Exception x) when (FileIO.IsFileError(x)) { }
        }
        Gateway.ApplyClaudeToken(ref e, profile, env);
        e["SESSIONHOPPER_SESSION_ID"] = sessionID;
        e["SESSIONHOPPER_PROFILE"] = profile.Name;
        e["SESSIONHOPPER_STATE_DIR"] = env.Paths.Root;
        e["SESSIONHOPPER_BIN"] = env.SelfPath;
        if (userStatusCommand != null) e["SESSIONHOPPER_USER_STATUSLINE"] = userStatusCommand; else e.Remove("SESSIONHOPPER_USER_STATUSLINE");
        // So that `sessionhopper` is found by our status line and by the agent, in any shell.
        if (windows && Path.GetDirectoryName(env.SelfPath) is { Length: > 0 } folder)
        {
            var path = e.GetValueOrDefault("PATH", "");
            if (path.Split(';')[0] != folder) e["PATH"] = path.Length == 0 ? folder : $"{folder};{path}";
        }
        return e;
    }

    /// <summary>
    /// The built-in continue prompt. A user's own (<see cref="HopperConfig.ContinuePrompt"/>) uses the same placeholders: <c>{reason}</c> why
    /// it stopped, <c>{jobs}</c> / <c>{crons}</c> background jobs and scheduled tasks (each with its own heading, or empty), <c>{from}</c> /
    /// <c>{to}</c> profile names. <c>[sessionhopper] </c> always goes in front.
    /// </summary>
    public const string DefaultContinuePrompt = """
        {reason}{jobs}{crons}

        Do this, in order:
        1. Re-read the end of the conversation to find exactly where you stopped.
        2. Redo the interrupted step, and restart every subagent and background job that had not finished.
        3. Carry on with the original work.
        Reply with one status line: what you restarted and what you are continuing. Only the account changed; do not ask whether to continue.
        """;

    /// <summary>
    /// Sent when a move cut work off, the last turn died on an error, or the agent was told to wind down for the move. A plain idle session
    /// resumes with no prompt, so no turn runs. An empty <paramref name="template"/> means the default.
    /// </summary>
    public static string ContinuePrompt(IReadOnlyList<string> jobs, bool limitStop, IReadOnlyList<string>? crons = null,
        bool loginFailed = false, string from = "", string to = "", string? template = null, bool jobsStale = false,
        bool windDown = false, bool schedulesOnly = false)
    {
        var reason = loginFailed
            ? "The last turn failed because that Claude account's login expired. The user's conversation was moved to another of their Claude accounts so the work can go on."
            : limitStop
            ? "The last turn stopped on a usage limit. The user moved this conversation to another of their Claude accounts so the work can go on."
            : "This conversation was moved to another of the user's Claude accounts. The move restarted Claude Code in the middle of your work, so everything that was running stopped with it.";
        var jobsHeader = jobsStale
            ? "\n\nBackground jobs at the last turn end (some may have finished since, and jobs started after it are not listed; check the conversation before restarting any):\n"
            : "\n\nBackground jobs that were still running:\n";
        static string Items(IReadOnlyList<string> list) => string.Join('\n', list.Select(i => "- " + i));
        var jobText = jobs.Count == 0 ? "" : jobsHeader + Items(jobs);
        var cronText = crons is not { Count: > 0 } ? "" : "\n\nScheduled tasks before the move (Claude Code restores most on resume; a self-paced /loop and wakeups are not). Run CronList first and re-create only what is missing:\n"
            + Items(crons);
        if (windDown && !loginFailed && !limitStop)
        {
            // shortcut: wind-down text is built in, not templated; add a second template key if a user asks.
            return "[sessionhopper] The user moved this conversation to another of their Claude accounts; the move is done. "
                + "Before it you were asked to wind down and end your turn early. Carry on from where you stopped: re-read the end "
                + "of the conversation, then continue the original work. If it was already complete, reply with one short line "
                + "saying so and stop. Only the account changed; do not ask whether to continue." + jobText + cronText;
        }
        if (schedulesOnly && !loginFailed && !limitStop)
        {
            return "[sessionhopper] This conversation was stopped for a while and now continues on the same work; nothing was cut off."
                + cronText + "\n\nThen end your turn; the user did not ask for anything else.";
        }
        var own = template?.Trim() ?? "";
        var s = own.Length == 0 ? DefaultContinuePrompt : own;
        foreach (var (key, value) in new[] { ("{reason}", reason), ("{jobs}", jobText), ("{crons}", cronText), ("{from}", from), ("{to}", to) })
            s = s.Replace(key, value, StringComparison.Ordinal);
        return "[sessionhopper] " + s;
    }
}
