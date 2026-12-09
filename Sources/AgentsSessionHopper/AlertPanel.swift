import AppKit
import SessionHopperCore
import SwiftUI

/// A borderless nonactivating NSPanel can never become key by default. Overriding canBecomeKey lets a click make it
/// key without calling makeKey ourselves: no focus stealing, no activating the app. Key keeps a compact panel open.
/// The pop-up has no keyboard shortcuts: the menu-bar window has the same question and buttons.
private final class KeyablePanel: NSPanel {
    override var canBecomeKey: Bool { true }
}

/// Per-panel state the view observes. The style is fixed at show time; the item can change in place (same style).
@MainActor @Observable final class PanelState {
    var item: PopupItem
    let style: AlertStyle
    var isKey = false { didSet { if isKey != oldValue { onPinnedChange() } } }
    /// Pointer over the panel (set by the view after its 0.3 s close delay); holds back an auto-close and opens a
    /// compact panel, which pushes the panels below it down.
    var pointerInside = false { didSet { if pointerInside != oldValue { onPinnedChange() } } }
    @ObservationIgnored var onPinnedChange: () -> Void = {}  // stack height may have changed
    @ObservationIgnored var raise: () -> Void = {}  // hovered compact panel comes to the front of the stack
    @ObservationIgnored var observers: [NSObjectProtocol] = []

    init(item: PopupItem, style: AlertStyle) {
        self.item = item
        self.style = style
    }

    var shape: PopupShape { style.shape }
    var geometry: PopupShape.Geometry { shape.geometry(item.content) }
    var panelSize: CGSize { shape.panelSize(item.content) }

    /// Height the panel shows now: collapsed unless pinned open, clicked (key) or pointed at.
    var visualHeight: CGFloat { pointerInside ? openHeight : restHeight }
    /// Height without the pointer: whether the panel fits on screen is decided at rest, so opening it never hides it.
    var restHeight: CGFloat { item.pinnedOpen || isKey ? openHeight : geometry.collapsed?.height ?? openHeight }
    private var openHeight: CGFloat { geometry.open.height }
}

// Compact shapes keep a fixed, always-open panel frame plus a transparent inset for their own shadow; the shape
// animates inside it. The window server passes clicks through fully transparent pixels, so the empty area never
// blocks what is below. Never set `ignoresMouseEvents`: setting it, even to false, turns that pass-through off.

/// Floating, non-activating panels that stack from the top of the screen. Islands stay together at the top, and only
/// the first one hugs the menu bar.
@MainActor
enum AlertPanel {
    private static var active: [(key: String, panel: NSPanel, state: PanelState)] = []
    private static var waitingForScreen: Set<String> = []  // keys whose show() retries until a display returns
    private static let gap: CGFloat = 10
    private static let margin: CGFloat = 12
    /// More panels than this: the oldest alert closes (never a question).
    private static let maxOpen = 4
    static let previewKey = "preview"

    private(set) static var lastPreviewKind: AlertKind = .switched

    static var openKeys: [String] { active.map(\.key) }
    /// Last time a pop-up opened or closed: the Ko-fi card waits 2 min after it (`SupportPrompt.alertsQuiet`).
    private(set) static var lastActivity = Date.distantPast
    static var isPreviewShowing: Bool { active.contains { $0.key == previewKey } }

    /// Settings › Alerts › Pop-up Style: a sample of `kind` in `style`, whose buttons only close it.
    static func showPreview(kind: AlertKind, style: AlertStyle, sound: Bool = true) {
        dismiss(key: previewKey)
        lastPreviewKind = kind
        var item = Popups.sample(kind)
        item.key = previewKey
        item.autoClose = nil
        show(item, style: style, sound: sound) { _ in }
    }

