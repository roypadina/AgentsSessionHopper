import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

/// What an alert is about. Each one is switched on or off per profile and per channel (`AlertSettings`).
public enum AlertKind: String, CaseIterable, Codable, Sendable {
    /// Sessions left a profile on their own (limit, login, threshold) and continue on another one.
    case switched = "switch"
    /// No profile has room: a session waits for a reset or stopped.
    case noRoom = "no-room"
    /// A profile passed its suggest threshold (`HopperConfig.suggest`).
    case usageWarning = "usage-warning"
    /// A profile passed its park threshold (`HopperConfig.hard`).
    case usageCritical = "usage-critical"
    /// A session moved onto a pay-per-use (API key) profile, including moves the user asked for, or runs on a Claude
    /// account's extra usage past its plan limit.
    case paid = "paid"
    /// Warm-up sent a ping that started a 5-hour window, or paused itself. Off unless turned on.
    case warmup = "warmup"
    /// The idle guard checked a session three times and got no answer: it may be stuck.
    case guardStuck = "guard"
    /// A session's sessionhopper process holds far more memory than a healthy one ever does (`Footprint.limitMB`): a leak.
    case memory = "memory"

    public var label: String {
        switch self {
        case .switched: return "Moved to another profile"
        case .noRoom: return "No profile has room"
        case .usageWarning: return "Usage warning"
        case .usageCritical: return "Usage critical"
        case .paid: return "Paid usage started"
        case .warmup: return "Warm-up"
        case .guardStuck: return "Session may be stuck"
        case .memory: return "High memory use"
        }
    }
    /// The kinds a profile's own settings row shows: API-key profiles only `paid`; subscription profiles all (their
    /// `paid` = extra usage); nil (every profile) shows all.
    public static func kinds(gateway: Bool?) -> [AlertKind] {
        gateway == true ? [.paid] : allCases
    }
    /// ntfy priority: high for the ones that need a look, default for the early warning. Never urgent.
    var priority: Int { self == .usageWarning || self == .warmup ? 3 : 4 }
}

/// One profile's setting for one kind. nil fields fall back to the "*" (every profile) rule, then the default.
public struct AlertRule: Codable, Equatable, Sendable {
    public var mac: Bool?
    public var ntfy: Bool?
    /// Usage alerts only while a session on this Mac runs on the profile (an account also used elsewhere
    /// can fill up with nobody here affected).
    public var activeOnly: Bool?
    public init(mac: Bool? = nil, ntfy: Bool? = nil, activeOnly: Bool? = nil) { self.mac = mac; self.ntfy = ntfy; self.activeOnly = activeOnly }
}

public struct AlertSettings: Codable, Equatable, Sendable {
    /// ntfy server root (`https://ntfy.sh` or your own) and topic. Both set = ntfy on. The access token, if any,
    /// is kept like a profile key (Keychain on macOS, private file on Linux), never here.
    public var ntfyServer: String?
    public var ntfyTopic: String?
    /// The server the stored access token belongs to; it is sent to no other. nil: to `ntfyServer`, wherever that is.
    public var ntfyTokenServer: String?
    /// The token goes to the server that is set now.
    public var ntfyTokenFits: Bool { ntfyTokenServer == nil || ntfyTokenServer == ntfyServer }
    /// profile name (or `AlertSettings.everyProfile`) → kind → rule.
    public var rules: [String: [String: AlertRule]] = [:]
    public static let everyProfile = "*"

    public init() {}

    /// What a command shows of the topic: at most its first 4 characters. On ntfy.sh the name is the only lock.
    public var shortTopic: String? { ntfyTopic.map { $0.isEmpty ? $0 : $0.prefix(min(4, $0.count / 2)) + "…" } }
    public var ntfyOn: Bool { !(ntfyServer ?? "").isEmpty && !(ntfyTopic ?? "").isEmpty }

    public struct Effective: Equatable, Sendable {
        public var mac: Bool, ntfy: Bool, activeOnly: Bool
    }

