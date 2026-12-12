import AppKit
import SwiftUI
import XCTest
@testable import AgentsSessionHopper

/// The menu-bar window keeps its top edge under the menu bar when a suggestion card goes away (the window shrinks).
///
/// MenuBarExtra re-places its window from the status item's window frame on every content resize
/// (top = that frame's minY - 2; a probe opening a real MenuBarExtra window, 2026-12-12). On macOS 27 that
/// frame is a stand-in MenuBarAgent keeps up to date, and the label changes width in the same update that
/// removes the card. MenuBarExtra can't run in a test, so this hosts the real PopoverView in a borderless,
/// non-activating panel (never key, transparent, click-through: nothing shows or takes focus) and does what
/// MenuBarExtra does on a resize: one setFrame from the status-item frame read at that moment.
@MainActor
extension ScreenshotRenderTests {
    private enum Bar { case valid, placeholder, missing }

    /// The icon's window stays valid (control).
    func test_popoverTopStaysPinnedWhenCardDismissed() throws { try dismissCard(after: .valid) }

    /// The status-item frame reads like macOS 27's unplaced stand-in, {x, 0, w, 0}, at the moment of the shrink.
    func test_popoverTopStaysPinnedWhenStatusItemFrameIsPlaceholder() throws { try dismissCard(after: .placeholder) }

    /// The status-item window is not found at the moment of the shrink.
    func test_popoverTopStaysPinnedWhenStatusItemMissing() throws { try dismissCard(after: .missing) }

    /// The window is hidden and shown again with the status item somewhere else: a pin before "open" (visible, not key yet)
    /// must not snap it to the previous open's top, and the new open takes the right one.
    func test_popoverTopIsForgottenWhenTheWindowHides() throws {
        let (model, root) = try sampleModel()
        let screen = try XCTUnwrap(NSScreen.screens.first)
        let first = NSWindow(contentRect: NSRect(x: screen.frame.maxX - 400, y: screen.frame.maxY - 31, width: 40, height: 31), styleMask: .borderless, backing: .buffered, defer: true)
        let second = NSWindow(contentRect: NSRect(x: screen.frame.maxX - 400, y: screen.frame.maxY - 81, width: 40, height: 31), styleMask: .borderless, backing: .buffered, defer: true)
        var current: NSWindow? = first
        let saved = SupportPanel.statusItemWindowSource
        SupportPanel.statusItemWindowSource = { current }
        let panel = NSPanel(contentRect: .zero, styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        defer { panel.orderOut(nil); SupportPanel.statusItemWindowSource = saved; try? FileManager.default.removeItem(at: root) }
        panel.alphaValue = 0
        panel.ignoresMouseEvents = true
        panel.level = .popUpMenu
        let host = NSHostingView(rootView: PopoverView(model: model).background(PopoverWindowReader()))
        host.sizingOptions = []
        panel.contentView = host
        func place() {
            let size = NSHostingView(rootView: PopoverView(model: model)).fittingSize
            let ref = current?.frame ?? .zero
            panel.setFrame(NSRect(x: ref.minX, y: ref.minY - 2 - size.height, width: size.width, height: size.height), display: false)
        }
        SupportPanel.watchPopover()
        place()
        panel.orderFrontRegardless()
        RunLoop.main.run(until: Date().addingTimeInterval(0.3))
        SupportPanel.pinPopover(panel, "open")
        let firstTop = panel.frame.maxY
        XCTAssertEqual(firstTop, first.frame.minY - 2, accuracy: 1.5)

        panel.orderOut(nil)
        RunLoop.main.run(until: Date().addingTimeInterval(0.4))
        current = second   // the icon moved (another display, a wider label)
        place()            // MenuBarExtra places it, then shows it: visible, but not key and not "open" yet
        panel.orderFrontRegardless()
        RunLoop.main.run(until: Date().addingTimeInterval(0.5))
        XCTAssertEqual(panel.frame.maxY, second.frame.minY - 2, accuracy: 1.5, "an early pin snapped the window to the previous open's top")
        SupportPanel.pinPopover(panel, "open")
        RunLoop.main.run(until: Date().addingTimeInterval(0.2))
        XCTAssertEqual(panel.frame.maxY, second.frame.minY - 2, accuracy: 1.5, "the new open took the wrong top")
    }

    private func dismissCard(after bar: Bar) throws {
        let (model, root) = try sampleModel()
        let screen = try XCTUnwrap(NSScreen.screens.first)
        let barRect = NSRect(x: screen.frame.maxX - 400, y: screen.frame.maxY - 31, width: 40, height: 31)
        let valid = NSWindow(contentRect: barRect, styleMask: .borderless, backing: .buffered, defer: true)
        let placeholder = NSWindow(contentRect: NSRect(x: barRect.minX, y: 0, width: 40, height: 0), styleMask: .borderless,
                                   backing: .buffered, defer: true)
        var current: NSWindow? = valid
        let saved = SupportPanel.statusItemWindowSource
        SupportPanel.statusItemWindowSource = { current }
        let panel = NSPanel(contentRect: .zero, styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        defer {
            panel.orderOut(nil)
            SupportPanel.statusItemWindowSource = saved
            try? FileManager.default.removeItem(at: root)
        }
        panel.alphaValue = 0
        panel.ignoresMouseEvents = true
        panel.level = .popUpMenu
        let host = NSHostingView(rootView: PopoverView(model: model).background(PopoverWindowReader()))
        host.sizingOptions = []  // the window's size is set below, as MenuBarExtra sets it
        panel.contentView = host
        /// MenuBarExtra's placement: hang the window 2 pt under the status item's frame as read right now.
        func place() {
            let size = NSHostingView(rootView: PopoverView(model: model)).fittingSize  // `host` has no intrinsic size
            let ref = current?.frame ?? .zero
            panel.setFrame(NSRect(x: ref.minX, y: ref.minY - 2 - size.height, width: size.width, height: size.height), display: false)
        }
        SupportPanel.watchPopover()
        place()
        panel.orderFrontRegardless()
        RunLoop.main.run(until: Date().addingTimeInterval(0.3))
        XCTAssertTrue(SupportPrompt.shared.popover === panel)
        SupportPanel.pinPopover(panel, "open")  // didBecomeKey in the app
        RunLoop.main.run(until: Date().addingTimeInterval(0.2))
        let top = panel.frame.maxY, tall = panel.frame.height
        XCTAssertEqual(top, barRect.minY - 2, accuracy: 1.5, "opens under the bar")

        switch bar {
        case .valid: break
        case .placeholder: current = placeholder
        case .missing: current = nil
        }
        model.notNow(try XCTUnwrap(model.snapshot.attentionGroups.first))
        RunLoop.main.run(until: Date().addingTimeInterval(0.3))  // SwiftUI drops the card
        place()
        RunLoop.main.run(until: Date().addingTimeInterval(0.5))  // the pins, including the next-run-loop ones
        current = valid

        XCTAssertLessThan(panel.frame.height, tall - 50, "the card went away and the window shrank")
        XCTAssertEqual(panel.frame.maxY, top, accuracy: 0.5, "top edge moved: \(NSStringFromRect(panel.frame)), was \(top)")
    }
}
