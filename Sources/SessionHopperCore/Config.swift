import Foundation

/// One Claude Code profile: a configuration directory with its own login.
/// Claude Code's documented way to run several accounts side by side is one `CLAUDE_CONFIG_DIR`
/// per account (https://code.claude.com/docs/en/authentication, "Log in with multiple accounts").
public struct Profile: Codable, Equatable, Sendable, Identifiable {
    public var name: String
    /// Absolute path of the configuration directory.
    public var dir: String
    /// Set `CLAUDE_CONFIG_DIR` when launching. Off by default for `~/.claude`: setting it, even to the
    /// default path, makes Claude Code look for a differently named login and asks you to log in again.
    /// Turn it on if you always launch that profile with the variable set.
    public var exportConfigDir: Bool
    /// nil or "claude": a Claude login. "openrouter" | "anthropic" | "gateway": the same `claude`, billed to an API key (see `Gateway`).
    public var kind: String?
    /// Gateway profiles: where the API key is read from, instead of the platform default (see `Gateway.key`).
    public var keyFile: String?
    /// Gateway profiles: Claude Code model alias (opus, sonnet, haiku, fable) → the gateway's model name.
    public var models: [String: String]?
    /// Gateway profiles: Anthropic-compatible endpoint. Default `Gateway.openRouterURL`; required for kind "gateway".
    public var baseURL: String?
    /// Gateway profiles: when a spent key has credit again: daily | weekly | monthly (UTC). Default daily.
    public var resets: String?
    /// Lower is preferred (see `Policy.priority` for the default). Equal priorities don't trade places before a limit.
    public var priority: Int?
    /// Display name only; `name` stays the id that aliases, `-P` and scripts use. nil/empty = show `name`.
    public var label: String?
    /// Opt-in: share one MCP login store with the other opted-in profiles (`McpShare`). Takes effect only while
    /// the profile runs on a setup-token.
    public var mcpShare: Bool?
    /// This profile's own suggest / park thresholds (percent). nil = the global ones (`HopperConfig`).
    public var suggestThreshold: Double?
    public var hardThreshold: Double?
    /// This profile's own weekly block threshold (percent); 100 = off for it. nil = the global `HopperConfig.weeklyBlockThreshold`.
    public var weeklyBlockThreshold: Double?
    /// Paused until this epoch time: nothing starts or moves here and its sessions move off like on a full profile.
    /// `Profile.pausedForever` = until turned off. nil = not paused.
    public var pausedUntil: Double?
    /// Opt-in: use the base profile's plugins folder instead of its own (`PluginShare`).
    public var sharePlugins: Bool?
    /// Claude profiles: past the park threshold, a session may keep running on the account's paid extra usage
    /// (if the account itself has extra usage on). nil = the global `HopperConfig.parkBeforePaid` decides.
    public var extraUsage: Bool?
    /// Priority of this profile's extra usage, on the same scale as `priority` (see `Policy.extraPriority`).
    public var extraPriority: Int?
    /// This profile's own warm-up settings, field by field over `HopperConfig.warmup`. nil = the default.
    public var warmup: WarmupSettings?
    public static let pausedForever: Double = 253_402_300_799   // 9999-12-31

    public var id: String { name }
    public func isPaused(now: Double) -> Bool { (pausedUntil ?? 0) > now }

    /// `30m`, `2h`, `1d`, `forever`, `5h-reset`, `weekly-reset` → when a pause ends. nil = not understood, or that
    /// window's reset time is not known.
    public static func pauseEnd(_ spec: String, limits: ProfileLimits?, now: Double) -> Double? {
        switch spec {
        case "forever": return pausedForever
        case "5h-reset": return limits?.fiveHour?.resetsAt.flatMap { $0 > now ? $0 : nil }
        case "weekly-reset": return limits?.sevenDay?.resetsAt.flatMap { $0 > now ? $0 : nil }
        default:
            guard let unit = spec.last, let n = Double(spec.dropLast()), n.isFinite, n > 0,
                  let mult = ["m": 60.0, "h": 3600.0, "d": 86400.0][unit] else { return nil }
            return now + n * mult
        }
    }
    public var displayName: String { label.flatMap { $0.isEmpty ? nil : $0 } ?? name }
    /// Billed per use (an API key), not a subscription: used only when no subscription profile has room.
    public var isGateway: Bool { Gateway.kinds.contains(kind ?? "") }

