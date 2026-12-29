import Foundation

/// One rate-limit window as Claude Code reports it to its status line:
/// `rate_limits.five_hour` / `rate_limits.seven_day` with `used_percentage` (0-100) and `resets_at`
/// (epoch seconds). Present only for Pro/Max subscribers and only after the first API response;
/// each window may be absent (https://code.claude.com/docs/en/statusline, "Rate limit usage").
public struct LimitWindow: Codable, Equatable, Sendable {
    public var usedPercentage: Double
    public var resetsAt: Double?

    public init(usedPercentage: Double, resetsAt: Double?) {
        self.usedPercentage = usedPercentage
        self.resetsAt = resetsAt
    }

    enum CodingKeys: String, CodingKey {
        case usedPercentage = "used_percentage"
        case resetsAt = "resets_at"
    }

    /// A window whose reset time has passed no longer says anything about the account.
    public func isLive(now: Double) -> Bool { resetsAt.map { $0 > now } ?? true }

    /// Reset times of one window can differ a little between reports; an unknown one counts as the same window.
    func isSameWindow(as other: LimitWindow) -> Bool {
        guard let a = resetsAt, let b = other.resetsAt else { return true }
        return abs(a - b) <= 60
    }

    init?(_ any: Any?) {
        guard let obj = any as? [String: Any], let pct = (obj["used_percentage"] as? NSNumber)?.doubleValue else { return nil }
        self.init(usedPercentage: pct, resetsAt: (obj["resets_at"] as? NSNumber)?.doubleValue)
    }
}

/// Last-known limits of one profile, from whichever of its sessions rendered a status line last.
public struct ProfileLimits: Codable, Equatable, Sendable {
    public var fiveHour: LimitWindow?
    public var sevenDay: LimitWindow?
    /// Behind a Claude apps gateway: how much of the user's spend limit is used. The gateway's spend cap: past it
    /// the gateway refuses requests (429), so it counts like an account window (not paid usage).
    public var spendLimit: LimitWindow?
    public var sampledAt: Double
    public var session: String?

    public init(fiveHour: LimitWindow?, sevenDay: LimitWindow?, spendLimit: LimitWindow? = nil, sampledAt: Double, session: String? = nil) {
        self.fiveHour = fiveHour
        self.sevenDay = sevenDay
        self.spendLimit = spendLimit
        self.sampledAt = sampledAt
        self.session = session
    }

    enum CodingKeys: String, CodingKey {
        case fiveHour = "five_hour"
        case sevenDay = "seven_day"
        case spendLimit = "spend_limit"
        case sampledAt = "sampled_at"
        case session
    }

    /// From the status-line JSON; nil when it carries no `rate_limits` window (not a subscriber, or no
    /// API response yet).
    public static func fromStatusLine(_ json: [String: Any], now: Double) -> ProfileLimits? {
        guard let rl = json["rate_limits"] as? [String: Any] else { return nil }
        let five = LimitWindow(rl["five_hour"]), week = LimitWindow(rl["seven_day"]), spend = LimitWindow(rl["spend_limit"])
        guard five != nil || week != nil || spend != nil else { return nil }
        return ProfileLimits(fiveHour: five, sevenDay: week, spendLimit: spend, sampledAt: now, session: json["session_id"] as? String)
    }

    /// What to store when a session's status line reports `self` over `stored`; nil = nothing new. A status line repeats its
    /// session's last API response on every redraw, so a report can be older than the stored sample. `last`: what this
    /// session reported before.
    func merged(over stored: ProfileLimits?, last: ProfileLimits?, now: Double) -> ProfileLimits? {
        var out = stored ?? self
        var took = false
        func merge(_ window: WritableKeyPath<ProfileLimits, LimitWindow?>) {
            guard let new = self[keyPath: window], new.isLive(now: now), new != last?[keyPath: window] else { return }
            if let old = stored?[keyPath: window], old.isLive(now: now), new.isSameWindow(as: old), new.usedPercentage < old.usedPercentage {
                // Usage only grows inside a window, so lower is older, unless this session itself saw it fall: a limit reset
                // on the account's page. Best effort: another session's reply from just before the reset can bring the old number back.
                guard let mine = last?[keyPath: window], mine.isSameWindow(as: new), new.usedPercentage < mine.usedPercentage else { return }
            }
            // A live window with an earlier reset than the stored one is taken: the stored reset was a guess (`OneShot.markFull`).
            out[keyPath: window] = new
            took = true
        }
        merge(\.fiveHour)
        merge(\.sevenDay)
        // A spend limit can be raised at any time and its stored reset may be a guess (`Gateway.markFull`): the last report wins.
        if let new = spendLimit, new != last?.spendLimit { out.spendLimit = new; took = true }
        guard took else { return nil }
        out.sampledAt = sampledAt
        out.session = session
        return out
    }

