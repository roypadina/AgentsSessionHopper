import Foundation
import SessionHopperCore

/// Shows engine alerts and the move question as the app's own pop-up (`AlertPanel`), in the style chosen for their
/// kind (Settings › Alerts › Pop-up Style). One question per profile (however many sessions ask it), with "Move at
/// turn end" / "Not now" / "Hold".
@MainActor
final class Notifier {
    static let enabledKey = "notificationsEnabled"

    private weak var model: AppModel?
    private let sound: Bool
    /// Alerts already in the log when the app started are not news.
    private var seenAlerts: Set<String>?

    init(model: AppModel, sound: Bool = true) {
        self.model = model
        self.sound = sound
    }

    var enabled: Bool { UserDefaults.standard.object(forKey: Self.enabledKey) as? Bool ?? true }

    /// Called on every refresh; shows what is new, updates open questions and closes the ones that went away.
    func update(_ snapshot: HopperSnapshot) {
        guard let model else { return }
        let config = snapshot.config
        let notices = model.popupNotices
        notices.trimIfDue()
        // One question per profile (`SuggestionGroup`), not one per session.
        var groups: [SuggestionGroup] = []
        if enabled {
            for g in snapshot.attentionGroups where !groups.contains(where: { $0.suggestion.from == g.suggestion.from }) { groups.append(g) }
        }

        // Alerts the engine decided on (`Alerts`: per profile and kind, one per event however many sessions moved).
        let alerts = Alerts.read(model.env.paths, last: 50)
        let fresh = seenAlerts.map { seen in alerts.filter { !seen.contains($0.id) } } ?? []
        seenAlerts = (seenAlerts ?? []).union(alerts.map(\.id))
        let showing = fresh.filter { $0.mac && !Popups.shadowed(kind: $0.kind, profile: $0.profile, by: groups) }
        // A newer alert takes the place of an older one of its kind, so they never pile up on a Mac nobody is at.
        for r in showing { AlertPanel.dismiss(prefix: Popups.keyPrefix(r), replacement: "newer") }
        for r in showing {
            let item = Popups.item(r, percent: snapshot.percent(r.profile), config: config, usage: snapshot.usage)
            let notice = notices.alert(r, item: item)
            AlertPanel.show(item, style: config.alertStyle(for: r.kind), sound: sound, current: { [weak self] in
                guard let self, let model = self.model else { return nil }
                var latest = model.snapshot
                latest.now = Date().timeIntervalSince1970
                guard !Popups.shadowed(kind: r.kind, profile: r.profile, by: self.enabled ? latest.attentionGroups : []) else { return nil }
                return Self.currentAlert(r, before: snapshot, now: latest, paths: model.env.paths)
            }, notice: notice) { _ in }
        }

        let asked = Set(groups.map { "ask|\($0.suggestion.from)" })
        notices.questionsGone(except: asked, live: snapshot.attentionGroups)
        for key in AlertPanel.openKeys {
            let parts = key.split(separator: "|", omittingEmptySubsequences: false).map(String.init)
            // An alert a question now says better; a question answered in the menu-bar window, moved on, or turned off.
            if parts.first == "alert", parts.count == 4, Popups.shadowed(kind: parts[1], profile: parts[2], by: groups) {
                AlertPanel.dismiss(key: key, replacement: "question")
            }
            if parts.first == "ask", !asked.contains(key) { AlertPanel.dismiss(key: key) }
        }

        for g in groups {
            let item = Popups.item(g, config: config, tilde: model.tilde, usage: snapshot.usage, paths: model.env.paths)
            let from = g.suggestion.from
            let style = config.alertStyle(for: item.kind)
            if AlertPanel.openKeys.contains(item.key), openKinds[item.key] != item.kind {
                AlertPanel.dismiss(key: item.key)  // another case now (warning → limit): its own style, sound and announcement
            }
            openKinds[item.key] = item.kind
            let sessionIDs = Set(g.sessions.map(\.id))
            let notice = notices.question(g, item: item, config: config)
            AlertPanel.show(item, style: style, sound: sound, identity: g.id, current: { [weak self] in
                guard let self, let model = self.model else { return nil }
                let latest = Self.currentQuestion(id: g.id, sessions: sessionIDs, in: model.snapshot.attentionGroups)
                notice.turnedOff = latest != nil && !self.enabled
                guard self.enabled, let latest else { return nil }
                return Popups.item(latest, config: model.snapshot.config, tilde: model.tilde, usage: model.snapshot.usage, paths: model.env.paths)
            }, notice: notice) { [weak model] role in
                // The group as it is when clicked: the button answers for every session asking now.
                guard let model, let g = model.snapshot.attentionGroups.first(where: { $0.suggestion.from == from }) else { return }
                switch role {
                case .move: model.confirmMove(g)
                case .notNow: model.notNow(g)
                case .hold: model.hold(g)
                case .ok: break
                }
            }
        }
    }

