import AppKit
import SessionHopperCore
import XCTest
@testable import AgentsSessionHopper

@MainActor
final class PopupAdoptionTests: XCTestCase {
    func testSnoozeReturnsOnlyWhenQuestionStillExists() async throws {
        let present = AlertPanel.present
        AlertPanel.present = { _ in }
        defer { AlertPanel.present = present }
        let group = Popups.sampleGroup()
        var item = Popups.item(group, config: Popups.sampleConfig, tilde: { $0 })
        item.key = "preview-reminder"
        let sample = item
        var groups = [group], actions = 0
        let sessionIDs = Set(group.sessions.map(\.id))
        AlertPanel.show(sample, style: .handoff, sound: false, current: {
            Notifier.currentQuestion(id: group.id, sessions: sessionIDs, in: groups).map { _ in sample }
        }) { _ in actions += 1 }
        try await Task.sleep(for: .milliseconds(60))
        AlertPanel.snooze(key: sample.key, for: 0.03)
        XCTAssertFalse(AlertPanel.openKeys.contains(sample.key))
        try await waitUntilOpen([sample.key])
        AlertPanel.snooze(key: sample.key, for: 0.03)
        groups = []
        try await Task.sleep(for: .milliseconds(100))
        XCTAssertFalse(AlertPanel.openKeys.contains(sample.key))
        XCTAssertEqual(actions, 0)
    }

    func testTwoUsageRecordsCanBeSnoozedIndependently() async throws {
        let present = AlertPanel.present
        AlertPanel.present = { _ in }
        var fiveHour = Popups.sampleRecord(.usageWarning)
        fiveHour.id = "five-hour"
        var weekly = fiveHour
        weekly.id = "weekly"
        weekly.title = "Work: 91% of its weekly limit"
        let items = [fiveHour, weekly].map { record in
            var item = Popups.item(record, percent: 91)
            item.key = "preview-\(item.key)"
            return item
        }
        defer {
            for item in items { AlertPanel.dismiss(key: item.key) }
            AlertPanel.present = present
        }

        for (record, item) in zip([fiveHour, weekly], items) {
            AlertPanel.show(item, style: .handoff, sound: false, identity: record.id, current: { item }) { _ in }
            AlertPanel.snooze(key: item.key, for: 0.03)
        }
        XCTAssertTrue(items.allSatisfy { !AlertPanel.openKeys.contains($0.key) })
        try await waitUntilOpen(items.map(\.key))
    }

    func testANewerAlertReplacesTheOpenOneOfItsKindOnly() {
        let present = AlertPanel.present
        AlertPanel.present = { _ in }
        func item(_ kind: AlertKind, _ id: String) -> PopupItem {
            var record = Popups.sampleRecord(kind)
            record.id = id
            var item = Popups.item(record, percent: 91)
            item.key = "preview-\(item.key)"
            return item
        }
        let old = item(.usageWarning, "old"), other = item(.memory, "other"), new = item(.usageWarning, "new")
        defer {
            for item in [old, other, new] { AlertPanel.dismiss(key: item.key) }
            AlertPanel.present = present
        }
        for item in [old, other] { AlertPanel.show(item, style: .handoff, sound: false) { _ in } }
        AlertPanel.dismiss(prefix: "preview-" + Popups.keyPrefix(Popups.sampleRecord(.usageWarning)))
        AlertPanel.show(new, style: .handoff, sound: false) { _ in }
        XCTAssertFalse(AlertPanel.openKeys.contains(old.key))
        XCTAssertTrue(AlertPanel.openKeys.contains(other.key))
        XCTAssertTrue(AlertPanel.openKeys.contains(new.key))
    }

    func testSnoozingAnUpdatedQuestionUsesItsLatestSessions() async throws {
        let present = AlertPanel.present
        AlertPanel.present = { _ in }
        var group = Popups.sampleGroup()
        group.sessions = [group.sessions[0]]
        let first = group
        let second = Popups.sampleGroup().sessions[1]
        func item(_ group: SuggestionGroup) -> PopupItem {
            var result = Popups.item(group, config: Popups.sampleConfig, tilde: { $0 })
            result.key = "preview-question-membership"
            return result
        }
        let key = item(first).key
        defer { AlertPanel.dismiss(key: key); AlertPanel.present = present }
        func show(_ shown: SuggestionGroup) {
            let sessions = Set(shown.sessions.map(\.id))
            AlertPanel.show(item(shown), style: .handoff, sound: false, identity: shown.id, current: {
                Notifier.currentQuestion(id: shown.id, sessions: sessions, in: [group]).map(item)
            }) { _ in }
        }

        show(first)
        group.sessions.append(second)
        show(group)
        group.sessions = [second]
        show(group)
        AlertPanel.snooze(key: key, for: 0.03)
        show(group)
        XCTAssertFalse(AlertPanel.openKeys.contains(key))
        try await waitUntilOpen([key])
    }

