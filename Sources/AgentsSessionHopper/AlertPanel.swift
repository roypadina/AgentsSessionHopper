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
    /// Pointer over the panel (set by the view after its 0.3 s close delay); holds back an auto-close.
    var pointerInside = false
    @ObservationIgnored var onPinnedChange: () -> Void = {}  // stack height may have changed
    @ObservationIgnored var raise: () -> Void = {}  // hovered compact panel comes to the front of the stack
    @ObservationIgnored var observers: [NSObjectProtocol] = []

    init(item: PopupItem, style: AlertStyle) {
        self.item = item
        self.style = style
    }

    /// Height the stack reserves: collapsed unless pinned open (hover-expansion overlaps the panel below).
    var visualHeight: CGFloat {
        guard let collapsed = style.collapsed, !(item.pinnedOpen || isKey) else { return style.expanded.height }
        return collapsed.height
    }
}

/// Per-style geometry. Capsule and Island keep a fixed, always-expanded panel frame plus a transparent inset for the
/// SwiftUI shadow; the shape animates inside it. The window server passes clicks through fully transparent pixels,
/// so the empty area never blocks what is below. Never set `ignoresMouseEvents`: setting it, even to false, turns
/// that per-pixel pass-through off.
extension AlertStyle {
    var expanded: CGSize {
        switch self {
        case .hairline: CGSize(width: 560, height: 184)
        case .capsule: CGSize(width: 580, height: 176)
        case .island: CGSize(width: 560, height: 172)
        }
    }

    var collapsed: CGSize? {
        switch self {
        case .capsule: CGSize(width: 580, height: 56)
        case .island: CGSize(width: 460, height: 40)  // wide enough for the title
        case .hairline: nil
        }
    }

    var inset: CGFloat { collapsed == nil ? 0 : 28 }  // sides and bottom; the top edge stays put
    var panelSize: CGSize { CGSize(width: expanded.width + 2 * inset, height: expanded.height + inset) }
}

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
    static func show(_ item: PopupItem, style: AlertStyle, sound: Bool = true, onAction: @escaping (PopupAction.Role) -> Void) {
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
        let state = PanelState(item: item, style: style)
        let panel = makePanel(style)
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
        let index = style == .island ? (active.lastIndex { $0.state.style == .island }.map { $0 + 1 } ?? 0) : active.count
        active.insert((item.key, panel, state), at: index)
        if active.count > maxOpen, let oldest = active.firstIndex(where: { $0.key.hasPrefix("alert|") && $0.panel !== panel }) {
            remove(at: oldest)
        }
        let all = frames(for: active.map(\.state), screen: screen)
        guard let mine = active.firstIndex(where: { $0.panel === panel }) else { return }
        let reduce = NSWorkspace.shared.accessibilityDisplayShouldReduceMotion
        panel.alphaValue = 0
        panel.setFrame(reduce ? all[mine] : all[mine].offsetBy(dx: 0, dy: 14), display: false)
        panel.orderFrontRegardless()
        NSAnimationContext.runAnimationGroup { ctx in
            ctx.duration = reduce ? 0.12 : 0.28
            ctx.timingFunction = CAMediaTimingFunction(name: .easeOut)
            panel.animator().alphaValue = 1
            panel.animator().setFrame(all[mine], display: true)
        }
        reflow()

        // The panel never takes VoiceOver focus (non-activating, app never active): speak it.
        AccessibilityNotification.Announcement("\(item.word.capitalized): \(item.title). \(item.detail)").post()
        if sound, item.tone != .info { NSSound(named: "Funk")?.play() }
        if let after = item.autoClose { autoClose(panel, key: item.key, after: after) }
    }

    /// New content for an open panel (same style), no sound, no announcement.
    static func update(key: String, item: PopupItem) {
        guard let entry = active.first(where: { $0.key == key }) else { return }
        if entry.state.item != item { entry.state.item = item }
        entry.panel.orderFrontRegardless()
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

    private static func makePanel(_ style: AlertStyle) -> NSPanel {
        let panel = KeyablePanel(contentRect: NSRect(origin: .zero, size: style.panelSize),
                                 styleMask: [.nonactivatingPanel, .borderless], backing: .buffered, defer: false)
        panel.isReleasedWhenClosed = false  // Swift owns it via `active`
        panel.isFloatingPanel = true
        panel.level = .screenSaver
        panel.hasShadow = style.inset == 0  // compact styles draw their own shadow inside the transparent inset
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
                entry.panel.animator().setFrame(rect, display: true)
            }
        }
    }

    private static func screenUnderMouse() -> NSScreen? {
        let location = NSEvent.mouseLocation
        return NSScreen.screens.first { $0.frame.contains(location) } ?? NSScreen.main ?? NSScreen.screens.first
    }

    /// Top-down stack, each panel `gap` below the visible height of the one above. An Island hugs the menu bar (and
    /// notch) only when it is first.
    private static func frames(for states: [PanelState], screen: NSScreen) -> [NSRect] {
        guard let first = states.first else { return [] }
        let top = first.style == .island
            ? min(screen.visibleFrame.maxY, screen.frame.maxY - screen.safeAreaInsets.top)
            : screen.visibleFrame.maxY - margin
        let offsets = stackOffsets(states.map(\.visualHeight), gap: gap, room: top - screen.visibleFrame.minY)
        return zip(states, offsets).map { state, offset in
            let size = state.style.panelSize
            return NSRect(x: screen.visibleFrame.midX - size.width / 2, y: top - offset - size.height, width: size.width, height: size.height)
        }
    }

    /// Distance from the stack top for each panel. Clamps to the last fully visible slot: beyond it, extra panels
    /// overlap that slot instead of going below the screen's bottom edge.
    static func stackOffsets(_ heights: [CGFloat], gap: CGFloat, room: CGFloat) -> [CGFloat] {
        var next: CGFloat = 0
        var lastFit: CGFloat = 0
        return heights.map { height in
            if next == 0 || next + height + gap <= room { lastFit = next }
            next += height + gap
            return lastFit
        }
    }
}

