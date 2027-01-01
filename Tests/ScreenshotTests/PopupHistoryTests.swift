import AppKit
import PadinaDesignSystem
import SwiftUI
import XCTest
@testable import AgentsSessionHopper
@testable import SessionHopperCore

@MainActor
final class PopupHistoryTests: XCTestCase {
    @MainActor private final class Fixture {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("hopper-history-\(UUID())")
        let model: AppModel
        private let presentation = AlertPanel.present
        private let isPresented = AlertPanel.isPresented
        private let screen = AlertPanel.screenUnderMouse
        private let putOnPasteboard = AgentCopy.putOnPasteboard
        var paths: StatePaths { model.env.paths }
        var history: NoticeHistory { model.popupNotices.history }
        var entries: [NoticeEntry] { history.loadNow().entries }

        init() throws {
            let env = HopperEnvironment(home: root.appendingPathComponent("home"), stateDir: root,
                                        selfPath: "/nonexistent/sessionhopper")
            var config = Popups.sampleConfig
            config.alerts.ntfyTopic = "TOPIC_PRIVATE_MARKER"
            try config.save(env.paths)
            model = AppModel(env: env, autoRefresh: false)
            model.notifier = Notifier(model: model, sound: false)
            AlertPanel.present = { _ in }
            AlertPanel.isPresented = { _ in true }
            AgentCopy.putOnPasteboard = { _ in true }
            model.refresh()
        }

        func cleanUp() {
            for key in AlertPanel.openKeys { AlertPanel.dismiss(key: key) }
            AlertPanel.present = presentation
            AlertPanel.isPresented = isPresented
            AlertPanel.screenUnderMouse = screen
            AgentCopy.putOnPasteboard = putOnPasteboard
            history.flush()
            try? FileManager.default.removeItem(at: root)
        }

        func writeQuestion(_ id: String, from: String = "Work", to: String? = "Personal", reason: String = "threshold",
                           percent: Double = 88, started: String = "2000-01-01") throws {
            var record = SessionRecord(session: id, profile: from, cwd: "/made-up/CWD_PRIVATE_MARKER")
            record.pid = getpid()
            record.started = started
            record.resume = "RESUME_PRIVATE_MARKER"
            let files = paths.session(id)
            try FileIO.encode(record, to: files.record)
            try FileIO.encode(Suggestion(from: from, to: to, percent: percent, reason: reason,
                                         detail: "BODY_PRIVATE_MARKER"), to: files.suggest)
        }

        func alert(_ kind: AlertKind, id: String, mac: Bool = true) -> AlertRecord {
            var record = Popups.sampleRecord(kind)
            record.id = id
            record.mac = mac
            Alerts.append(record, paths)
            return record
        }

        func live(_ entry: NoticeEntry) -> NoticeLive {
            model.popupNotices.questionActions(entry, model: model)
        }

        func question(_ from: String = "Work") -> NoticeEntry? {
            entries.first { $0.kind == "question" && $0.title.hasPrefix(from) }
        }
    }

    /// For this process only: the saved setting is shared with the tests that run beside this one.
    private func turnPopupsOff() {
        UserDefaults.standard.setVolatileDomain([Notifier.enabledKey: false], forName: UserDefaults.argumentDomain)
    }

    private func until(_ condition: () -> Bool, file: StaticString = #filePath, line: UInt = #line) async throws {
        let clock = ContinuousClock()
        let end = clock.now.advanced(by: .seconds(5))
        while !condition(), clock.now < end { try await Task.sleep(for: .milliseconds(10)) }
        XCTAssertTrue(condition(), "Timed out waiting for the history or panel", file: file, line: line)
    }

    func testHistoryMenuItemHasCommandYBesideTheHandOffLog() throws {
        let f = try Fixture()
        defer { f.cleanUp() }
        let previous = SettingsWindow.model
        SettingsWindow.model = f.model
        defer { SettingsWindow.model = previous }
        let items = StatusMenu.shared.menu().items
        let index = try XCTUnwrap(items.firstIndex { $0.title == "Notification History" })
        XCTAssertEqual(items[index - 1].title, "Show Hand-off Log")
        XCTAssertEqual(items[index].keyEquivalent, "y")
        XCTAssertEqual(items[index].keyEquivalentModifierMask, .command)
    }