    /// Defaults: a Mac pop-up when no profile has room (what the app always did) or a session starts billing
    /// an API key, nothing else;
    /// usage alerts only for profiles a session here runs on.
    public func effective(_ profile: String, _ kind: AlertKind) -> Effective {
        let own = rules[profile]?[kind.rawValue], any = rules[Self.everyProfile]?[kind.rawValue]
        return Effective(mac: own?.mac ?? any?.mac ?? (kind == .noRoom || kind == .paid || kind == .guardStuck || kind == .memory),
                         ntfy: own?.ntfy ?? any?.ntfy ?? false,
                         activeOnly: own?.activeOnly ?? any?.activeOnly ?? true)
    }

    /// Setting "*" clears the same field on every profile, so "all" means all.
    public mutating func set(_ profile: String, _ kind: AlertKind, mac: Bool? = nil, ntfy: Bool? = nil, activeOnly: Bool? = nil) {
        if profile == Self.everyProfile {
            for p in rules.keys where p != profile {
                if mac != nil { rules[p]?[kind.rawValue]?.mac = nil }
                if ntfy != nil { rules[p]?[kind.rawValue]?.ntfy = nil }
                if activeOnly != nil { rules[p]?[kind.rawValue]?.activeOnly = nil }
            }
        }
        var r = rules[profile]?[kind.rawValue] ?? AlertRule()
        if let mac { r.mac = mac }
        if let ntfy { r.ntfy = ntfy }
        if let activeOnly { r.activeOnly = activeOnly }
        rules[profile, default: [:]][kind.rawValue] = r
    }
}

/// One alert that fired, a line of `alerts.jsonl`. The app shows the `mac` ones; `sessionhopper alerts deliver`
/// sends the `ntfy` ones.
public struct AlertRecord: Codable, Equatable, Sendable, Identifiable {
    public var id: String
    public var ts: String
    public var kind: String
    public var profile: String
    public var title: String
    public var body: String
    public var mac: Bool
    public var ntfy: Bool
    /// `switch`: the profile the sessions moved to (absent in older records).
    public var to: String?
}

/// Decides which events and usage samples become alerts. Every session, hook and the app call it, so the decision
/// and its memory live in the state dir under a lock: many sessions on one profile moving at once give one alert.
/// - a move off a profile: one alert, then quiet until that profile's blocking window resets
/// - no profile has room: one alert, then quiet until the first profile frees up
/// - a usage threshold: once per profile, window and level (critical also covers the warning)
public enum Alerts {
    /// Claude Code's reset times jitter by a second or two between samples; a window closer than this is the same one.
    static let windowTolerance: Double = 120
    /// Quiet time when no reset time is known.
    static let cooldown: Double = 3600
    /// Quiet time after a `paid` alert for the same profile.
    static let paidQuiet: Double = 600

    struct Memory: Codable, Equatable {
        /// switch / no-room: quiet until then.
        var until: Double?
        /// usage: the window (its reset time) already alerted.
        var window: Double?
    }

    // MARK: - Triggers