struct AlertContent: View {
    let state: PanelState
    var forceExpanded = false  // review renders and Guide pictures: draw Capsule/Island open without hover or focus
    let onAction: (PopupAction.Role) -> Void

    @Environment(\.accessibilityReduceMotion) var reduceMotion
    @Environment(\.colorSchemeContrast) var contrast
    @Environment(\.accessibilityReduceTransparency) var reduceTransparency
    @Environment(\.self) var environment  // Island resolves its hue as dark
    @State var hovering = false
    @State var hoverGeneration = 0

    var item: PopupItem { state.item }

    var body: some View {
        Group {
            switch state.style {
            case .hairline: hairlineCard
            case .capsule: capsuleCard
            case .island: islandCard
            }
        }
        .frame(width: state.style.panelSize.width, height: state.style.panelSize.height, alignment: .top)
        .onChange(of: hovering) { _, inside in state.pointerInside = inside }
    }

    /// The compact styles open on hover or click (key), and always for critical pop-ups: hover is never the only way in.
    var isExpanded: Bool { forceExpanded || hovering || state.isKey || item.pinnedOpen }

    func stateRow(size: CGFloat = 12) -> some View {
        HStack(spacing: 5) {
            Image(systemName: item.symbol).font(.system(size: size, weight: .semibold))
            Text(item.word).font(.system(size: size, weight: .semibold, design: .rounded)).tracking(0.6)
        }
        .foregroundStyle(item.tone.signal)
    }

    /// `skipPrimary`: Capsule keeps its filled button in the top row instead.
    func actions(plain: Bool = false, short: Bool = false, skipPrimary: Bool = false) -> some View {
        HStack(spacing: 8) {
            ForEach(Array(item.actions.enumerated()), id: \.offset) { i, a in
                if !(skipPrimary && i == 0) {
                    Button(short ? a.short : a.title) { onAction(a.role) }
                        .buttonStyle(SignalButtonStyle(signal: item.tone.signal, prominent: i == 0, plain: plain))
                        .help(a.help)
                }
            }
            Spacer(minLength: 0)
        }
    }
}

/// One button look for the whole panel: hover highlight, press shrink. `prominent` fills with the tone's hue (exactly
/// one per panel); the rest have a soft fill and no outline. Custom on purpose: this app is never active and the
/// panel is not key until clicked, so system `.borderedProminent` buttons would render gray and lose the hue.
struct SignalButtonStyle: ButtonStyle {
    var signal: Color
    var prominent = false
    var plain = false  // Hairline: flat text buttons, the prominent one a filled rounded rectangle

    @ViewBuilder func makeBody(configuration: Configuration) -> some View {
        if plain {
            PlainButtonBody(cfg: configuration, signal: signal, prominent: prominent)
        } else {
            SignalButtonBody(cfg: configuration, signal: signal, prominent: prominent)
        }
    }

    private struct PlainButtonBody: View {
        let cfg: Configuration
        let signal: Color
        let prominent: Bool
        @State private var hover = false
        @Environment(\.colorSchemeContrast) private var contrast

        var body: some View {
            let shape = RoundedRectangle(cornerRadius: 6, style: .continuous)
            cfg.label
                .font(.system(size: 13, weight: prominent ? .semibold : .medium))
                .lineLimit(1)
                .padding(.horizontal, prominent ? 12 : 8)
                .frame(height: 28)
                .foregroundStyle(prominent ? AnyShapeStyle(PopupTheme.onSignal) : AnyShapeStyle(.primary))
                .background(shape.fill(prominent ? AnyShapeStyle(signal) : AnyShapeStyle(Color.primary.opacity(hover ? 0.08 : 0))))
                // Text-only buttons get an edge under Increase Contrast so they still read as buttons.
                .overlay(shape.strokeBorder(contrast == .increased && !prominent ? Color.primary : .clear, lineWidth: 1.5))
                .opacity(prominent && hover ? 0.92 : 1)
                .scaleEffect(cfg.isPressed ? 0.97 : 1)
                .animation(.easeOut(duration: 0.12), value: hover)
                .contentShape(shape)
                .onHover { hover = $0 }
        }
    }

    private struct SignalButtonBody: View {
        let cfg: Configuration
        let signal: Color
        let prominent: Bool
        @State private var hover = false
        @Environment(\.colorSchemeContrast) private var contrast

        var body: some View {
            cfg.label
                .font(PopupTheme.button)
                .lineLimit(1)
                .padding(.horizontal, 14)
                .frame(height: 32)
                .foregroundStyle(prominent ? AnyShapeStyle(PopupTheme.onSignal) : AnyShapeStyle(.primary))
                .background(
                    Capsule()
                        .fill(prominent ? AnyShapeStyle(signal) : AnyShapeStyle(Color.primary.opacity(hover ? 0.14 : 0.08)))
                        // No outline: soft fill only; an edge under Increase Contrast so it still reads as a button.
                        .overlay(Capsule().strokeBorder(contrast == .increased && !prominent ? Color.primary : .clear, lineWidth: 1.5))
                )
                // Hover never brightens the filled button: white on a lighter fill fell to ~4.1:1.
                .opacity(prominent && hover ? 0.92 : 1)
                .scaleEffect(cfg.isPressed ? 0.97 : 1)
                .animation(.easeOut(duration: 0.12), value: hover)
                .contentShape(Capsule())
                .onHover { hover = $0 }
        }
    }
}