    func testPanelRecordsShownOnceInSingleBlockAndOverflow() async throws {
        let f = try Fixture()
        defer { f.cleanUp() }
        let first = f.alert(.usageWarning, id: "warning-0")
        f.model.refresh()
        try await until { f.entries.count == 1 }
        let initial = f.entries[0].id
        // Feed the panel more rows than fit with distinct keys, even though they have the same alert kind.
        for i in 1...12 { _ = f.alert(.usageWarning, id: "warning-\(i)") }
        // A production refresh replaces the old warning, then the fresh batch arrives as a block.
        f.model.refresh()
        try await until { f.entries.count == 13 }
        XCTAssertTrue(f.entries.filter { $0.id != initial }.allSatisfy { $0.steps.map(\.what) == [.shown] })
        XCTAssertEqual(f.entries.first { $0.refs["alert"] == first.id }?.steps.map(\.what), [.shown, .replaced])
        let survivor = f.entries.first { $0.refs["alert"] == "warning-1" }
        for key in AlertPanel.openKeys where !key.hasSuffix("|warning-1") { AlertPanel.dismiss(key: key) }
        AlertPanel.groupSettingChanged()
        try await until { AlertPanel.openKeys.count == 1 }
        try await Task.sleep(for: .milliseconds(40))
        XCTAssertEqual(f.entries.first { $0.id == survivor?.id }?.steps.map(\.what), [.shown])
    }

    func testNoDisplayOrHiddenOnArrivalAddsNothing() async throws {
        let f = try Fixture()
        defer { f.cleanUp() }
        AlertPanel.screenUnderMouse = { nil }
        let undisplayed = f.alert(.switched, id: "no-screen")
        f.model.refresh()
        XCTAssertFalse(AlertPanel.openKeys.contains(Popups.keyPrefix(undisplayed) + undisplayed.id))
        XCTAssertTrue(f.entries.isEmpty)
        AlertPanel.dismiss(prefix: Popups.keyPrefix(undisplayed))
        AlertPanel.screenUnderMouse = { NSScreen.main }
        AlertPanel.isPresented = { _ in false }
        let neverPresented = f.alert(.switched, id: "not-presented")
        f.model.refresh()
        try await until { AlertPanel.panel != nil }
        AlertPanel.dismiss(key: Popups.keyPrefix(neverPresented) + neverPresented.id)
        XCTAssertTrue(f.entries.isEmpty)
        AlertPanel.isPresented = { _ in true }
        try f.writeQuestion("hidden-fixture")
        _ = f.alert(.usageWarning, id: "shadowed")
        _ = f.alert(.paid, id: "channel-off", mac: false)
        Alerts.append(AlertRecord(kind: "test", profile: "*", title: "Test", body: "Test"), f.paths)
        AlertPanel.showGroupPreview()
        f.model.refresh()
        try await until { f.entries.count == 1 }
        XCTAssertEqual(f.entries.map(\.kind), ["question"])
    }

    func testManualCloseAndNewsTimeoutAreClosedWithTheRightActor() async throws {
        let f = try Fixture()
        defer { f.cleanUp() }
        for (role, id) in [("ok", "okay"), ("close", "cross")] {
            let alert = f.alert(.usageWarning, id: id)
            f.model.refresh()
            try await until { f.entries.contains { $0.refs["alert"] == id } }
            AlertPanel.act(key: Popups.keyPrefix(alert) + alert.id, role: role)
            let steps = f.entries.first { $0.refs["alert"] == id }?.steps
            XCTAssertEqual(steps?.map(\.what), [.shown, .closed])
            XCTAssertEqual(steps?.last?.who, .you)
        }

        var news = Popups.sampleRecord(.switched)
        news.id = "timer"
        var item = Popups.item(news, percent: nil)
        XCTAssertEqual(item.autoClose, 12)
        item.autoClose = 1
        let notice = f.model.popupNotices.alert(news, item: item)
        AlertPanel.show(item, style: .island, sound: false, notice: notice) { _ in XCTFail("A timer is not a button") }
        try await until { f.entries.contains { $0.id == notice?.entry.id } }
        let showing = try XCTUnwrap(f.entries.first { $0.id == notice?.entry.id })
        let live = f.model.popupNotices.alertActions(showing, records: [news.id: news], model: f.model)
        XCTAssertTrue(live.showing)
        XCTAssertTrue(live.buttons.isEmpty)
        try await until { f.entries.first { $0.id == notice?.entry.id }?.steps.last?.what == .closed }
        let entry = try XCTUnwrap(f.entries.first { $0.id == notice?.entry.id })
        XCTAssertEqual(entry.steps.last?.who, .app)
        XCTAssertEqual(entry.outcome(showing: false), .quiet)
        XCTAssertNil(Popups.sample(.usageWarning).autoClose)
        XCTAssertNil(Popups.item(Popups.sampleRecord(.paid), percent: nil).autoClose)
    }

