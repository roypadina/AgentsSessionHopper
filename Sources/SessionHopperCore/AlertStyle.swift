import Foundation

/// How the app's alert pop-up looks, chosen per `AlertKind` (Settings › Alerts › Pop-up Style).
public enum AlertStyle: String, Codable, CaseIterable, Sendable {
    case hairline, capsule, island, handoff
}

extension AlertKind {
    /// For anyone who has not chosen: every move case is a Handoff (the session, from one account to another),
    /// warm-up an Island and paid usage a Capsule.
    public var defaultStyle: AlertStyle {
        switch self {
        case .switched, .usageWarning, .usageCritical, .noRoom: return .handoff
        case .warmup: return .island
        case .paid, .guardStuck, .memory: return .capsule
        }
    }

    /// The kind whose style a move question uses: no target → no room; a limit or login stop → critical; else a warning.
    public static func forQuestion(reason: String, hasTarget: Bool) -> AlertKind {
        if !hasTarget { return .noRoom }
        return reason == "limit" || reason == "login" ? .usageCritical : .usageWarning
    }
}

extension HopperConfig {
    /// `kind`: an `AlertKind` raw value; "test" or anything unknown counts as `switch`. An unknown style → the default.
    public func alertStyle(for kind: String) -> AlertStyle {
        let k = AlertKind(rawValue: kind) ?? .switched
        return alertStyles[k.rawValue].flatMap(AlertStyle.init(rawValue:)) ?? k.defaultStyle
    }
}

// Public inits so the app can build sample pop-ups (Settings › Preview, Guide pictures) without a live session.
extension SessionRecord {
    public init(session: String, profile: String, cwd: String) {
        self.init(session: session, resume: session, pid: 0, child: 0, profile: profile, cwd: cwd, started: "")
    }
}

extension LiveSession {
    public init(record: SessionRecord, busy: Bool) {
        self.init(record: record, busy: busy, held: false, pending: nil, suggestion: nil, waitingUntil: nil)
    }
}

extension Suggestion {
    public init(from: String, to: String?, percent: Double?, reason: String, detail: String?) {
        self.init(from: from, to: to, percent: percent, reason: reason, dismissed: false, detail: detail)
    }
}

extension AlertRecord {
    public init(kind: String, profile: String, title: String, body: String, to: String? = nil) {
        self.init(id: "sample", ts: "", kind: kind, profile: profile, title: title, body: body, mac: true, ntfy: false, to: to)
    }
}
