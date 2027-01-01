import AppKit
import PadinaDesignSystem
import SessionHopperCore
import SwiftUI

/// A borderless nonactivating NSPanel can never become key by default. Overriding canBecomeKey lets a click make it
/// key without calling makeKey ourselves: no focus stealing, no activating the app. Key keeps a compact panel open.
/// The pop-up has no keyboard shortcuts: the menu-bar window has the same question and buttons.
private final class KeyablePanel: PopupMovePanel {
    override var canBecomeKey: Bool { true }
}

/// Per-panel state the view observes. The style is fixed at show time; the item can change in place (same style).
@MainActor @Observable final class PanelState {
    var item: PopupItem
    let style: AlertStyle
    var isKey = false
    /// Pointer over the panel (set by the view after its 0.3 s close delay); holds back an auto-close and the change
    /// to or from the group block.
    var pointerInside = false { didSet { if pointerInside != oldValue { onPointerChange() } } }
    @ObservationIgnored var onPointerChange: () -> Void = {}

    init(item: PopupItem, style: AlertStyle) {
        self.item = item
        self.style = style
    }

    var shape: PopupShape { style.shape }
    var geometry: PopupShape.Geometry { shape.geometry(item.content) }
    var panelSize: CGSize { shape.panelSize(item.content) }
}

/// The group block's rows and state, observed by `AlertBlockContent`.
@MainActor @Observable final class BlockModel {
    var rows: [PopupBlockRow] = []
    var room: CGFloat = .greatestFiniteMagnitude
    let state = PopupBlockState()
    var isKey = false
    var pointerInside = false { didSet { if pointerInside != oldValue { onPointerChange() } } }
    @ObservationIgnored var onPointerChange: () -> Void = {}

    /// "+N more" opens the menu-bar window.
    static let more = PopupButton(id: "more", title: "Open Menu Bar Window", short: "Open", help: "Open the AgentsSessionHopper menu-bar window")

    var title: String { rows.count == 1 ? "1 alert" : "\(rows.count) alerts" }
    /// The rows shown (newest first, the rest under "+N more").
    var shown: Int { PopupBlockLayout.shown(rows.map(\.content), room: room) }
    var height: CGFloat { PopupBlockLayout.height(rows.map { ($0.content, state.isOpen($0)) }, shown: shown) }
}

// Compact shapes keep a fixed, always-open panel frame plus a transparent inset for their own shadow; the shape
// animates inside it. The window server passes clicks through fully transparent pixels, so the empty area never
// blocks what is below. Never set `ignoresMouseEvents`: setting it, even to false, turns that pass-through off.

/// One floating, non-activating window at the top of the screen. One pop-up shows alone in its style (a compact one
/// opens on hover); two or more show as one group block (`PopupBlockView`) whose rows open on a click, or always
/// (Settings › Alerts › Alerts in a group). Nothing moves on hover in a block, and no other window ever moves.
@MainActor
enum AlertPanel {
    private struct Entry {
        let key: String
        var item: PopupItem
        let style: AlertStyle
        let onAction: (PopupRole) -> Void
        let identity: String
        var current: (() -> PopupItem?)?
        var notice: PopupNotice?
        var reported = false
        var timing = false  // its auto-close is counting: starts once it is on screen (not under "+N more")
        let token = UUID()  // a timer from an earlier pop-up with the same key never closes this one
    }

    private enum Mode: Equatable { case single(String), block }

