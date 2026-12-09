import Foundation

/// How the app's alert pop-up looks, chosen per `AlertKind` (Settings › Alerts › Pop-up Style).
public enum AlertStyle: String, Codable, CaseIterable, Sendable {
    case hairline, capsule, island
}

extension AlertKind {
    /// The escalating ladder for anyone who has not chosen: news is an Island, a warning a Capsule, a full plan a Hairline.
    public var defaultStyle: AlertStyle {
        switch self {
        case .switched, .warmup: return .island
        case .paid, .usageWarning: return .capsule
        case .usageCritical, .noRoom: return .hairline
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