    /// A `switch`, `run` (served after a retry) or `park` event from the engine.
    public static func event(_ e: HopperEvent, env: HopperEnvironment, now: Double = Date().timeIntervalSince1970) {
        let config = HopperConfig.load(env.paths)
        let userSources: Set<String> = ["menu", "cli", "notification"]
        switch e.type {
        case "switch", "run":
            if let from = e.from, let to = e.to, from != to, config.profile(named: to)?.isGateway == true {
                // Money: alerted even when the user asked for the move; sessions moving together give one alert.
                fire(.paid, profile: to, key: "paid|\(to)", config: config, env: env, now: now, active: true,
                     title: "\(config.display(from)) → \(config.display(to)) (pay per use)",
                     body: "A session now runs on \(config.display(to)), billed per token. More moves there stay quiet for \(Int(paidQuiet / 60)) minutes.") { old in
                    (old?.until ?? 0) > now ? nil : Memory(until: now + paidQuiet)
                }
                // One alert per move: a move onto an API key is a `paid` alert, not also a `switch`.
                return
            }
            // A move the user asked for is not news.
            guard let from = e.from, let to = e.to, from != to, !userSources.contains(e.source ?? ""),
                  !["confirm", "now"].contains(e.trigger ?? "") else { return }
            let limits = LimitStore.read(from, env.paths)
            let (until, untilText) = quietUntil(blockedUntil(limits, threshold: config.suggest(from), now: now), now: now)
            let why: String
            switch e.trigger ?? "" {
            case "limit_stop", "limit": why = "hit its usage limit"
            case "login_stop", "login": why = "could not run (login expired or account blocked)"
            case "paused": why = "is paused"
            default: why = "is near its usage limit" + (limits?.percent(now: now).map { " (\(Int($0.rounded()))%)" } ?? "")
            }
            fire(.switched, profile: from, key: "switch|\(from)", config: config, env: env, now: now, active: true,
                 title: "\(config.display(from)) → \(config.display(to))",
                 body: "\(config.display(from)) \(why). Sessions continue on \(config.display(to)). More moves off \(config.display(from)) stay quiet \(untilText).",
                 to: to) { old in
                (old?.until ?? 0) > now ? nil : Memory(until: until)
            }
        case "extra":
            // Money: a session runs on this account's extra usage. One alert per profile until its plan window resets.
            guard let p = e.from else { return }
            let (until, untilText) = quietUntil(blockedUntil(LimitStore.read(p, env.paths), threshold: config.hard(p), now: now), now: now)
            fire(.paid, profile: p, key: "paid|\(p)", config: config, env: env, now: now, active: true,
                 title: "\(config.display(p)) is on extra usage",
                 body: "\(config.display(p)) passed its plan limit and a session goes on with the account's paid extra usage (allowed in Settings → Extra Usage). More of these stay quiet \(untilText).") { old in
                (old?.until ?? 0) > now ? nil : Memory(until: until)
            }
        case "guard_giveup":
            // Once per arming prompt: the guard stops after this, so every one is news.
            let folder = e.cwd.map { ($0 as NSString).lastPathComponent } ?? "a session"
            fire(.guardStuck, profile: e.from ?? AlertSettings.everyProfile, key: "guard|\(e.session ?? "")", config: config, env: env, now: now, active: true,
                 title: "\(folder) may be stuck",
                 body: "The idle guard checked this session \(IdleGuard.maxNudges) times and got no answer. It stops checking until you send a new request.") { _ in Memory(until: now) }
        case "memory":
            // Once per supervisor process (it sends this once), so every one is news.
            let folder = e.cwd.map { ($0 as NSString).lastPathComponent } ?? "A session"
            fire(.memory, profile: e.from ?? AlertSettings.everyProfile, key: "memory|\(e.session ?? "")", config: config, env: env, now: now, active: true,
                 title: "\(folder): high memory use",
                 body: "This session's sessionhopper process holds \(e.detail ?? "a lot of memory"); a healthy one stays under 50 MB. Restart the session to free it (/exit, or Ctrl-C while it waits for a reset, then sessionhopper --resume\(e.session.map { " " + $0 } ?? "")) and please report it (Report a Bug…). See all sessions: sessionhopper doctor.") { _ in Memory(until: now) }
        case "park":
            let from = e.from ?? AlertSettings.everyProfile
            let (until, untilText) = quietUntil(config.profiles.filter { !$0.isGateway }
                .compactMap { blockedUntil(LimitStore.read($0.name, env.paths), threshold: config.hard($0.name), now: now) }.min(), now: now)
            fire(.noRoom, profile: from, key: "no-room", config: config, env: env, now: now, active: true,
                 title: "No profile has room",
                 body: (e.detail.map { "A session is \($0)." } ?? "A session stopped: every profile is full.") + " More of these stay quiet \(untilText).") { old in
                (old?.until ?? 0) > now ? nil : Memory(until: until)
            }
        default:
            return
        }
    }

