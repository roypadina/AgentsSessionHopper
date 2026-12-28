import Foundation

/// How the unmodified `claude` is started for a supervised session. Pure functions, unit-tested.
public enum LaunchPlan {
    /// Hook events the engine listens to (https://code.claude.com/docs/en/hooks).
    public static let hookEvents = ["SessionStart", "UserPromptSubmit", "PostToolUse", "Stop", "SubagentStop", "StopFailure"]

    /// Passed with `--settings`, which ranks above user, project and local settings for this session only
    /// and writes no file; hook arrays merge with the user's own hooks instead of replacing them
    /// (https://code.claude.com/docs/en/settings, "Settings precedence"). Our status line replaces the
    /// user's for the session and runs theirs itself (see `StatusLineBridge`).
    /// `caller`: settings passed to us with `--settings` (see `extractSettings`); merged in, not passed twice.
    /// `guardWaiter`: also the idle guard's `asyncRewake` waiter on Stop and SessionStart (`HookHandler.guardWait`).
    public static func settingsJSON(selfPath: String, userStatusLine: [String: Any]?, caller: [String: Any]? = nil, guardWaiter: Bool = false) -> String {
        let bin = FileIO.shellQuote(selfPath)
        var obj = caller ?? [:]
        var hooks = obj["hooks"] as? [String: Any] ?? [:]
        for ev in hookEvents {
            hooks[ev] = (hooks[ev] as? [Any] ?? []) + [["hooks": [["type": "command", "command": "\(bin) hook", "timeout": 10]]]]
            if guardWaiter, ev == "Stop" || ev == "SessionStart" {
                // Claude Code kills the waiter at `timeout` (silently); each Stop starts a new one.
                hooks[ev] = (hooks[ev] as? [Any] ?? []) + [["hooks": [["type": "command", "command": "\(bin) hook --guard-wait", "asyncRewake": true, "timeout": IdleGuard.waiterTimeout]]]]
            }
        }
        var statusLine: [String: Any] = ["type": "command", "command": "\(bin) statusline"]
        for key in ["padding", "refreshInterval", "hideVimModeIndicator"] { statusLine[key] = userStatusLine?[key] }
        obj["hooks"] = hooks
        // shortcut: a caller's own statusLine is replaced, not chained; chain it if a tool ever sends one.
        obj["statusLine"] = statusLine
        let data = (try? JSONSerialization.data(withJSONObject: obj, options: [.sortedKeys, .withoutEscapingSlashes])) ?? Data()
        return String(data: data, encoding: .utf8) ?? "{}"
    }

    /// Takes `--settings <json or file>` out of the caller's args. Claude Code reads only one of several
    /// `--settings` flags (which one changed across versions), so ours absorbs theirs: cmux passes its
    /// hooks this way. A value that is neither a JSON object nor a readable JSON file stays in the args.
    public static func extractSettings(_ args: [String]) -> (args: [String], settings: [String: Any]?) {
        var rest: [String] = []
        var merged: [String: Any]?
        var i = 0
        while i < args.count {
            var value: String?
            if args[i] == "--settings", i + 1 < args.count { value = args[i + 1] }
            else if args[i].hasPrefix("--settings=") { value = String(args[i].dropFirst("--settings=".count)) }
            let obj = value.flatMap { v in FileIO.jsonObject(Data(v.utf8)) ?? FileIO.jsonObject(FileIO.read(URL(fileURLWithPath: (v as NSString).expandingTildeInPath))) }
            guard let obj else { rest.append(args[i]); i += 1; continue }
            var m = merged ?? [:]
            var hooks = m["hooks"] as? [String: Any] ?? [:]
            for (ev, list) in obj["hooks"] as? [String: Any] ?? [:] { hooks[ev] = (hooks[ev] as? [Any] ?? []) + (list as? [Any] ?? []) }
            m.merge(obj) { _, new in new }
            if !hooks.isEmpty { m["hooks"] = hooks }
            merged = m
            i += args[i] == "--settings" ? 2 : 1
        }
        return (rest, merged)
    }

