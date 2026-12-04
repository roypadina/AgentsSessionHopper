import Foundation
import SessionHopperCore
import UserNotifications

/// One notification per profile with a new question (however many sessions ask it), with "Move at turn end" / "Not now" / "Hold" actions.
/// Only in the packaged app: UNUserNotificationCenter needs a bundle.
@MainActor
final class Notifier: NSObject, UNUserNotificationCenterDelegate {
    static let enabledKey = "notificationsEnabled"
    static let category = "SUGGESTION"
    enum Action: String { case move = "MOVE", notNow = "NOT_NOW", hold = "HOLD" }

    private weak var model: AppModel?
    private var posted = Set<String>()
    /// Alerts already in the log when the app started are not news.
    private var seenAlerts: Set<String>?
    private let center: UNUserNotificationCenter?

    init(model: AppModel) {
        self.model = model
        center = Bundle.main.bundleIdentifier == nil ? nil : UNUserNotificationCenter.current()
        super.init()
        guard let center else { return }
        center.delegate = self
        center.setNotificationCategories([UNNotificationCategory(
            identifier: Self.category,
            actions: [UNNotificationAction(identifier: Action.move.rawValue, title: "Move at turn end"),
                      UNNotificationAction(identifier: Action.notNow.rawValue, title: "Not now"),
                      UNNotificationAction(identifier: Action.hold.rawValue, title: "Hold")],
            intentIdentifiers: [])])
        center.requestAuthorization(options: [.alert, .sound]) { _, _ in }
    }

    var enabled: Bool { UserDefaults.standard.object(forKey: Self.enabledKey) as? Bool ?? true }

    /// Called on every refresh; posts only what it has not posted before.
    func update(_ snapshot: HopperSnapshot) {
        // Alerts the engine decided on (`Alerts`: per profile and kind, one per event however many sessions moved).
        let alerts = model.map { Alerts.read($0.env.paths, last: 50) } ?? []
        let fresh = seenAlerts.map { seen in alerts.filter { !seen.contains($0.id) } } ?? []
        seenAlerts = (seenAlerts ?? []).union(alerts.map(\.id))
        guard let center else { return }
        for r in fresh where r.mac {
            let content = UNMutableNotificationContent()
            content.title = r.title
            content.body = r.body
            center.add(UNNotificationRequest(identifier: r.id, content: content, trigger: nil))
        }
        guard enabled else { return }
        // One notification per profile (`SuggestionGroup`), not one per session. A question that went away
        // may notify again when it comes back.
        let groups = snapshot.attentionGroups
        // At most one per profile: keyed by the profile, not by its question or target.
        posted.formIntersection(groups.map(\.suggestion.from))
        for g in groups where posted.insert(g.suggestion.from).inserted {
            let sug = g.suggestion
            let content = UNMutableNotificationContent()
            let from = model?.config.display(sug.from) ?? sug.from
            content.title = sug.reason == "login" ? "\(from)'s Claude login expired" : sug.reason == "limit" ? "\(from) hit its usage limit" : "\(from) is near its usage limit"
            let what = g.sessions.count == 1 ? "this conversation" : "these \(g.sessions.count) conversations"
            let folders = Array(Set(g.sessions.map { model?.tilde($0.record.cwd) ?? $0.record.cwd })).sorted().joined(separator: ", ")
            content.body = (sug.detail.map { "\($0). " } ?? "") + (sug.to.map { "Continue \(what) on \(model?.config.display($0) ?? $0)? " } ?? "No other profile has room right now. ")
                + "(\(folders))"
            content.categoryIdentifier = sug.to == nil ? "" : Self.category
            content.userInfo = ["group": g.id]
            center.add(UNNotificationRequest(identifier: "suggest|\(g.suggestion.from)", content: content, trigger: nil))
        }
    }

    nonisolated func userNotificationCenter(_ center: UNUserNotificationCenter, didReceive response: UNNotificationResponse) async {
        let action = response.actionIdentifier
        guard let id = response.notification.request.content.userInfo["group"] as? String else { return }
        await MainActor.run {
            guard let model, let g = model.snapshot.attentionGroups.first(where: { $0.id == id }) else { return }
            switch Action(rawValue: action) {
            case .move: model.confirmMove(g)
            case .notNow: model.notNow(g)
            case .hold: model.hold(g)
            case nil: break
            }
        }
    }

    nonisolated func userNotificationCenter(_ center: UNUserNotificationCenter, willPresent notification: UNNotification) async
        -> UNNotificationPresentationOptions { [.banner, .sound] }
}