    /// After a new usage sample for `profile` (status line, refresh, `run`).
    public static func usage(_ profile: String, env: HopperEnvironment, now: Double = Date().timeIntervalSince1970) {
        let config = HopperConfig.load(env.paths)
        guard let p = config.profile(named: profile), !p.isGateway, let l = LimitStore.read(profile, env.paths) else { return }
        let active = Sessions.live(env.paths).contains { $0.record.profile == profile }
        let windows: [(String, String, LimitWindow?)] = [("5h", "5-hour", l.fiveHour), ("7d", "weekly", l.sevenDay)]
        for (kind, threshold) in [(AlertKind.usageCritical, config.hard(profile)), (.usageWarning, config.suggest(profile))] {
            for (short, name, w) in windows {
                guard let w, w.isLive(now: now), w.usedPercentage >= threshold else { continue }
                let reset = w.resetsAt
                // No reset time: quiet for `cooldown` instead of forever.
                let seen: (Memory?) -> Bool = { m in
                    guard let m else { return false }
                    if let reset { return m.window.map { abs($0 - reset) < windowTolerance } ?? false }
                    return (m.until ?? 0) > now
                }
                // A critical alert for this window already said more than the warning would.
                if kind == .usageWarning, seen(memory(env.paths)["\(AlertKind.usageCritical.rawValue)|\(profile)|\(short)"]) { continue }
                fire(kind, profile: profile, key: "\(kind.rawValue)|\(profile)|\(short)", config: config, env: env, now: now, active: active,
                     title: "\(config.display(profile)): \(Int(w.usedPercentage.rounded()))% of its \(name) limit",
                     body: startsAgain(reset, now: now)) { old in
                    seen(old) ? nil : reset.map { Memory(window: $0) } ?? Memory(until: now + cooldown)
                }
            }
        }
    }

    /// A usage alert's second line (its title says which account, which window and how full).
    public static func startsAgain(_ reset: Double?, now: Double) -> String {
        guard let reset else { return "When it starts again is not known." }
        let minutes = Int(((reset - now) / 60).rounded())
        func count(_ n: Int, _ unit: String) -> String { "\(n) \(unit)" + (n == 1 ? "" : "s") }
        let wait = minutes <= 0 ? "" : minutes < 60 ? ", in \(count(minutes, "minute"))"
            : minutes < 48 * 60 ? ", in about \(count(Int((Double(minutes) / 60).rounded()), "hour"))"
            : ", in about \(count(Int((Double(minutes) / 1440).rounded()), "day"))"
        return "Starts again at \(ProfileLimits.clock(reset, now: now))\(wait)."
    }

    /// A warm-up send that started a window, or a warm-up self-pause. Every one is news (off by default).
    static func warmup(_ profile: String, title: String, body: String, env: HopperEnvironment, now: Double) {
        let config = HopperConfig.load(env.paths)
        fire(.warmup, profile: profile, key: "warmup|\(profile)", config: config, env: env, now: now, active: true, title: title, body: body) { _ in
            Memory(until: now)
        }
    }

    /// End of the quiet time plus its wording: a real reset reads "reset at …", the cooldown fallback only "until HH:mm".
    static func quietUntil(_ blocked: Double?, now: Double) -> (at: Double, text: String) {
        guard let b = blocked else { let t = now + cooldown; return (t, "until \(ProfileLimits.clock(t, now: now))") }
        return (b, "until \(ProfileLimits.resetAt(b, now: now))")
    }

    /// The latest reset among the windows at or over `threshold`: until then the profile stays blocked. nil = none over.
    static func blockedUntil(_ l: ProfileLimits?, threshold: Double, now: Double) -> Double? {
        [l?.fiveHour, l?.sevenDay].compactMap { $0 }.filter { $0.isLive(now: now) && $0.usedPercentage >= threshold }
            .compactMap(\.resetsAt).max()
    }

    // MARK: - Firing

    /// Under the lock: skips a kind switched off for this profile (or off while no session runs on it), asks `decide`
    /// whether the memory says it is new, records it and queues delivery.
    static func fire(_ kind: AlertKind, profile: String, key: String, config: HopperConfig, env: HopperEnvironment, now: Double,
                     active: Bool, title: String, body: String, to: String? = nil, decide: (Memory?) -> Memory?) {
        let rule = config.alerts.effective(profile, kind)
        let ntfy = rule.ntfy && config.alerts.ntfyOn
        guard rule.mac || ntfy, active || !rule.activeOnly else { return }
        let record: AlertRecord? = locked(env.paths) {
            var mem = memory(env.paths)
            guard let next = decide(mem[key]) else { return nil }
            mem[key] = next
            try? FileIO.encode(mem, to: env.paths.alertMemory)
            let r = AlertRecord(id: eventID(now: now), ts: FileIO.isoNow(), kind: kind.rawValue, profile: profile,
                                title: title, body: body, mac: rule.mac, ntfy: ntfy, to: to)
            append(r, env.paths)
            return r
        }
        if let record, record.ntfy { deliverDetached(record, env: env) }
    }

