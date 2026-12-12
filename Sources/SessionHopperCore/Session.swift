import Foundation

/// A live supervised session, as the supervisor publishes it in `sessions/<id>.json`.
public struct SessionRecord: Codable, Equatable, Sendable {
    /// The id the session was started or adopted with; keys every file of this session.
    public var session: String
    /// The id `--resume` uses (differs from `session` after `/clear`).
    public var resume: String
    public var pid: Int32
    public var child: Int32
    public var profile: String
    public var cwd: String
    public var started: String
}

/// A move the user confirmed (or opt-in auto-move queued), done when the session is idle.
public struct PendingMove: Codable, Equatable, Sendable {
    /// Profile name, "-" for "the next one with room", or "park".
    public var to: String
    /// confirm | auto | hard | limit_stop | login_stop | park | now
    public var trigger: String
    /// menu | notification | cli | engine
    public var source: String

    public init(to: String, trigger: String, source: String) {
        self.to = to
        self.trigger = trigger
        self.source = source
    }

    public static let park = "park"
    public static let anywhere = "-"
}

/// A hand-off the engine proposes; nothing happens until the user confirms.
public struct Suggestion: Codable, Equatable, Sendable {
    public var from: String
    public var to: String?
    public var percent: Double?
    /// threshold | limit | login
    public var reason: String
    public var dismissed: Bool = false
    /// Claude Code's own words for the stop (`StopFailure.error_details`), e.g. which model's limit it was.
    public var detail: String?
}

extension Suggestion {
    /// Reason of a "go back up" suggestion; `detail` then says what the current slot is ("pay per use", "extra usage", "fallback").
    public static let better = "better"

    public enum Plan: Equatable, Sendable { case keep, write(Suggestion), remove }

    /// What the engine does with the open suggestion `old` when the policy now says `new` (nil = nothing to suggest).
    /// A limit or login suggestion belongs to the stop that wrote it and is never touched. The same question stays as it is,
    /// so a "Not now" holds; a changed target or reason replaces it; one the policy no longer makes is withdrawn.
    public static func plan(old: Suggestion?, new: Suggestion?) -> Plan {
        guard let old else { return new.map(Plan.write) ?? .keep }
        if old.reason == "limit" || old.reason == "login" { return .keep }
        guard let new else { return .remove }
        // A dismissed one without a target (a cancelled "next with room" move) covers every target.
        if old.dismissed, old.to == nil { return .keep }
        return old.to == new.to && old.reason == new.reason ? .keep : .write(new)
    }
}

public struct LiveSession: Codable, Equatable, Sendable, Identifiable {
    public var record: SessionRecord
    public var busy: Bool
    public var held: Bool
    public var pending: PendingMove?
    public var suggestion: Suggestion?
    /// Every profile is full: the supervisor waits until this time (epoch seconds) for a window reset.
    public var waitingUntil: Double?
    /// The last relaunch did not come up or did not take its prompt: when it was noticed (epoch seconds).
    public var stalledSince: Double? = nil
    /// When the pending move was queued (epoch seconds), and what holds it: "turn" (busy) or "jobs" (background work).
    public var pendingSince: Double? = nil
    public var waitingOn: String? = nil
    /// The idle guard's state for this session (nil = no guard file: never armed, or not in scope).
    public var guardState: GuardState? = nil
    public var id: String { record.session }
}

public enum Sessions {
    /// Supervised sessions whose supervisor is still alive. Stale records (crashed supervisor) are skipped.
    public static func live(_ paths: StatePaths) -> [LiveSession] {
        let files = (try? FileManager.default.contentsOfDirectory(at: paths.sessionsDir, includingPropertiesForKeys: nil)) ?? []
        let holdAll = FileIO.exists(paths.holdAll)
        return files.filter { $0.pathExtension == "json" }
            .compactMap { FileIO.decode(SessionRecord.self, from: $0) }
            .filter { FileIO.isAlive($0.pid) }
            .sorted { $0.started < $1.started }
            .map { r in
                let f = paths.session(r.session)
                let pending = FileIO.decode(PendingMove.self, from: f.pending)
                return LiveSession(record: r, busy: FileIO.exists(f.busy), held: holdAll || FileIO.exists(f.hold),
                                   pending: pending,
                                   suggestion: FileIO.decode(Suggestion.self, from: f.suggest),
                                   waitingUntil: FileIO.readString(f.waiting).flatMap(Double.init),
                                   stalledSince: FileIO.readString(f.stalled)?.split(separator: " ").first.flatMap { Double($0) },
                                   pendingSince: pending == nil ? nil : FileIO.modified(f.pending),
                                   waitingOn: pending == nil ? nil : FileIO.exists(f.busy) ? "turn" : FileIO.hasContent(f.jobs) ? "jobs" : nil,
                                   guardState: FileIO.exists(f.guard) ? GuardStore.read(f) : nil)
            }
    }