    private static var entries: [Entry] = []  // oldest first; the block shows them newest first
    private static var waitingForScreen: [String: PopupNotice?] = [:]  // keys whose show() retries until a display returns
    static var panel: NSPanel? { window?.panel }
    static var present: (NSPanel) -> Void = { $0.orderFrontRegardless() }
    private static var move = PopupMove()
    private static var snoozed: [String: (identity: String, current: () -> PopupItem?, task: Task<Void, Never>, notice: PopupNotice?)] = [:]
    private static var window: (mode: Mode, panel: KeyablePanel, observers: [NSObjectProtocol], floats: PDFloatPanels)?
    private static var single: PanelState?
    private static let block = BlockModel()
    private static var visibleKeys: Set<String> = []
    private static var renderQueued = false
    private static let margin: CGFloat = 12
    private static let screens = NotificationCenter.default.addObserver(forName: NSApplication.didChangeScreenParametersNotification,
                                                                         object: nil, queue: .main) { _ in
        MainActor.assumeIsolated { scheduleRender() }
    }
    static let previewKey = "preview"
    static let groupAlwaysKey = "alertGroupAlwaysExpanded"

    private(set) static var lastPreviewKind: AlertKind = .switched

    static var openKeys: [String] { entries.map(\.key) }
    static func isOpen(key: String, notice: PopupNotice) -> Bool {
        entries.contains { $0.key == key && $0.notice === notice && $0.reported }
    }

    static func isOpen(noticeID: UUID) -> Bool {
        entries.contains { $0.notice?.entry.id == noticeID && $0.reported }
    }

    /// Last time a pop-up opened or closed: the Ko-fi card waits 2 min after it (`SupportPrompt.alertsQuiet`).
    private(set) static var lastActivity = Date.distantPast
    /// The single-style preview (not the group one): a style change re-shows it.
    static var isPreviewShowing: Bool { entries.contains { $0.key == previewKey } }

    /// Settings › Alerts › Pop-up Style: a sample of `kind` in `style`, whose buttons only close it. With other
    /// pop-ups open it joins their group, as a real alert would.
    static func showPreview(kind: AlertKind, style: AlertStyle, sound: Bool = true) {
        dismissPreviews()
        lastPreviewKind = kind
        var item = Popups.sample(kind)
        item.key = previewKey
        item.autoClose = nil
        (item.agentPrompt, item.content.canCopy) = (nil, false)  // made up
        show(item, style: style, sound: sound) { _ in }
    }

    /// Settings › Alerts › Alerts in a group: three samples as a group block, whose buttons only close their row.
    static func showGroupPreview() {
        dismissPreviews()
        for kind in [AlertKind.noRoom, .usageWarning, .switched] {
            var item = Popups.sample(kind)
            item.key = "\(previewKey)|\(kind.rawValue)"
            item.autoClose = nil
            (item.agentPrompt, item.content.canCopy) = (nil, false)
            show(item, style: kind.defaultStyle, sound: kind == .noRoom) { _ in }  // one sound for the three
        }
    }

    /// Settings › Alerts › Alerts in a group changed: an open block follows it.
    static func groupSettingChanged() { scheduleRender() }

    private static func dismissPreviews() {
        for key in openKeys where key.hasPrefix(previewKey) { dismiss(key: key) }
    }