    static func currentQuestion(id: String, sessions: Set<String>, in groups: [SuggestionGroup]) -> SuggestionGroup? {
        groups.first { $0.id == id && !sessions.isDisjoint(with: $0.sessions.map(\.id)) }
    }

    static func currentAlert(_ original: AlertRecord, before: HopperSnapshot, now: HopperSnapshot, paths: StatePaths) -> PopupItem? {
        var record = original
        guard let kind = AlertKind(rawValue: record.kind) else { return nil }
        let profile = record.profile
        let rule = now.config.alerts.effective(profile, kind)
        guard rule.mac else { return nil }
        let sameSessionIDs: (String) -> Set<String> = { name in
            Set(before.sessions(on: name).map(\.id)).intersection(now.sessions(on: name).map(\.id))
        }
        let sameWindow: (LimitWindow?, LimitWindow?) -> Bool = { original, current in
            guard let original, let current, original.isLive(now: now.now), current.isLive(now: now.now) else { return false }
            switch (original.resetsAt, current.resetsAt) {
            case (nil, nil): return true
            case let (old?, new?): return abs(old - new) < 120
            default: return false
            }
        }
        var percent: Double?
        let applies: Bool
        switch kind {
        case .usageWarning, .usageCritical:
            let fiveHour = record.title.hasSuffix("5-hour limit")
            let window = fiveHour ? \ProfileLimits.fiveHour : \ProfileLimits.sevenDay
            let threshold = kind == .usageCritical ? now.config.hard(profile) : now.config.suggest(profile)
            guard let current = now.limits[profile]?[keyPath: window],
                  (!rule.activeOnly || !now.sessions(on: profile).isEmpty),
                  sameWindow(before.limits[profile]?[keyPath: window], current),
                  current.usedPercentage >= threshold else { return nil }
            percent = current.usedPercentage
            let name = fiveHour ? "5-hour" : "weekly"
            record.title = "\(now.config.display(profile)): \(Int(current.usedPercentage.rounded()))% of its \(name) limit"
            record.body = Alerts.startsAgain(current.resetsAt, now: now.now)
            applies = true
        case .noRoom:
            let waiting = Set(before.sessions.filter { $0.waitingUntil != nil }.map(\.id))
            applies = now.sessions.contains { waiting.contains($0.id) && ($0.waitingUntil ?? 0) > now.now }
        case .switched:
            applies = record.to.map { !sameSessionIDs($0).isEmpty } ?? false
        case .warmup:
            if record.title.hasPrefix("Warm-up paused on ") {
                applies = now.config.profile(named: profile) != nil && WarmupState.load(paths).profiles[profile]?.autoPaused != nil
            } else {
                applies = sameWindow(before.limits[profile]?.fiveHour, now.limits[profile]?.fiveHour)
            }
        case .paid:
            let target = record.to ?? profile
            applies = !sameSessionIDs(target).isEmpty && (record.to != nil || now.config.profile(named: profile)?.isGateway == true
                || (now.percent(profile) ?? 0) >= now.config.hard(profile))
        case .guardStuck, .memory:
            let original = before.sessions.filter { $0.record.profile == profile || profile == AlertSettings.everyProfile }
            applies = now.sessions.contains { current in
                guard let old = original.first(where: { $0.id == current.id && $0.record.started == current.record.started }),
                      record.title.hasPrefix((current.record.cwd as NSString).lastPathComponent) else { return false }
                if kind == .memory {
                    guard old.record.pid == current.record.pid, let bytes = Footprint.bytes(pid: current.record.pid) else { return false }
                    return Double(bytes) >= Footprint.limitMB * 1_048_576
                }
                return old.guardState?.state == .gaveup && current.guardState?.state == .gaveup
                    && old.guardState?.since == current.guardState?.since && current.guardState?.off == false
            }
        }
        guard applies else { return nil }
        return Popups.item(record, percent: percent, config: now.config, usage: now.usage)
    }

    /// The kind each open question was shown as.
    private var openKinds: [String: String] = [:]
}
