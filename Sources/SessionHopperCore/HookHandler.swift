import Foundation

/// `sessionhopper hook`: the command Claude Code runs on hook events (input JSON on stdin).
///
/// Supervised sessions get it through `--settings` and keep the turn state current, so a hand-off
/// lands between turns. Profiles with `install-hooks` also run it (`--profile <name>`) in sessions
/// started without `sessionhopper`; there it only records limit stops.
///
/// Events and fields used (https://code.claude.com/docs/en/hooks):
/// - common input: `hook_event_name`, `session_id`
/// - `SessionStart.source` == "clear" / "fork": `/clear`, or a copy (the account dialog's "Copy to … and continue"),
///   started a new conversation in the same process; "resume" with another id: `/resume` went on with that one
/// - `Stop.background_tasks[]` (`id`, `type`, `status`, `description`, `command`): work still in flight
/// - `Stop.session_crons[]` (`id`, `schedule`, `recurring`, `prompt`): scheduled tasks, listed in a continue prompt
/// - `StopFailure.error` == "rate_limit" (not `error_type`)
/// - `UserPromptSubmit.prompt_id`: links a prompt to its transcript record, which says who sent it (idle guard)
/// - output: top-level `systemMessage` (shown to the user) and `hookSpecificOutput.additionalContext`
///   (given to the model) on UserPromptSubmit / PostToolUse. StopFailure output is ignored by Claude Code.
public enum HookHandler {
    public static let agentNotice = """
        [sessionhopper] The user asked to continue this conversation on another of their Claude accounts. \
        The move happens when this turn ends and no background work is left, with nothing lost. Get to a \
        clean stopping point: finish the step you are on, do not start new subagents or background jobs, let \
        the ones already running finish, then end your turn. The session resumes on the other account by \
        itself. Do not mention this unless the user asks.
        """

    /// `StopFailure.error` values that mean this profile cannot run at all: move on, like a limit stop.
    static let loginErrors: Set<String> = ["authentication_failed", "oauth_org_not_allowed", "account_on_hold"]

    /// Returns what to print on stdout (nil = nothing).
    public static func handle(input: Data, env: HopperEnvironment, installedProfile: String?) -> String? {
        guard let ev = FileIO.jsonObject(input), let event = ev["hook_event_name"] as? String else { return nil }
        let answer = handle(ev, event: event, env: env, installedProfile: installedProfile)
        // The supervisor waits for the turn state above. Check the shared store before the next turn.
        if event == "SessionStart" || event == "Stop" { McpShare.guardIfShared(env) }
        return answer
    }