    // Flags of Claude Code (https://code.claude.com/docs/en/cli-reference): with a value, which may be optional; with all the words
    // up to the next flag; without one.
    private static let oneValue: Set<String> = [
        "--advisor", "--agent", "--agents", "--append-subagent-system-prompt", "--append-subagent-system-prompt-file", "--append-system-prompt",
        "--append-system-prompt-file", "--autocompact", "--correlation-id", "--debug", "-d", "--debug-file", "--effort", "--environment", "--exec",
        "--fallback-model", "--from-pr", "--input-format", "--instruction-dirs", "--json-schema", "--managed-settings", "--max-budget-usd", "--max-turns",
        "--metadata", "--model", "--name", "-n", "--output-format", "--permission-mode", "--permission-prompt-tool", "--permission-prompts",
        "--plugin-dir", "--plugin-url", "--prompt-suggestions", "--ref",
        "--remote-control", "--rc", "--remote-control-session-name-prefix", "--resume", "-r", "--resume-session-at", "--session-id",
        "--setting-sources", "--settings", "--system-prompt", "--system-prompt-file", "--system-prompt-snapshot", "--teammate-mode", "--teleport",
        "--worktree", "-w"
    ]
    private static let manyValues: Set<String> = [
        "--add-dir", "--allowedTools", "--allowed-tools", "--betas", "--channels", "--dangerously-load-development-channels", "--disallowedTools",
        "--disallowed-tools", "--file", "--mcp-config", "--tools"
    ]
    private static let noValue: Set<String> = [
        "--allow-account-switch", "--allow-dangerously-skip-permissions", "--ax-screen-reader", "--bare", "--brief", "--chrome", "--continue", "-c",
        "--dangerously-skip-permissions", "--desktop", "--disable-slash-commands", "--enable-auto-mode", "--exclude-dynamic-system-prompt-sections",
        "--fork-session", "--forward-subagent-text", "--ide", "--include-hook-events", "--include-partial-messages", "--init", "--maintenance",
        "--no-chrome", "--no-session-persistence", "--print", "-p", "--replay-user-messages", "--restricted", "--safe-mode",
        "--strict-mcp-config", "--tmux", "--verbose"
    ]

    /// The first prompt (`sessionhopper "fix the tests" --model opus`) belongs to the first launch only: a relaunch resumes the
    /// conversation, so sending it again would replay the task. It is every word that is not the value of a flag. No flag is ever dropped.
    // shortcut: behind a flag these lists do not know, one word counts as its value and several words as the prompt.
    public static func relaunchArgs(_ args: [String]) -> [String] {
        var rest: [String] = []
        var flag = ""
        for arg in args {
            if arg == "--" { break }   // everything behind it is the prompt, also what looks like a flag
            let spaced = arg.contains(where: \.isWhitespace)
            if arg.hasPrefix("-"), !(oneValue.contains(flag) && spaced) {
                rest.append(arg)
                flag = arg
                continue
            }
            let many = manyValues.contains(flag)
            if many || oneValue.contains(flag) || (!flag.isEmpty && !noValue.contains(flag) && !flag.contains("=") && !spaced) { rest.append(arg) }
            if !many { flag = "" }
        }
        return rest
    }

    /// `oneValue` flags that also stand alone: a flag behind them is not their value.
    private static let optionalValue: Set<String> = [
        "--debug", "-d", "--from-pr", "--prompt-suggestions", "--remote-control", "--rc", "--resume", "-r", "--teleport", "--worktree", "-w"
    ]

    /// `claude` writes no conversation of this run, so nobody can damage or resume it. It takes this one spelling only; as the value of
    /// another flag or in the prompt it is just a word.
    public static func savesNothing(_ args: [String]) -> Bool {
        var isValue = false
        for arg in args {
            if isValue { isValue = false; continue }
            if arg == "--" { return false }
            if arg == "--no-session-persistence" { return true }
            isValue = manyValues.contains(arg) || (oneValue.contains(arg) && !optionalValue.contains(arg))
        }
        return false
    }

    /// Variables Claude Code sets for its own child processes. Cleared so a session started from inside
    /// another Claude Code session behaves like one started from a plain terminal.
    public static let scrubbed = [
        "CLAUDECODE", "CLAUDE_CODE", "CLAUDE_CODE_ENTRYPOINT", "CLAUDE_CODE_SESSION_ID", "CLAUDE_CODE_PARENT_SESSION_ID",
        "CLAUDE_CODE_CHILD_SESSION", "CLAUDE_CODE_BRIDGE_SESSION_ID", "CLAUDE_CODE_EXECPATH", "CLAUDE_CODE_SSE_PORT"
    ]

