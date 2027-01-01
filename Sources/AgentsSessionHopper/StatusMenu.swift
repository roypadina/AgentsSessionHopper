import AppKit
import OSLog
import SessionHopperCore

/// Right-click / control-click menu on the menu-bar icon. SwiftUI's MenuBarExtra has no hook for it,
/// so a local event monitor catches the click on the status-bar window, swallows it and pops an NSMenu.
@MainActor final class StatusMenu: NSObject {
    static let shared = StatusMenu()
    private var monitor: Any?

    static let requestFeature = URL(string: "https://github.com/roypadina/AgentsSessionHopper/issues/new?template=feature_request.yml")!
    static let contribute = URL(string: "https://github.com/roypadina/AgentsSessionHopper/blob/main/CONTRIBUTING.md")!

    func install() {
        guard monitor == nil else { return }
        monitor = NSEvent.addLocalMonitorForEvents(matching: [.rightMouseDown, .leftMouseDown]) { [weak self] event in
            guard event.type == .rightMouseDown || event.modifierFlags.contains(.control),
                  let view = event.window?.contentView,
                  String(describing: type(of: event.window!)).contains("NSStatusBarWindow") else { return event }
            NSMenu.popUpContextMenu(self?.menu() ?? NSMenu(), with: event, for: view)
            return nil
        }
        // The menu-bar window closes itself on any click outside it (a click in another of our windows; a click in
        // another app or switching apps is the resign-active below) and whenever a window of ours opens (AccessoryWindows.show).
        NSEvent.addLocalMonitorForEvents(matching: [.leftMouseDown, .rightMouseDown]) { event in
            if let w = event.window, w.canBecomeMain, w !== SupportPrompt.shared.popover { Self.closePopover() }
            return event
        }
        NotificationCenter.default.addObserver(forName: NSApplication.didResignActiveNotification, object: nil, queue: .main) { _ in
            MainActor.assumeIsolated { Self.closePopover() }
        }
    }