    /// Every button closes the pop-up (or its row), then calls `onAction`. An open key gets the new content in place.
    static func show(_ original: PopupItem, style: AlertStyle, sound: Bool = true, identity: String? = nil,
                     current: (() -> PopupItem?)? = nil, notice: PopupNotice? = nil, onAction: @escaping (PopupRole) -> Void) {
        let identity = identity ?? original.key
        if let reminder = snoozed[original.key] {
            if reminder.identity == identity, reminder.current() != nil { return }
            reminder.task.cancel()
            if reminder.notice !== notice { reminder.notice?.over() }
            snoozed[original.key] = nil
        }
        var item = original
        item.content.canSnooze = current != nil
        if let index = entries.firstIndex(where: { $0.key == item.key }) {
            if entries[index].identity == identity {
                entries[index].current = current
                if entries[index].notice !== notice {
                    entries[index].notice = notice
                    entries[index].reported = false
                    scheduleRender()
                }
                if entries[index].item != item {
                    entries[index].item = item
                    scheduleRender()
                }
                return
            }
            dismiss(key: item.key)
        }
        // No screen at all (e.g. woke with displays not yet back): retry instead of losing the alert.
        guard screenUnderMouse() != nil else {
            waitingForScreen[item.key] = .some(notice)
            Task { @MainActor in
                try? await Task.sleep(for: .seconds(30))
                guard waitingForScreen.removeValue(forKey: item.key) != nil else { return }
                show(item, style: style, sound: sound, identity: identity, current: current, notice: notice, onAction: onAction)
            }
            return
        }
        if !item.key.hasPrefix(previewKey) {
            lastActivity = Date()
            SupportPrompt.shared.makeWay()  // an alert beats the Ko-fi card
            UsageData.count("alertsShown")
        }
        entries.append(Entry(key: item.key, item: item, style: style, onAction: onAction, identity: identity,
                             current: current, notice: notice))
        scheduleRender()

        // The panel never takes VoiceOver focus (non-activating, app never active): speak it.
        AccessibilityNotification.Announcement("\(item.state): \(item.title). \(item.detail)").post()
        if sound, item.level != .info { NSSound(named: "Funk")?.play() }
    }

    /// `answered`: the caller records the answer, so one that waits for a display is not "over".
    static func dismiss(key: String, replacement: String? = nil, answered: Bool = false) {
        let waiting = waitingForScreen.removeValue(forKey: key) ?? nil
        guard let i = entries.firstIndex(where: { $0.key == key }) else {
            if !answered { waiting?.over() }
            return
        }
        if !key.hasPrefix(previewKey) { lastActivity = Date() }
        if let replacement { entries[i].notice?.finish(.replaced, .app, code: replacement) }
        entries.remove(at: i)
        block.state.keep(Set(entries.map(\.key)))  // a key back later starts as new (an urgent row open again)
        scheduleRender()
    }

    /// Every open pop-up, or one waiting for a display, whose key starts so. Snoozed ones keep their own time.
    static func dismiss(prefix: String, replacement: String? = nil) {
        for key in Set(waitingForScreen.keys).union(openKeys) where key.hasPrefix(prefix) { dismiss(key: key, replacement: replacement) }
    }

    /// One pass per run-loop turn: a dismiss and re-show in the same refresh never flickers, and nothing renders from
    /// inside a window or key notification.
    private static func scheduleRender() {
        _ = screens
        guard !renderQueued else { return }
        renderQueued = true
        Task { @MainActor in
            renderQueued = false
            render()
        }
    }

    /// Single when one pop-up is open, the block for more. Under the pointer the window keeps its form (a pop-up
    /// never turns into the block, or back, while you point at it); it changes once the pointer leaves.
    static func mode(count: Int, current: (block: Bool, held: Bool)?) -> Bool? {
        guard count > 0 else { return nil }
        if let current, current.held { return current.block }
        return count > 1
    }

    /// The pop-up a single window shows: the one under the pointer while it is still open, else the oldest.
    static func singleKey(shown: String?, held: Bool, keys: [String]) -> String {
        if let shown, held, keys.contains(shown) { return shown }
        return keys[0]
    }

    private static func render() {
        guard let screen = screenUnderMouse() else {
            // No display (e.g. woke with displays not yet back): nothing left closes now, the rest waits for one.
            if entries.isEmpty { return closeWindow(resetPlacement: true) }
            Task { @MainActor in
                try? await Task.sleep(for: .seconds(30))
                scheduleRender()
            }
            return
        }
        let held = window != nil && (move.isDragging || single?.pointerInside ?? false || (window?.mode == .block && block.pointerInside))
        let current = window.map { (block: $0.mode == .block, held: held) }
        // A held single pop-up whose item is gone can't stay.
        let keepSingle: Bool = { if case .single(let k)? = window?.mode { entries.contains { $0.key == k } } else { true } }()
        guard let wantsBlock = mode(count: entries.count, current: keepSingle ? current : nil) else { return closeWindow(resetPlacement: true) }
        let shownKey: String? = { if case .single(let k)? = window?.mode { k } else { nil } }()
        let wanted: Mode = wantsBlock ? .block : .single(singleKey(shown: shownKey, held: held, keys: entries.map(\.key)))
        let opening = window?.mode != wanted
        if opening { closeWindow() }
        refresh(wanted, screen: window?.panel.screen ?? screen)
        if opening { open(wanted, screen: screen) }
        guard let panel = window?.panel, isPresented(panel) else { return }
        // A block announces every row in its count, including the ones under "+N more".
        for i in entries.indices where !entries[i].reported && (wantsBlock || visibleKeys.contains(entries[i].key)) {
            entries[i].reported = true
            entries[i].notice?.show()
        }
    }

