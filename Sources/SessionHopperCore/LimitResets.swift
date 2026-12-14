import Foundation

/// claude.ai "Limit resets" (Settings › Usage, e.g. a free Fable reset) still left on a profile's account.
/// ASH never reads OAuth tokens, so this reads Agents Monitor's shared usage cache
/// (`~/Library/Caches/com.roy.agentsmonitor/<config dir name>.usage.json`, the raw `/api/oauth/usage?cedar_ember=1` body).
/// No Agents Monitor, an older one, or an unreadable body: no resets, never an error. Using one stays in Claude Code (`/limit-reset`).
public enum LimitResets {
    public struct Grant: Equatable, Sendable {
        public let label: String
        public let left: Int
        public let expiresAt: Double?
        public let usableNow: Bool
    }

    public static func file(forDir dir: String, home: String = NSHomeDirectory()) -> URL {
        let name = URL(fileURLWithPath: (dir as NSString).expandingTildeInPath).standardizedFileURL.lastPathComponent
        return URL(fileURLWithPath: home).appendingPathComponent("Library/Caches/com.roy.agentsmonitor/\(name).usage.json")
    }

    /// A cache entry older than this is not shown: Agents Monitor stopped checking that account, and a one-time
    /// reset may already be used. shortcut: fixed hour, not Agents Monitor's own poll interval; tie them if it shows gaps.
    public static let maxAge: Double = 3600

    /// `home`: the hopper environment's home (tests use a temporary one).
    public static func read(_ p: Profile, home: String, now: Double = Date().timeIntervalSince1970) -> [Grant] {
        guard !p.isGateway, let data = FileIO.read(file(forDir: p.dir, home: home)),
              let entry = FileIO.jsonObject(data), let body = entry["body"] as? String,
              let fetched = (entry["fetched_at"] as? NSNumber)?.doubleValue, now - fetched < maxAge else { return [] }
        return parse(Data(body.utf8))
    }

    /// Grants with resets left (`cedar_ember.grants[]`, Anthropic's undocumented field names), soonest expiry first.
    public static func parse(_ body: Data) -> [Grant] {
        guard let root = FileIO.jsonObject(body), let ce = root["cedar_ember"] as? [String: Any],
              let grants = ce["grants"] as? [[String: Any]] else { return [] }
        let iso = ISO8601DateFormatter()
        return grants.compactMap { g -> Grant? in
            guard let left = (g["resets_left"] as? NSNumber)?.intValue, left > 0 else { return nil }
            return Grant(label: g["label"] as? String ?? "Limit reset", left: left,
                         expiresAt: (g["ends_at"] as? String).flatMap { iso.date(from: $0) }?.timeIntervalSince1970,
                         usableNow: g["usable_now"] as? Bool == true && g["paused"] as? Bool != true)
        }
        .sorted { ($0.expiresAt ?? .infinity) < ($1.expiresAt ?? .infinity) }
    }

    /// The row's how-to, only while a reset can be used now: the app never redeems one itself.
    public static let hintText = "Run /limit-reset in Claude Code on this profile"
    public static func hint(_ grants: [Grant], now: Double) -> String? {
        grants.contains { $0.usableNow && ($0.expiresAt ?? .infinity) > now } ? hintText : nil
    }

    /// The profile row's line: "1 limit reset · use by Mar 9" (expired grants dropped).
    public static func summary(_ grants: [Grant], now: Double) -> String? {
        let live = grants.filter { ($0.expiresAt ?? .infinity) > now }
        let count = live.reduce(0) { $0 + $1.left }
        guard count > 0 else { return nil }
        var text = count == 1 ? "1 limit reset" : "\(count) limit resets"
        if let first = live.first?.expiresAt {
            text += " · use by " + Date(timeIntervalSince1970: first).formatted(.dateTime.month(.abbreviated).day())
        }
        if !live.contains(where: \.usableNow) { text += " · not usable now" }
        return text
    }
}
