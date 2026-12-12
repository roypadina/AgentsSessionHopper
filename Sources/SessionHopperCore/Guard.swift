import Foundation

/// Idle guard: wakes a session that went quiet with its request not marked finished.
/// The hook only records (a candidate arming prompt, a waiter); the supervisor decides (`IdleGuard.decide`).
public struct GuardState: Codable, Equatable, Sendable {
    public enum Phase: String, Codable, Sendable { case unarmed, armed, done, wait, gaveup }
    public struct Candidate: Codable, Equatable, Sendable {
        public var promptId: String?
        public var time: Double
        public init(promptId: String?, time: Double) { self.promptId = promptId; self.time = time }
    }

    public var state: Phase = .unarmed
    /// `guard off` was run in the session: nothing is sent until `guard on`, which returns to `state`.
    public var off: Bool = false
    /// What `guard done` / `guard wait` said.
    public var note: String?
    /// Checks sent since the arming prompt.
    public var nudges: Int = 0
    /// A guard relaunch was made since the arming prompt (at most one).
    public var relaunched: Bool = false
    /// A prompt the supervisor has not yet classified from the transcript.
    public var candidate: Candidate?
    /// Epoch time of the last change by `guard done|wait`, an arming or `/clear`. A candidate older than this is dropped.
    public var since: Double = 0

    public init() {}
}

public enum GuardStore {
    /// At most one nudge per `spacing` seconds across all sessions: check and touch `guard-last` under the lock.
    public static func claimSpacing(_ paths: StatePaths, spacing: Double, now: Double) -> Bool {
        Alerts.locked(paths, lock: ".guard.lock") {
            if let last = FileIO.modified(paths.guardLast), now - last < spacing { return false }
            FileIO.touch(paths.guardLast)
            return true
        }
    }

    public static func read(_ files: SessionFiles) -> GuardState { FileIO.decode(GuardState.self, from: files.guard) ?? GuardState() }

    /// Hook, CLI and supervisor all change this file: read, change and write under one lock.
    @discardableResult
    public static func update(_ files: SessionFiles, _ paths: StatePaths, _ body: (inout GuardState) -> Void) -> GuardState {
        Alerts.locked(paths, lock: ".guard.lock") {
            var s = read(files)
            body(&s)
            try? FileIO.encode(s, to: files.guard)
            return s
        }
    }
}

public enum IdleGuard {
    /// Checks per arming prompt. Test knob `SESSIONHOPPER_GUARD_NUDGES`, not a setting.
    public static let maxNudges = 3
    /// First Claude Code that has `asyncRewake` (probed live; older ones would run the waiter as a plain 24 h Stop hook).
    public static let minClaude = "2.1.345"
    /// Seconds Claude Code lets the waiter live (probed: 86400 is accepted, 25 min verified).
    public static let waiterTimeout = 86400
    /// Set to 1 in the child's environment of an interactive session started with the guard on. The hook's guard
    /// writes, the teaching sentence and the waiter all require it, so `run`, `delegate` and `-p` are out by construction.
    public static let scopeVar = "SESSIONHOPPER_GUARD"

    /// The wake text for check 1...3. Never the same text twice: repeats make the model call it a hook loop.
    public static func text(check: Int, idleMinutes: Double) -> String {
        let n = idleMinutes >= 1 ? "\(Int(idleMinutes.rounded())) min" : "\(Int(idleMinutes * 60)) s"
        let head = "[sessionhopper] guard (automatic): this is not from the user and not an error. If you are in the middle of a request, ignore it."
        // First, and a hard rule: an open question is never "work left" (an agent that asked "shall I deploy?" must not go on).
        let ask = "If your last message asked the user a question or needs their approval or input, do not act on it: run `\"$SESSIONHOPPER_BIN\" guard wait \"<what you need>\"` and end your turn. Use `guard wait` only when the user must answer or act, never for a pause you chose yourself."
        let done = "When all the work is finished, run `\"$SESSIONHOPPER_BIN\" guard done \"<what you finished>\"` before you end your turn."
        switch check {
        case 1:
            return "\(head) \(ask) Otherwise, if work is left, continue it. \(done) The session has been idle for \(n) and your last request is not marked finished."
        case 2:
            return "\(head) \(ask) Still idle after the first check, and neither guard command was run. Otherwise say in one line what blocks you, then continue. \(done)"
        default:
            return "\(head) \(ask) This is the last check: after it the guard stops and tells the user the session may be stuck. Otherwise continue your work. \(done)"
        }
    }