    static var isPresented: (NSPanel) -> Bool = { $0.isVisible }

    private static func open(_ mode: Mode, screen: NSScreen) {
        let panel: KeyablePanel
        let observers: [NSObjectProtocol]
        let floats = PDFloatPanels(theme: Look.theme)  // the buttons' tooltips: the system shows none in a window that is not key
        switch mode {
        case .single(let key):
            guard let e = entries.first(where: { $0.key == key }) else { return }
            let state = PanelState(item: e.item, style: e.style)
            state.onPointerChange = { scheduleRender() }
            single = state
            panel = makePanel(size: state.panelSize, shadow: state.geometry.inset == 0)  // inset shapes draw their own
            panel.contentView = PDFirstMouseHostingView(rootView: AlertContent(state: state) { act(key: key, role: $0) }
                .environment(\.pdFloats, floats.floats))
            observers = keyObservers(panel) { state.isKey = $0 }
        case .block:
            block.onPointerChange = { scheduleRender() }
            block.state.onChange = { scheduleRender() }
            panel = makePanel(size: CGSize(width: PopupBlockLayout.width, height: PopupBlockLayout.header), shadow: true)
            panel.contentView = PDFirstMouseHostingView(rootView: AlertBlockContent(model: block) { id, button in
                if let id { act(key: id, role: button) } else { openMenu() }
            }.environment(\.pdFloats, floats.floats))
            observers = keyObservers(panel) { block.isKey = $0 }
        }
        window = (mode, panel, observers, floats)
        panel.popupMove = move
        move.attach(to: panel, card: { _ in card(for: mode) }, onDragChange: { dragging in
            if !dragging { scheduleRender() }
        })
        floats.attach(panel)
        let frame = frame(for: mode, screen: screen)
        let reduce = NSWorkspace.shared.accessibilityDisplayShouldReduceMotion
        panel.alphaValue = 0
        panel.setFrame(reduce || move.hasPlacement ? frame : frame.offsetBy(dx: 0, dy: 14), display: false)
        present(panel)
        NSAnimationContext.runAnimationGroup { ctx in
            ctx.duration = reduce ? 0.12 : 0.28
            ctx.timingFunction = CAMediaTimingFunction(name: .easeOut)
            panel.animator().alphaValue = 1
            move.setFrame(frame, on: panel, animated: true)
        }
    }