    func menu() -> NSMenu {
        let m = NSMenu()
        m.autoenablesItems = false
        @discardableResult func item(_ title: String, _ action: Selector, key: String = "") -> NSMenuItem {
            let i = NSMenuItem(title: title, action: action, keyEquivalent: key)
            i.target = self
            m.addItem(i)
            return i
        }
        if SupportPrompt.shared.feedbackShowing {  // the feedback card is mouse-only; same four answers here
            m.addItem(.sectionHeader(title: "Feedback for AgentsSessionHopper"))
            for (tag, title) in ["Report a Bug…", "Request a Feature…", "Not Now", "Don't Ask Again"].enumerated() {
                item(title, #selector(answerFeedback(_:))).tag = tag  // index into feedbackAnswers
            }
            m.addItem(.separator())
        }
        if SupportPrompt.shared.showing {  // the receipt card is mouse-only; same three answers here
            m.addItem(.sectionHeader(title: "Support AgentsSessionHopper"))
            for (tag, title) in ["Tip a Coffee on Ko-fi ☕", "Ask Me in 2 Weeks", "Don't Ask Again"].enumerated() {
                item(title, #selector(answerSupport(_:))).tag = tag  // index into supportAnswers
            }
            m.addItem(.separator())
        }
        item("Open", #selector(open))
        if let model = SettingsWindow.model {
            let all = NSMenuItem(title: "Move All Sessions To", action: nil, keyEquivalent: "")
            let sub = NSMenu()
            for p in model.config.profiles {
                let i = NSMenuItem(title: "\(p.displayName) (\(percentText(model.snapshot.percent(p.name))))", action: #selector(moveAll(_:)), keyEquivalent: "")
                i.target = self
                i.representedObject = p.name
                i.isEnabled = !p.isPaused(now: model.snapshot.now) && model.snapshot.sessions.contains { $0.record.profile != p.name }
                sub.addItem(i)
            }
            sub.autoenablesItems = false
            all.submenu = sub
            all.isEnabled = !model.snapshot.sessions.isEmpty
            m.addItem(all)
            let pause = NSMenuItem(title: "Pause or Resume", action: nil, keyEquivalent: "")
            let pm = NSMenu()
            for p in model.config.profiles {
                if p.isPaused(now: model.snapshot.now) {
                    let i = NSMenuItem(title: "Resume \(p.displayName)", action: #selector(pauseProfile(_:)), keyEquivalent: "")
                    i.target = self
                    i.representedObject = [p.name]
                    pm.addItem(i)
                    continue
                }
                let item = NSMenuItem(title: "Pause \(p.displayName)", action: nil, keyEquivalent: "")
                let sub = NSMenu()
                sub.autoenablesItems = false
                for (title, spec) in PauseMenu.choices {
                    let i = NSMenuItem(title: title, action: #selector(pauseProfile(_:)), keyEquivalent: "")
                    i.target = self
                    i.representedObject = [p.name, spec]
                    i.isEnabled = Profile.pauseEnd(spec, limits: model.snapshot.limits[p.name], now: model.snapshot.now) != nil
                    sub.addItem(i)
                }
                item.submenu = sub
                pm.addItem(item)
            }
            pause.submenu = pm
            m.addItem(pause)
        }
        item("Show Hand-off Log", #selector(switchLog))
        if SettingsWindow.model != nil { item("Notification History", #selector(showHistory), key: "y") }
        item(Updates.menuTitle, #selector(checkForUpdates)).isEnabled = Updates.notice.canCheck
        m.addItem(.separator())
        item("Settings…", #selector(settings), key: ",")
        item(FeedbackKind.bug.menuTitle, #selector(reportBug)).keyEquivalentModifierMask = []  // no modifier, so ⌥ swaps in the alternate below
        let previewFeedback = item("Show Feedback Prompt Now", #selector(previewFeedbackCard))  // hold ⌥; never recorded
        previewFeedback.keyEquivalentModifierMask = .option
        previewFeedback.isAlternate = true
        item(FeedbackKind.feature.menuTitle, #selector(feature))
        item("Contribute", #selector(contribute))
        item("About AgentsSessionHopper", #selector(about))
        item("AgentsSessionHopper Guide", #selector(guide)).keyEquivalentModifierMask = []  // no modifier, so ⌥ swaps in the alternate below
        let allNews = item("Show All What's New Pages", #selector(allNews))  // hold ⌥; unreleased pages too, for review
        allNews.keyEquivalentModifierMask = .option
        allNews.isAlternate = true
        if GuideLauncher.hasNews {
            let news = item("What's New in AgentsSessionHopper", #selector(whatsNew))
            if GuideLauncher.hasPendingNews { news.badge = NSMenuItemBadge(string: "New") }  // after a login launch
        }
        item("Support on Ko-fi ☕", #selector(kofi)).keyEquivalentModifierMask = []  // no modifier, so ⌥ swaps in the alternate below
        let preview = item("Show Support Prompt Now", #selector(previewSupport))  // hold ⌥; never recorded
        preview.keyEquivalentModifierMask = .option
        preview.isAlternate = true
        m.addItem(.separator())
        item("Quit AgentsSessionHopper", #selector(quit), key: "q")
        return m
    }

    @objc private func open() { Self.togglePopover() }
    /// Opens or closes the menu-bar window. MenuBarExtra has no API for it. Up to macOS 26 a click on the status
    /// button does it. On macOS 27 that button has no action: the window opens through an "expanded interface
    /// session" (AppKit SPI, called the way MenuBarExtraAccess does; every selector is checked first).
    private static func statusItem() -> NSStatusItem? {
        let key = NSSelectorFromString("statusItem")
        return NSApp.windows.lazy
            .filter { String(describing: type(of: $0)).contains("NSStatusBarWindow") && $0.responds(to: key) }
            .compactMap { $0.value(forKey: "statusItem") as? NSStatusItem }
            .first { $0.isVisible }
    }

    /// Closes the menu-bar window if it is open (no activation, unlike togglePopover). Same two paths as togglePopover.
    static func closePopover() {
        guard SupportPrompt.shared.popover?.isVisible == true, let item = statusItem() else { return }
        let current = NSSelectorFromString("expandedInterfaceSession"), cancel = NSSelectorFromString("cancel")
        if item.responds(to: current), let session = item.perform(current)?.takeUnretainedValue() as? NSObject, session.responds(to: cancel) {
            session.perform(cancel)
        } else if item.button?.action != nil {
            item.button?.performClick(nil)
        } else {
            SupportPrompt.shared.popover?.close()
        }
    }

    static func togglePopover() {
        let item = statusItem()
        guard let item else { return log.error("hotkey: no status item found") }
        // Forceful: hotkey or menu (user action). On macOS 14+ activate() is a request the front app can refuse, and the
        // panel's first menu then forces the activation, which closes that menu (traced in PullPing).
        NSApp.activate(ignoringOtherApps: true)
        let begin = NSSelectorFromString("_beginExpandedInterfaceSession:"), current = NSSelectorFromString("expandedInterfaceSession")
        guard item.responds(to: begin), item.responds(to: current) else { return item.button?.performClick(nil) ?? () }
        if let session = item.perform(current)?.takeUnretainedValue() as? NSObject {
            if session.responds(to: NSSelectorFromString("cancel")) { session.perform(NSSelectorFromString("cancel")) }
        } else {
            // The argument is the triggering event's time; AppKit drops a begin older than the last session's end.
            typealias Begin = @convention(c) (NSStatusItem, Selector, TimeInterval) -> Void
            unsafeBitCast(item.method(for: begin), to: Begin.self)(item, begin, .greatestFiniteMagnitude)
        }
    }

    static let log = Logger(subsystem: "com.padina.agents-session-hopper", category: "hotkey")

    @objc private func pauseProfile(_ sender: NSMenuItem) {
        guard let a = sender.representedObject as? [String], let name = a.first else { return }
        SettingsWindow.model?.pause(name, a.count > 1 ? a[1] : nil)
    }
    @objc private func moveAll(_ sender: NSMenuItem) {
        if let to = sender.representedObject as? String { SettingsWindow.model?.moveAll(to: to) }
    }
    @objc private func settings() { AgentsSessionHopperApp.openSettings() }
    @objc func switchLog() {
        SettingsWindow.show(.log)
    }
    @objc func showHistory() {
        if let model = SettingsWindow.model { PopupHistoryWindow.show(model: model) }
    }
    @objc private func reportBug() { FeedbackWindow.show(.bug) }
    @objc private func feature() { FeedbackWindow.show(.feature) }
    @objc private func previewFeedbackCard() { SupportPrompt.shared.presentFeedback(record: false) }
    private static let feedbackAnswers: [FeedbackPromptState.Answer] = [.report(.bug), .report(.feature), .notNow, .never]
    @objc private func answerFeedback(_ sender: NSMenuItem) { FeedbackCardPanel.answer(Self.feedbackAnswers[sender.tag]) }
    @objc private func contribute() { NSWorkspace.shared.open(Self.contribute) }
    @objc private func checkForUpdates() { Updates.installOrCheck() }
    @objc private func about() { AboutWindow.show() }
    @objc private func guide() { GuideWindow.showTour() }
    @objc private func allNews() { GuideWindow.showAllNews() }
    @objc private func whatsNew() { GuideWindow.showNews() }
    @objc private func kofi() { NSWorkspace.shared.open(HopperInfo.koFi) }
    @objc private func previewSupport() { SupportPrompt.shared.present(record: false) }
    private static let supportAnswers: [SupportPromptState.Answer] = [.support, .snooze, .never]
    @objc private func answerSupport(_ sender: NSMenuItem) { SupportPrompt.shared.answerFromMenu(Self.supportAnswers[sender.tag]) }
    @objc private func quit() { NSApplication.shared.terminate(nil) }
}
