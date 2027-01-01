import CoreFoundation
import Foundation
import Observation
import SessionHopperCore

/// In-memory identity follows the panel entry and its snooze. The file is never consulted by the pop-up.
@MainActor
final class PopupNotice {
    let history: NoticeHistory
    var entry: NoticeEntry
    private(set) var appeared = false
    private(set) var snoozed = false
    private(set) var ended = false
    var turnedOff = false  // the question is still there, its pop-ups are off

    init(_ entry: NoticeEntry, history: NoticeHistory) {
        self.entry = entry
        self.history = history
    }

    func show() {
        guard !ended else { return }
        (appeared, snoozed) = (true, false)
        history.present(entry)  // "again" when its entry is still there; it may have been cleared meanwhile
    }

    /// The snooze is over; the pop-up may still have to wait for a display or for its turn.
    func woke() { snoozed = false }

    func step(_ what: NoticeStep.What, _ who: NoticeStep.Who, code: String? = nil,
              name: String? = nil, at: Date = Date(), until: Date? = nil) {
        guard appeared else { return }
        history.step(entry.id, NoticeStep(at: at, what: what, who: who, code: code, name: name, until: until))
    }

    func finish(_ what: NoticeStep.What, _ who: NoticeStep.Who, code: String? = nil, name: String? = nil) {
        guard !ended else { return }
        ended = true
        step(what, who, code: code, name: name)
    }

    /// The answer did not work: the question is still asked, by the same pop-up or by its next one.
    func moveFailed(of sessions: Int) {
        ended = false
        step(.runFailed, .app, code: sessions == 1 ? "move" : "moveSome")
    }

    /// It does not come back from its snooze.
    func over() {
        if turnedOff { finish(.closed, .app, code: "off") } else { finish(.resolved, .app, code: "over") }
    }

    func snooze(for duration: TimeInterval) {
        guard !ended else { return }
        let now = Date()
        snoozed = true
        step(.snoozed, .you, at: now, until: now.addingTimeInterval(duration))
    }

    func copy(_ prompt: String) {
        if AgentCopy.copy(prompt), !ended { step(.acted, .you, code: "copied") }
    }
}

@MainActor @Observable
final class PopupNotices {
    static let daysKey = "historyDays"
    let history: NoticeHistory
    private let defaults: UserDefaults
    private var lastTrim: Date?
    private(set) var days: Int

    private struct Question {
        let notice: PopupNotice
        let groupID: String
        var sessions: Set<String>
        var seen: Set<String>  // what its row in the history says: its buttons answer for these only
        var withdrawn = false  // gone while it was snoozed: asked again later is another question, until the pop-up is back

        func matches(_ group: SuggestionGroup) -> Bool {
            group.id == groupID && !sessions.isDisjoint(with: group.sessions.map(\.id))
        }
    }

    private var questions: [String: Question] = [:]
    @ObservationIgnored private var live: [SuggestionGroup] = []

    init(root: URL, defaults: UserDefaults = .standard) {
        history = NoticeHistory(url: root.appendingPathComponent("notices.jsonl"))
        self.defaults = defaults
        days = Self.days(from: defaults.object(forKey: Self.daysKey))
    }

    static func days(from raw: Any?) -> Int {
        guard let number = raw as? NSNumber, CFGetTypeID(number) != CFBooleanGetTypeID() else { return 7 }
        let value = number.doubleValue
        guard value.isFinite, value.rounded(.towardZero) == value else { return 7 }
        return Int(min(max(value, 1), 365))
    }

    func setDays(_ value: Int, at now: Date = Date()) -> String? {
        let value = Self.days(from: value)
        if value < days {
            do { try history.trim(days: value, now: now) }
            catch { return "Could not trim the notification history. \(error.localizedDescription)" }
        }
        days = value
        defaults.set(value, forKey: Self.daysKey)
        return nil
    }

    func start(at now: Date = Date()) {
        lastTrim = now
        let history = history, days = days
        history.load { loaded in
            _ = try? history.trim(days: days, now: now)
            for entry in loaded.entries where entry.kind != "update" && Self.wasOpen(entry) {
                history.step(entry.id, NoticeStep(at: now, what: .interrupted, who: .app, code: "quit"))
            }
        }
    }

    /// Copy leaves the panel open. Update snoozes have their own persisted schedule.
    nonisolated private static func wasOpen(_ entry: NoticeEntry) -> Bool {
        let last = entry.steps.last { $0.what != .acted || $0.code != "copied" }
        return last?.what == .shown || last?.what == .runFailed || last?.what == .shownAgain || last?.what == .snoozed
    }

    func trimIfDue(at now: Date = Date()) {
        guard let lastTrim, now.timeIntervalSince(lastTrim) >= 86_400 else { return }
        self.lastTrim = now
        let history = history, days = days
        Task.detached(priority: .utility) { _ = try? history.trim(days: days, now: now) }
    }