    /// New content (and, for an open block, height) for `mode`; starts auto-close for what is now on screen.
    private static func refresh(_ mode: Mode, screen: NSScreen) {
        switch mode {
        case .single(let key):
            if let e = entries.first(where: { $0.key == key }), let single, single.item != e.item { single.item = e.item }
            visibleKeys = [key]
        case .block:
            let always = UserDefaults.standard.bool(forKey: groupAlwaysKey)
            if block.state.always != always { block.state.always = always }
            let rows = entries.reversed().map { PopupBlockRow(id: $0.key, content: $0.item.content, urgent: $0.item.pinnedOpen) }
            if block.rows != rows { block.rows = rows }
            block.state.keep(Set(rows.map(\.id)))
            let room = move.roomBelow(screen.visibleFrame.height - 2 * margin, card: card(for: .block), bottomMargin: margin)
            if block.room != room { block.room = room }
            visibleKeys = Set(rows.prefix(block.shown).map(\.id))
        }
        if let panel = window?.panel {
            let frame = frame(for: mode, screen: screen)
            if panel.frame != frame {
                let reduce = NSWorkspace.shared.accessibilityDisplayShouldReduceMotion
                NSAnimationContext.runAnimationGroup { ctx in
                    ctx.duration = reduce ? 0 : 0.2
                    ctx.timingFunction = CAMediaTimingFunction(name: .easeOut)
                    move.setFrame(frame, on: panel, animated: true)
                }
                panel.invalidateShadow()
            }
        }
        for i in entries.indices where visibleKeys.contains(entries[i].key) && !entries[i].timing {
            guard let after = entries[i].item.autoClose else { continue }
            entries[i].timing = true
            autoClose(entries[i].token, after: after)
        }
    }

    /// A button: the pop-up (or its row) closes, then its action runs.
    static func act(key: String, role: String) {
        guard let e = entries.first(where: { $0.key == key }) else { return }
        if role == AgentCopy.id {
            if let prompt = e.item.agentPrompt {
                if let notice = e.notice { notice.copy(prompt) } else { AgentCopy.write(prompt) }
            }
            return
        }
        if let duration = snoozeChoices.first(where: { $0.id == role })?.duration {
            snooze(key: key, for: duration)
            return
        }
        if e.notice?.entry.refs["alert"] != nil { e.notice?.finish(.closed, .you) }
        dismiss(key: key)
        e.onAction(PopupRole(rawValue: role) ?? .ok)
    }

    // shortcut: reminders live only in memory. A snooze never answers the underlying question.
    static func snooze(key: String, for duration: TimeInterval) {
        guard let entry = entries.first(where: { $0.key == key }), let current = entry.current else { return }
        let task = Task { @MainActor in
            do { try await Task.sleep(for: .seconds(duration)) } catch { return }
            snoozed[key] = nil
            guard let item = current() else {
                entry.notice?.over()
                return
            }
            entry.notice?.woke()
            show(item, style: entry.style, sound: false, identity: entry.identity, current: current,
                 notice: entry.notice, onAction: entry.onAction)
        }
        snoozed[key] = (entry.identity, current, task, entry.notice)
        entry.notice?.snooze(for: duration)
        dismiss(key: key)
    }

    private static func openMenu() {
        if SupportPrompt.shared.popover?.isVisible != true { StatusMenu.togglePopover() }
    }

    /// News closes on its own, counting only while it is on screen, and not while the pointer is over the window or
    /// it was clicked (a row leaving would move the others under the pointer).
    private static func autoClose(_ token: UUID, after: TimeInterval) {
        Task { @MainActor in
            try? await Task.sleep(for: .seconds(after))
            guard let i = entries.firstIndex(where: { $0.token == token }) else { return }
            let key = entries[i].key
            let held = move.isDragging || (single?.isKey ?? false) || (single?.pointerInside ?? false) || block.isKey || block.pointerInside
            if !visibleKeys.contains(key) { entries[i].timing = false }  // folded under "+N more": starts again when shown
            else if held { autoClose(token, after: 3) }
            else {
                entries[i].notice?.finish(.closed, .app)
                dismiss(key: key)
            }
        }
    }