    func testPopupAndMenuAnswersUseTheSameSteps() async throws {
        for popup in [true, false] {
            for (role, what) in [(PopupRole.move, NoticeStep.What.acted), (.notNow, .dismissed), (.hold, .acted)] {
                let f = try Fixture()
                defer { f.cleanUp() }
                try f.writeQuestion("answer-fixture")
                f.model.refresh()
                try await until { f.question() != nil }
                let id = try XCTUnwrap(f.question()?.id)
                let group = try XCTUnwrap(f.model.snapshot.attentionGroups.first)
                if popup {
                    AlertPanel.act(key: "ask|Work", role: role.rawValue)
                } else {
                    switch role {
                    case .move: f.model.confirmMove(group)
                    case .notNow: f.model.notNow(group)
                    case .hold: f.model.hold(group)
                    case .ok: XCTFail("Unexpected answer")
                    }
                }
                let entry = try XCTUnwrap(f.entries.first { $0.id == id })
                XCTAssertEqual(entry.steps.map(\.what), [.shown, what], role.rawValue)
                XCTAssertEqual(entry.steps.last?.code, role.rawValue)
                XCTAssertEqual(entry.steps.last?.name, role == .move ? "Personal" : nil)
                XCTAssertEqual(entry.steps.last?.who, .you)
                XCTAssertEqual(f.live(entry).why, "This question is over.")
                XCTAssertFalse(AlertPanel.openKeys.contains("ask|Work"))
                let session = try XCTUnwrap(Sessions.find("answer-fixture", f.paths))
                XCTAssertEqual(session.pending?.to, role == .move ? "Personal" : nil)
                XCTAssertEqual(session.held, role == .hold)
                if role != .move { XCTAssertEqual(session.suggestion?.dismissed, true) }
            }
        }
    }

    func testFailedMoveAndGoneQuestion() async throws {
        let f = try Fixture()
        defer { f.cleanUp() }
        try f.writeQuestion("missing-target", to: "Missing")
        f.model.refresh()
        try await until { f.question() != nil }
        let original = try XCTUnwrap(f.question()?.id)
        f.model.confirmMove(try XCTUnwrap(f.model.snapshot.attentionGroups.first))
        let failed = try XCTUnwrap(f.entries.first { $0.id == original })
        XCTAssertEqual(failed.steps.map(\.what), [.shown, .acted, .runFailed])
        XCTAssertEqual(failed.steps.last?.code, "move")
        XCTAssertEqual(PopupNotices.words(try XCTUnwrap(failed.steps.last)), "The move could not be queued")
        XCTAssertEqual(f.live(failed).buttons.first?.id, "move")  // still asked, so still answerable
        AlertPanel.act(key: "ask|Work", role: "move")
        try await until { f.entries.first { $0.id == original }?.steps.last?.what == .shownAgain }
        XCTAssertEqual(f.entries.first { $0.id == original }?.steps.map(\.what), [.shown, .acted, .runFailed, .acted, .runFailed, .shownAgain])
        XCTAssertNil(Sessions.find("missing-target", f.paths)?.pending)

        FileIO.remove(f.paths.session("missing-target").suggest)
        f.model.refresh()
        try f.writeQuestion("gone-fixture")
        f.model.refresh()
        try await until { f.entries.count == 2 }
        let next = try XCTUnwrap(f.entries.first { $0.id != original }?.id)
        FileIO.remove(f.paths.session("gone-fixture").suggest)
        f.model.refresh()
        let gone = try XCTUnwrap(f.entries.first { $0.id == next })
        XCTAssertEqual(gone.steps.map(\.what), [.shown, .resolved])
        XCTAssertEqual(gone.steps.last?.code, "gone")
        XCTAssertEqual(gone.steps.last?.who, .app)
    }

    func testContentAndSnoozeKeepOneQuestionAndCanResolveAtWake() async throws {
        let f = try Fixture()
        defer { f.cleanUp() }
        try f.writeQuestion("same-session")
        f.model.refresh()
        try await until { f.question() != nil }
        let first = try XCTUnwrap(f.question())
        try f.writeQuestion("same-session", percent: 93)
        try f.writeQuestion("added-session", percent: 93)
        f.model.refresh()
        XCTAssertEqual(f.entries, [first])
        AlertPanel.snooze(key: "ask|Work", for: 0.15)
        let sleeping = try XCTUnwrap(f.question())
        XCTAssertNotNil(sleeping.steps.last?.until)
        XCTAssertEqual(sleeping.steps.last?.who, .you)
        XCTAssertEqual(f.live(sleeping).buttons.prefix(3).map(\.id), ["move", "notNow", "hold"])
        XCTAssertFalse(f.live(sleeping).showing)
        FileIO.remove(f.paths.session("same-session").suggest)
        try f.writeQuestion("added-session", percent: 94)
        f.model.refresh()
        try await until { f.question()?.steps.last?.what == .shownAgain }
        XCTAssertEqual(f.question()?.id, first.id)
        AlertPanel.snooze(key: "ask|Work", for: 0.15)
        FileIO.remove(f.paths.session("added-session").suggest)
        f.model.refresh()
        try await until { f.question()?.steps.last?.what == .resolved }
        let ended = try XCTUnwrap(f.question())
        XCTAssertEqual(ended.id, first.id)
        XCTAssertEqual(ended.steps.map(\.what), [.shown, .snoozed, .shownAgain, .snoozed, .resolved])
        XCTAssertEqual(ended.steps.last?.code, "over")
    }