    private var windows: [(name: String, window: LimitWindow)] {
        [("5h", fiveHour), ("7d", sevenDay), ("spend", spendLimit)].compactMap { name, w in w.map { (name, $0) } }
    }

    /// The fullest window that has not reset since the sample, or nil when nothing is known.
    public func blocking(now: Double) -> (name: String, window: LimitWindow)? {
        windows.filter { $0.window.isLive(now: now) }.max { $0.window.usedPercentage < $1.window.usedPercentage }
    }

    public func percent(now: Double) -> Double? { blocking(now: now)?.window.usedPercentage }

    /// When this profile is under `limit` again: the latest reset among its windows at or past it.
    /// nil when one of those windows has no reset time.
    public func freeAt(under limit: Double, now: Double) -> Double? {
        let resets = windows.filter { $0.window.isLive(now: now) && $0.window.usedPercentage >= limit }.map(\.window.resetsAt)
        return resets.contains(nil) ? nil : resets.compactMap { $0 }.max() ?? now
    }

    /// How long each window runs, to tell how fast it filled since it opened. A spend limit has no fixed window.
    static let windowLength: [String: Double] = ["5h": 5 * 3600, "7d": 7 * 86400]

    /// When a window first reaches `limit` if use goes on at its average pace since the window opened. nil when no
    /// window gets there before it resets, or one opened under 10 minutes before the sample (too early for a pace).
    public func reaches(_ limit: Double, now: Double) -> Double? {
        windows.compactMap { name, w -> Double? in
            guard w.isLive(now: now), let r = w.resetsAt, let len = Self.windowLength[name] else { return nil }
            if w.usedPercentage >= limit { return sampledAt }
            let elapsed = sampledAt - (r - len)
            guard elapsed >= 600, w.usedPercentage > 0 else { return nil }
            let at = sampledAt + (limit - w.usedPercentage) * elapsed / w.usedPercentage
            return at < r ? at : nil
        }.min()
    }

    /// A sample older than this is shown with its age.
    public static let staleAfter: Double = 600

    /// "resets Thu 14:00 · sampled 3 h ago": when the fullest window resets, and the sample's age once it is stale.
    public func note(now: Double) -> String {
        var parts: [String] = []
        if let w = blocking(now: now) {
            if let r = w.window.resetsAt { parts.append(Self.resetAt(r, now: now)) }
        } else {
            parts.append("reset since last seen")
        }
        if now - sampledAt >= Self.staleAfter { parts.append("sampled \(Self.age(now - sampledAt)) ago") }
        return parts.joined(separator: " · ")
    }

    /// "5h 98% · resets 14:00 · sampled 3 h ago"; "unknown" without a sample.
    public static func label(_ l: ProfileLimits?, now: Double) -> String {
        guard let l else { return "unknown" }
        let pct = l.blocking(now: now).map { "\($0.name) \(Int($0.window.usedPercentage.rounded()))%" }
        return [pct, l.note(now: now)].compactMap { $0 }.filter { !$0.isEmpty }.joined(separator: " · ")
    }

    /// "HH:mm" on the same day as `now`, else "EEE HH:mm". `now` is the caller's decision time (tests pin it).
    public static func clock(_ epoch: Double, now: Double = Date().timeIntervalSince1970) -> String {
        let f = DateFormatter()
        let sameDay = Calendar.current.isDate(Date(timeIntervalSince1970: epoch), inSameDayAs: Date(timeIntervalSince1970: now))
        f.dateFormat = sameDay ? "HH:mm" : "EEE HH:mm"
        return f.string(from: Date(timeIntervalSince1970: epoch))
    }