    func alert(_ record: AlertRecord, item: PopupItem) -> PopupNotice? {
        guard let kind = AlertKind(rawValue: record.kind) else { return nil }
        let place: String
        switch kind {
        case .usageWarning, .usageCritical: place = item.detail
        case .switched: place = "Moved automatically"
        case .paid: place = "Paid usage"
        case .noRoom: place = "Every profile is full"
        case .warmup: place = "Warm-up"
        case .guardStuck: place = "Idle guard"
        case .memory: place = "Supervisor memory"
        }
        // These two titles contain a folder name. Keep the rest of the title in the history.
        let title = switch kind {
        case .guardStuck: "A session may be stuck"
        case .memory: "A session: high memory use"
        default: item.title
        }
        return PopupNotice(NoticeEntry(id: Self.alertID(record.id), kind: record.kind,
                                       title: title, place: place, refs: ["alert": record.id]), history: history)
    }

    private static func alertID(_ id: String) -> UUID { NoticeHistory.id(from: "alert|" + id) }
    private static func groupRef(_ id: String) -> String { NoticeHistory.id(from: id).uuidString }

    func question(_ group: SuggestionGroup, item: PopupItem, config: HopperConfig) -> PopupNotice {
        let sessions = Set(group.sessions.map(\.id))
        let place = group.suggestion.to.map {
            "To \(config.display($0)) · \(sessions.count) \(sessions.count == 1 ? "conversation" : "conversations")"
        } ?? "No other profile has room"
        if var question = questions[item.key], question.matches(group),
           !question.notice.ended || AlertPanel.isOpen(key: item.key, notice: question.notice) {
            question.sessions = sessions
            if !question.notice.snoozed { question.withdrawn = false }  // its pop-up is back
            questions[item.key] = question
            if !question.notice.appeared {
                question.notice.entry.title = item.title
                question.notice.entry.place = place
                questions[item.key]?.seen = sessions
            }
            return question.notice
        }
        if let previous = questions[item.key]?.notice, !previous.snoozed {
            // Still asked in the menu-bar window, but the pop-up of this profile asks something else now.
            if live.contains(where: questions[item.key]!.matches) { previous.finish(.replaced, .app, code: "question") }
            else { previous.finish(.resolved, .app, code: "gone") }
        }
        let notice = PopupNotice(NoticeEntry(kind: "question", title: item.title, place: place,
                                            refs: ["group": Self.groupRef(group.id)]), history: history)
        questions[item.key] = Question(notice: notice, groupID: group.id, sessions: sessions, seen: sessions)
        return notice
    }

    /// `asked`: the pop-ups there should be now. `live`: every question there is, also with the pop-ups turned off.
    func questionsGone(except asked: Set<String>, live: [SuggestionGroup]) {
        self.live = live
        for (key, question) in questions {
            let isLive = live.contains(where: question.matches)
            if question.notice.snoozed, !question.notice.ended {
                question.notice.turnedOff = isLive && !asked.contains(key)
                if !isLive { questions[key]?.withdrawn = true }
            } else if !asked.contains(key) {
                if isLive { question.notice.finish(.closed, .app, code: "off") } else { question.notice.finish(.resolved, .app, code: "gone") }
                questions[key] = nil
            }
        }
    }

    func openQuestion(_ group: SuggestionGroup) -> PopupNotice? {
        guard let question = questions["ask|\(group.suggestion.from)"], question.matches(group),
              isAnswerable(question) else { return nil }
        return question.notice
    }

    @discardableResult
    func answer(_ group: SuggestionGroup, _ role: PopupRole, config: HopperConfig) -> PopupNotice? {
        guard let notice = openQuestion(group) else { return nil }
        switch role {
        case .move: notice.finish(.acted, .you, code: "move", name: group.suggestion.to.map(config.display))
        case .notNow: notice.finish(.dismissed, .you, code: "notNow")
        case .hold: notice.finish(.acted, .you, code: "hold")
        case .ok: break
        }
        return notice
    }

    func questionActions(_ entry: NoticeEntry, model: AppModel) -> NoticeLive {
        guard let (key, _, group) = liveQuestion(entry, in: model.snapshot) else {
            return NoticeLive(why: "This question is over.")
        }
        let content = Popups.item(group, config: model.config, tilde: model.tilde, usage: model.snapshot.usage).content
        var buttons = content.actions.map { button in
            NoticeButton(id: button.id, title: button.short, tip: button.help, prominent: button.id == PopupRole.move.rawValue) { [weak self, weak model] in
                guard let self, let model else { return }
                self.runQuestion(button.id, entry: entry, key: key, model: model)
            }
        }
        if content.canCopy {
            buttons.append(Self.copyButton { [weak self, weak model] in
                guard let self, let model else { return }
                self.runQuestion(AgentCopy.id, entry: entry, key: key, model: model)
            })
        }
        return NoticeLive(buttons: buttons, showing: AlertPanel.isOpen(noticeID: entry.id))
    }

    /// Snoozed counts: it is still asked.
    private func isAnswerable(_ question: Question) -> Bool {
        question.notice.appeared && !question.notice.ended && (!question.withdrawn || AlertPanel.isOpen(noticeID: question.notice.entry.id))
    }

