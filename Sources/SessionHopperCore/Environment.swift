import Foundation

/// Where everything lives, resolved once per process. Every path can be overridden through
/// `SESSIONHOPPER_*` variables, which is how the tests run against temp dirs and a fake `claude`.
public struct HopperEnvironment: Sendable {
    /// The user's home: profile discovery looks for `~/.claude` and `~/.claude-*` here.
    public var home: URL
    public var paths: StatePaths
    /// `claude` (looked up on PATH) or an absolute path.
    public var claudeBin: String
    /// A SESSIONHOPPER_CLAUDE_BIN path that names nothing runnable; `claudeBin` fell back to `claude`.
    public var staleClaudeBin: String?
    /// Absolute path of the `sessionhopper` binary, used in the hook and status-line commands.
    public var selfPath: String
    /// Seconds Claude Code gets to exit after SIGTERM before SIGKILL.
    public var killGrace: TimeInterval
    /// Supervisor tick. Control files and the turn state are checked once per tick.
    public var pollInterval: TimeInterval
    /// A full window counts as full this long past its stated reset, so a waiting session resumes only
    /// after the account itself reset.
    public var resetSlack: TimeInterval
    /// The process environment the supervisor starts from.
    public var vars: [String: String]

    public init(home: URL, stateDir: URL, claudeBin: String = "claude", selfPath: String,
                killGrace: TimeInterval = 10, pollInterval: TimeInterval = 0.25, resetSlack: TimeInterval = 60, vars: [String: String] = [:]) {
        self.home = home
        self.paths = StatePaths(root: stateDir)
        self.claudeBin = claudeBin
        self.selfPath = selfPath
        self.killGrace = killGrace
        self.pollInterval = pollInterval
        self.resetSlack = resetSlack
        self.vars = vars
    }

    /// A `*-shim` link runs in shim mode (`shim hook` would exec the real claude), so the hooks, status line,
    /// SESSIONHOPPER_BIN and alerts must name the binary behind it. Follows links only while the name ends in
    /// `-shim`, so brew's stable path is kept.
    static func realSelf(_ path: String) -> String {
        var p = path
        for _ in 0..<8 {
            guard (p as NSString).lastPathComponent.hasSuffix("-shim"),
                  let dest = try? FileManager.default.destinationOfSymbolicLink(atPath: p) else { break }
            p = URL(fileURLWithPath: dest, relativeTo: URL(fileURLWithPath: p).deletingLastPathComponent()).path
        }
        return p
    }

    public static func current(selfPath: String? = nil) -> HopperEnvironment {
        let vars = ProcessInfo.processInfo.environment
        let home = vars["SESSIONHOPPER_HOME"].map { URL(fileURLWithPath: $0) }
            ?? FileManager.default.homeDirectoryForCurrentUser
        let state = vars["SESSIONHOPPER_STATE_DIR"].map { URL(fileURLWithPath: $0) }
            ?? defaultStateDir()
        let bin = claudeOverride(vars)
        var env = HopperEnvironment(
            home: home,
            stateDir: state,
            claudeBin: bin.bin,
            selfPath: realSelf(selfPath ?? Bundle.main.executablePath ?? CommandLine.arguments[0]),
            killGrace: vars["SESSIONHOPPER_KILL_GRACE"].flatMap(TimeInterval.init) ?? 10,
            pollInterval: vars["SESSIONHOPPER_POLL"].flatMap(TimeInterval.init) ?? 0.25,
            resetSlack: vars["SESSIONHOPPER_RESET_SLACK"].flatMap(TimeInterval.init) ?? 60,
            vars: vars)
        env.staleClaudeBin = bin.stale
        return env
    }

    /// SESSIONHOPPER_CLAUDE_BIN, or `claude` when it is a path to nothing runnable: a long-running parent (a terminal
    /// server, tmux) can keep a removed value and must not stop every launch. Bare names stay (looked up later).
    public static func claudeOverride(_ vars: [String: String]) -> (bin: String, stale: String?) {
        guard let v = vars["SESSIONHOPPER_CLAUDE_BIN"], !v.isEmpty else { return ("claude", nil) }
        return v.contains("/") && !FileManager.default.isExecutableFile(atPath: v) ? ("claude", v) : (v, nil)
    }

    public static func defaultStateDir() -> URL {
        #if os(macOS)
        FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent("Library/Application Support/AgentsSessionHopper", isDirectory: true)
        #else
        // XDG base directories: ${XDG_STATE_HOME:-~/.local/state}/agents-session-hopper.
        (ProcessInfo.processInfo.environment["XDG_STATE_HOME"].flatMap { $0.isEmpty ? nil : URL(fileURLWithPath: $0) }
            ?? FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent(".local/state"))
            .appendingPathComponent("agents-session-hopper", isDirectory: true)
        #endif
    }

    /// The session this process runs inside, when started by `sessionhopper`.
    public var currentSessionID: String? { vars["SESSIONHOPPER_SESSION_ID"].flatMap { $0.isEmpty ? nil : $0 } }

    /// `~/x` for display.
    public func tilde(_ path: String) -> String {
        let h = home.path
        if path == h { return "~" }
        return path.hasPrefix(h + "/") ? "~" + path.dropFirst(h.count) : path
    }
}

/// The state directory: one file protocol shared by the CLI, the hooks and the app.
public struct StatePaths: Sendable {
    public let root: URL
    public init(root: URL) { self.root = root }

