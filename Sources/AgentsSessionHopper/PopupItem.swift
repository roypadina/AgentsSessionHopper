import SessionHopperCore
import SwiftUI

/// What a pop-up button does here; its `PopupButton.id` is the raw value.
enum PopupRole: String { case move, notNow, hold, ok }

extension PopupButton {
    init(_ role: PopupRole, _ title: String, short: String? = nil, help: String) {
        self.init(id: role.rawValue, title: title, short: short ?? title, help: help)
    }
}

extension AlertStyle {
    /// The kit shape for this setting (same raw values; `PopupTests` checks the two lists match).
    var shape: PopupShape { PopupShape(rawValue: rawValue) ?? .hairline }
}

/// A profile's usage now: percent used and when its fullest window resets.
typealias PopupUsage = (String) -> (percent: Double?, resets: Double?)

extension HopperSnapshot {
    func usage(_ profile: String) -> (percent: Double?, resets: Double?) {
        let w = limits[profile]?.blocking(now: now)?.window
        return (w?.usedPercentage, w?.resetsAt)
    }
}

/// One pop-up: an engine alert (`AlertRecord`) or a move question (`SuggestionGroup`).
@dynamicMemberLookup
struct PopupItem: Equatable {
    /// One move question per profile, one engine pop-up per alert record.
    var key: String
    /// AlertKind raw value (or "test"): picks the style.
    var kind: String
    var content: PopupContent
    /// News closes by itself; nil = stays until answered.
    var autoClose: TimeInterval?
    var agentPrompt: String? = nil

    /// Critical pop-ups always show the full card, never the compact form.
    var pinnedOpen: Bool { content.level == .critical }

    subscript<T>(dynamicMember path: KeyPath<PopupContent, T>) -> T { content[keyPath: path] }
}

@MainActor
enum Popups {
    static func keyPrefix(_ r: AlertRecord) -> String { "alert|\(r.kind)|\(r.profile)|" }

    static let ok = PopupButton(.ok, "OK", help: "Close this alert")

    /// Level, symbol and state word per kind; "test" and unknown kinds read as news.
    static func look(_ kind: String) -> (PopupLevel, String, String) {
        switch AlertKind(rawValue: kind) {
        case .switched: (.info, "arrow.triangle.swap", "MOVED")
        case .warmup: (.info, "sunrise.fill", "WARM-UP")
        case .paid: (.warn, "creditcard.fill", "PAID USAGE")
        case .usageWarning: (.warn, "exclamationmark.triangle.fill", "NEAR LIMIT")
        case .usageCritical: (.critical, "xmark.octagon.fill", "AT LIMIT")
        case .noRoom: (.critical, "tray.full.fill", "NO ROOM")
        case .guardStuck: (.warn, "hourglass", "STUCK?")
        case .memory: (.warn, "memorychip.fill", "MEMORY")
        case nil: (.info, "bell.fill", kind == "test" ? "TEST" : "ALERT")
        }
    }

    private static func badge(_ p: Double?) -> PopupBadge? { p.map { PopupBadge(value: "\(Int($0.rounded()))", unit: "%", caption: "used") } }

    /// An engine alert. `percent`: the profile's usage now (only shown for usage alerts). With `config` and `usage`, a
    /// move or no-room alert also carries Handoff's accounts.
    static func item(_ r: AlertRecord, percent p: Double?, config: HopperConfig? = nil, usage: PopupUsage? = nil) -> PopupItem {
        let (tone, symbol, word) = look(r.kind)
        var flow: PopupFlow?
        if let config, let use = usage, r.profile != AlertSettings.everyProfile {
            if r.kind == AlertKind.switched.rawValue, let to = r.to {
                flow = Self.flow(from: r.profile, to: to, verb: "moved", subject: nil, config: config, usage: use)
            } else if r.kind == AlertKind.noRoom.rawValue {
                flow = Self.flow(from: r.profile, to: nil, verb: "no target", subject: nil, config: config, usage: use)
            }
        }
        let usage = (r.kind == AlertKind.usageWarning.rawValue || r.kind == AlertKind.usageCritical.rawValue) && r.profile != AlertSettings.everyProfile
        let alert = AlertKind(rawValue: r.kind)
        let names = [r.profile, r.to].compactMap { $0 }.filter { $0 != AlertSettings.everyProfile }
        let now = Date()
        let date = ISO8601DateFormatter().date(from: r.ts)
        let prompt: String? = alert.flatMap { kind in
            guard CopyForAgent.includes(kind) else { return nil }
            return CopyForAgent.prompt(title: r.title, detail: r.body,
                                time: date.map { CopyForAgent.time($0, now: now) } ?? "at an unknown time",
                                profileNames: names.map { CopyForAgent.profileName($0, config: config ?? HopperConfig()) },
                                alert: true, needsConsent: [.noRoom, .guardStuck, .memory].contains(kind),
                                topic: config?.alerts.ntfyTopic, cliPath: AgentsSessionHopperApp.cliPath)
        }
        return PopupItem(key: keyPrefix(r) + r.id, kind: r.kind,
                         content: PopupContent(level: tone, symbol: symbol, word: word, title: r.title, detail: r.body,
                                               badge: usage ? badge(p) : nil, actions: [ok], flow: flow, canCopy: prompt != nil, close: ok),
                         autoClose: tone == .info ? 12 : nil, agentPrompt: prompt)
    }