    /// A test alert on every channel that is set up, past the memory.
    @discardableResult
    public static func test(env: HopperEnvironment) -> AlertRecord {
        let config = HopperConfig.load(env.paths)
        let r = AlertRecord(id: eventID(now: FileIO.now()), ts: FileIO.isoNow(), kind: "test", profile: AlertSettings.everyProfile,
                            title: "AgentsSessionHopper test alert", body: "Alerts reach you here.", mac: true, ntfy: config.alerts.ntfyOn)
        append(r, env.paths)
        return r
    }

    static func memory(_ paths: StatePaths) -> [String: Memory] { FileIO.decode([String: Memory].self, from: paths.alertMemory) ?? [:] }

    static func append(_ r: AlertRecord, _ paths: StatePaths) {
        let enc = JSONEncoder()
        enc.outputFormatting = [.sortedKeys, .withoutEscapingSlashes]
        guard let data = try? enc.encode(r), let line = String(data: data, encoding: .utf8) else { return }
        FileIO.appendLine(line, to: paths.alerts)
    }

    /// Newest last.
    public static func read(_ paths: StatePaths, last n: Int = 200) -> [AlertRecord] {
        let dec = JSONDecoder()
        return FileIO.lines(paths.alerts).suffix(n).compactMap { try? dec.decode(AlertRecord.self, from: Data($0.utf8)) }
    }

    /// `YYYYMMDD-HHMMSS-<4 hex>`, also the ntfy footer's `event`.
    static func eventID(now: Double) -> String {
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.dateFormat = "yyyyMMdd-HHmmss"
        return f.string(from: Date(timeIntervalSince1970: now)) + "-" + String(format: "%04x", UInt16.random(in: 0...UInt16.max))
    }

    static func locked<T>(_ paths: StatePaths, lock: String = ".alerts.lock", _ body: () -> T) -> T {
        try? FileManager.default.createDirectory(at: paths.root, withIntermediateDirectories: true)
        let fd = open(paths.root.appendingPathComponent(lock).path, O_RDWR | O_CREAT, 0o600)
        defer { if fd >= 0 { close(fd) } }
        // shortcut: on a lock that can't be opened it decides unlocked; a duplicate alert is the worst case.
        if fd >= 0 { _ = flock(fd, LOCK_EX) }
        return body()
    }

    // MARK: - ntfy

    /// The ntfy access token is stored like a profile key under this name (no profile can be called that).
    public static let tokenEntry = Profile(name: ".ntfy", dir: "", exportConfigDir: false)

    /// Stores the token for the server that is set now.
    @discardableResult
    public static func storeToken(_ token: String, env: HopperEnvironment) throws -> String {
        let place = try Gateway.storeKey(token, for: tokenEntry, env: env)
        var config = HopperConfig.load(env.paths)
        config.alerts.ntfyTokenServer = config.alerts.ntfyServer
        try config.save(env.paths)
        return place
    }

