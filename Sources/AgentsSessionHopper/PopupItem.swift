import SessionHopperCore
import SwiftUI

/// How much a pop-up asks for attention. Drives hue, symbol and state word together: never colour alone.
enum PopupTone {
    case info, warn, critical

    var signal: Color {
        switch self {
        case .info: PopupTheme.info
        case .warn: PopupTheme.warn
        case .critical: PopupTheme.critical
        }
    }
}

struct PopupAction: Equatable {
    enum Role { case move, notNow, hold, ok }
    var role: Role
    var title: String
    var short: String
    var help: String
}

/// What one pop-up shows: an engine alert (`AlertRecord`) or a move question (`SuggestionGroup`).
struct PopupItem: Equatable {
    /// "ask|<from>" or "alert|<kind>|<profile>": one panel per key.
    var key: String
    /// AlertKind raw value (or "test"): picks the style.
    var kind: String
    var tone: PopupTone
    var symbol: String
    var word: String
    var title: String
    var detail: String
    var meta: String?
    /// Usage percent, drawn with a "%" unit; nil = no numeral.
    var numeral: String?
    /// The first one is the one filled button.
    var actions: [PopupAction]
    /// News closes by itself; nil = stays until answered.
    var autoClose: TimeInterval?

    /// Critical pop-ups always show the full card, never the compact form.
    var pinnedOpen: Bool { tone == .critical }
}

@MainActor
enum Popups {
    static let ok = PopupAction(role: .ok, title: "OK", short: "OK", help: "Close this alert")

    /// Tone, symbol and state word per kind; "test" and unknown kinds read as news.
    static func look(_ kind: String) -> (PopupTone, String, String) {
        switch AlertKind(rawValue: kind) {
        case .switched: (.info, "arrow.triangle.swap", "MOVED")
        case .warmup: (.info, "sunrise.fill", "WARM-UP")
        case .paid: (.warn, "creditcard.fill", "PAID USAGE")
        case .usageWarning: (.warn, "exclamationmark.triangle.fill", "NEAR LIMIT")
        case .usageCritical: (.critical, "xmark.octagon.fill", "AT LIMIT")
        case .noRoom: (.critical, "tray.full.fill", "NO ROOM")
        case nil: (.info, "bell.fill", kind == "test" ? "TEST" : "ALERT")
        }
    }

    private static func percent(_ p: Double?) -> String? { p.map { "\(Int($0.rounded()))" } }

    /// An engine alert. `percent`: the profile's usage now (only shown for usage alerts).
    static func item(_ r: AlertRecord, percent p: Double?) -> PopupItem {
        let (tone, symbol, word) = look(r.kind)
        let usage = (r.kind == AlertKind.usageWarning.rawValue || r.kind == AlertKind.usageCritical.rawValue) && r.profile != AlertSettings.everyProfile
        return PopupItem(key: "alert|\(r.kind)|\(r.profile)", kind: r.kind, tone: tone, symbol: symbol, word: word,
                         title: r.title, detail: r.body, meta: nil, numeral: usage ? percent(p) : nil,
                         actions: [ok], autoClose: tone == .info ? 12 : nil)
    }