    public static func childEnvironment(base: [String: String], profile: Profile, sessionID: String,
                                        env: HopperEnvironment, userStatusCommand: String?) -> [String: String] {
        var e = Profiles.environment(for: profile, base: base)
        for k in scrubbed { e[k] = nil }
        // The supervisor checks the key before it launches a gateway profile (`Claude.isLoggedIn`).
        if profile.isGateway, let key = try? Gateway.key(profile, env: env) { e.merge(Gateway.environment(profile, key: key)) { _, new in new } }
        Gateway.applyClaudeToken(&e, profile, env: env)
        e["SESSIONHOPPER_SESSION_ID"] = sessionID
        e["SESSIONHOPPER_PROFILE"] = profile.name
        e["SESSIONHOPPER_STATE_DIR"] = env.paths.root.path
        e["SESSIONHOPPER_BIN"] = env.selfPath
        e["SESSIONHOPPER_USER_STATUSLINE"] = userStatusCommand
        return e
    }

    /// The built-in continue prompt. A user's own (`HopperConfig.continuePrompt`) uses the same placeholders:
    /// `{reason}` why it stopped, `{jobs}` / `{crons}` background jobs and scheduled tasks (each with its own
    /// heading, or empty), `{from}` / `{to}` profile names. `[sessionhopper] ` always goes in front.
    public static let defaultContinuePrompt = """
        {reason}{jobs}{crons}

        Do this, in order:
        1. Re-read the end of the conversation to find exactly where you stopped.
        2. Redo the interrupted step, and restart every subagent and background job that had not finished.
        3. Carry on with the original work.
        Reply with one status line: what you restarted and what you are continuing. Only the account changed; do not ask whether to continue.
        """

    /// Sent when a move cut work off, the last turn died on an error, or the agent was told to wind down for
    /// the move. A plain idle session resumes with no prompt, so no turn runs. An empty `template` means the default.
    public static func continuePrompt(jobs: [String], crons: [String] = [], limitStop: Bool, loginFailed: Bool = false,
                                      from: String = "", to: String = "", template: String? = nil, jobsStale: Bool = false,
                                      windDown: Bool = false, schedulesOnly: Bool = false) -> String {
        let reason = loginFailed
            ? "The last turn failed because that Claude account's login expired. The user's conversation was moved to another of their Claude accounts so the work can go on."
            : limitStop
            ? "The last turn stopped on a usage limit. The user moved this conversation to another of their Claude accounts so the work can go on."
            : "This conversation was moved to another of the user's Claude accounts. The move restarted Claude Code in the middle of your work, so everything that was running stopped with it."
        let jobsHeader = jobsStale
            ? "\n\nBackground jobs at the last turn end (some may have finished since, and jobs started after it are not listed; check the conversation before restarting any):\n"
            : "\n\nBackground jobs that were still running:\n"
        let jobText = jobs.isEmpty ? "" : jobsHeader + jobs.map { "- \($0)" }.joined(separator: "\n")
        let cronText = crons.isEmpty ? "" : "\n\nScheduled tasks before the move (Claude Code restores most on resume; a self-paced /loop and wakeups are not). Run CronList first and re-create only what is missing:\n"
            + crons.map { "- \($0)" }.joined(separator: "\n")
        if windDown && !loginFailed && !limitStop {
            // shortcut: wind-down text is built in, not templated; add a second template key if a user asks.
            return "[sessionhopper] The user moved this conversation to another of their Claude accounts; the move is done. "
                + "Before it you were asked to wind down and end your turn early. Carry on from where you stopped: re-read the end "
                + "of the conversation, then continue the original work. If it was already complete, reply with one short line "
                + "saying so and stop. Only the account changed; do not ask whether to continue." + jobText + cronText
        }
        if schedulesOnly && !loginFailed && !limitStop {
            return "[sessionhopper] This conversation was stopped for a while and now continues on the same work; nothing was cut off."
                + cronText + "\n\nThen end your turn; the user did not ask for anything else."
        }
        let own = template?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        var s = own.isEmpty ? defaultContinuePrompt : own
        for (key, value) in [("{reason}", reason), ("{jobs}", jobText), ("{crons}", cronText), ("{from}", from), ("{to}", to)] {
            s = s.replacingOccurrences(of: key, with: value)
        }
        return "[sessionhopper] " + s
    }
}