    func testSnoozedWarmupPauseFollowsTheCurrentPauseState() throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        let paths = StatePaths(root: root)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root) }
        var before = usageSnapshot()
        before.config.alerts.set("Work", .warmup, mac: true)
        var record = Popups.sampleRecord(.warmup)
        record.title = "Warm-up paused on Work"

        XCTAssertNil(Notifier.currentAlert(record, before: before, now: before, paths: paths))
        var warmup = WarmupState()
        var profile = WarmupState.Profile()
        profile.autoPaused = "The window changed"
        warmup.profiles["Work"] = profile
        warmup.save(paths)
        var after = before
        after.limits["Work"]?.fiveHour?.resetsAt = before.now + 18_000
        XCTAssertNotNil(Notifier.currentAlert(record, before: before, now: after, paths: paths))
        XCTAssertNil(Notifier.currentAlert(Popups.sampleRecord(.warmup), before: before, now: after, paths: paths))
    }

    func testSnoozedUsageAlertRefreshesItsOwnWindow() throws {
        let before = usageSnapshot()
        var after = before
        after.now += 3_600
        after.limits["Work"]?.fiveHour?.usedPercentage = 94
        after.limits["Work"]?.sevenDay?.usedPercentage = 99
        let paths = StatePaths(root: FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString))
        let record = Popups.sampleRecord(.usageWarning)
        let item = try XCTUnwrap(Notifier.currentAlert(record, before: before, now: after, paths: paths))
        XCTAssertEqual(item.title, "Work: 94% of its 5-hour limit")
        XCTAssertEqual(item.badge?.value, "94")
        XCTAssertEqual(item.detail, Alerts.startsAgain(after.limits["Work"]?.fiveHour?.resetsAt, now: after.now))
    }

    /// A snoozed alert comes back in a task of its own, late on a busy machine: wait for it, not for a fixed time.
    private func waitUntilOpen(_ keys: [String], file: StaticString = #filePath, line: UInt = #line) async throws {
        let clock = ContinuousClock()
        let end = clock.now + .seconds(5)
        while !keys.allSatisfy(AlertPanel.openKeys.contains), clock.now < end { try await Task.sleep(for: .milliseconds(10)) }
        XCTAssertTrue(keys.allSatisfy(AlertPanel.openKeys.contains), "the snoozed alert did not come back", file: file, line: line)
    }

    private func usageSnapshot() -> HopperSnapshot {
        let now = 1_000_000.0
        var config = Popups.sampleConfig
        config.alerts.set("Work", .usageWarning, mac: true, activeOnly: false)
        return HopperSnapshot(config: config, limits: ["Work": ProfileLimits(
            fiveHour: .init(usedPercentage: 88, resetsAt: now + 7_200),
            sevenDay: .init(usedPercentage: 90, resetsAt: now + 86_400), sampledAt: now)],
            sessions: [], events: [], now: now)
    }

    func testDragAnchorsSingleToBlockRelayout() async throws {
        let present = AlertPanel.present
        AlertPanel.present = { _ in }
        defer { AlertPanel.present = present }
        var first = Popups.sample(.usageWarning), second = Popups.sample(.noRoom)
        (first.key, second.key) = ("preview-drag-1", "preview-drag-2")
        defer { AlertPanel.dismiss(key: first.key); AlertPanel.dismiss(key: second.key) }
        AlertPanel.show(first, style: .island, sound: false) { _ in }
        try await Task.sleep(for: .milliseconds(420))
        let panel = try XCTUnwrap(AlertPanel.panel)
        XCTAssertFalse(panel.isVisible)
        let before = panel.frame
        try drag(panel)
        XCTAssertNotEqual(panel.frame.origin, before.origin)
        let inset = PopupShape.island.geometry(first.content).inset
        let expected = NSPoint(x: panel.frame.minX + inset, y: panel.frame.maxY)
        AlertPanel.show(second, style: .handoff, sound: false) { _ in }
        try await Task.sleep(for: .milliseconds(360))
        let block = try XCTUnwrap(AlertPanel.panel)
        XCTAssertFalse(block === panel)
        XCTAssertEqual(block.frame.minX, expected.x, accuracy: 0.5)
        XCTAssertEqual(block.frame.maxY, expected.y, accuracy: 0.5)
    }

    func testUpdatePopupMovesWithoutRunningItsActions() throws {
        let screen = try XCTUnwrap(NSScreen.main)
        var acted = false
        let content = makeUpdateCard(name: GuideApp.name, icon: nil, version: "2.0", count: 2, automaticInstall: false,
                                     showWhatsNew: { acted = true }, openReleaseNotes: {}, snooze: { _ in acted = true })
        let panel = UpdateNoticePanel(content: content, theme: GuideApp.theme, visibleFrame: screen.visibleFrame,
                                      dismiss: { acted = true })
        defer { panel.hide() }
        let before = panel.frame
        try drag(panel)
        XCTAssertEqual(panel.frame.minX, before.minX - 52, accuracy: 0.5)
        XCTAssertEqual(panel.frame.maxY, before.maxY - 42, accuracy: 0.5)
        XCTAssertFalse(panel.isKeyWindow)
        XCTAssertFalse(panel.isVisible)
        XCTAssertFalse(acted)
    }

    private func drag(_ panel: NSPanel) throws {
        let start = NSPoint(x: panel.frame.midX, y: panel.frame.maxY - 36)
        let end = NSPoint(x: start.x - 52, y: start.y - 42)
        for (index, step) in [(NSEvent.EventType.leftMouseDown, start), (.leftMouseDragged, end), (.leftMouseUp, end)].enumerated() {
            let event = try XCTUnwrap(NSEvent.mouseEvent(with: step.0, location: panel.convertPoint(fromScreen: step.1),
                                                        modifierFlags: [], timestamp: ProcessInfo.processInfo.systemUptime,
                                                        windowNumber: panel.windowNumber, context: nil, eventNumber: index,
                                                        clickCount: 1, pressure: step.0 == .leftMouseUp ? 0 : 1))
            panel.sendEvent(event)
        }
    }
}