    /// Every button closes the panel, then calls `onAction`. An open key gets the new content in place.
    static func show(_ item: PopupItem, style: AlertStyle, sound: Bool = true, onAction: @escaping (PopupRole) -> Void) {
        if active.contains(where: { $0.key == item.key }) { return update(key: item.key, item: item) }
        // No screen at all (e.g. woke with displays not yet back): retry instead of losing the alert.
        guard let screen = screenUnderMouse() else {
            waitingForScreen.insert(item.key)
            Task { @MainActor in
                try? await Task.sleep(for: .seconds(30))
                guard waitingForScreen.remove(item.key) != nil else { return }
                show(item, style: style, sound: sound, onAction: onAction)
            }
            return
        }
        if item.key != previewKey {
            lastActivity = Date()
            SupportPrompt.shared.makeWay()  // an alert beats the Ko-fi card
        }
        let state = PanelState(item: item, style: style)
        let panel = makePanel(state)
        state.onPinnedChange = { reflow() }
        state.raise = { [weak panel] in panel?.orderFrontRegardless() }
        state.observers = [NSWindow.didBecomeKeyNotification, NSWindow.didResignKeyNotification].map { name in
            NotificationCenter.default.addObserver(forName: name, object: panel, queue: .main) { [weak state] note in
                let isKey = note.name == NSWindow.didBecomeKeyNotification
                MainActor.assumeIsolated { state?.isKey = isKey }
            }
        }
        panel.contentView = NSHostingView(rootView: AlertContent(state: state) { [weak panel] role in
            if let panel { dismiss(panel) }
            onAction(role)
        })
        // Islands stay together at the top of the stack; everything else joins at the bottom.
        let index = state.shape == .island ? (active.lastIndex { $0.state.shape == .island }.map { $0 + 1 } ?? 0) : active.count
        active.insert((item.key, panel, state), at: index)
        if active.count > maxOpen, let oldest = active.firstIndex(where: { $0.key.hasPrefix("alert|") && $0.panel !== panel }) {
            remove(at: oldest)
        }
        let all = frames(for: active.map(\.state), screen: screen)
        guard let mine = active.firstIndex(where: { $0.panel === panel }) else { return }
        let reduce = NSWorkspace.shared.accessibilityDisplayShouldReduceMotion
        if let frame = all[mine] {  // nil: no room on screen yet, reflow shows it when there is
            panel.alphaValue = 0
            panel.setFrame(reduce ? frame : frame.offsetBy(dx: 0, dy: 14), display: false)
            panel.orderFrontRegardless()
            NSAnimationContext.runAnimationGroup { ctx in
                ctx.duration = reduce ? 0.12 : 0.28
                ctx.timingFunction = CAMediaTimingFunction(name: .easeOut)
                panel.animator().alphaValue = 1
                panel.animator().setFrame(frame, display: true)
            }
        }
        reflow()

        // The panel never takes VoiceOver focus (non-activating, app never active): speak it.
        AccessibilityNotification.Announcement("\(item.word.capitalized): \(item.title). \(item.detail)").post()
        if sound, item.level != .info { NSSound(named: "Funk")?.play() }
        if let after = item.autoClose { autoClose(panel, key: item.key, after: after) }
    }

    /// New content for an open panel (same style), no sound, no announcement, no raise: Notifier re-shows open
    /// questions on every refresh, and raising them would cover a hover-opened panel above.
    static func update(key: String, item: PopupItem) {
        guard let entry = active.first(where: { $0.key == key }) else { return }
        if entry.state.item != item { entry.state.item = item }
    }

    static func dismiss(key: String) {
        waitingForScreen.remove(key)
        guard let idx = active.firstIndex(where: { $0.key == key }) else { return }
        remove(at: idx)
    }

    /// News closes on its own, but not while the pointer is over it or it was clicked.
    private static func autoClose(_ panel: NSPanel, key: String, after: TimeInterval) {
        Task { @MainActor [weak panel] in
            try? await Task.sleep(for: .seconds(after))
            guard let panel, let entry = active.first(where: { $0.panel === panel }) else { return }
            if entry.state.isKey || entry.state.pointerInside { autoClose(panel, key: key, after: 3) } else { dismiss(key: key) }
        }
    }