    func testASnoozedQuestionCanBeAnsweredFromTheHistory() async throws {
        let f = try Fixture()
        defer { f.cleanUp() }
        try f.writeQuestion("sleeper")
        f.model.refresh()
        try await until { f.question() != nil }
        AlertPanel.snooze(key: "ask|Work", for: 0.3)
        let entry = try XCTUnwrap(f.question())
        XCTAssertTrue(NoticeHistoryApp(live: f.live).invoke("move", for: entry))
        XCTAssertEqual(Sessions.find("sleeper", f.paths)?.pending?.to, "Personal")
        try await Task.sleep(for: .milliseconds(500))  // past the snooze: it does not come back
        XCTAssertFalse(AlertPanel.openKeys.contains("ask|Work"))
        XCTAssertEqual(f.question()?.steps.map(\.what), [.shown, .snoozed, .acted])
    }

    func testHistoryAnswersOnlyForTheConversationsItsRowShows() async throws {
        let f = try Fixture()
        defer { f.cleanUp() }
        try f.writeQuestion("seen")
        f.model.refresh()
        try await until { f.question() != nil }
        let first = try XCTUnwrap(f.question())
        try f.writeQuestion("joined-later")
        f.model.refresh()
        XCTAssertTrue(NoticeHistoryApp(live: f.live).invoke("move", for: first))
        XCTAssertEqual(Sessions.find("seen", f.paths)?.pending?.to, "Personal")
        XCTAssertNil(Sessions.find("joined-later", f.paths)?.pending)
        try await until { f.entries.count == 2 }  // the rest is asked again, as a question of its own
        XCTAssertEqual(f.entries.first { $0.id == first.id }?.steps.map(\.what), [.shown, .acted])
        XCTAssertEqual(f.entries.first { $0.id != first.id }?.place, "To Personal · 1 conversation")
    }

    func testAWithdrawnSnoozedQuestionGetsItsButtonsBackOnlyWithThePopup() async throws {
        let f = try Fixture()
        defer { f.cleanUp() }
        try f.writeQuestion("withdrawn")
        f.model.refresh()
        try await until { f.question() != nil }
        AlertPanel.snooze(key: "ask|Work", for: 0.4)
        let entry = try XCTUnwrap(f.question())
        FileIO.remove(f.paths.session("withdrawn").suggest)
        f.model.refresh()
        try f.writeQuestion("withdrawn")
        f.model.refresh()
        XCTAssertTrue(f.live(entry).buttons.isEmpty)
        try f.history.clear()  // cleared while it sleeps: its return is an entry again
        try await until { f.question()?.steps.map(\.what) == [.shown] && f.live(entry).showing }
        XCTAssertEqual(f.live(entry).buttons.first?.id, "move")
        AlertPanel.act(key: "ask|Work", role: "move")  // at once, before any refresh
        XCTAssertEqual(f.question()?.steps.map(\.what), [.shown, .acted])
    }

    func testAnAnswerFromTheHistoryWhileThePopupWaitsForADisplayIsTheLastStep() async throws {
        let f = try Fixture()
        defer { f.cleanUp() }
        try f.writeQuestion("waiting")
        f.model.refresh()
        try await until { f.question() != nil }
        let entry = try XCTUnwrap(f.question())
        AlertPanel.screenUnderMouse = { nil }
        AlertPanel.snooze(key: "ask|Work", for: 0.05)
        try await Task.sleep(for: .milliseconds(300))
        XCTAssertFalse(AlertPanel.openKeys.contains("ask|Work"))
        XCTAssertTrue(NoticeHistoryApp(live: f.live).invoke("move", for: entry))
        XCTAssertEqual(Sessions.find("waiting", f.paths)?.pending?.to, "Personal")
        XCTAssertEqual(f.question()?.steps.map(\.what), [.shown, .snoozed, .acted])
    }