    private static func handle(_ ev: [String: Any], event: String, env: HopperEnvironment, installedProfile: String?) -> String? {
        guard let poolID = env.currentSessionID else {
            // Unsupervised session on a profile with installed hooks: log limit stops, nothing else.
            if let profile = installedProfile, event == "StopFailure", ev["error"] as? String == "rate_limit" {
                EventLog.append(HopperEvent(type: "limit", session: ev["session_id"] as? String, cwd: ev["cwd"] as? String,
                                            from: profile, trigger: "limit", source: "hook",
                                            detail: ev["error_details"] as? String), env.paths)
            }
            return nil
        }
        // Supervised: the copy injected with --settings does the work; an installed copy stays quiet.
        if installedProfile != nil { return nil }

        let f = env.paths.session(poolID)
        // A hook of an earlier launch that the move already killed: this launch's state is not its to change.
        if let mine = env.vars["SESSIONHOPPER_LAUNCH"], let live = FileIO.readString(f.launch), mine != live { return nil }
        let conversation = FileIO.readString(f.current) ?? poolID
        let sid = ev["session_id"] as? String
        let guarded = env.vars[IdleGuard.scopeVar] == "1"
        if event == "SessionStart" {
            // `--resume` goes on with the same conversation, `/resume` with another one. That one, and a copy, only when our own
            // Claude Code did it: another `claude` started in the session inherits our environment.
            let source = ev["source"] as? String
            if let sid, source == "clear" || (["fork", "resume"].contains(source) && sid != conversation && fromOurs(f) != false) {
                try? FileIO.write(sid, to: f.current)
                // A new conversation has no request yet.
                if guarded { GuardStore.update(f, env.paths) { let off = $0.off; $0 = GuardState(); $0.off = off; $0.since = FileIO.now() } }
            }
            FileIO.touch(f.started)
            return sessionContext(env: env)
        }
        // A different conversation (e.g. a nested `claude` that inherited our environment) is not ours.
        // From our own Claude Code it means that its new conversation could not be written down: do it now.
        if let sid, sid != conversation {
            guard ev["agent_id"] == nil, fromOurs(f) == true else { return nil }
            try? FileIO.write(sid, to: f.current)
        }

        // Subagent (and teammate) hooks carry `agent_id`: they neither get nor use up the wind-down notice.
        let sub = ev["agent_id"] is String
        switch event {
        case "UserPromptSubmit":
            FileIO.touch(f.busy)
            FileIO.remove(f.interrupted)
            FileIO.remove(f.owed)   // any prompt of this conversation counts: nothing else runs before the main turn
            // A guard check is not the user working (it would keep warm-up thinking they are active).
            if !((ev["prompt"] as? String) ?? "").hasPrefix("<task-notification>\n<summary>Stop hook feedback") {
                Warmup.recordPrompt(env: env, interactive: true, profile: env.vars["SESSIONHOPPER_PROFILE"])
            }
            if guarded, !sub { guardPrompt(f, ev, env) }
            return sub ? nil : notice(f, event: event)
        case "PostToolUse":
            return sub ? nil : notice(f, event: event)
        case "Stop":
            let running = (ev["background_tasks"] as? [[String: Any]] ?? [])
                .filter { ["running", "pending"].contains(($0["status"] as? String) ?? "running") && !isPluginMonitor($0) }
            if running.isEmpty { FileIO.remove(f.jobs) } else { try? FileIO.write(running.map(describe).joined(), to: f.jobs) }
            let crons = (ev["session_crons"] as? [[String: Any]] ?? []).map(describeCron)
            if crons.isEmpty { FileIO.remove(f.crons) } else { try? FileIO.write(crons.joined(), to: f.crons) }
            FileIO.remove(f.busy)
            FileIO.remove(f.interrupted)
        case "SubagentStop":
            // Same lists as Stop, scoped to the parent session. Only when Claude Code sent them: an older one must not wipe a list that is still true.
            if let tasks = ev["background_tasks"] as? [[String: Any]] {
                let me = ev["agent_id"] as? String
                let running = tasks.filter { ["running", "pending"].contains(($0["status"] as? String) ?? "running") && ($0["id"] as? String) != me && !isPluginMonitor($0) }
                // Empty file, not removed: the supervisor waits a moment for the main agent's turn on the result (STOP_SETTLE).
                if running.isEmpty { FileIO.touch(f.jobs) } else { try? FileIO.write(running.map(describe).joined(), to: f.jobs) }
            }
            if let list = ev["session_crons"] as? [[String: Any]] {
                let crons = list.map(describeCron)
                if crons.isEmpty { FileIO.remove(f.crons) } else { try? FileIO.write(crons.joined(), to: f.crons) }
            }
        case "StopFailure":
            // The turn is over either way; a limit stop also tells the supervisor to ask (or move).
            FileIO.touch(f.interrupted)
            if ev["error"] as? String == "rate_limit" {
                try? FileIO.write((ev["error_details"] as? String) ?? "rate_limit", to: f.limited)
            } else if let e = ev["error"] as? String, loginErrors.contains(e) {
                try? FileIO.write(e, to: f.loginFailed)
            }
            // Last: once the session is not busy, the supervisor may run a queued move, and the stop must be known before that.
            FileIO.remove(f.busy)
        default:
            break
        }
        return nil
    }

    /// The hook was started by the `claude` this session runs, directly or by the shell that ran its command, also
    /// when that `claude` is a script that runs the real one. nil: no record names one yet.
    static func fromOurs(_ f: SessionFiles) -> Bool? {
        guard let child = FileIO.decode(SessionRecord.self, from: f.record)?.child, child > 0 else { return nil }
        let parent = getppid()
        if parent == child { return true }
        func process(_ pid: Int32) -> (parent: Int32?, shell: Bool) {
            let ps = Shell.run("/bin/ps", ["-o", "ppid=,comm=", "-p", String(pid)], timeout: 5).stdout.split(whereSeparator: \.isWhitespace)
            let name = ps.count < 2 ? "" : ps[1].split(separator: "/").last.map { $0.hasPrefix("-") ? String($0.dropFirst()) : String($0) } ?? ""
            return (ps.first.flatMap { Int32($0) }, ["sh", "bash", "dash", "zsh", "busybox"].contains(name))
        }
        let it = process(parent)
        return it.parent == child && (it.shell || process(child).shell)
    }