    public static func find(_ id: String, _ paths: StatePaths) -> LiveSession? {
        live(paths).first { $0.record.session == id || $0.record.resume == id || $0.record.session.hasPrefix(id) }
    }
}

/// Requests from outside the supervisor: the CLI, the app, or the agent itself.
public enum Control {
    private static func logQueue(_ type: String, _ s: LiveSession, _ m: PendingMove, source: String, detail: String? = nil,
                                 _ env: HopperEnvironment) {
        EventLog.append(HopperEvent(type: type, session: s.record.resume, cwd: s.record.cwd, from: s.record.profile,
                                    to: m.to, trigger: m.trigger, source: source, detail: detail), env.paths)
    }

    /// Confirm a move. `to` nil = the next profile with room. `now` ends the current turn immediately.
    public static func requestMove(session id: String, to: String?, now: Bool, source: String,
                                   env: HopperEnvironment) throws -> LiveSession {
        guard let s = Sessions.find(id, env.paths) else { throw HopperError("no live session \(id) (see: sessionhopper status)") }
        let config = HopperConfig.load(env.paths)
        if let to {
            guard config.profile(named: to) != nil else { throw HopperError("unknown profile '\(to)'") }
            guard to != s.record.profile else { throw HopperError("session already runs on \(to)") }
            if config.profile(named: to)?.isPaused(now: FileIO.now()) == true { throw HopperError("\(to) is paused (sessionhopper profiles unpause \(to))") }
        }
        let move = PendingMove(to: to ?? PendingMove.anywhere, trigger: now ? "now" : "confirm", source: source)
        let f = env.paths.session(s.record.session)
        if !now {
            if let old = s.pending, old != move { logQueue("cancelled", s, old, source: source, detail: "replaced", env) }
            logQueue("queued", s, move, source: source, env)
        }
        try FileIO.encode(move, to: now ? f.ctl : f.pending)
        FileIO.remove(f.suggest)
        return s
    }

    /// Drops a pending move, whoever queued it, and treats it as "Not now" so the next usage update doesn't ask again.
    /// Returns the dropped move, nil when none was pending. The engine may queue an `auto`/`park` move again; `hold` stops that.
    @discardableResult
    public static func cancelMove(session id: String, env: HopperEnvironment) throws -> PendingMove? {
        guard let s = Sessions.find(id, env.paths) else { throw HopperError("no live session \(id)") }
        guard let p = s.pending else { return nil }
        let f = env.paths.session(s.record.session)
        FileIO.remove(f.pending)
        FileIO.remove(f.warned)
        logQueue("cancelled", s, p, source: "cli", detail: "user", env)
        let to = [PendingMove.park, PendingMove.anywhere].contains(p.to) ? nil : p.to
        try? FileIO.encode(Suggestion(from: s.record.profile, to: to, reason: "threshold", dismissed: true), to: f.suggest)
        return p
    }

    /// "Not now": keep the suggestion out of the way until something changes.
    public static func dismiss(session id: String, env: HopperEnvironment) {
        guard let s = Sessions.find(id, env.paths), var sug = s.suggestion else { return }
        sug.dismissed = true
        try? FileIO.encode(sug, to: env.paths.session(s.record.session).suggest)
    }

    public static func setHold(session id: String?, on: Bool, env: HopperEnvironment) throws {
        let url: URL
        if let id {
            guard let s = Sessions.find(id, env.paths) else { throw HopperError("no live session \(id)") }
            url = env.paths.session(s.record.session).hold
            // A hold cancels what the engine queued on its own; a move the user confirmed stays.
            if on, let p = s.pending, ["park", "auto", "paused"].contains(p.trigger) {
                FileIO.remove(env.paths.session(s.record.session).pending)
                FileIO.remove(env.paths.session(s.record.session).warned)
                logQueue("cancelled", s, p, source: "cli", detail: "hold", env)
            }
        } else {
            url = env.paths.holdAll
        }
        if on { FileIO.touch(url) } else { FileIO.remove(url) }
    }
}