    /// The move question for every session on one profile (same words as the menu-bar window's card).
    static func item(_ g: SuggestionGroup, config: HopperConfig, tilde: (String) -> String,
                     usage: PopupUsage = { _ in (nil, nil) }, paths: StatePaths? = nil) -> PopupItem {
        let sug = g.suggestion
        let kind = AlertKind.forQuestion(reason: sug.reason, hasTarget: sug.to != nil).rawValue
        var (tone, symbol, word) = look(kind)
        if sug.reason == "login", sug.to != nil { (symbol, word) = ("person.crop.circle.badge.exclamationmark", "LOGIN EXPIRED") }
        let better = sug.reason == Suggestion.better && sug.to != nil
        if better { (tone, symbol, word) = (.info, "arrow.up.circle.fill", "ROOM AGAIN") }
        let paused = sug.reason == "paused"
        if paused { (symbol, word) = ("pause.circle.fill", "PAUSED") }
        let from = config.display(sug.from)
        let n = g.sessions.count
        let what = n == 1 ? "this conversation" : "these \(n) conversations"
        var actions = [PopupButton(.notNow, "Not now", help: "Ask again later"),
                       PopupButton(.hold, "Hold",
                                   help: n == 1 ? "Keep this session on its profile: no park, no automatic move."
                                                : "Keep these \(n) sessions on their profile: no park, no automatic move.")]
        if let to = sug.to {
            actions.insert(PopupButton(.move, "Move to \(config.display(to)) at turn end", short: "Move",
                                       help: "Continue \(what) on \(config.display(to)) when the turn ends"), at: 0)
        }
        let title = better ? "\(config.display(sug.to ?? "")) has room again" : sug.reason == "login" ? "\(from)'s Claude login expired" : sug.reason == "limit" ? "\(from) hit its usage limit" : paused ? "\(from) is paused" : "\(from) is near its usage limit"
        let detail = better ? "Continue \(what) on \(config.display(sug.to ?? "")) instead of \(from) (\(sug.detail ?? "fallback"))?"
                : (sug.detail.map { "\($0). " } ?? "") + (sug.to.map { "Continue \(what) on \(config.display($0))?" } ?? "No other profile has room right now.")
        let folders = Array(Set(g.sessions.map { tilde($0.record.cwd) })).sorted().joined(separator: ", ")
        let prompt: String?
        if CopyForAgent.includesQuestion(sug.reason) {
            let date = paths.flatMap { paths in
                g.sessions.compactMap {
                    try? paths.session($0.id).suggest.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate
                }.min()
            }
            let now = Date()
            let when = date.map { CopyForAgent.time($0, now: now) } ?? "shown " + CopyForAgent.time(now, now: now)
            prompt = CopyForAgent.prompt(title: title, detail: detail, folders: folders, time: when,
                                         profileNames: [sug.from, sug.to].compactMap { $0 }.map { CopyForAgent.profileName($0, config: config) },
                                         loginUsesToken: sug.reason == "login" ? config.profile(named: sug.from)?.mcpShare == true : nil,
                                         needsConsent: true, topic: config.alerts.ntfyTopic, cliPath: AgentsSessionHopperApp.cliPath)
        } else { prompt = nil }
        return PopupItem(key: "ask|\(sug.from)", kind: kind, content: PopupContent(
            level: tone, symbol: symbol, word: word, title: title, detail: detail,
            meta: SuggestionCard.detail(g.sessions, tilde: tilde), badge: better || paused ? nil : badge(sug.percent), actions: actions,
            flow: flow(from: sug.from, to: sug.to, verb: sug.to == nil ? "no target" : "suggested",
                       subject: folders,
                       config: config, usage: { p in p == sug.from ? (usage(p).percent ?? (paused ? nil : sug.percent), usage(p).resets) : usage(p) }),
            canCopy: prompt != nil, close: actions.first { $0.id == PopupRole.notNow.rawValue }), agentPrompt: prompt)  // "Not now": ask again later
    }

