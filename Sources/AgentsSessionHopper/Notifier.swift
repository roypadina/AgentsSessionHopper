import Foundation
import SessionHopperCore

/// Shows engine alerts and the move question as the app's own pop-up (`AlertPanel`), in the style chosen for their
/// kind (Settings › Alerts › Pop-up Style). One question per profile (however many sessions ask it), with "Move at
/// turn end" / "Not now" / "Hold".
@MainActor
final class Notifier {
    static let enabledKey = "notificationsEnabled"

    private weak var model: AppModel?
    /// Alerts already in the log when the app started are not news.
    private var seenAlerts: Set<String>?

    init(model: AppModel) {
        self.model = model
    }

    var enabled: Bool { UserDefaults.standard.object(forKey: Self.enabledKey) as? Bool ?? true }

    /// Called on every refresh; shows what is new, updates open questions and closes the ones that went away.
    func update(_ snapshot: HopperSnapshot) {
        guard let model else { return }
        let config = snapshot.config
        // One question per profile (`SuggestionGroup`), not one per session.
        var groups: [SuggestionGroup] = []
        if enabled {
            for g in snapshot.attentionGroups where !groups.contains(where: { $0.suggestion.from == g.suggestion.from }) { groups.append(g) }
        }

        // Alerts the engine decided on (`Alerts`: per profile and kind, one per event however many sessions moved).
        let alerts = Alerts.read(model.env.paths, last: 50)
        let fresh = seenAlerts.map { seen in alerts.filter { !seen.contains($0.id) } } ?? []
        seenAlerts = (seenAlerts ?? []).union(alerts.map(\.id))
        for r in fresh where r.mac && !Popups.shadowed(kind: r.kind, profile: r.profile, by: groups) {
            AlertPanel.show(Popups.item(r, percent: snapshot.percent(r.profile), config: config, usage: snapshot.usage), style: config.alertStyle(for: r.kind)) { _ in }
        }

        let asked = Set(groups.map { "ask|\($0.suggestion.from)" })
        for key in AlertPanel.openKeys {
            let parts = key.split(separator: "|", omittingEmptySubsequences: false).map(String.init)
            // An alert a question now says better; a question answered in the menu-bar window, moved on, or turned off.
            if parts.first == "alert", parts.count == 3, Popups.shadowed(kind: parts[1], profile: parts[2], by: groups) { AlertPanel.dismiss(key: key) }
            if parts.first == "ask", !asked.contains(key) { AlertPanel.dismiss(key: key) }
        }

        for g in groups {
            let item = Popups.item(g, config: config, tilde: model.tilde, usage: snapshot.usage)
            let from = g.suggestion.from
            let style = config.alertStyle(for: item.kind)
            if AlertPanel.openKeys.contains(item.key), openKinds[item.key] != item.kind {
                AlertPanel.dismiss(key: item.key)  // another case now (warning → limit): its own style, sound and announcement
            }
            openKinds[item.key] = item.kind
            AlertPanel.show(item, style: style) { [weak model] role in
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

    /// The kind each open question was shown as.
    private var openKinds: [String: String] = [:]
}