    public var config: URL { root.appendingPathComponent("config.json") }
    var removedProfiles: URL { root.appendingPathComponent("removed-profiles.json") }
    /// The switch log, one JSON object per line.
    public var events: URL { root.appendingPathComponent("events.jsonl") }
    public var holdAll: URL { root.appendingPathComponent("hold-all") }
    public var sessionsDir: URL { root.appendingPathComponent("sessions", isDirectory: true) }
    public var profilesDir: URL { root.appendingPathComponent("profiles", isDirectory: true) }
    /// Alerts that fired, one JSON object per line (`AlertRecord`), and what they remember (`Alerts.Memory`).
    public var alerts: URL { root.appendingPathComponent("alerts.jsonl") }
    public var alertMemory: URL { root.appendingPathComponent("alerts-memory.json") }
    public var backupsDir: URL { root.appendingPathComponent("backups", isDirectory: true) }
    var profileImportLock: URL { root.appendingPathComponent(".profiles-import.lock") }
    /// Warm-up: sends, back-off and pauses per profile (`WarmupState`).
    public var warmupState: URL { root.appendingPathComponent("warmup.json") }
    /// Warm-up: one `{"t": epoch}` line per day's first prompt after a 3-hour gap (smart mode learns from it).
    public var warmupStarts: URL { root.appendingPathComponent("warmup-starts.jsonl") }
    /// Warm-up: empty file, its modification time is the last prompt.
    public var warmupActivity: URL { root.appendingPathComponent("activity") }
    /// Idle guard: its mtime is the last nudge of any session (global spacing).
    public var guardLast: URL { root.appendingPathComponent("guard-last") }

    public func limits(_ profile: String) -> URL { profilesDir.appendingPathComponent("\(profile).limits.json") }
    /// Session id → the limits its status line reported last (`LimitStore.report`).
    func seenLimits(_ profile: String) -> URL { profilesDir.appendingPathComponent("\(profile).seen.json") }
    /// The user's own status line, kept when `install-hooks` put ours in its place.
    public func savedStatusLine(_ profile: String) -> URL { profilesDir.appendingPathComponent("\(profile).statusline.json") }
    public func session(_ id: String) -> SessionFiles { SessionFiles(dir: sessionsDir, id: id) }
}

/// Per-session files. Small, single-purpose, written by temp file + rename.
public struct SessionFiles: Sendable {
    public let dir: URL
    public let id: String
    private func f(_ ext: String) -> URL { dir.appendingPathComponent("\(id).\(ext)") }

    /// Live session record (`SessionRecord`), removed when the supervisor exits.
    public var record: URL { f("json") }
    /// A turn is running (UserPromptSubmit sets it, Stop / StopFailure clear it).
    public var busy: URL { f("busy") }
    /// Background tasks still running at the last Stop, one per line.
    public var jobs: URL { f("jobs") }
    /// A confirmed hand-off (`PendingMove`), carried out when the session is idle.
    public var pending: URL { f("pending") }
    /// "Move now", even mid-turn.
    public var ctl: URL { f("ctl") }
    /// Where the supervisor, and a cancel, put a request while they take it: a rename that only one of them can do.
    var taken: URL { f("taken") }
    var cancelled: URL { f("cancelled") }
    /// Held by the process that runs this conversation (`Owner`).
    var lock: URL { f("lock") }
    /// A suggestion waiting for the user (`Suggestion`).
    public var suggest: URL { f("suggest") }
    public var suggestShown: URL { f("suggest-shown") }
    /// The agent was told about the pending move.
    public var warned: URL { f("warned") }
    public var hold: URL { f("hold") }
    /// What was cut off when a move ended a turn early.
    public var killed: URL { f("killed") }
    /// The last turn died on an API error (StopFailure).
    public var interrupted: URL { f("interrupted") }
    /// The last turn died on `rate_limit`.
    public var limited: URL { f("limited") }
    /// The last turn died because this profile cannot run (login expired, org not allowed, account on hold).
    public var loginFailed: URL { f("login-failed") }
    /// Conversation id after `/clear` (Claude Code starts a new one in the same process).
    public var current: URL { f("current") }
    /// Scheduled tasks (`Stop.session_crons`) at the last Stop, one per line.
    public var crons: URL { f("crons") }
    /// Every profile is full: the epoch time the supervisor waits until.
    public var waiting: URL { f("waiting") }
    /// A continue prompt was passed at a relaunch and no turn has taken it yet (survives the next relaunch).
    public var owed: URL { f("owed") }
    /// Token of the running launch (`SESSIONHOPPER_LAUNCH` in its environment): a hook of an earlier, killed launch carries another one.
    public var launch: URL { f("launch") }
    /// Claude Code reported `SessionStart` since the last relaunch.
    public var started: URL { f("started") }
    /// "<epoch> <detail>": the last relaunch did not come up or did not take its prompt.
    public var stalled: URL { f("stalled") }

    /// Idle guard state (`GuardState`). Survives a relaunch, so a session armed before a move stays armed.
    public var `guard`: URL { f("guard") }
    /// Idle guard: the supervisor asks the waiter to wake Claude (the text is the file); the waiter renames it to `woke` when it takes it.
    public var wake: URL { f("wake") }
    public var woke: URL { f("woke") }
    /// Idle guard: "<pid> <launch token>" of the newest live waiter hook.
    public var waiter: URL { f("waiter") }

    /// Turn state cleared on every (re)launch.
    public var turnFiles: [URL] { [busy, jobs, pending, ctl, taken, cancelled, suggest, suggestShown, warned, killed, interrupted, limited, loginFailed, crons, waiting, started, stalled, wake, woke, waiter] }
    /// Live update: the running supervisor's state, read by the new binary it execs (`AdoptState`).
    public var adopt: URL { f("adopt") }
    public var all: [URL] { turnFiles + [record, hold, current, owed, launch, `guard`, adopt] }
}