    private func liveQuestion(_ entry: NoticeEntry, in snapshot: HopperSnapshot) -> (String, PopupNotice, SuggestionGroup)? {
        guard let (key, question) = questions.first(where: { $0.value.notice.entry.id == entry.id }),
              isAnswerable(question) else { return nil }
        var snapshot = snapshot
        snapshot.sessions.removeAll { !question.seen.contains($0.id) }
        guard let group = snapshot.attentionGroups.first(where: question.matches) else { return nil }
        return (key, question.notice, group)
    }

    private func runQuestion(_ id: String, entry: NoticeEntry, key: String, model: AppModel) {
        // Re-read live sessions at the click: a CLI/policy decision may have landed since the last refresh.
        var latest = model.snapshot
        latest.sessions = Sessions.live(model.env.paths)
        guard let (_, notice, group) = liveQuestion(entry, in: latest) else { return }
        let item = Popups.item(group, config: model.config, tilde: model.tilde, usage: latest.usage, paths: model.env.paths)
        if id == AgentCopy.id {
            if let prompt = item.agentPrompt { notice.copy(prompt) }
            return
        }
        guard item.actions.contains(where: { $0.id == id }), let role = PopupRole(rawValue: id) else { return }
        AlertPanel.dismiss(key: key)
        switch role {
        case .move: model.confirmMove(group)
        case .notNow: model.notNow(group)
        case .hold: model.hold(group)
        case .ok: break
        }
    }

    func alertActions(_ entry: NoticeEntry, records: [String: AlertRecord], model: AppModel) -> NoticeLive {
        let showing = AlertPanel.isOpen(noticeID: entry.id)
        guard let id = entry.refs["alert"], let record = records[id], Self.matches(record, entry: entry),
              let kind = AlertKind(rawValue: entry.kind), CopyForAgent.includes(kind) else { return NoticeLive(showing: showing) }
        return NoticeLive(buttons: [Self.copyButton { [weak self, weak model] in
            guard let self, let model,
                  let current = Alerts.read(model.env.paths, last: .max).last(where: { Self.matches($0, entry: entry) }),
                  let prompt = Popups.item(current, percent: nil, config: model.config).agentPrompt else { return }
            if AgentCopy.copy(prompt) { self.history.step(entry.id, NoticeStep(what: .acted, who: .you, code: "copied")) }
        }], showing: showing)
    }

    private static func matches(_ record: AlertRecord, entry: NoticeEntry) -> Bool {
        entry.id == alertID(record.id) && entry.refs["alert"] == record.id && entry.kind == record.kind
    }

    private static func copyButton(_ run: @escaping @MainActor () -> Void) -> NoticeButton {
        NoticeButton(id: AgentCopy.id, title: AgentCopy.label, symbol: AgentCopy.symbol(false), tip: AgentCopy.tip, run: run)
    }

    func recordUpdate(_ version: String, event: UpdateNotice.Event, at date: Date = Date()) {
        let entry = NoticeEntry(id: NoticeHistory.id(from: "update@\(version)"), kind: "update",
                                title: "Version \(version) is ready", refs: ["version": version])
        switch event {
        case .shown: history.present(entry, code: "updateShown", at: date)
        case .later(let until):
            history.step(entry.id, NoticeStep(at: date, what: .snoozed, who: .you, code: "updateLater", until: until))
        case .closed: history.step(entry.id, NoticeStep(at: date, what: .closed, who: .you, code: "updateClosed"))
        case .openedWhatsNew: history.step(entry.id, NoticeStep(at: date, what: .acted, who: .you, code: "updateOpened"))
        }
    }

    static func updateActions(_ entry: NoticeEntry, offered: String?, canOpen: Bool,
                              open: @escaping @MainActor () -> Void) -> NoticeLive {
        guard let version = entry.refs["version"], version == offered,
              entry.id == NoticeHistory.id(from: "update@\(version)") else { return NoticeLive() }
        return NoticeLive(buttons: [
            NoticeButton(id: "whatsNew", title: "What's New…", symbol: "sparkles",
                         tip: "See what changed in version \(version)", disabled: !canOpen, run: open)
        ])
    }

    static func words(_ step: NoticeStep) -> String? {
        switch step.code {
        case "move":
            if step.what == .runFailed { return "The move could not be queued" }
            return "You chose Move" + (step.name.map { " to \($0)" } ?? "")
        case "moveSome": return "The move could not be queued for every conversation"
        case "off": return "Closed: these pop-ups were turned off"
        case "notNow": return "You chose Not now"
        case "hold": return "You chose Hold"
        case "gone": return "No longer needed"
        case "question": return "A question took its place"
        case "over": return "It was over before it came back"
        case "updateShown": return "Shown: the update was ready"
        case "updateClosed": return "You closed the update notice"
        case "updateOpened": return "You opened What’s New"
        case "updateLater":
            guard let until = step.until else { return "You chose Later" }
            return "You chose Later, until \(until.formatted(date: .abbreviated, time: .shortened))"
        default: return nil
        }
    }
}