    /// "5M" under 100 minutes, "~3H" from 100 minutes (hours rounded); nil when `epoch` is not ahead of `now`.
    public static func relative(_ epoch: Double, now: Double) -> String? {
        let m = Int(((epoch - now) / 60).rounded())
        return m <= 0 ? nil : m < 100 ? "\(m)M" : "~\(Int((Double(m) / 60).rounded(.toNearestOrAwayFromZero)))H"
    }

    /// "reset at 14:20 (5M)": the one wording of a reset time everywhere; no "(…)" once it is past.
    public static func resetAt(_ epoch: Double, now: Double = Date().timeIntervalSince1970) -> String {
        "reset at \(clock(epoch, now: now))" + (relative(epoch, now: now).map { " (\($0))" } ?? "")
    }

    public static func age(_ seconds: Double) -> String {
        let m = Int(seconds / 60)
        return m < 90 ? "\(m) min" : m < 48 * 60 ? "\(m / 60) h" : "\(m / 1440) d"
    }
}

/// Limits that cover one model only (Claude Code's `seven_day_opus`, `seven_day_sonnet`, …), as learned from a rejected run.
/// Kept apart from `ProfileLimits`: the status line rewrites that file on every sample and knows nothing of them.
public enum ModelLimits {
    static func url(_ profile: String, _ paths: StatePaths) -> URL { paths.profilesDir.appendingPathComponent("\(profile).models.json") }

    /// Model or limit name → epoch time it is free again. Expired entries are dropped.
    public static func read(_ profile: String, _ paths: StatePaths, now: Double) -> [String: Double] {
        (FileIO.decode([String: Double].self, from: url(profile, paths)) ?? [:]).filter { $0.value > now }
    }

    public static func markFull(_ profile: String, keys: [String], until: Double, _ paths: StatePaths, now: Double) {
        var m = read(profile, paths, now: now)
        for k in keys where !k.isEmpty { m[k.lowercased()] = until }
        try? FileIO.encode(m, to: url(profile, paths))
    }

    /// `model` (as passed to `--model`) is spent on `profile` right now.
    public static func isFull(_ profile: String, model: String, _ paths: StatePaths, now: Double) -> Bool {
        read(profile, paths, now: now)[model.lowercased()] != nil
    }

    /// The key for runs without `--model` (the account's default model).
    public static let defaultModel = "default"

    /// Claude Code's rate-limit types that cover the whole account; anything else is one model's.
    static let accountWide: Set<String> = ["five_hour", "seven_day", "overage", "seven_day_overage_included"]
}

public enum LimitStore {
    public static func read(_ profile: String, _ paths: StatePaths) -> ProfileLimits? {
        // Testing: `SESSIONHOPPER_MOCK_LIMITS=<dir>` with `<dir>/<profile>.limits.json` (same format) overrides
        // what sessions report, so hand-offs can be forced with the real `claude` (Scripts/live/).
        if let dir = ProcessInfo.processInfo.environment["SESSIONHOPPER_MOCK_LIMITS"], !dir.isEmpty,
           let mock = FileIO.decode(ProfileLimits.self, from: URL(fileURLWithPath: dir).appendingPathComponent("\(profile).limits.json")) {
            return mock
        }
        return FileIO.decode(ProfileLimits.self, from: paths.limits(profile))
    }

    public static func write(_ limits: ProfileLimits, profile: String, _ paths: StatePaths) throws {
        try locked(profile, paths) { try FileIO.encode(limits, to: paths.limits(profile)) }
    }

    /// Read, change and write as one step, so two processes never lose each other's sample. `change` returns nil to leave it
    /// alone and must not call `write` (same lock).
    static func update(_ profile: String, _ paths: StatePaths, _ change: (ProfileLimits?) -> ProfileLimits?) throws {
        try locked(profile, paths) {
            if let new = change(read(profile, paths)) { try FileIO.encode(new, to: paths.limits(profile)) }
        }
    }