    func testPopupsTurnedOffJustBeforeASnoozeEndsSaysSo() async throws {
        let f = try Fixture()
        defer { f.cleanUp() }
        try f.writeQuestion("off-asleep")
        f.model.refresh()
        try await until { f.question() != nil }
        defer { UserDefaults.standard.removeVolatileDomain(forName: UserDefaults.argumentDomain) }
        AlertPanel.snooze(key: "ask|Work", for: 0.05)
        turnPopupsOff()  // no refresh in between
        try await until { f.question()?.steps.count == 3 }
        XCTAssertEqual(f.question()?.steps.last?.code, "off")
    }

    func testPopupsTurnedOffIsNotNoLongerNeeded() async throws {
        let f = try Fixture()
        defer { f.cleanUp() }
        try f.writeQuestion("off")
        f.model.refresh()
        try await until { f.question() != nil }
        defer { UserDefaults.standard.removeVolatileDomain(forName: UserDefaults.argumentDomain) }
        turnPopupsOff()
        f.model.refresh()
        XCTAssertEqual(f.question()?.steps.last?.code, "off")
        XCTAssertFalse(AlertPanel.openKeys.contains("ask|Work"))
    }

    func testASnoozedAlertReplacedWhileItWaitsForADisplayEnds() async throws {
        let f = try Fixture()
        defer { f.cleanUp() }
        let record = Popups.sampleRecord(.paid), item = Popups.item(record, percent: nil)
        let notice = try XCTUnwrap(f.model.popupNotices.alert(record, item: item))
        func show() { AlertPanel.show(item, style: .capsule, sound: false, current: { item }, notice: notice) { _ in } }
        func steps() -> [NoticeStep.What]? { f.entries.first { $0.id == notice.entry.id }?.steps.map(\.what) }
        show()
        try await until { steps() == [.shown] }
        AlertPanel.screenUnderMouse = { nil }
        AlertPanel.snooze(key: item.key, for: 0.05)
        try await until { !notice.snoozed }  // it is back, and waits for a display
        XCTAssertEqual(steps(), [.shown, .snoozed])
        AlertPanel.screenUnderMouse = { NSScreen.main }
        show()  // a display before the next try: on screen now
        try await until { steps() == [.shown, .snoozed, .shownAgain] }
        AlertPanel.act(key: item.key, role: "ok")
        XCTAssertEqual(steps(), [.shown, .snoozed, .shownAgain, .closed])

        var later = record
        later.id = "later"
        let second = try XCTUnwrap(f.model.popupNotices.alert(later, item: item))
        AlertPanel.show(item, style: .capsule, sound: false, current: { item }, notice: second) { _ in }
        try await until { f.entries.count == 2 }
        AlertPanel.screenUnderMouse = { nil }
        AlertPanel.snooze(key: item.key, for: 0.05)
        try await until { !second.snoozed }
        AlertPanel.dismiss(prefix: item.key)  // a newer one of its kind
        XCTAssertEqual(f.entries.first { $0.id == second.entry.id }?.steps.map(\.what), [.shown, .snoozed, .resolved])
    }

    func testWarningToLimitAndDifferentSessionsCannotReuseOldButtons() async throws {
        let f = try Fixture()
        defer { f.cleanUp() }
        try f.writeQuestion("original")
        f.model.refresh()
        try await until { f.question() != nil }
        let original = try XCTUnwrap(f.question())
        let stale = try XCTUnwrap(f.live(original).buttons.first { $0.id == "move" }?.run)
        try f.writeQuestion("original", reason: "limit")
        f.model.refresh()
        try await until { f.entries.count == 2 }
        let limit = try XCTUnwrap(f.entries.first { $0.id != original.id })
        XCTAssertEqual(limit.title, "Work hit its usage limit")
        XCTAssertEqual(limit.steps.map(\.what), [.shown])
        XCTAssertTrue(f.live(original).buttons.isEmpty)
        XCTAssertEqual(f.entries.first { $0.id == original.id }?.steps.last?.code, "gone")
        stale()
        XCTAssertNil(Sessions.find("original", f.paths)?.pending)

        FileIO.remove(f.paths.session("original").suggest)
        try f.writeQuestion("different", reason: "limit")
        f.model.refresh()
        try await until { f.entries.count == 3 }
        XCTAssertTrue(f.live(limit).buttons.isEmpty)
        XCTAssertEqual(f.entries.filter { $0.refs == limit.refs }.count, 2)
    }

