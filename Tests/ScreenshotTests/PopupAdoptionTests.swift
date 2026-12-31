import AppKit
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
        try await Task.sleep(for: .milliseconds(110))
        XCTAssertTrue(AlertPanel.openKeys.contains(sample.key))
        AlertPanel.snooze(key: sample.key, for: 0.03)
        groups = []
        try await Task.sleep(for: .milliseconds(100))
        XCTAssertFalse(AlertPanel.openKeys.contains(sample.key))
        XCTAssertEqual(actions, 0)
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
        let content = makeUpdateCard(name: GuideApp.name, icon: nil, version: "2.0", count: 2,
                                     showWhatsNew: { acted = true }, snooze: { _ in acted = true })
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