    /// Sending waits on the network, so a session, hook or status line never does it itself: a detached
    /// `sessionhopper alerts deliver <id>` does.
    static func deliverDetached(_ r: AlertRecord, env: HopperEnvironment) {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: env.selfPath)
        p.arguments = ["alerts", "deliver", r.id]
        p.environment = env.vars
        p.standardInput = FileHandle.nullDevice
        p.standardOutput = FileHandle.nullDevice
        p.standardError = FileHandle.nullDevice
        try? p.run()
    }

    /// An optional second topic, as a full URL (`https://ntfy.sh/<topic>`), used only when the first post fails.
    /// Stored like the token: a public topic name is a secret.
    public static let fallbackEntry = Profile(name: ".ntfy-fallback", dir: "", exportConfigDir: false)

    /// Posts `r` to the configured ntfy topic, then to the fallback topic if that failed (no answer or not 2xx).
    /// Each attempt is one line in `ntfy.log` in the state dir. Returns the first post's HTTP status (nil = no answer).
    public static func sendNtfy(_ r: AlertRecord, env: HopperEnvironment) -> Int? {
        let s = HopperConfig.load(env.paths).alerts
        guard s.ntfyOn, let server = s.ntfyServer.flatMap(URL.init(string:)), let topic = s.ntfyTopic else { return nil }
        let host = ProcessInfo.processInfo.hostName.split(separator: ".").first.map(String.init) ?? "host"
        let payload: [String: Any] = [
            "title": r.title, "priority": AlertKind(rawValue: r.kind)?.priority ?? 3,
            "tags": ["agents-session-hopper", r.kind],
            "message": "\(r.body)\n\nsender: agents-session-hopper@\(host)\nflow: \(r.kind)\nevent: \(r.id)\nlog: \(env.tilde(env.paths.root.path))/ntfy.log"
        ]
        let token = s.ntfyTokenFits ? try? Gateway.key(tokenEntry, env: env) : nil
        let status = post(payload, server: server, topic: topic, token: token)
        // Topic names stay out of the log: on ntfy.sh the name is the only lock.
        log(r, topic: "primary", status: status, env: env)
        if !(status.map { (200..<300).contains($0) } ?? false),
           let (fbServer, fbTopic) = (try? Gateway.key(fallbackEntry, env: env)).flatMap(splitTopicURL) {
            // The token belongs to the first server only.
            let fbStatus = post(payload, server: fbServer, topic: fbTopic, token: fbServer.host == server.host ? token : nil)
            log(r, topic: "fallback", status: fbStatus, env: env)
        }
        return status
    }

    /// `https://host[:port][/path]/<topic>` → the server root it posts to (with any path before the topic) and the topic.
    public static func splitTopicURL(_ s: String) -> (URL, String)? {
        guard var c = URLComponents(string: s.trimmingCharacters(in: .whitespacesAndNewlines)), c.host?.isEmpty == false else { return nil }
        var parts = c.path.split(separator: "/").map(String.init)
        guard let topic = parts.popLast(), validTopic(topic) else { return nil }
        c.path = parts.isEmpty ? "" : "/" + parts.joined(separator: "/")
        c.query = nil
        c.fragment = nil
        return c.url.map { ($0, topic) }
    }

    static func post(_ payload: [String: Any], server: URL, topic: String, token: String?) -> Int? {
        var body = payload
        body["topic"] = topic
        var req = URLRequest(url: server, timeoutInterval: 15)
        req.httpMethod = "POST"
        req.setValue("application/json", forHTTPHeaderField: "Content-Type")
        if let token { req.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization") }
        req.httpBody = try? JSONSerialization.data(withJSONObject: body)
        let done = DispatchSemaphore(value: 0)
        nonisolated(unsafe) var status: Int?
        URLSession.shared.dataTask(with: req) { _, resp, _ in
            status = (resp as? HTTPURLResponse)?.statusCode
            done.signal()
        }.resume()
        _ = done.wait(timeout: .now() + 20)
        return status
    }

    /// `<time> ntfy event=<id> topic=<topic> http=<status|error>`.
    static func log(_ r: AlertRecord, topic: String, status: Int?, env: HopperEnvironment) {
        FileIO.appendLine("\(FileIO.isoNow()) ntfy event=\(r.id) topic=\(topic) http=\(status.map(String.init) ?? "error")",
                          to: env.paths.root.appendingPathComponent("ntfy.log"))
    }

    /// ntfy topics: letters, digits, - and _ (max 64).
    public static func validTopic(_ t: String) -> Bool {
        !t.isEmpty && t.count <= 64 && t.allSatisfy { $0.isASCII && ($0.isLetter || $0.isNumber || $0 == "-" || $0 == "_") }
    }
}
