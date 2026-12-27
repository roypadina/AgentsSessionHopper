import Foundation

/// One line of the switch log (`events.jsonl`). Schema v1: additive changes only, readers ignore
/// unknown keys.
public struct HopperEvent: Codable, Equatable, Sendable, Identifiable {
    public var v: Int = 1
    public var ts: String
    /// switch | park | limit | suggest | queued | cancelled | stalled | relaunch_failed | live_update
    public var type: String
    public var session: String?
    public var cwd: String?
    public var from: String?
    public var to: String?
    /// confirm | auto | limit_stop | login_stop | park | now | threshold | limit | login
    public var trigger: String?
    /// menu | notification | cli | engine | hook
    public var source: String?
    /// Free text; for queued/cancelled: retagged | replaced | user | hold | stale | limit | recheck
    public var detail: String?
    /// Every profile's last-known numbers at that moment.
    public var profiles: [String: ProfileSample]?

    public var id: String { ts + type + (session ?? "") }

    public init(type: String, session: String? = nil, cwd: String? = nil, from: String? = nil, to: String? = nil,
                trigger: String? = nil, source: String? = nil, detail: String? = nil,
                profiles: [String: ProfileSample]? = nil, ts: String? = nil) {
        self.ts = ts ?? FileIO.isoNow()
        self.type = type
        self.session = session
        self.cwd = cwd
        self.from = from
        self.to = to
        self.trigger = trigger
        self.source = source
        self.detail = detail
        self.profiles = profiles
    }
}

public struct ProfileSample: Codable, Equatable, Sendable {
    public var dir: String
    public var fiveHour: Double?
    public var sevenDay: Double?
    public var sampledAt: Double?

    enum CodingKeys: String, CodingKey {
        case dir
        case fiveHour = "five_hour"
        case sevenDay = "seven_day"
        case sampledAt = "sampled_at"
    }
}

public enum EventLog {
    public static func append(_ event: HopperEvent, _ paths: StatePaths) {
        let enc = JSONEncoder()
        enc.outputFormatting = [.sortedKeys, .withoutEscapingSlashes]
        guard let data = try? enc.encode(event), let line = String(data: data, encoding: .utf8) else { return }
        FileIO.appendLine(line, to: paths.events)
        notify(event, paths)
    }

    /// The profile that served the last `run` turn of `session` (else the last `run` turn at all): the "current"
    /// profile for one-shot callers, which `Policy.pick` keeps while it has room.
    public static func lastServed(session: String?, _ paths: StatePaths) -> String? {
        let runs = read(paths, last: 500).filter { $0.type == "run" && $0.trigger != "error" && $0.to != nil }
        return (session.flatMap { s in runs.last { $0.session == s } } ?? runs.last)?.to
    }

    /// Events worth telling someone about: a move, a limit stop, a park, a `run` served after a retry.
    public static func isSwitch(_ e: HopperEvent) -> Bool {
        ["switch", "limit", "park"].contains(e.type) || (e.type == "run" && e.from != nil)
    }

    /// Runs the user's `onSwitch` command for `e`, detached: its output goes nowhere and it is never waited for,
    /// so a slow or failing command cannot hold up a session or a caller reading our output.
    static func notify(_ e: HopperEvent, _ paths: StatePaths) {
        guard isSwitch(e) else { return }
        let config = HopperConfig.load(paths)
        guard let cmd = config.onSwitch, !cmd.isEmpty else { return }
        var vars: [String: String] = [:]
        for (k, v) in [("EVENT", e.type), ("FROM", e.from), ("TO", e.to), ("REASON", e.trigger), ("DETAIL", e.detail), ("SESSION", e.session)] {
            vars["SESSIONHOPPER_\(k)"] = v ?? ""
        }
        // _FROM/_TO carry the profile name; a hook matching what the user sees needs the label.
        vars["SESSIONHOPPER_FROM_LABEL"] = e.from.map(config.display) ?? ""
        vars["SESSIONHOPPER_TO_LABEL"] = e.to.map(config.display) ?? ""
        runDetached(cmd, vars)
    }

    /// Runs the user's `onWake` command, detached, with `SESSIONHOPPER_EVENT=wake` (the menu-bar app calls it
    /// after the Mac wakes; the CLI has no long-running process to notice a wake).
    public static func wake(_ paths: StatePaths) {
        guard let cmd = HopperConfig.load(paths).onWake, !cmd.isEmpty else { return }
        // A wake belongs to no session. An app opened from a terminal or an agent's shell holds that session's
        // variables (ZMX_SESSION, GHOSTEX_*, TMUX, CLAUDE*), and the command's `ghostex` or `tmux` would act as it.
        // The command gets the login variables only: what the app has when opened from Finder.
        let login = ProcessInfo.processInfo.environment.filter { wakeVariables.contains($0.key) }
        runDetached(cmd, ["SESSIONHOPPER_EVENT": "wake"], base: login)
    }

    static let wakeVariables: Set = ["HOME", "USER", "LOGNAME", "SHELL", "TMPDIR", "PATH", "LANG", "SSH_AUTH_SOCK"]

    private static func runDetached(_ cmd: String, _ extra: [String: String], base: [String: String] = ProcessInfo.processInfo.environment) {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: "/bin/sh")
        p.arguments = ["-c", cmd]
        p.environment = base.merging(extra) { $1 }
        p.standardInput = FileHandle.nullDevice
        p.standardOutput = FileHandle.nullDevice
        p.standardError = FileHandle.nullDevice
        try? p.run()
    }

    /// Newest last.
    // shortcut: reads the whole file; fine for months of hand-offs, trim or tail-read when retention lands.
    public static func read(_ paths: StatePaths, last n: Int? = nil) -> [HopperEvent] {
        guard let text = FileIO.readString(paths.events) else { return [] }
        let dec = JSONDecoder()
        let all = text.split(separator: "\n").compactMap { try? dec.decode(HopperEvent.self, from: Data($0.utf8)) }
        return n.map { Array(all.suffix($0)) } ?? all
    }

    public static func samples(_ config: HopperConfig, _ paths: StatePaths, now: Double) -> [String: ProfileSample] {
        var out: [String: ProfileSample] = [:]
        for p in config.profiles {
            let l = LimitStore.read(p.name, paths)
            out[p.name] = ProfileSample(dir: p.dir,
                                        fiveHour: l?.fiveHour.flatMap { $0.isLive(now: now) ? $0.usedPercentage : nil },
                                        sevenDay: l?.sevenDay.flatMap { $0.isLive(now: now) ? $0.usedPercentage : nil },
                                        sampledAt: l?.sampledAt)
        }
        return out
    }
}

extension EventLog {
    /// Drops entries older than `days`. Rewrites the file (temp + rename).
    public static func prune(_ paths: StatePaths, days: Int = 90, now: Date = Date()) {
        guard let text = FileIO.readString(paths.events) else { return }
        let cutoff = now.addingTimeInterval(-Double(days) * 86400)
        let iso = ISO8601DateFormatter()
        let lines = text.split(separator: "\n")
        let kept = lines.filter { line in
            guard let ts = FileIO.jsonObject(Data(line.utf8))?["ts"] as? String, let d = iso.date(from: ts) else { return true }
            return d >= cutoff
        }
        guard kept.count != lines.count else { return }
        try? FileIO.write(kept.map { $0 + "\n" }.joined(), to: paths.events)
    }
}