    /// Stores what a session's status line reported unless it is only a redraw of old numbers. True when the sample changed.
    static func report(_ limits: ProfileLimits, profile: String, _ paths: StatePaths) -> Bool {
        var stored = false
        try? update(profile, paths) { old in
            let id = limits.session ?? ""
            var seen = (FileIO.decode([String: ProfileLimits].self, from: paths.seenLimits(profile)) ?? [:])
                .filter { limits.sampledAt - $0.value.sampledAt < 86_400 }
            let last = seen[id]
            // An unchanged redraw writes nothing at all.
            if last?.fiveHour != limits.fiveHour || last?.sevenDay != limits.sevenDay || last?.spendLimit != limits.spendLimit {
                seen[id] = limits
                try? FileIO.encode(seen, to: paths.seenLimits(profile))
            }
            let new = limits.merged(over: old, last: last, now: limits.sampledAt)
            stored = new != nil
            return new
        }
        return stored
    }

    private static func locked<T>(_ profile: String, _ paths: StatePaths, _ body: () throws -> T) throws -> T {
        try Alerts.locked(paths, lock: ".limits-\(profile).lock") { Result { try body() } }.get()
    }

    public static func all(_ config: HopperConfig, _ paths: StatePaths) -> [String: ProfileLimits] {
        var out: [String: ProfileLimits] = [:]
        for p in config.profiles { out[p.name] = read(p.name, paths) }
        return out
    }
}

/// Extra usage that ran out: a session past the park threshold on a profile that allows extra usage still hit a limit
/// stop, so the account has no extra usage left (or has it off). Claude Code's status line has no extra-usage signal;
/// this stop is the only one. Kept apart from `ProfileLimits`, which every status-line sample rewrites.
public enum ExtraStore {
    static func url(_ profile: String, _ paths: StatePaths) -> URL { paths.profilesDir.appendingPathComponent("\(profile).extra-spent") }

    /// Epoch time this profile's extra usage may work again; nil = not known to be spent.
    public static func spentUntil(_ profile: String, _ paths: StatePaths, now: Double) -> Double? {
        FileIO.readString(url(profile, paths)).flatMap { Double($0.trimmingCharacters(in: .whitespacesAndNewlines)) }.flatMap { $0 > now ? $0 : nil }
    }

    public static func markSpent(_ profile: String, until: Double, _ paths: StatePaths) {
        try? FileIO.write(String(until), to: url(profile, paths))
    }

    public static func clear(_ profile: String, _ paths: StatePaths) { FileIO.remove(url(profile, paths)) }

    public static func all(_ config: HopperConfig, _ paths: StatePaths, now: Double) -> [String: Double] {
        var out: [String: Double] = [:]
        for p in config.profiles { out[p.name] = spentUntil(p.name, paths, now: now) }
        return out
    }
}

/// Claude profiles whose last login check (`claude auth status`) said "not logged in": the policy never picks one, so a
/// signed-out profile's "usage unknown" is never read as room. Every check rewrites it (`Claude.isLoggedIn`), and marked
/// profiles are checked again before each launch, so a login made anywhere clears it.
public enum LoginStore {
    static func url(_ profile: String, _ paths: StatePaths) -> URL { paths.profilesDir.appendingPathComponent("\(profile).signed-out") }

    public static func signedOut(_ profile: String, _ paths: StatePaths) -> Bool { FileIO.exists(url(profile, paths)) }

    static func record(_ profile: String, loggedIn: Bool, _ paths: StatePaths) {
        if loggedIn { FileIO.remove(url(profile, paths)) } else if !signedOut(profile, paths) { FileIO.touch(url(profile, paths)) }
    }

    /// Import must establish the mark before publishing a profile even when state writes fail.
    static func markForImport(_ profile: String, _ paths: StatePaths) throws -> URL? {
        let mark = url(profile, paths)
        if FileIO.kind(mark) == .file { return nil }
        try FileManager.default.createDirectory(at: paths.profilesDir, withIntermediateDirectories: true)
        try Data().write(to: mark, options: .withoutOverwriting)
        return mark
    }

    public static func all(_ config: HopperConfig, _ paths: StatePaths) -> Set<String> {
        Set(config.profiles.filter { !$0.isGateway && signedOut($0.name, paths) }.map(\.name))
    }
}