    public init(name: String, dir: String, exportConfigDir: Bool, kind: String? = nil, keyFile: String? = nil,
                models: [String: String]? = nil, baseURL: String? = nil, resets: String? = nil, priority: Int? = nil, label: String? = nil, mcpShare: Bool? = nil) {
        self.name = name
        self.dir = dir
        self.exportConfigDir = exportConfigDir
        self.kind = kind
        self.keyFile = keyFile
        self.models = models
        self.baseURL = baseURL
        self.resets = resets
        self.priority = priority
        self.label = label
        self.mcpShare = mcpShare
    }
}

public struct HopperConfig: Codable, Equatable, Sendable {
    /// Fallback order: the first profile with room is used.
    public var profiles: [Profile] = []
    /// Suggest a hand-off from this percentage of the fullest window.
    public var suggestThreshold: Double = 85
    /// Past this, park the session at its next turn end (if `parkBeforePaid`).
    public var hardThreshold: Double = 97
    /// Opt-in: move at turn end without asking. Off by default.
    public var autoMove: Bool = false
    /// End the session at its next turn end past the hard threshold, instead of running into paid usage.
    public var parkBeforePaid: Bool = true
    /// Opt-in: past the hard threshold an automatic move or park happens at once, even mid-turn, instead of
    /// at the next turn end (a long turn could otherwise run past 100%). Held sessions are never cut into.
    public var moveNowAtHard: Bool = false
    /// When every profile is full, wait for the first known window reset and carry on there, instead of
    /// exiting. Nothing is billed while waiting.
    public var waitForReset: Bool = true
    /// The user's own continue prompt (placeholders: see `LaunchPlan.defaultContinuePrompt`). nil = built-in.
    public var continuePrompt: String?
    /// When pay-per-use (gateway) profiles are used: `last` only once every subscription profile is full,
    /// `order` by their place in the list like any profile, `manual` only when asked for (`-P`, `switch`).
    public var gatewayUse: String = "last"
    public static let gatewayUses = ["last", "order", "manual"]
    /// A shell command run (not waited for) on every move, limit stop and park, with `SESSIONHOPPER_EVENT`,
    /// `_FROM`, `_TO`, `_REASON`, `_DETAIL` and `_SESSION` set. nil = none.
    public var onSwitch: String?
    /// A shell command the menu-bar app runs (not waited for) when the Mac wakes from sleep, with
    /// `SESSIONHOPPER_EVENT=wake`. nil = none.
    public var onWake: String?
    /// The shared MCP login store (`McpShare`). nil = `~/.claude-mcp-store`.
    public var mcpStore: String?
    /// Which alerts go where, per profile (`Alerts`).
    public var alerts = AlertSettings()
    /// The user's own instructions, given to every supervised session at its start (SessionStart context). nil = none.
    public var sessionRules: String?
    /// Warm-up default for every Claude profile (`Warmup`); off unless turned on.
    public var warmup = WarmupSettings()
    /// The pop-up style chosen per alert kind: `AlertKind` raw value → `AlertStyle` raw value. Sparse: a missing kind
    /// uses its default (`HopperConfig.alertStyle(for:)`).
    public var alertStyles: [String: String] = [:]
    /// Idle guard: wake an unfinished session that went quiet (`IdleGuard`). Applies to sessions started while it is on.
    public var idleGuard: Bool = true
    /// Minutes of silence before the guard checks on a session. Floor `minGuardIdleMinutes`.
    public var guardIdleMinutes: Double = 20
    /// An account whose weekly (7d) usage is at or above this percent is held: never picked for a move, a new session
    /// or a hop until that window resets (`Policy.weeklyHold`). 100 = off (default); a profile may override it.
    public var weeklyBlockThreshold: Double = 100
    public static let minGuardIdleMinutes: Double = 2
    public static let maxGuardIdleMinutes: Double = 240   // what Settings offers

    public init() {}

    enum CodingKeys: String, CodingKey { case profiles, suggestThreshold, hardThreshold, autoMove, parkBeforePaid, moveNowAtHard, waitForReset, continuePrompt, gatewayUse, onSwitch, onWake, mcpStore, alerts, sessionRules, warmup, alertStyles, idleGuard, guardIdleMinutes, weeklyBlockThreshold }