    /// Handoff's accounts: `from` and `to` with their usage; no `to`: every Claude profile with its reset time.
    static func flow(from: String, to: String?, verb: String, subject: String?, config: HopperConfig, usage: PopupUsage) -> PopupFlow {
        func account(_ p: String, _ caption: String) -> PopupFlow.Account {
            PopupFlow.Account(name: config.display(p), caption: caption, percent: usage(p).percent)
        }
        guard let to else {
            let claude = config.profiles.filter { !$0.isGateway }.map(\.name)
            let next = claude.compactMap { usage($0).resets }.min()
            return PopupFlow(subject: subject, from: account(from, "from"),
                             to: PopupFlow.Account(name: "No profile has room", caption: next.map { "Waiting for \(ProfileLimits.resetAt($0))" } ?? "Waiting for a reset",
                                                   percent: nil, symbol: "hourglass"),
                             verb: verb, verbSymbol: "hourglass",
                             all: claude.map { account($0, usage($0).resets.map { ProfileLimits.resetAt($0) } ?? "–") })
        }
        return PopupFlow(subject: subject, from: account(from, "from"), to: account(to, "to"), verb: verb)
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
        case .usageWarning: ("Work: 88% of its 5-hour limit", "Starts again at 17:40, in about 2 hours.")
        case .usageCritical: ("Work: 97% of its 5-hour limit", "Starts again at 17:40, in about 2 hours.")
        case .noRoom: ("No profile has room", "A session stopped: every profile is full. More of these stay quiet until 17:40.")
        case .guardStuck: ("app may be stuck", "The idle guard checked this session 3 times and got no answer. It stops checking until you send a new request.")
        case .memory: ("app: high memory use", "This session's sessionhopper process holds 1.2 GB; a healthy one stays under 50 MB. Restart the session to free it and please report it (Report a Bug…).")
        }
        return AlertRecord(kind: kind.rawValue, profile: "Work", title: title, body: body, to: kind == .switched ? "Personal" : nil)
    }

    /// Six made-up profiles, so no-room shows a full grid.
    static let sampleConfig: HopperConfig = {
        var c = HopperConfig()
        c.profiles = ["Work", "Personal", "Team", "Research", "Client", "Backup"].map { Profile(name: $0, dir: "/\($0)", exportConfigDir: true) }
        return c
    }()

    /// Work at `work`%, Personal at 12%, the rest at 40% (all at 100% when `full`), each resetting at a fixed time today.
    static func sampleUsage(work: Double, full: Bool = false) -> PopupUsage {
        let hours: [String: Double] = ["Work": 16, "Personal": 17 + 10 / 60, "Team": 16 + 40 / 60, "Research": 18 + 5 / 60, "Client": 16 + 25 / 60, "Backup": 19.5]
        let midnight = Calendar.current.startOfDay(for: Date()).timeIntervalSince1970
        return { p in (full ? 100 : p == "Work" ? work : p == "Personal" ? 12 : 40, midnight + (hours[p] ?? 16) * 3600) }
    }

    /// What a kind most often looks like: the move question for usage and no-room cases, the alert for the rest.
    static func sample(_ kind: AlertKind) -> PopupItem {
        let c = sampleConfig
        switch kind {
        case .usageWarning: return item(sampleGroup(), config: c, tilde: { $0 }, usage: sampleUsage(work: 88))
        case .usageCritical: return item(sampleGroup(percent: 100, reason: "limit", detail: "5-hour limit reached"), config: c, tilde: { $0 },
                                         usage: sampleUsage(work: 100))
        case .noRoom: return item(sampleGroup(to: nil, percent: 100, reason: "limit"), config: c, tilde: { $0 }, usage: sampleUsage(work: 100, full: true))
        default: return item(sampleRecord(kind), percent: nil, config: c, usage: sampleUsage(work: 96))
        }
    }
}