    /// A prompt reached the main agent: a pending wake is moot, and the prompt may be a new request.
    /// Only the supervisor can tell (from the transcript: cron and `/loop` fires look typed here), so this stores a candidate.
    static func guardPrompt(_ f: SessionFiles, _ ev: [String: Any], _ env: HopperEnvironment) {
        FileIO.remove(f.wake)
        FileIO.remove(f.woke)
        let prompt = (ev["prompt"] as? String) ?? ""
        if prompt.hasPrefix("[sessionhopper]") || prompt.hasPrefix("<task-notification>") { return }
        let c = GuardState.Candidate(promptId: ev["prompt_id"] as? String, time: FileIO.now())
        GuardStore.update(f, env.paths) { $0.candidate = c }
    }

    /// The `asyncRewake` waiter (`hook --guard-wait`, started on every Stop and SessionStart): holds still until the
    /// supervisor writes `wake`, then exits 2 with its text on stderr, which wakes Claude Code. Dumb on purpose: every
    /// decision is the supervisor's. Exit 0 = nothing to do. Claude Code ends it with SIGTERM (exit, timeout).
    public static func guardWait(input: Data, env: HopperEnvironment) -> Int32 {
        guard env.vars[IdleGuard.scopeVar] == "1", let poolID = env.currentSessionID,
              let ev = FileIO.jsonObject(input), ev["agent_id"] == nil else { return 0 }
        let f = env.paths.session(poolID)
        let token = env.vars["SESSIONHOPPER_LAUNCH"] ?? ""
        func current() -> Bool { FileIO.readString(f.launch) == token && FileIO.exists(f.record) }
        // The record check also keeps a waiter from leaving files behind after the session ended.
        guard current(), let record = FileIO.decode(SessionRecord.self, from: f.record) else { return 0 }
        if ev["hook_event_name"] as? String != "SessionStart", let sid = ev["session_id"] as? String, sid != (FileIO.readString(f.current) ?? poolID) { return 0 }
        let me = "\(getpid()) \(token)"
        let parent = getppid()
        // Not atomic: Claude Code's SIGTERM can land mid-write, and an atomic write's temp file has a name cleanup never removes.
        try? Data(me.utf8).write(to: f.waiter)
        // The supervisor's cleanup may have run between the check above and the write: leave nothing behind.
        guard FileIO.exists(f.record) else { FileIO.remove(f.waiter); return 0 }
        let poll = env.vars["SESSIONHOPPER_GUARD_POLL"].flatMap(TimeInterval.init) ?? 1
        /// One look: the exit code, or nil to keep waiting.
        func look() -> Int32? {
            // Newest wins; a moved or ended launch, a dead supervisor or Claude Code gone (re-parented) ends it.
            guard FileIO.readString(f.waiter) == me, current(), FileIO.isAlive(record.pid), getppid() == parent else { return 0 }
            // Not while a turn runs (a wake would cut into it); the supervisor drops the wake when busy appears.
            // The text is read before the claim: a racing UserPromptSubmit deletes `woke`.
            if !FileIO.exists(f.busy), let text = FileIO.readString(f.wake), rename(f.wake.path, f.woke.path) == 0 {
                FileHandle.standardError.write(Data(text.utf8))
                return 2
            }
            return nil
        }
        while true {
            // A pool per look (`pooled`): the waiter can sit here for a day.
            if let code = pooled(look) { return code }
            Thread.sleep(forTimeInterval: poll)
        }
    }