    // Missing keys keep their defaults, so older config files keep loading.
    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        let d = HopperConfig()
        profiles = try c.decodeIfPresent([Profile].self, forKey: .profiles) ?? d.profiles
        suggestThreshold = try c.decodeIfPresent(Double.self, forKey: .suggestThreshold) ?? d.suggestThreshold
        hardThreshold = try c.decodeIfPresent(Double.self, forKey: .hardThreshold) ?? d.hardThreshold
        autoMove = try c.decodeIfPresent(Bool.self, forKey: .autoMove) ?? d.autoMove
        parkBeforePaid = try c.decodeIfPresent(Bool.self, forKey: .parkBeforePaid) ?? d.parkBeforePaid
        moveNowAtHard = try c.decodeIfPresent(Bool.self, forKey: .moveNowAtHard) ?? d.moveNowAtHard
        waitForReset = try c.decodeIfPresent(Bool.self, forKey: .waitForReset) ?? d.waitForReset
        continuePrompt = try c.decodeIfPresent(String.self, forKey: .continuePrompt)
        gatewayUse = try c.decodeIfPresent(String.self, forKey: .gatewayUse) ?? d.gatewayUse
        onSwitch = try c.decodeIfPresent(String.self, forKey: .onSwitch)
        onWake = try c.decodeIfPresent(String.self, forKey: .onWake)
        mcpStore = try c.decodeIfPresent(String.self, forKey: .mcpStore)
        alerts = try c.decodeIfPresent(AlertSettings.self, forKey: .alerts) ?? d.alerts
        sessionRules = try c.decodeIfPresent(String.self, forKey: .sessionRules)
        warmup = try c.decodeIfPresent(WarmupSettings.self, forKey: .warmup) ?? d.warmup
        // try?: a hand-edited, wrong-typed value must not make `load` fall back to an empty config.
        alertStyles = ((try? c.decodeIfPresent([String: String].self, forKey: .alertStyles)) ?? nil) ?? d.alertStyles
        idleGuard = ((try? c.decodeIfPresent(Bool.self, forKey: .idleGuard)) ?? nil) ?? d.idleGuard
        guardIdleMinutes = ((try? c.decodeIfPresent(Double.self, forKey: .guardIdleMinutes)) ?? nil) ?? d.guardIdleMinutes
        weeklyBlockThreshold = ((try? c.decodeIfPresent(Double.self, forKey: .weeklyBlockThreshold)) ?? nil) ?? d.weeklyBlockThreshold
    }

    /// A file that cannot be read now (`problem`) must not take a running session's profiles away: then what this process read last.
    public static func load(_ paths: StatePaths) -> HopperConfig {
        var problem: String?
        return load(paths, problem: &problem)
    }

    /// Reports the read problem from the same bytes that supplied the config or caused its fallback.
    public static func load(_ paths: StatePaths, problem: inout String?) -> HopperConfig {
        problem = nil
        guard let data = content(paths) else { return HopperConfig() }
        lastLock.lock()
        defer { lastLock.unlock() }
        do {
            let config = try JSONDecoder().decode(HopperConfig.self, from: data)
            lastRead[paths.config.path] = config
            return config
        } catch {
            problem = readProblem(paths, error: error)
            return lastRead[paths.config.path] ?? HopperConfig()
        }
    }
    /// nil: no file, or an empty one. One that is there and may not be opened gives what cannot be decoded.
    private static func content(_ paths: StatePaths) -> Data? {
        guard let data = FileIO.read(paths.config) else { return FileIO.exists(paths.config) ? Data("?".utf8) : nil }
        return data.isEmpty ? nil : data
    }
    private static let lastLock = NSLock()
    // Guarded by `lastLock`.
    nonisolated(unsafe) private static var lastRead: [String: HopperConfig] = [:]

    /// Why the file cannot be read, and what to do. nil: it can, or there is none.
    public static func problem(_ paths: StatePaths) -> String? {
        guard let data = content(paths) else { return nil }
        do { _ = try JSONDecoder().decode(HopperConfig.self, from: data); return nil }
        catch { return readProblem(paths, error: error) }
    }

    private static func readProblem(_ paths: StatePaths, error: any Error) -> String {
        let place: String
        if let e = error as? DecodingError {
            func at(_ path: [CodingKey]) -> String { path.isEmpty ? "" : " (at \(path.map { $0.intValue.map(String.init) ?? $0.stringValue }.joined(separator: ".")))" }
            switch e {
            case .keyNotFound(let key, let c): place = at(c.codingPath + [key])
            case .typeMismatch(_, let c), .valueNotFound(_, let c), .dataCorrupted(let c): place = at(c.codingPath)
            @unknown default: place = ""
            }
        } else { place = "" }
        return "\(paths.config.path) cannot be read\(place). Correct it, or rename it to start with new settings; until then no setting is saved."
    }

    public func save(_ paths: StatePaths) throws {
        // Nothing is saved over a file that cannot be read, whoever saves.
        if let why = Self.problem(paths) { throw HopperError(why) }
        try validateForSave()
        var new = self
        // The stored ntfy token belongs to the server it was stored for, not to the one that is entered next.
        let old = Self.load(paths).alerts
        if new.alerts.ntfyTokenServer == nil, old.ntfyServer != nil, old.ntfyServer != new.alerts.ntfyServer { new.alerts.ntfyTokenServer = old.ntfyServer }
        if new.alerts.ntfyServer == nil { new.alerts.ntfyTokenServer = nil }
        try FileIO.encode(new, to: paths.config)
    }

    func validateForSave() throws {
        func percent(_ value: Double) -> String { Int(exactly: value.rounded(.towardZero)).map(String.init) ?? String(value) }
        guard suggestThreshold > 0, suggestThreshold < hardThreshold, hardThreshold <= 100 else {
            throw HopperError("thresholds must satisfy 0 < suggest (\(percent(suggestThreshold))) < hard (\(percent(hardThreshold))) <= 100")
        }
        for p in profiles where p.suggestThreshold != nil || p.hardThreshold != nil {
            let s = suggest(p.name), h = hard(p.name)
            guard s > 0, s < h, h <= 100 else { throw HopperError("\(p.name): thresholds must satisfy 0 < suggest (\(percent(s))) < park (\(percent(h))) <= 100") }
        }
        guard Self.gatewayUses.contains(gatewayUse) else { throw HopperError("gateway use is one of: \(Self.gatewayUses.joined(separator: ", "))") }
        guard guardIdleMinutes.isFinite, guardIdleMinutes >= Self.minGuardIdleMinutes, guardIdleMinutes <= Self.maxGuardIdleMinutes else {
            throw HopperError("guard idle minutes must be at least \(Int(Self.minGuardIdleMinutes)) and at most \(Int(Self.maxGuardIdleMinutes))")
        }
        for t in [weeklyBlockThreshold] + profiles.compactMap(\.weeklyBlockThreshold) {
            guard t.isFinite, t > 0, t <= 100 else { throw HopperError("weekly block threshold must be above 0 and at most 100 (100 = off)") }
        }
        try warmup.validate("warm-up")
        for p in profiles { try p.warmup?.validate(p.name) }
    }

    public func profile(named name: String) -> Profile? { profiles.first { $0.name == name } }
    /// The suggest / park threshold for profile `name`: its own, else the global one.
    public func suggest(_ name: String) -> Double { profile(named: name)?.suggestThreshold ?? suggestThreshold }
    public func hard(_ name: String) -> Double { profile(named: name)?.hardThreshold ?? hardThreshold }
    /// The weekly block percent for profile `name`: its own, else the global one. nil = off (100 or more).
    public func weeklyBlock(_ name: String) -> Double? {
        let t = profile(named: name)?.weeklyBlockThreshold ?? weeklyBlockThreshold
        return t < 100 ? t : nil
    }
    /// The label of profile `name` if set, else `name` itself (also for unknown names, e.g. old log entries).
    public func display(_ name: String) -> String { profile(named: name)?.displayName ?? name }
    /// True when `label` would read like another profile ("Move to X" must stay unambiguous).
    public func labelClashes(_ label: String, for name: String) -> Bool {
        profiles.contains { $0.name != name && ($0.name.caseInsensitiveCompare(label) == .orderedSame
                                                || $0.displayName.caseInsensitiveCompare(label) == .orderedSame) }
    }

    /// `prefer` moves to the front, the rest keep their order behind it; `only` drops the rest.
    public func order(prefer: [String], only: Bool) throws -> [Profile] {
        for name in prefer where profile(named: name) == nil {
            throw HopperError("unknown profile '\(name)' (known: \(profiles.map(\.name).joined(separator: ", ")))")
        }
        let front = prefer.compactMap { profile(named: $0) }
        return only ? front : front + profiles.filter { !prefer.contains($0.name) }
    }
}

public struct HopperError: Error, CustomStringConvertible {
    public let description: String
    public init(_ description: String) { self.description = description }
}
