import AppKit
import SessionHopperCore
import XCTest
@testable import AgentsSessionHopper

@MainActor
final class StatusMenuTests: XCTestCase {
    func testMenuLayout() {
        let m = StatusMenu.shared.menu()
        XCTAssertEqual(m.items.map { $0.isSeparatorItem ? "-" : $0.title }, [
            "Open", "Show Hand-off Log", Updates.menuTitle, "-", "Settings…", "Report a Bug…", "Show Feedback Prompt Now", "Request a Feature…", "Contribute",
            "About AgentsSessionHopper", "AgentsSessionHopper Guide", "Show All What's New Pages"]
            + (GuideLauncher.hasNews ? ["What's New in AgentsSessionHopper"] : [])
            + ["Support on Ko-fi ☕", "Show Support Prompt Now", "-", "Quit AgentsSessionHopper"])
        XCTAssertTrue(m.items.first { $0.title == "Show Support Prompt Now" }?.isAlternate == true)
        XCTAssertTrue(m.items.first { $0.title == "Show Feedback Prompt Now" }?.isAlternate == true)
        XCTAssertTrue(m.items.first { $0.title == "Show All What's New Pages" }?.isAlternate == true)
        XCTAssertEqual(m.items.last?.keyEquivalent, "q")
        XCTAssertTrue(m.items.filter { !$0.isSeparatorItem }.allSatisfy { $0.action != nil && $0.target != nil })
    }

    /// Regression (0.1.4): Settings… / Switch log… did nothing, `showSettingsWindow:` is ignored on macOS 14+.
    func testSettingsItemsOpenWindow() throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("hopper-menu-\(UUID().uuidString.prefix(6))")
        defer { try? FileManager.default.removeItem(at: root) }
        SettingsWindow.model = AppModel(env: HopperEnvironment(home: root, stateDir: root, selfPath: "/usr/bin/true"), autoRefresh: false)
        _ = NSApplication.shared  // xctest has no NSApp until something asks for it
        let item = try XCTUnwrap(StatusMenu.shared.menu().items.first { $0.title == "Show Hand-off Log" })
        NSApp.sendAction(try XCTUnwrap(item.action), to: item.target, from: item)
        let w = try XCTUnwrap(NSApp.windows.first { $0.title == "Log" })
        XCTAssertTrue(w.isVisible)
        RunLoop.main.run(until: Date().addingTimeInterval(0.5))  // hosting controller sizes the window on a later pass
        XCTAssertGreaterThan(w.frame.height, 300)
        w.close()
    }
}