    /// A monitor that an installed plugin declares runs as long as its session, and Claude Code starts it again in the resumed
    /// one: a move cuts nothing off. One the agent started itself (also with a plugin's script) is work.
    static func isPluginMonitor(_ t: [String: Any]) -> Bool {
        guard t["type"] as? String == "monitor", let command = t["command"] as? String,
              let path = command.range(of: #"/[^"']+"#, options: .regularExpression) else { return false }
        // The plugin's folder: in Claude Code's plugin cache, or wherever a local marketplace keeps it (inside an app).
        // A string, not a URL: deleting the last component of a URL that ends in ".." never gets shorter.
        var root = String(command[path])
        while root != "/" {
            root = (root as NSString).deletingLastPathComponent
            guard let data = FileManager.default.contents(atPath: root + "/monitors/monitors.json") else { continue }
            let declared = (try? JSONSerialization.jsonObject(with: data)) as? [[String: Any]] ?? []
            return declared.contains { ($0["command"] as? String)?.replacingOccurrences(of: "${CLAUDE_PLUGIN_ROOT}", with: root) == command }
        }
        return false
    }

    static func describe(_ t: [String: Any]) -> String {
        let kind = (t["type"] as? String) ?? "task"
        let what = (t["description"] as? String) ?? (t["command"] as? String) ?? (t["agent_type"] as? String) ?? ""
        let id = (t["id"] as? String) ?? ""
        let short = what.split(whereSeparator: \.isWhitespace).joined(separator: " ").prefix(160)
        return [kind, id, "-", String(short)].filter { !$0.isEmpty }.joined(separator: " ") + "\n"
    }

    /// Tells the agent it runs supervised (once per start, resume, /clear or compact; a few dozen tokens).
    static func sessionContext(env: HopperEnvironment) -> String? {
        guard let profile = env.vars["SESSIONHOPPER_PROFILE"] else { return nil }
        let config = HopperConfig.load(env.paths)
        let order = config.profiles.map(\.name).joined(separator: ", ")
        var text = "This session runs under AgentsSessionHopper on profile \(profile) (profiles in order: \(order)). "
            + "Near a usage limit it may move to another of the user's own Claude accounts; the conversation continues there. "
            + "For usage, switching or holding, use the sessionhopper skill or run `$SESSIONHOPPER_BIN help`."
        if env.vars[IdleGuard.scopeVar] == "1" {
            text += " When all the work is finished, run `$SESSIONHOPPER_BIN guard done \"<what you finished>\"` before you end your turn. Run `guard wait \"<what you need>\"` only when the user must answer or act, never for a pause you chose yourself. Otherwise the guard may ask whether work is left."
        }
        if let rules = config.sessionRules?.trimmingCharacters(in: .whitespacesAndNewlines), !rules.isEmpty {
            text += "\n\nThe user's rules for sessions under AgentsSessionHopper:\n" + rules
        }
        let out: [String: Any] = ["hookSpecificOutput": ["hookEventName": "SessionStart", "additionalContext": text]]
        return (try? JSONSerialization.data(withJSONObject: out)).flatMap { String(data: $0, encoding: .utf8) }
    }

    /// `session_crons[]` entry (`id`, `schedule`, `recurring`, `prompt`) as one line.
    static func describeCron(_ c: [String: Any]) -> String {
        let schedule = (c["schedule"] as? String) ?? "?"
        let what = ((c["prompt"] as? String) ?? "").split(whereSeparator: \.isWhitespace).joined(separator: " ").prefix(160)
        return "\(schedule)\(c["recurring"] as? Bool == true ? " (recurring)" : "") - \(what)\n"
    }

    /// One-time messages: to the agent once a move is pending, to the user once a move is suggested.
    static func notice(_ f: SessionFiles, event: String) -> String? {
        var out: [String: Any] = [:]
        if let p = FileIO.decode(PendingMove.self, from: f.pending), !FileIO.exists(f.warned) {
            // Who was told: a wind-down notice (agent) owes a continue prompt after the move; a park notice (user) does not.
            try? FileIO.write(p.to == PendingMove.park ? "user" : "agent", to: f.warned)
            if p.to == PendingMove.park {
                out["systemMessage"] = p.trigger == "paused"
                    ? "[sessionhopper] This account is paused and no other has room: the session ends when this turn ends. Resume it later or on another profile."
                    : "[sessionhopper] This account is past its limit threshold: the session ends when this turn ends, so it does not run into paid usage. Resume it later or on another profile."
            } else {
                out["hookSpecificOutput"] = ["hookEventName": event, "additionalContext": agentNotice]
                out["systemMessage"] = "[sessionhopper] This conversation moves to \(p.to == PendingMove.anywhere ? "the next profile with room" : p.to) when this turn ends."
            }
        } else if let s = FileIO.decode(Suggestion.self, from: f.suggest), !s.dismissed, !FileIO.exists(f.suggestShown) {
            FileIO.touch(f.suggestShown)
            out["systemMessage"] = suggestionText(s) + " To continue this conversation there when the turn ends, run: ! sessionhopper switch"
        }
        guard !out.isEmpty, let data = try? JSONSerialization.data(withJSONObject: out) else { return nil }
        return String(data: data, encoding: .utf8)
    }

    public static func suggestionText(_ s: Suggestion) -> String {
        let pct = s.percent.map { " (\(Int($0.rounded()))%)" } ?? ""
        // Never a usage figure here: the current slot is not near any limit, a better one has room again.
        if s.reason == Suggestion.better, let to = s.to { return "[sessionhopper] \(to) has room again. This session runs on \(s.from) (\(s.detail ?? "fallback"))." }
        let head = s.reason == "login" ? "\(s.from) can't run: its Claude login expired (sessionhopper login \(s.from))."
            : s.reason == "limit" ? "\(s.from) hit its usage limit\(s.detail.map { " (\($0))" } ?? "")."
            : s.reason == "paused" ? "\(s.from) is paused." : "\(s.from) is near its usage limit\(pct)."
        return "[sessionhopper] " + head + (s.to.map { " \($0) has room." } ?? "")
    }
}