    func testHistoryMovesTheOpenGroupWithTwoProfilesAndTwoGroupsOnTheSameProfile() async throws {
        let f = try Fixture()
        defer { f.cleanUp() }
        try f.writeQuestion("work-original", started: "2026-01-01")
        try f.writeQuestion("team-original", from: "Team")
        f.model.refresh()
        try await until { f.entries.count == 2 }
        let work = try XCTUnwrap(f.question())
        let team = try XCTUnwrap(f.question("Team"))
        let app = NoticeHistoryApp(live: f.live)
        XCTAssertEqual(app.live(work).buttons.map(\.id), ["move", "notNow", "hold", AgentCopy.id])
        XCTAssertEqual(app.live(team).buttons.map(\.id), ["move", "notNow", "hold", AgentCopy.id])

        // Another Work group is now first in the files, but it never owned the selected history row.
        try f.writeQuestion("work-earlier", to: "Research", reason: "login", started: "2025-01-01")
        XCTAssertTrue(app.invoke("move", for: work))
        XCTAssertEqual(Sessions.find("work-original", f.paths)?.pending?.to, "Personal")
        XCTAssertNil(Sessions.find("work-earlier", f.paths)?.pending)
        XCTAssertNil(Sessions.find("team-original", f.paths)?.pending)
        XCTAssertFalse(app.invoke("move", for: work))
        XCTAssertTrue(app.live(team).showing)
        XCTAssertEqual(f.entries.first { $0.id == work.id }?.steps.last?.code, "move")
    }

    func testNewerAndQuestionReplacementsKeepTheAlertReference() async throws {
        let f = try Fixture()
        defer { f.cleanUp() }
        let old = f.alert(.usageWarning, id: "old")
        f.model.refresh()
        try await until { f.entries.count == 1 }
        let new = f.alert(.usageWarning, id: "new")
        f.model.refresh()
        try await until { f.entries.count == 2 }
        XCTAssertEqual(f.entries.first { $0.refs["alert"] == old.id }?.steps.last?.code, "newer")
        try f.writeQuestion("question-replaces-alert")
        f.model.refresh()
        try await until { f.entries.count == 3 }
        let shadowed = try XCTUnwrap(f.entries.first { $0.refs["alert"] == new.id })
        XCTAssertEqual(shadowed.steps.last?.what, .replaced)
        XCTAssertEqual(shadowed.steps.last?.code, "question")
        XCTAssertEqual(shadowed.id, NoticeHistory.id(from: "alert|new"))
        XCTAssertEqual(shadowed.place, new.body)
        XCTAssertEqual(shadowed.title, new.title)
    }

    func testCopyRequiresSuccessAndHistoryUsesOnlyItsOwnAlertRecord() async throws {
        let f = try Fixture()
        defer { f.cleanUp() }
        let old = f.alert(.memory, id: "memory-old")
        f.model.refresh()
        try await until { f.entries.count == 1 }
        let entry = try XCTUnwrap(f.entries.first)
        let key = Popups.keyPrefix(old) + old.id
        AgentCopy.putOnPasteboard = { _ in false }
        AlertPanel.act(key: key, role: AgentCopy.id)
        XCTAssertEqual(f.entries.first?.steps.map(\.what), [.shown])
        var copied: [String] = []
        AgentCopy.putOnPasteboard = { copied.append($0); return true }
        AlertPanel.act(key: key, role: AgentCopy.id)
        XCTAssertTrue(AlertPanel.openKeys.contains(key))
        XCTAssertEqual(f.entries.first?.steps.map(\.what), [.shown, .acted])
        XCTAssertEqual(f.entries.first?.steps.last?.code, "copied")
        let new = f.alert(.memory, id: "memory-new")
        f.model.refresh()
        let app = NoticeHistoryApp(live: { f.model.popupNotices.alertActions($0, records: [old.id: old, new.id: new], model: f.model) })
        XCTAssertTrue(app.invoke(AgentCopy.id, for: entry))
        XCTAssertEqual(copied.count, 2)
        XCTAssertTrue(try XCTUnwrap(copied.last).contains(old.body))
        FileIO.remove(f.paths.alerts)
        Alerts.append(new, f.paths)
        XCTAssertTrue(f.model.popupNotices.alertActions(entry, records: [new.id: new], model: f.model).buttons.isEmpty)
        _ = app.invoke(AgentCopy.id, for: entry) // even a stale cached list has to recheck the log at the click
        XCTAssertEqual(copied.count, 2)
    }

