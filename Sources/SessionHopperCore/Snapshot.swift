import Foundation

/// Everything `status` and the menu-bar app show, read from the state directory in one go.
public struct HopperSnapshot: Codable, Equatable, Sendable {
    public var config: HopperConfig
    public var limits: [String: ProfileLimits]
    public var sessions: [LiveSession]
    public var events: [HopperEvent]
    public var now: Double
    /// Profile name → login email, for profiles where Claude Code's `.claude.json` has one.
    public var emails: [String: String]
    /// Live session id → its name (`/rename`, else Claude Code's own title), when the transcript has one.
    public var names: [String: String]
    /// Claude profiles the last login check found not logged in (`LoginStore`): never picked.
    public var signedOut: [String]

    public init(config: HopperConfig, limits: [String: ProfileLimits], sessions: [LiveSession], events: [HopperEvent], now: Double,
                emails: [String: String] = [:], names: [String: String] = [:], signedOut: [String] = []) {
        self.config = config
        self.limits = limits
        self.sessions = sessions
        self.events = events
        self.now = now
        self.emails = emails
        self.names = names
        self.signedOut = signedOut
    }

    // Older `status --json` output has no `names` or `signedOut`.
    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        config = try c.decode(HopperConfig.self, forKey: .config)
        limits = try c.decode([String: ProfileLimits].self, forKey: .limits)
        sessions = try c.decode([LiveSession].self, forKey: .sessions)
        events = try c.decode([HopperEvent].self, forKey: .events)
        now = try c.decode(Double.self, forKey: .now)
        emails = try c.decodeIfPresent([String: String].self, forKey: .emails) ?? [:]
        names = try c.decodeIfPresent([String: String].self, forKey: .names) ?? [:]
        signedOut = try c.decodeIfPresent([String].self, forKey: .signedOut) ?? []
    }

    public static func load(_ paths: StatePaths, home: URL, events n: Int = 5) -> HopperSnapshot {
        load(paths, home: home, events: n, config: HopperConfig.load(paths))
    }

    public static func load(_ paths: StatePaths, home: URL, events n: Int, config: HopperConfig) -> HopperSnapshot {
        var emails: [String: String] = [:]   // a loop, not uniqueKeysWithValues: a hand-edited config may repeat a name
        for p in config.profiles where emails[p.name] == nil { emails[p.name] = Profiles.email(of: p, home: home) }
        let sessions = Sessions.live(paths)
        var names: [String: String] = [:]
        let projects = Profiles.projectsDir(config, home: home)
        for s in sessions {
            // The conversation id moves on after `/clear`.
            let id = FileIO.readString(paths.session(s.record.session).current) ?? s.record.resume
            if let n = Transcripts.cachedTitle(id, projects: projects) { names[s.record.session] = n }
        }
        return HopperSnapshot(config: config, limits: LimitStore.all(config, paths), sessions: sessions,
                              events: EventLog.read(paths, last: n), now: FileIO.now(), emails: emails, names: names,
                              signedOut: LoginStore.all(config, paths).sorted())
    }

    public func sessions(on profile: String) -> [LiveSession] { sessions.filter { $0.record.profile == profile } }

    public func percent(_ profile: String) -> Double? { limits[profile]?.percent(now: now) }

    /// Highest usage among profiles that have live sessions (for the menu-bar label).
    public var worstLivePercent: Double? {
        Set(sessions.map(\.record.profile)).compactMap { percent($0) }.max()
    }

    public var needsAttention: [LiveSession] { sessions.filter { ($0.suggestion.map { !$0.dismissed } ?? false) && $0.pending == nil } }

    /// `needsAttention` as one question per profile: every session on a full profile asks the same thing, so they get
    /// one card and one notification, answered for all of them at once.
    public var attentionGroups: [SuggestionGroup] {
        var groups: [SuggestionGroup] = []
        for s in needsAttention {
            guard let sug = s.suggestion else { continue }
            let key = SuggestionGroup.key(sug)
            if let i = groups.firstIndex(where: { $0.id == key }) {
                groups[i].sessions.append(s)
                if (sug.percent ?? 0) > (groups[i].suggestion.percent ?? 0) { groups[i].suggestion.percent = sug.percent }
            } else {
                groups.append(SuggestionGroup(suggestion: sug, sessions: [s]))
            }
        }
        return groups
    }
}

/// Sessions with the same open question: same profile, same reason, same proposed target.
public struct SuggestionGroup: Identifiable, Equatable, Sendable {
    /// The first session's suggestion, with the highest percent of the group.
    public var suggestion: Suggestion
    public var sessions: [LiveSession]
    public var id: String { Self.key(suggestion) }
    public static func key(_ s: Suggestion) -> String { "\(s.from)|\(s.reason)|\(s.to ?? "-")" }
    public init(suggestion: Suggestion, sessions: [LiveSession]) { self.suggestion = suggestion; self.sessions = sessions }
}

public enum HopperInfo {
    public static let version = "1.35.0"
    public static let repo = URL(string: "https://github.com/roypadina/AgentsSessionHopper")!
    public static let koFi = URL(string: "https://ko-fi.com/roypadina")!
    public static let disclaimer = "AgentsSessionHopper is an independent open-source tool. It is not made by, affiliated with, or endorsed by Anthropic. Claude and Claude Code are trademarks of Anthropic, PBC."
}