    private static func makePanel(_ state: PanelState) -> NSPanel {
        let panel = KeyablePanel(contentRect: NSRect(origin: .zero, size: state.panelSize),
                                 styleMask: [.nonactivatingPanel, .borderless], backing: .buffered, defer: false)
        panel.isReleasedWhenClosed = false  // Swift owns it via `active`
        panel.isFloatingPanel = true
        panel.level = .screenSaver
        panel.hasShadow = state.geometry.inset == 0  // inset shapes draw their own shadow inside the transparent inset
        panel.backgroundColor = .clear
        panel.isOpaque = false
        panel.hidesOnDeactivate = false
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary]
        return panel
    }

    private static func dismiss(_ panel: NSPanel) {
        guard let idx = active.firstIndex(where: { $0.panel === panel }) else { return }
        remove(at: idx)
    }

    private static func remove(at idx: Int) {
        let panel = active[idx].panel
        if active[idx].key != previewKey { lastActivity = Date() }
        active[idx].state.observers.forEach(NotificationCenter.default.removeObserver)
        active.remove(at: idx)
        NSAnimationContext.runAnimationGroup({ ctx in
            ctx.duration = 0.15
            panel.animator().alphaValue = 0
        }, completionHandler: {
            MainActor.assumeIsolated {
                // close, not orderOut: a hidden panel keeps rendering
                panel.contentView = nil
                panel.close()
                reflow()
            }
        })
    }

    // shortcut: reflow moves every open panel to the screen under the mouse now; per-panel screens if that matters.
    private static func reflow() {
        guard let screen = screenUnderMouse() else { return }
        let reduce = NSWorkspace.shared.accessibilityDisplayShouldReduceMotion
        NSAnimationContext.runAnimationGroup { ctx in
            ctx.duration = reduce ? 0 : 0.2
            ctx.timingFunction = CAMediaTimingFunction(name: .easeOut)
            for (entry, rect) in zip(active, frames(for: active.map(\.state), screen: screen)) {
                guard let rect else { entry.panel.orderOut(nil); continue }  // waits for room
                if !entry.panel.isVisible {
                    entry.panel.setFrame(rect, display: false)
                    entry.panel.alphaValue = 1
                    entry.panel.orderFrontRegardless()
                }
                entry.panel.animator().setFrame(rect, display: true)
            }
        }
    }

    private static func screenUnderMouse() -> NSScreen? {
        let location = NSEvent.mouseLocation
        return NSScreen.screens.first { $0.frame.contains(location) } ?? NSScreen.main ?? NSScreen.screens.first
    }

    /// Top-down stack, each panel `gap` below the visible height of the one above. An Island hugs the menu bar (and
    /// notch) only when it is first. nil: no room below the others yet.
    private static func frames(for states: [PanelState], screen: NSScreen) -> [NSRect?] {
        guard let first = states.first else { return [] }
        let top = first.shape == .island
            ? min(screen.visibleFrame.maxY, screen.frame.maxY - screen.safeAreaInsets.top)
            : screen.visibleFrame.maxY - margin
        let offsets = stackOffsets(states.map(\.visualHeight), rest: states.map(\.restHeight), gap: gap, room: top - screen.visibleFrame.minY)
        return zip(states, offsets).map { state, offset in
            guard let offset else { return nil }
            let size = state.panelSize
            return NSRect(x: screen.visibleFrame.midX - size.width / 2, y: top - offset - size.height, width: size.width, height: size.height)
        }
    }

    /// Distance from the stack top for each panel, from the height each shows now: an opened panel pushes the ones
    /// below it down and they come back up when it closes, so no two overlap. A panel that would not fit above the
    /// screen's bottom (`room`) at its `rest` height waits hidden (nil), and so does every panel after it; the first
    /// always shows. Panels above an opened one never move.
    static func stackOffsets(_ heights: [CGFloat], rest: [CGFloat]? = nil, gap: CGFloat, room: CGFloat) -> [CGFloat?] {
        let rest = rest ?? heights
        var next: CGFloat = 0
        var full = false
        return heights.indices.map { i in
            if full || (i > 0 && next + rest[i] > room) {
                full = true
                return nil
            }
            defer { next += heights[i] + gap }
            return next
        }
    }
}

/// The kit's `PopupView` for one panel: opens on hover or click (key), and always for critical pop-ups, so hover is
/// never the only way in. Hover also brings the panel to the front and holds back its auto-close.
struct AlertContent: View {
    let state: PanelState
    var forceExpanded = false  // review renders and Guide pictures: draw Capsule/Island open without hover or focus
    let onAction: (PopupRole) -> Void
    @State private var hovering = false

    var body: some View {
        PopupView(content: state.item.content, shape: state.shape,
                  expanded: forceExpanded || hovering || state.isKey || state.item.pinnedOpen,
                  onHover: { inside in
                      hovering = inside
                      state.pointerInside = inside
                      if inside { state.raise() }
                  },
                  onAction: { onAction(PopupRole(rawValue: $0) ?? .ok) })
    }
}