    private static func makePanel(size: CGSize, shadow: Bool) -> KeyablePanel {
        let panel = KeyablePanel(contentRect: NSRect(origin: .zero, size: size),
                                 styleMask: [.nonactivatingPanel, .borderless], backing: .buffered, defer: false)
        panel.isReleasedWhenClosed = false  // Swift owns it via `window`
        panel.isFloatingPanel = true
        panel.level = .screenSaver
        panel.hasShadow = shadow
        panel.backgroundColor = .clear
        panel.isOpaque = false
        panel.hidesOnDeactivate = false
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary]
        return panel
    }

    private static func keyObservers(_ panel: NSPanel, _ set: @escaping @MainActor (Bool) -> Void) -> [NSObjectProtocol] {
        [NSWindow.didBecomeKeyNotification, NSWindow.didResignKeyNotification].map { name in
            NotificationCenter.default.addObserver(forName: name, object: panel, queue: .main) { note in
                let isKey = note.name == NSWindow.didBecomeKeyNotification
                MainActor.assumeIsolated { set(isKey) }
            }
        }
    }

    private static func closeWindow(resetPlacement: Bool = false) {
        move.detach()
        if resetPlacement { move = PopupMove() }
        guard let (_, panel, observers, floats) = window else { return }
        floats.detach(panel)
        observers.forEach(NotificationCenter.default.removeObserver)
        window = nil
        single = nil
        block.isKey = false
        block.pointerInside = false
        visibleKeys = []
        NSAnimationContext.runAnimationGroup({ ctx in
            ctx.duration = 0.15
            panel.animator().alphaValue = 0
        }, completionHandler: {
            MainActor.assumeIsolated {
                // close, not orderOut: a hidden panel keeps rendering
                panel.contentView = nil
                panel.close()
            }
        })
    }

    // shortcut: the window opens on the screen under the mouse and stays there; per-screen windows if that matters.
    static var screenUnderMouse: () -> NSScreen? = {
        let location = NSEvent.mouseLocation
        return NSScreen.screens.first { $0.frame.contains(location) } ?? NSScreen.main ?? NSScreen.screens.first
    }

    /// A single pop-up centred at the top (an Island hugs the menu bar and notch); the block centred under the menu
    /// bar, its top fixed.
    private static func card(for mode: Mode) -> PopupMove.Card {
        if case .single = mode, let single {
            return PopupMove.Card(width: single.geometry.open.width, leftInset: single.geometry.inset)
        }
        return PopupMove.Card(width: PopupBlockLayout.width)
    }

    private static func frame(for mode: Mode, screen: NSScreen) -> NSRect {
        let visible = screen.visibleFrame
        switch mode {
        case .block:
            return move.placed(PopupBlockLayout.frame(height: block.height, in: visible), card: card(for: mode))
        case .single:
            guard let state = single else { return .zero }
            let top = state.shape == .island ? min(visible.maxY, screen.frame.maxY - screen.safeAreaInsets.top) : visible.maxY - margin
            let size = state.panelSize
            let fallback = NSRect(x: visible.midX - size.width / 2, y: top - size.height, width: size.width, height: size.height)
            return move.placed(fallback, card: card(for: mode))
        }
    }
}

/// The group block in the app's words, from `BlockModel`.
struct AlertBlockContent: View {
    let model: BlockModel
    let onAction: (String?, String) -> Void

    var body: some View {
        PopupBlockView(title: model.title, rows: model.rows, more: BlockModel.more, block: model.state, room: model.room,
                       onHover: { model.pointerInside = $0 }, onAction: onAction)
            .environment(\.pdTheme, Look.theme)
    }
}

/// The kit's `PopupView` for one pop-up alone: opens on hover or click (key), and always for critical pop-ups, so hover
/// is never the only way in. Hover also holds back its auto-close.
struct AlertContent: View {
    let state: PanelState
    var forceExpanded = false  // review renders and Guide pictures: draw Capsule/Island open without hover or focus
    let onAction: (String) -> Void
    @State private var hovering = false

    var body: some View {
        PopupView(content: state.item.content, shape: state.shape,
                  expanded: forceExpanded || hovering || state.isKey || state.item.pinnedOpen,
                  onHover: { inside in
                      hovering = inside
                      state.pointerInside = inside
                  },
                  onAction: onAction)
            .environment(\.pdTheme, Look.theme)
    }
}