    func testRestartInterruptsShowingCopiedAndSleepingOnce() async throws {
        let f = try Fixture()
        defer { f.cleanUp() }
        try f.writeQuestion("restart-fixture")
        f.model.refresh()
        try await until { f.question() != nil }
        let question = try XCTUnwrap(f.question())
        AlertPanel.snooze(key: "ask|Work", for: 0.3)
        let alert = f.alert(.memory, id: "open-after-copy")
        f.model.refresh()
        try await until { f.entries.count == 2 }
        AlertPanel.act(key: Popups.keyPrefix(alert) + alert.id, role: AgentCopy.id)
        let restarted = PopupNotices(root: f.root)
        restarted.start()
        try await until { restarted.history.loadNow().entries.allSatisfy { $0.steps.last?.what == .interrupted } }
        XCTAssertEqual(restarted.history.loadNow().entries.count, 2)
        XCTAssertTrue(restarted.history.loadNow().entries.allSatisfy { $0.steps.last?.code == "quit" })
        let sleeping = try XCTUnwrap(restarted.history.loadNow().entries.first { $0.kind == "question" })
        XCTAssertEqual(sleeping.outcome(showing: false), .quiet)  // not "Back at …"
        restarted.start()
        try await Task.sleep(for: .milliseconds(60))
        XCTAssertTrue(restarted.history.loadNow().entries.allSatisfy { $0.steps.filter { $0.what == .interrupted }.count == 1 })
        XCTAssertTrue(restarted.questionActions(question, model: f.model).buttons.isEmpty)
        FileIO.remove(f.paths.session("restart-fixture").suggest)
        f.model.refresh()
        try await until { !AlertPanel.openKeys.contains("ask|Work") && f.question()?.steps.last?.code == "over" }
    }

    func testPrivacyAndUnwritableHistoryDoNotAffectThePanel() async throws {
        let f = try Fixture()
        defer { f.cleanUp() }
        try f.writeQuestion("SESSION_PRIVATE_MARKER")
        for (kind, title) in [(AlertKind.memory, "CWD_PRIVATE_MARKER: high memory use"),
                              (.guardStuck, "CWD_PRIVATE_MARKER may be stuck")] {
            var alert = Popups.sampleRecord(kind)
            alert.id = kind.rawValue + "-privacy"
            alert.title = title
            alert.body = "BODY_PRIVATE_MARKER: sessionhopper --resume RESUME_PRIVATE_MARKER; MAIL_PRIVATE_MARKER@example.test"
            Alerts.append(alert, f.paths)
        }
        f.model.refresh()
        try await until { f.entries.count == 3 }
        let file = f.root.appendingPathComponent("notices.jsonl")
        let bytes = try String(contentsOf: file, encoding: .utf8)
        for marker in ["CWD", "SESSION", "RESUME", "BODY", "MAIL", "TOPIC"] {
            XCTAssertFalse(bytes.contains(marker + "_PRIVATE_MARKER"), marker)
        }
        XCTAssertTrue(f.entries.allSatisfy { $0.text == nil })
        XCTAssertEqual(f.question()?.place, "To Personal · 1 conversation")
        XCTAssertEqual(f.question()?.refs.values.first, NoticeHistory.id(from: "Work|threshold|Personal").uuidString)

        let broken = f.root.appendingPathComponent("regular-file")
        try Data().write(to: broken)
        let history = PopupNotices(root: broken)
        let record = Popups.sampleRecord(.paid)
        let item = Popups.item(record, percent: nil)
        let notice = history.alert(record, item: item)
        var actions: [PopupRole] = []
        AlertPanel.show(item, style: .capsule, sound: false, notice: notice) { actions.append($0) }
        try await until { notice?.appeared == true }
        AlertPanel.act(key: item.key, role: "ok")
        XCTAssertEqual(actions, [.ok])
        XCTAssertFalse(AlertPanel.openKeys.contains(item.key))
        XCTAssertTrue(history.history.loadNow().entries.isEmpty)
    }

    func testDaysAndUsageSnapshot() async throws {
        let f = try Fixture()
        defer { f.cleanUp() }
        let name = "hopper-history-test-\(UUID())"
        let defaults = try XCTUnwrap(UserDefaults(suiteName: name))
        defer { defaults.removePersistentDomain(forName: name) }
        let notices = PopupNotices(root: f.root, defaults: defaults)
        let snapshot = UsageSettings.snapshot(f.model.config)
        let now = Date()
        for age in [0, 2, 8, 366] {
            let at = now.addingTimeInterval(-Double(age) * 86_400)
            notices.history.presentNow(NoticeEntry(kind: "update", title: "Day \(age)"), at: at)
        }
        XCTAssertEqual(notices.days, 7)
        XCTAssertEqual([true, "10", 4.5, Double.infinity].map(PopupNotices.days(from:)), [7, 7, 7, 7])
        XCTAssertEqual([0, 900].map(PopupNotices.days(from:)), [1, 365])
        XCTAssertNil(notices.setDays(365))
        notices.start(at: now)
        try await until { notices.history.loadNow().entries.count == 3 }
        let count = try XCTUnwrap(notices.history.count(olderThanDays: 7, now: now))
        XCTAssertEqual(count, 1)
        XCTAssertEqual(NoticeDaysQuestion.Change(days: 7, count: count).confirm, "Delete 1 Entry")
        XCTAssertEqual(notices.history.loadNow().entries.count, 3)
        XCTAssertNil(notices.setDays(7, at: now))
        XCTAssertEqual(defaults.integer(forKey: PopupNotices.daysKey), 7)
        notices.trimIfDue(at: now.addingTimeInterval(7 * 86_400 + 1))
        try await until { notices.history.loadNow().entries.isEmpty }
        XCTAssertEqual(UsageSettings.snapshot(f.model.config), snapshot)
        XCTAssertNil(snapshot[PopupNotices.daysKey])
    }

