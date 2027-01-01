import AppKit
import PadinaDesignSystem
import SessionHopperCore
import SwiftUI

@MainActor enum PopupHistoryWindow {
    private static var window: NoticeHistoryWindow?

    static func show(model: AppModel) {
        if window == nil {
            let feed = NoticeFeed(history: model.popupNotices.history)
            window = NoticeHistoryWindow(PopupHistoryPage(model: model, feed: feed, updates: Updates.notice))
        }
        if let window { AccessoryWindows.shared.show(window) }
    }
}

struct PopupHistoryPage: View {
    @ObservedObject var model: AppModel
    let feed: NoticeFeed
    @ObservedObject var updates: UpdateNotice
    @State private var alerts: [String: AlertRecord] = [:]

    var body: some View {
        let notices = model.popupNotices
        return NoticeHistoryPage(feed: feed, app: NoticeHistoryApp(live: { entry in
            switch entry.kind {
            case "update":
                let version = entry.refs["version"]
                return PopupNotices.updateActions(entry, offered: updates.offeredVersion, canOpen: updates.canCheck) {
                    if updates.offeredVersion == version { updates.showWhatsNew() }
                }
            case "question": return notices.questionActions(entry, model: model)
            default: return notices.alertActions(entry, records: alerts, model: model)
            }
        }, words: PopupNotices.words, icon: Self.icon), days: notices.days)
        .windowLook()
        // An alert is in the log before its pop-up is here, so new rows are the moment to read it again.
        .task(id: feed.loaded.entries.compactMap { $0.refs["alert"] }) {
            let paths = model.env.paths
            let records = await Task.detached(priority: .utility) { Alerts.read(paths, last: .max) }.value
            alerts = Dictionary(records.map { ($0.id, $0) }, uniquingKeysWith: { _, newest in newest })
        }
    }

    static func icon(_ kind: String) -> PDIcon {
        switch kind {
        case "question": "arrow.triangle.swap"
        case "update": "sparkles"
        default: PDIcon(Popups.look(kind).1)
        }
    }
}

/// The Guide uses the real page with an in-memory history and made-up profiles.
struct HistoryGuidePicture: View {
    static let feed: NoticeFeed = {
        let history = NoticeHistory(url: nil)
        let day = Calendar.current.startOfDay(for: Date())
        func at(_ hour: Int, _ minute: Int) -> Date { day.addingTimeInterval(Double(hour * 3600 + minute * 60)) }
        let open = NoticeEntry(kind: "question", title: "Work is near its usage limit", place: "To Personal · 2 conversations",
                               steps: [NoticeStep(at: at(10, 5), what: .shown, who: .app),
                                       NoticeStep(at: at(10, 6), what: .snoozed, who: .you, until: at(10, 21)),
                                       NoticeStep(at: at(10, 21), what: .shownAgain, who: .app)])
        history.begin(open)
        history.begin(NoticeEntry(kind: AlertKind.switched.rawValue, title: "Team → Personal", place: "Moved automatically",
                                  steps: [NoticeStep(at: at(9, 40), what: .shown, who: .app), NoticeStep(at: at(9, 40), what: .closed, who: .app)]))
        let feed = NoticeFeed(history: history)
        feed.openID = open.id
        return feed
    }()

    var body: some View {
        NoticeHistoryPage(feed: Self.feed, app: NoticeHistoryApp(live: { entry in
            entry.kind == "question" ? NoticeLive(buttons: [NoticeButton(id: "move", title: "Move", prominent: true) {},
                                                            NoticeButton(id: "notNow", title: "Not now") {},
                                                            NoticeButton(id: "hold", title: "Hold") {}], showing: true) : NoticeLive()
        }, words: PopupNotices.words, icon: PopupHistoryPage.icon))
            .windowLook()
            .frame(width: 510, height: 360, alignment: .top)
            .scaleEffect(0.68, anchor: .top)
            .frame(width: 347, height: 245, alignment: .top)
            .clipShape(RoundedRectangle(cornerRadius: PDRadius.card))
    }
}

struct PopupHistorySettings: View {
    let notices: PopupNotices
    var exampleQuestion: NoticeDaysQuestion.Change?

    var body: some View {
        PDGroup("Notification History", caption: "Kept on this Mac.") {
            NoticeDaysSetting(days: exampleQuestion?.days ?? notices.days,
                              countOlder: { notices.history.count(olderThanDays: $0) },
                              apply: { notices.setDays($0) })
                .disabled(exampleQuestion != nil)
            if let exampleQuestion {
                NoticeDaysQuestion(change: exampleQuestion, cancel: {}, confirm: {})
            }
        }
    }
}
