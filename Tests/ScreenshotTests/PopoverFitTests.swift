import AppKit
import PadinaDesignSystem
import SwiftUI
import XCTest
@testable import AgentsSessionHopper

/// The window-fit math: shrink to the content, same top edge.
final class PopoverFitMathTests: XCTestCase {
    func test_fittedShrinksToContentKeepingTop() throws {
        // The live numbers (2026-12-12): window grew to 543 for a card, the content went back to 434.
        let fit = try XCTUnwrap(SupportPanel.fitted(window: NSRect(x: 1889, y: 505, width: 360, height: 543), host: 543, content: 434))
        XCTAssertEqual(fit, NSRect(x: 1889, y: 614, width: 360, height: 434))
        XCTAssertEqual(fit.maxY, 1048)
    }

    func test_fittedLeavesAFittingWindowAlone() {
        XCTAssertNil(SupportPanel.fitted(window: NSRect(x: 0, y: 0, width: 360, height: 434), host: 434, content: 434))
        XCTAssertNil(SupportPanel.fitted(window: NSRect(x: 0, y: 0, width: 360, height: 434), host: 434, content: 433.5), "sub-point slack is rounding")
    }

    func test_fittedNeverGrowsOrCollapses() {
        XCTAssertNil(SupportPanel.fitted(window: NSRect(x: 0, y: 0, width: 360, height: 434), host: 434, content: 543), "growing is MenuBarExtra's job")
        XCTAssertNil(SupportPanel.fitted(window: NSRect(x: 0, y: 0, width: 360, height: 434), host: 434, content: 0), "no layout yet")
    }
}

/// Every row stays readable: the widest usage text and a long profile name fit their columns (Roy's screenshot,
/// 2026-12-13: "7d 100%" showed as "7d 10…", a longer account name cut short).
@MainActor
final class PopoverWidthTests: XCTestCase {
    private func width(_ text: some View) -> CGFloat { NSHostingView(rootView: text.fixedSize()).fittingSize.width }

    func test_widestUsageFits() {
        for s in ["7d 100%", "5h 100%"] {
            XCTAssertLessThanOrEqual(width(Text(s).font(UsageRow.usageFont)), UsageRow.usageWidth, s)
        }
    }

    func test_longProfileNameFits() {
        XCTAssertLessThanOrEqual(width(Text("second-team").font(UsageRow.nameFont)), UsageRow.nameWidth)
    }

    func test_theNameTakesTheFreeRoomOfItsRow() {
        for name in ["internal-tools", "second-team"] {
            let widest = UsageRow.identityWidth(name)
            XCTAssertLessThanOrEqual(widest, UsageRow.columns(widest: widest, anySessions: true).name, name)
        }
        XCTAssertEqual(UsageRow.columns(widest: 40, anySessions: true).name, UsageRow.nameWidth)
        XCTAssertEqual(UsageRow.columns(widest: 400, anySessions: true).name, 102)
        XCTAssertTrue(UsageRow.columns(widest: 90, anySessions: false).sessionsSlot)
        XCTAssertFalse(UsageRow.columns(widest: 150, anySessions: false).sessionsSlot)
        XCTAssertEqual(UsageRow.columns(widest: 400, anySessions: false).name, 206)
    }

    func test_sessionsButtonFits() {
        XCTAssertLessThanOrEqual(width(Button {} label: { SessionsLabel(count: 12) }.buttonStyle(PDButtonStyle(small: true))), UsageRow.sessionsWidth)
    }

    func test_windowIsAsWideAsTheContent() throws {
        let (model, root) = try ScreenshotRenderTests().sampleModel()
        defer { try? FileManager.default.removeItem(at: root) }
        XCTAssertEqual(NSHostingView(rootView: PopoverView(model: model)).fittingSize.width, PopoverView.width)
    }
}

/// A card leaves the menu-bar window and the content hangs from the window's top, right under the menu bar.
///
/// What macOS 27's MenuBarExtra really does (DebugHook repro, 2026-12-12, all pins off): it GROWS its window when the
/// content grows and never shrinks it, so a card leaving left the content centred in the taller window, half the slack
/// as a gap under the bar. This emulates exactly that (grow-only placement) around the real PopoverView.
@MainActor
extension ScreenshotRenderTests {
    func test_popoverContentHangsFromTopAfterCardLeavesWhileOpen() throws { try cardLeaves(hidden: false) }

    /// The card goes while the window is closed (answered on the floating pop-up), then the window opens again.
    func test_popoverContentHangsFromTopAfterCardLeavesWhileClosed() throws { try cardLeaves(hidden: true) }

    private func cardLeaves(hidden: Bool) throws {
        let (model, root) = try sampleModel()
        let screen = try XCTUnwrap(NSScreen.screens.first)
        let bar = NSRect(x: screen.frame.maxX - 400, y: screen.frame.maxY - 30, width: 32, height: 30)
        let panel = NSPanel(contentRect: .zero, styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        defer { panel.orderOut(nil); try? FileManager.default.removeItem(at: root) }
        panel.alphaValue = 0
        panel.ignoresMouseEvents = true
        panel.level = .popUpMenu
        let host = NSHostingView(rootView: PopoverView(model: model).background(PopoverWindowReader()))
        host.sizingOptions = []  // sized below, as MenuBarExtra sizes it
        panel.contentView = host
        /// MenuBarExtra: hang 2 pt under the status item, and only ever grow.
        func growOnly() {
            let h = NSHostingView(rootView: PopoverView(model: model)).fittingSize.height
            guard h > panel.frame.height else { return }
            panel.setFrame(NSRect(x: bar.minX, y: bar.minY - 2 - h, width: PopoverView.width, height: h), display: false)
        }
        growOnly()
        panel.orderFrontRegardless()
        RunLoop.main.run(until: Date().addingTimeInterval(0.3))
        XCTAssertTrue(SupportPrompt.shared.popover === panel)
        let top = panel.frame.maxY, tall = panel.frame.height

        if hidden { panel.orderOut(nil); RunLoop.main.run(until: Date().addingTimeInterval(0.2)) }
        model.notNow(try XCTUnwrap(model.snapshot.attentionGroups.first))
        RunLoop.main.run(until: Date().addingTimeInterval(0.3))  // SwiftUI drops the card
        growOnly()
        if hidden { panel.orderFrontRegardless() }
        RunLoop.main.run(until: Date().addingTimeInterval(0.5))

        let content = try XCTUnwrap(SupportPanel.popoverContent).convert(try XCTUnwrap(SupportPanel.popoverContent).bounds, to: nil)
        XCTAssertLessThan(content.height, tall - 50, "the card left the content")
        XCTAssertEqual(content.maxY, panel.frame.height, accuracy: 1, "gap under the menu bar: content \(NSStringFromRect(content)) in window \(NSStringFromRect(panel.frame))")
        XCTAssertEqual(panel.frame.height, content.height, accuracy: 1, "window kept the card's height")
        XCTAssertEqual(panel.frame.maxY, top, accuracy: 0.5, "top edge moved")
        XCTAssertEqual(panel.frame.maxY, bar.minY - 2, accuracy: 1.5, "not hanging from the status item")
    }
}