    /// The move question for every session on one profile (same words as the menu-bar window's card).
    static func item(_ g: SuggestionGroup, config: HopperConfig, tilde: (String) -> String) -> PopupItem {
        let sug = g.suggestion
        let kind = AlertKind.forQuestion(reason: sug.reason, hasTarget: sug.to != nil).rawValue
        var (tone, symbol, word) = look(kind)
        if sug.reason == "login", sug.to != nil { (symbol, word) = ("person.crop.circle.badge.exclamationmark", "LOGIN EXPIRED") }
        let from = config.display(sug.from)
        let n = g.sessions.count
        let what = n == 1 ? "this conversation" : "these \(n) conversations"
        var actions = [PopupAction(role: .notNow, title: "Not now", short: "Not now", help: "Ask again later"),
                       PopupAction(role: .hold, title: "Hold", short: "Hold",
                                   help: n == 1 ? "Keep this session on its profile: no park, no automatic move."
                                                : "Keep these \(n) sessions on their profile: no park, no automatic move.")]
        if let to = sug.to {
            actions.insert(PopupAction(role: .move, title: "Move to \(config.display(to)) at turn end", short: "Move",
                                       help: "Continue \(what) on \(config.display(to)) when the turn ends"), at: 0)
        }
        return PopupItem(
            key: "ask|\(sug.from)", kind: kind, tone: tone, symbol: symbol, word: word,
            title: sug.reason == "login" ? "\(from)'s Claude login expired" : sug.reason == "limit" ? "\(from) hit its usage limit" : "\(from) is near its usage limit",
            detail: (sug.detail.map { "\($0). " } ?? "") + (sug.to.map { "Continue \(what) on \(config.display($0))?" } ?? "No other profile has room right now."),
            meta: SuggestionCard.detail(g.sessions, tilde: tilde), numeral: percent(sug.percent), actions: actions, autoClose: nil)
    }

    /// An open or new question already says what this usage or no-room alert would: show only the question.
    static func shadowed(kind: String, profile: String, by groups: [SuggestionGroup]) -> Bool {
        switch kind {
        case AlertKind.usageWarning.rawValue, AlertKind.usageCritical.rawValue: groups.contains { $0.suggestion.from == profile }
        case AlertKind.noRoom.rawValue: groups.contains { $0.suggestion.to == nil }
        default: false
        }
    }

    // MARK: Sample data (Preview, review renders, Guide pictures): fixed, no real names or folders.

    static func sampleGroup(from: String = "Work", to: String? = "Personal", percent: Double = 88, reason: String = "threshold",
                            detail: String? = nil, folders: [String] = ["~/Code/app", "~/Code/api"]) -> SuggestionGroup {
        let sessions = folders.enumerated().map { i, cwd in
            LiveSession(record: SessionRecord(session: "s\(i)", profile: from, cwd: cwd), busy: i == 0)
        }
        return SuggestionGroup(suggestion: Suggestion(from: from, to: to, percent: percent, reason: reason, detail: detail), sessions: sessions)
    }

    static func sampleRecord(_ kind: AlertKind) -> AlertRecord {
        let (title, body): (String, String) = switch kind {
        case .switched: ("Work → Personal", "Work hit its usage limit. Sessions continue on Personal. More moves off Work stay quiet until 17:40.")
        case .warmup: ("Warm-up: Personal", "Personal: started its 5-hour window at 07:00, so it resets at 12:00.")
        case .paid: ("Work → OpenRouter (pay per use)", "A session now runs on OpenRouter, billed per token. More moves there stay quiet for 10 minutes.")
        case .usageWarning: ("Work: 88% of its 5-hour limit", "Work passed 85% of its 5-hour usage, resets 17:40.")
        case .usageCritical: ("Work: 97% of its 5-hour limit", "Work passed 97% of its 5-hour usage, resets 17:40.")
        case .noRoom: ("No profile has room", "A session stopped: every profile is full. More of these stay quiet until 17:40.")
        }
        return AlertRecord(kind: kind.rawValue, profile: "Work", title: title, body: body)
    }

    /// What a kind most often looks like: the move question for usage and no-room cases, the alert for the rest.
    static func sample(_ kind: AlertKind) -> PopupItem {
        let c = HopperConfig()
        switch kind {
        case .usageWarning: return item(sampleGroup(), config: c, tilde: { $0 })
        case .usageCritical: return item(sampleGroup(percent: 100, reason: "limit", detail: "5-hour limit reached"), config: c, tilde: { $0 })
        case .noRoom: return item(sampleGroup(to: nil, percent: 100, reason: "limit"), config: c, tilde: { $0 })
        default: return item(sampleRecord(kind), percent: nil)
        }
    }
}