    /// The most the first check is delayed per session: a quarter of the idle time, at most 2 minutes.
    public static func jitterMax(idle: Double) -> Double { min(120, idle / 4) }

    /// Per-session offset so sessions that went quiet together are not all checked together. Stable across runs.
    public static func jitter(session: String, max: Double) -> Double {
        max > 0 ? Double(session.utf8.reduce(5381) { ($0 &* 33 &+ Int($1)) & 0xFFFF }) .truncatingRemainder(dividingBy: max) : 0
    }

    /// `dropWake`: an unclaimed wake that cannot be followed by a relaunch: remove it, start a new idle period.
    public enum Decision: Equatable, Sendable { case wait, wake, relaunch, giveUp, dropWake }

    /// Everything `decide` looks at: one flag per rule, so each rule is one test case.
    public struct Facts: Sendable {
        public var enabled = true              // config on, not `guard off`, session in scope
        public var phase: GuardState.Phase = .armed
        public var busy = false                // busy flag, or the transcript turn is open
        public var jobsOrCrons = false         // background jobs or session crons at the last Stop
        public var moveMachinery = false       // pending / ctl / parked / limit / login / undismissed suggestion
        public var held = false                // hold, hold-all, paused profile
        public var userStopped = false         // Esc ended the last turn
        public var costBlocked = false         // usage at suggest, extra usage, gateway profile
        public var idle: Double = 0            // seconds
        public var threshold: Double = 1200    // seconds, with jitter
        public var nudges = 0
        public var maxNudges = IdleGuard.maxNudges
        public var woke = false                // a waiter claimed the wake and no UserPromptSubmit came yet
        public var wakeAge: Double?            // age of an unclaimed wake file, on the uptime clock
        public var wokeAge: Double?            // age of a claimed one, same clock
        public var takeWait: Double = 30
        public var waiterAlive = false
        public var canRelaunch = false         // transcript exists, SessionStart seen, no earlier guard relaunch
        public var spacingOK = true
        public init() {}
    }

    public static func decide(_ f: Facts) -> Decision {
        guard f.enabled, f.phase == .armed else { return .wait }
        if f.busy || f.jobsOrCrons || f.moveMachinery || f.held || f.userStopped || f.costBlocked { return .wait }
        // Claimed, Claude Code holds it (typing, dialog): never relaunch over a draft, but tell the user after a full idle period.
        if f.woke { return (f.wokeAge ?? 0) >= f.threshold ? .giveUp : .wait }
        // Written, not claimed in time: no waiter took it.
        if let age = f.wakeAge {
            guard age >= f.takeWait else { return .wait }
            if f.canRelaunch { return f.spacingOK ? .relaunch : .wait }
            return f.nudges >= f.maxNudges ? .giveUp : .dropWake
        }
        guard f.idle >= f.threshold else { return .wait }
        // A 4th check is due: stop and tell the user.
        if f.nudges >= f.maxNudges { return .giveUp }
        guard f.spacingOK else { return .wait }
        if f.waiterAlive { return .wake }
        return f.canRelaunch ? .relaunch : .wait
    }

    /// How long a file has been there, on the uptime clock (a closed lid does not age it). nil = not there.
    public struct Stamp: Sendable {
        var since: Double?
        public init() {}
        public mutating func age(present: Bool, uptime: Double) -> Double? {
            guard present else { since = nil; return nil }
            if since == nil { since = uptime }
            return uptime - (since ?? uptime)
        }
    }

    /// Idle seconds on a clock that stops during sleep, so a closed lid is not idleness.
    public struct Clock: Sendable {
        var base: Double?
        var last: (uptime: Double, wall: Double)?
        public init() {}

        /// `changed`: anything moved (transcript, busy, jobs...). A wall clock that ran 60 s or more ahead of the uptime
        /// means the machine slept: start counting again, so every session gets a full idle period awake.
        public mutating func idle(uptime: Double, wall: Double, changed: Bool) -> Double {
            if let l = last, (wall - l.wall) - (uptime - l.uptime) >= 60 { base = uptime }
            if changed || base == nil { base = uptime }
            last = (uptime, wall)
            return uptime - (base ?? uptime)
        }

        public mutating func reset(uptime: Double) { base = uptime }
    }
}