    func testUpdateStepsAndOnlyTheOfferedVersionActs() throws {
        let f = try Fixture()
        defer { f.cleanUp() }
        let notices = f.model.popupNotices
        let now = Date()
        notices.recordUpdate("3.1", event: .shown, at: now)
        notices.recordUpdate("3.1", event: .later(until: now.addingTimeInterval(3600)), at: now)
        notices.recordUpdate("3.1", event: .shown, at: now)
        notices.recordUpdate("3.1", event: .closed, at: now)
        notices.recordUpdate("3.1", event: .openedWhatsNew, at: now)
        notices.recordUpdate("3.2", event: .shown, at: now.addingTimeInterval(60))
        let row = try XCTUnwrap(f.entries.last)
        XCTAssertEqual(row.steps.map(\.what), [.shown, .snoozed, .shownAgain, .closed, .acted])
        XCTAssertEqual(try XCTUnwrap(row.steps[1].until).timeIntervalSince(now), 3600, accuracy: 0.01)
        var offered = "3.1", opened = 0
        let app = NoticeHistoryApp(live: {
            PopupNotices.updateActions($0, offered: offered, canOpen: true, open: { opened += 1 })
        })
        XCTAssertTrue(app.invoke("whatsNew", for: row))
        offered = "3.2"
        XCTAssertFalse(app.invoke("whatsNew", for: row))
        XCTAssertEqual(opened, 1)
    }

    func testRenderHistory() async throws {
        guard let output = ProcessInfo.processInfo.environment["RENDER_HISTORY"] else { throw XCTSkip("dev-only") }
        let dir = URL(fileURLWithPath: output)
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        let f = try Fixture()
        defer { f.cleanUp() }
        let feed = NoticeFeed(history: f.history)
        let page = PopupHistoryPage(model: f.model, feed: feed, updates: Updates.notice)
        let size = CGSize(width: 510, height: 680)
        try await until { !feed.loading && !HistoryGuidePicture.feed.loading }
        for dark in [false, true] {
            let mode = dark ? "dark" : "light"
            try PopupRenderTests.png(page, size: size, to: dir.appendingPathComponent("empty-\(mode).png"), dark: dark)
            let settings = PDPane(scrolls: false) {
                PopupHistorySettings(notices: f.model.popupNotices, exampleQuestion: .init(days: 3, count: 4))
            }.windowLook()
            try PopupRenderTests.png(settings, size: CGSize(width: 560, height: 175),
                                     to: dir.appendingPathComponent("setting-\(mode).png"), dark: dark)
        }

        try f.writeQuestion("done", from: "Team")
        f.model.refresh()
        try await until { f.question("Team") != nil }
        f.model.notNow(try XCTUnwrap(f.model.snapshot.attentionGroups.first))
        _ = f.alert(.switched, id: "render-move")
        f.model.refresh()
        try await until { f.entries.count == 2 }
        _ = f.alert(.usageWarning, id: "render-usage")
        f.model.refresh()
        try await until { f.entries.count == 3 }
        try f.writeQuestion("open", from: "Research")
        try f.writeQuestion("open-too", from: "Research")
        f.model.refresh()
        try await until { f.entries.count == 4 && feed.loaded.entries.count == 4 }
        let answered = try XCTUnwrap(f.question("Team"))
        let open = try XCTUnwrap(f.question("Research"))
        for dark in [false, true] {
            let mode = dark ? "dark" : "light"
            feed.openID = answered.id
            try PopupRenderTests.png(page, size: size, to: dir.appendingPathComponent("answered-\(mode).png"), dark: dark)
            feed.openID = open.id
            try PopupRenderTests.png(page, size: size, to: dir.appendingPathComponent("history-\(mode).png"), dark: dark)
            try PopupRenderTests.png(GuidePicture(art: .notificationHistory), size: CGSize(width: 512, height: 250),
                                     to: dir.appendingPathComponent("guide-history-\(mode).png"), dark: dark)
        }
    }
}
