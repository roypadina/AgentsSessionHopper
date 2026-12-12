import AppKit
import Combine
import CoreAudio
import OSLog
import SessionHopperCore
import SwiftUI

/// Ko-fi ask bookkeeping (UserDefaults → `supportPrompt`). The rules live here, pure, so tests can
/// drive them with any clock and version.
struct SupportPromptState: Codable, Equatable {
    enum Answer { case support, snooze, never }

    var shownAt: [Date] = []  // asks in the last 365 days (older ones are dropped)
    var snoozedUntil: Date?
    var neverVersion: String?  // app version when the user said "Nope, don't ask again"
    var neverAt: Date?
    var supportedAt: Date?

    static let day: TimeInterval = 24 * 3600
    /// Two profiles hop a few times a week (a 5-hour or weekly limit reached): more than 10 is about 3 weeks of use.
    static let hopsNeeded = 10

    init() {}

    // Tolerant decode: a missing key must not wipe the rest.
    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        shownAt = try c.decodeIfPresent([Date].self, forKey: .shownAt) ?? []
        snoozedUntil = try c.decodeIfPresent(Date.self, forKey: .snoozedUntil)
        neverVersion = try c.decodeIfPresent(String.self, forKey: .neverVersion)
        neverAt = try c.decodeIfPresent(Date.self, forKey: .neverAt)
        supportedAt = try c.decodeIfPresent(Date.self, forKey: .supportedAt)
    }

    /// First ask: ≥ 7 days installed and more than `hopsNeeded` hops. Then: snooze = 14 days,
    /// support = 180 days quiet, "never" = until the next major version AND ≥ 90 days, max 3 asks / 365 days.
    func mayAsk(now: Date, installDate: Date, hops: Int, appVersion: String) -> Bool {
        guard now >= installDate.addingTimeInterval(7 * Self.day), hops > Self.hopsNeeded else { return false }
        if let snoozedUntil, now < snoozedUntil { return false }
        if let supportedAt, now < supportedAt.addingTimeInterval(180 * Self.day) { return false }
        if let neverAt, let neverVersion,
           Self.major(appVersion) <= Self.major(neverVersion) || now < neverAt.addingTimeInterval(90 * Self.day) {
            return false
        }
        return shownAt.filter { $0 > now.addingTimeInterval(-365 * Self.day) }.count < 3
    }

    mutating func recordShown(_ now: Date) {
        shownAt = shownAt.filter { $0 > now.addingTimeInterval(-365 * Self.day) } + [now]
    }

    mutating func record(_ answer: Answer, now: Date, appVersion: String) {
        switch answer {
        case .support: supportedAt = now
        case .snooze: snoozedUntil = now.addingTimeInterval(14 * Self.day)
        case .never: neverVersion = appVersion; neverAt = now
        }
    }

    static func major(_ version: String) -> Int { Int(version.split(separator: ".").first ?? "") ?? 0 }
}

/// Hops whose conversation kept going, from the events log as the app sees it: a `switch` whose session still runs
/// on the target profile 100 s later (its `claude` alive, not parked or stalled, nothing else logged for it meanwhile), or a `run`
/// turn another profile served after a retry. Only events logged while the app runs count.
struct HopCounter {
    private var seen: Set<String>?  // event ids already looked at; everything in the log at launch is not news
    private var pending: [HopperEvent] = []
    /// Sessions that ran on an account's paid extra usage (`extra` events): a hop of theirs is next to a fresh bill too.
    private var onExtra: Set<String> = []

    /// Hops confirmed by this snapshot, how many of them may arm the card (not onto a pay-per-use profile or by a
    /// session on extra usage: no tip ask next to a fresh bill), whether something went wrong (a park, a limit stop, a stalled or failed relaunch,
    /// a failed `run`), whether a session went on with paid extra usage, and the warm-up sends that started a 5-hour
    /// window (never arm). Kept apart from `trouble`: a retried `run` clears that.
    mutating func update(_ s: HopperSnapshot) -> (hops: Int, arms: Int, trouble: Bool, paidExtra: Bool, warmups: Int) {
        let fresh = seen.map { seen in s.events.filter { !seen.contains($0.id) } } ?? []
        seen = (seen ?? []).union(s.events.map(\.id))
        var hops = 0, arms = 0, trouble = false, paidExtra = false, warmups = 0
        var extraIDs = onExtra  // a local copy: the closure cannot capture a mutating self
        let paid = { (e: HopperEvent) in e.to.flatMap(s.config.profile(named:))?.isGateway == true || extraIDs.contains(e.session ?? "") }
        for e in fresh {
            if !["suggest", "extra", "warmup", "guard_done", "guard_wait", "guard_nudge"].contains(e.type) { pending.removeAll { $0.session == e.session } }
            switch e.type {
            case "switch" where e.to != nil: pending.append(e)
            case "run" where e.trigger == "error": trouble = true
            case "run" where e.from != nil:  // the limit stop before a retry that worked
                hops += 1; trouble = false
                if !paid(e) { arms += 1 }
            case "park", "limit", "stalled", "relaunch_failed", "guard_giveup": trouble = true
            case "warmup" where e.detail?.hasPrefix("started the window") == true: warmups += 1  // Warmup.verify's verified start only
            case "extra":
                paidExtra = true
                if let id = e.session { onExtra.insert(id); extraIDs.insert(id) }
            default: break
            }
        }
        let iso = ISO8601DateFormatter()
        pending.removeAll { e in
            guard let t = iso.date(from: e.ts)?.timeIntervalSince1970 else { return true }
            guard s.now - t >= 100 else { return false }  // past the 45 s / 90 s stall watchdogs
            if s.sessions.contains(where: { ($0.record.resume == e.session || $0.record.session == e.session)
                && $0.record.profile == e.to && $0.waitingUntil == nil && $0.stalledSince == nil && $0.record.child > 0 && kill($0.record.child, 0) == 0 }) {
                hops += 1
                if !paid(e) && e.trigger != "fallback" { arms += 1 }  // a fallback follows a crashed relaunch: no ask
            }
            return true
        }
        return (hops, arms, trouble, paidExtra, warmups)
    }
}

extension HopperSnapshot {
    /// Nothing needs the user: no suggestion, pending move or parked session, the profiles in use under the suggest
    /// threshold and not on pace to reach it within the hour, at least one profile with room, and no session on a
    /// pay-per-use profile. The Ko-fi card never shows next to a limit or a running bill.
    var isCalm: Bool {
        sessions.allSatisfy { $0.pending == nil && $0.waitingUntil == nil && $0.stalledSince == nil && ($0.suggestion?.dismissed ?? true) }
            && sessions.allSatisfy { config.profile(named: $0.record.profile)?.isGateway != true }
            && (worstLivePercent ?? 0) < config.suggestThreshold
            && sessions.allSatisfy { s in limits[s.record.profile]?.reaches(config.suggestThreshold, now: now).map { $0 > now + 3600 } ?? true }
            && config.profiles.contains { (percent($0.name) ?? 0) < config.hardThreshold }
    }

    /// Seconds since the newest logged event (a `guard done` is no app activity: work just finished is the calm moment); infinity with none.
    var quietFor: Double {
        events.last(where: { $0.type != "guard_done" }).flatMap { ISO8601DateFormatter().date(from: $0.ts) }.map { now - $0.timeIntervalSince1970 } ?? .infinity
    }
}

/// When the Ko-fi card shows. The moment: a hop kept a conversation going (HopCounter), then, once everything is
/// calm, the user looks at the menu-bar window and closes it; the card follows ~10 s later if they are still settled
/// at the desk. The hop itself happens mid-work in a terminal, so it is never the moment to ask.
@MainActor
final class SupportPrompt {
    static let shared = SupportPrompt()
    private(set) var showing = false  // mirrored in the status menu: the card never takes keyboard focus
    private(set) var feedbackShowing = false  // same, for the "tell me what's missing" card (FeedbackCard.swift)
    weak var popover: NSWindow?  // set by PopoverWindowReader: MenuBarExtra gives no handle to its window
    private weak var model: AppModel?
    private var counter = HopCounter()
    private var armedAt: Date?  // a hop kept a conversation going since the last try
    private var armedSpend: [String: Double] = [:]  // API-key spend when it armed
    private var pending: Task<Void, Never>?
    private var wokeAt: Date?  // last wake; an on-wake command restarts agents right after it
    private var watch: AnyCancellable?

    private static let installDateKey = "supportInstallDate"
    private static let hopsKey = "supportHops"
    private static let warmupsKey = "supportWarmups"
    private static let stateKey = "supportPrompt"
    private static let feedbackKey = "feedbackPrompt"

    private var state: SupportPromptState {
        get {
            UserDefaults.standard.data(forKey: Self.stateKey)
                .flatMap { try? JSONDecoder().decode(SupportPromptState.self, from: $0) } ?? SupportPromptState()
        }
        set { UserDefaults.standard.set(try? JSONEncoder().encode(newValue), forKey: Self.stateKey) }
    }

    private var feedbackState: FeedbackPromptState {
        get {
            UserDefaults.standard.data(forKey: Self.feedbackKey)
                .flatMap { try? JSONDecoder().decode(FeedbackPromptState.self, from: $0) } ?? FeedbackPromptState()
        }
        set { UserDefaults.standard.set(try? JSONEncoder().encode(newValue), forKey: Self.feedbackKey) }
    }

    var installDate: Date? { UserDefaults.standard.object(forKey: Self.installDateKey) as? Date }

    var hops: Int { UserDefaults.standard.integer(forKey: Self.hopsKey) }
    var warmups: Int { UserDefaults.standard.integer(forKey: Self.warmupsKey) }

    /// A hop arms one try for 12 hours: later, the card would no longer follow anything the user remembers.
    nonisolated static func armed(_ at: Date?, now: Date = Date()) -> Bool {
        at.map { now.timeIntervalSince($0) < 12 * 3600 } ?? false
    }

    /// At launch: the first-ask clock starts at the first launch of the version that ships the card. Our own UI
    /// taking focus (menu-bar window, Settings, About, Welcome, Sparkle) or the user leaving (sleep, screen lock)
    /// drops a pending try and closes a card on screen as "Ask me in 2 weeks".
    func start(model: AppModel) {
        self.model = model
        let d = UserDefaults.standard
        if d.object(forKey: Self.installDateKey) == nil { d.set(Date(), forKey: Self.installDateKey) }
        watch = model.$snapshot.sink { s in MainActor.assumeIsolated { SupportPrompt.shared.update(s) } }
        let makeWay: @Sendable (Notification) -> Void = { _ in MainActor.assumeIsolated { SupportPrompt.shared.makeWay() } }
        NotificationCenter.default.addObserver(forName: NSWindow.didBecomeKeyNotification, object: nil, queue: .main) { note in
            let w = note.object as? NSWindow
            MainActor.assumeIsolated {
                // Our windows only; a menu (the status menu mirroring the card) must not close it.
                guard let w, w.canBecomeMain || w === SupportPrompt.shared.popover else { return }
                SupportPrompt.shared.makeWay()
            }
        }
        NotificationCenter.default.addObserver(forName: NSWindow.didResignKeyNotification, object: nil, queue: .main) { note in
            let w = note.object as? NSWindow
            MainActor.assumeIsolated { SupportPrompt.shared.resigned(w) }
        }
        NSWorkspace.shared.notificationCenter.addObserver(forName: NSWorkspace.willSleepNotification, object: nil,
                                                          queue: .main, using: makeWay)
        DistributedNotificationCenter.default().addObserver(forName: .init("com.apple.screenIsLocked"), object: nil,
                                                            queue: .main, using: makeWay)
        NSWorkspace.shared.notificationCenter.addObserver(forName: NSWorkspace.didWakeNotification, object: nil, queue: .main) { _ in
            MainActor.assumeIsolated { SupportPrompt.shared.wokeAt = Date() }
        }
    }

    /// Every snapshot: count confirmed hops; a park, limit stop, stalled or failed relaunch, or failed run disarms and closes an open card.
    private func update(_ s: HopperSnapshot) {
        let (n, arms, trouble, paidExtra, w) = counter.update(s)
        if n > 0 { UserDefaults.standard.set(hops + n, forKey: Self.hopsKey); UsageData.count("hops", by: n) }
        if w > 0 { UserDefaults.standard.set(warmups + w, forKey: Self.warmupsKey); UsageData.count("warmups", by: w) }
        if let model { UsageData.sendIfDue(installDate: installDate, settings: model.usageSettings()) }
        if arms > 0 { armedAt = Date(); armedSpend = model?.spendUSD ?? [:] }
        if n > arms { armedAt = nil }  // a move onto a pay-per-use profile: no tip ask next to a fresh bill
        if trouble || paidExtra {  // paid extra usage: no tip ask next to a fresh bill
            armedAt = nil
            makeWay()
        }
    }

    func makeWay() {
        pending?.cancel()
        if feedbackShowing { FeedbackCardPanel.answer(.notNow) }
        guard showing else { return }
        SupportPanel.respond(.snooze)
        SupportPanel.close()
    }

    private var calm: Bool {
        guard let model else { return false }
        return model.lastError == nil && !model.refreshing && model.snapshot.isCalm
    }

    /// The menu-bar window lost focus: it closed (Settings or a sheet taking over cancels via makeWay). A calm look
    /// after a hop is the moment; one try ~10 s later, a newer close replaces it.
    private func resigned(_ window: NSWindow?) {
        guard let window, window === popover else { return }
        pending?.cancel()
        guard Self.armed(armedAt), calm else { return }
        let start = Date()
        pending = Task { [weak self] in
            try? await Task.sleep(for: .seconds(10))
            // Cancelled (our UI, trouble, sleep, lock) or the Mac slept meanwhile: the user isn't settled.
            guard !Task.isCancelled, Date().timeIntervalSince(start) < 30 else { return }
            self?.maybeShow()
        }
    }

    private func maybeShow(now: Date = Date()) {
        // Not now: our own UI up (menu-bar window, Settings, About, Welcome, setup, Sparkle), no longer calm, nobody
        // settled at the desk (input in the last 10 s, but not mid-typing), a menu open or a mouse button down, the
        // screen locked, a call (mic in use), an event logged in the last 2 min (the engine is busy with something), or
        // the first 2 min after a wake when an on-wake command is set (it may be restarting the user's agents), the guide
        // up or for a day after it opened by itself, an alert pop-up open or one opened or closed in the last 2 min.
        // Skipped, not queued: the next calm look tries again.
        guard Self.armed(armedAt), !showing, !feedbackShowing, popover?.isVisible != true, !GuideWindow.isShowing, !GuideLauncher.quietForSupport(now: now),
              !NSApp.windows.contains(where: { $0.isVisible && $0.canBecomeMain }),
              calm, (model?.snapshot.quietFor ?? 0) > 120,
              Self.alertsQuiet(open: AlertPanel.openKeys, lastActivity: AlertPanel.lastActivity, now: now),
              model?.config.onWake == nil || Date().timeIntervalSince(wokeAt ?? .distantPast) > 130,
              Self.idleSeconds() < 10, Self.idleSeconds(.keyDown) > 2,
              RunLoop.main.currentMode != .eventTracking, !Self.menuOpen(), NSEvent.pressedMouseButtons == 0,
              !Self.screenLocked, !Self.micInUse(),
              !Self.spendRose(from: armedSpend, to: model?.spendUSD ?? [:])
        else { return }
        armedAt = nil  // one try per hop
        guard let installDate else { return }
        // Feedback card first (it asks for words, not money); the two cards stay ≥ 14 days apart.
        if feedbackState.mayAsk(now: now, installDate: installDate, uses: hops, otherCardShownAt: state.shownAt.max()) {
            feedbackState.recordShown(now)
            return presentFeedback()
        }
        if let feedbackShown = feedbackState.shownAt.max(), now < feedbackShown.addingTimeInterval(14 * 86400) { return }
        if feedbackState.holdsSupportAsk(now: now, appVersion: HopperInfo.version) { return }
        guard state.mayAsk(now: now, installDate: installDate, hops: hops, appVersion: HopperInfo.version) else { return }
        state.recordShown(now)
        present()
    }

    /// `record: false` = the ⌥ menu preview: the real card, but the ask bookkeeping stays untouched.
    func presentFeedback(record: Bool = true) {
        guard !feedbackShowing, !showing else { return }
        feedbackShowing = true
        FeedbackCardPanel.show(appName: "AgentsSessionHopper", accent: Self.feedbackColors.accent, onAccent: Self.feedbackColors.onAccent,
                               hasRelay: !FeedbackWindow.app.endpoint.isEmpty,
                               giveUp: { Self.idleSeconds() > 120 || Self.micInUse() },
                               onAnswer: { [weak self] answer in self?.answerFeedback(answer, record: record) },
                               onClosed: { [weak self] in self?.feedbackShowing = false })
    }

    static var feedbackColors: (accent: Color, onAccent: Color) { (Theme.calm, Theme.onSignal) }

    func recordBugSent() { feedbackState.recordBugSent(now: Date(), appVersion: HopperInfo.version) }

    private func answerFeedback(_ answer: FeedbackPromptState.Answer, record: Bool) {
        if case .report(let kind) = answer {
            feedbackShowing = false  // our form taking focus must not close this card a second time as "not now" (makeWay)
            FeedbackWindow.show(kind)
        }
        guard record else { return }
        let name = switch answer { case .report: "feedbackCard_report"; case .notNow: "feedbackCard_notNow"; case .never: "feedbackCard_never" }
        UsageData.count(name)
        feedbackState.record(answer, now: Date())
    }

    /// "10 Jan", or "10 Jan 2026" when the date is in an earlier year (else a year-old count reads as weeks).
    /// Alert pop-ups are panels, which the "our UI up" check above misses, and usage alerts log no event: no tip ask
    /// while one is open or in the 2 min after one opened or closed.
    nonisolated static func alertsQuiet(open: [String], lastActivity: Date, now: Date = Date()) -> Bool {
        open.isEmpty && now.timeIntervalSince(lastActivity) > 120
    }

    nonisolated static func sinceText(_ since: Date, now: Date = Date()) -> String {
        let cal = Calendar.current
        return cal.component(.year, from: since) == cal.component(.year, from: now)
            ? since.formatted(.dateTime.day().month()) : since.formatted(.dateTime.day().month().year())
    }

    /// An API-key profile spent more since the hop armed the card: a tip ask next to a fresh bill feels like a second bill.
    /// A rise only (a 30-day total also falls as old days leave); a profile with no number at arm time counts as no rise.
    nonisolated static func spendRose(from armed: [String: Double], to now: [String: Double]) -> Bool {
        now.contains { name, usd in armed[name].map { usd > $0 + 0.005 } ?? false }
    }

    /// `record: false` = the ⌥ menu preview: shows the real card but never touches the ask bookkeeping.
    func present(record: Bool = true) {
        guard !showing, !feedbackShowing else { return }
        showing = true
        SupportPanel.show(hops: hops, warmups: warmups, profiles: model?.config.profiles.filter { !$0.isGateway }.count ?? 0,
                          since: UserDefaults.standard.object(forKey: Self.installDateKey) as? Date ?? Date(),
                          onAnswer: { [weak self] answer in self?.answer(answer, record: record) },
                          onClosed: { [weak self] in self?.showing = false })
    }

    /// The status menu's mirror of the card's buttons.
    func answerFromMenu(_ answer: SupportPromptState.Answer) {
        SupportPanel.respond(answer)
        SupportPanel.close()
    }

    private func answer(_ answer: SupportPromptState.Answer, record: Bool) {
        if answer == .support { NSWorkspace.shared.open(HopperInfo.koFi) }
        guard record else { return }
        let name = switch answer { case .support: "supportCard_tip"; case .snooze: "supportCard_snooze"; case .never: "supportCard_never" }
        UsageData.count(name)
        state.record(answer, now: Date(), appVersion: HopperInfo.version)
    }

    /// Seconds since the last input (or since the last key press).
    static func idleSeconds(_ type: CGEventType = CGEventType(rawValue: ~0)!) -> TimeInterval {
        CGEventSource.secondsSinceLastEventType(.combinedSessionState, eventType: type)
    }

    private static var screenLocked: Bool {
        (CGSessionCopyCurrentDictionary() as? [String: Any])?["CGSSessionScreenIsLocked"] as? Bool ?? false
    }

    /// Another app's menu is on screen (a pop-up-menu-level window). Reads only layer, owner pid and alpha, which
    /// need no Screen Recording permission (window names would).
    private static func menuOpen() -> Bool {
        let me = Int(getpid()), level = Int(CGWindowLevelForKey(.popUpMenuWindow))
        return (CGWindowListCopyWindowInfo([.optionOnScreenOnly, .excludeDesktopElements], kCGNullWindowID) as? [[String: Any]] ?? [])
            .contains {
                $0[kCGWindowLayer as String] as? Int == level && $0[kCGWindowOwnerPID as String] as? Int != me
                    && ($0[kCGWindowAlpha as String] as? Double ?? 0) > 0
            }
    }

    /// The default input device is recording for some app (a call, dictation). Reading it needs no mic permission.
    private static func micInUse() -> Bool {
        var address = AudioObjectPropertyAddress(mSelector: kAudioHardwarePropertyDefaultInputDevice,
                                                 mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
        var device = AudioObjectID(kAudioObjectUnknown)
        var size = UInt32(MemoryLayout<AudioObjectID>.size)
        guard AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &address, 0, nil, &size, &device) == noErr,
              device != kAudioObjectUnknown else { return false }
        var running: UInt32 = 0
        size = UInt32(MemoryLayout<UInt32>.size)
        address.mSelector = kAudioDevicePropertyDeviceIsRunningSomewhere
        return AudioObjectGetPropertyData(device, &address, 0, nil, &size, &running) == noErr && running != 0
    }
}

/// Hands the menu-bar window to SupportPrompt: its closing after a calm look is the card's moment.
struct PopoverWindowReader: NSViewRepresentable {
    func makeNSView(context: Context) -> NSView { Reader() }
    func updateNSView(_ nsView: NSView, context: Context) {}

    private final class Reader: NSView {
        override func viewDidMoveToWindow() {
            super.viewDidMoveToWindow()
            if let window { SupportPrompt.shared.popover = window; SupportPanel.popoverContent = self }
        }
        // The panel's content changed height (a card dismissed, a list collapsed). The window's resize/move
        // notifications did not always arrive (log, 2026-12-07), so pin from the content side as well.
        override func setFrameSize(_ newSize: NSSize) {
            super.setFrameSize(newSize)
            DispatchQueue.main.async { [weak self] in
                MainActor.assumeIsolated {
                    if let self, let w = self.window, w === SupportPrompt.shared.popover {
                        SupportPanel.fitPopover(w, content: self)
                        SupportPanel.pinPopover(w, "content")
                    }
                }
            }
        }
    }
}

/// One dynamic colour from a light/dark pair (plus optional Increase Contrast variants), so every Color
/// below flips with the appearance automatically.
private func dyn(light: NSColor, dark: NSColor, hcLight: NSColor? = nil, hcDark: NSColor? = nil) -> Color {
    Color(nsColor: NSColor(name: nil) {
        switch $0.bestMatch(from: [.aqua, .darkAqua, .accessibilityHighContrastAqua, .accessibilityHighContrastDarkAqua]) {
        case .darkAqua: dark
        case .accessibilityHighContrastAqua: hcLight ?? light
        case .accessibilityHighContrastDarkAqua: hcDark ?? dark
        default: light
        }
    })
}

/// The card's colours (MeetAlert's Theme values; AgentsSessionHopper has no theme file).
private enum Theme {
    /// Card base tint over .regularMaterial. Navy-ink, not neutral black.
    static let ink = dyn(light: NSColor(red: 1.00, green: 1.00, blue: 1.00, alpha: 0.45),
                         dark: NSColor(red: 0.05, green: 0.07, blue: 0.13, alpha: 0.55))
    static let kofi = dyn(light: NSColor(red: 0.78, green: 0.19, blue: 0.18, alpha: 1),   // #C8302D
                          dark: NSColor(red: 1.00, green: 0.37, blue: 0.36, alpha: 1),    // #FF5E5B
                          hcLight: NSColor(red: 0.64, green: 0.14, blue: 0.13, alpha: 1), // #A32320
                          hcDark: NSColor(red: 1.00, green: 0.53, blue: 0.51, alpha: 1))  // #FF8783
    /// Feedback card's accent (calm blue); `onSignal` is the text on it.
    static let calm = dyn(light: NSColor(red: 0.12, green: 0.37, blue: 0.75, alpha: 1),   // #1F5FBF
                          dark: NSColor(red: 0.50, green: 0.69, blue: 1.00, alpha: 1),    // #80B0FF
                          hcLight: NSColor(red: 0.08, green: 0.27, blue: 0.58, alpha: 1),
                          hcDark: NSColor(red: 0.66, green: 0.79, blue: 1.00, alpha: 1))
    /// Ink text on the bright dark-mode fill, white on the deep light-mode fill.
    static let onSignal = dyn(light: .white, dark: NSColor(red: 0.05, green: 0.07, blue: 0.13, alpha: 1))
}

/// The floating receipt card, top-right under the menu bar. Borderless, so it can never become key:
/// no keystroke can reach its buttons (a stray Return must not tip or opt out). Keyboard and
/// VoiceOver users get the same three actions in the status menu instead.
@MainActor
enum SupportPanel {
    private static var panel: NSPanel?
    private static var onAnswer: ((SupportPromptState.Answer) -> Void)?
    private static var onClosed: (@MainActor () -> Void)?  // @MainActor = Sendable: close()'s completion captures it
    /// Transparent room around the card: shadow on top/right, coffee burst on left/bottom.
    static let insets = EdgeInsets(top: 12, leading: 48, bottom: 48, trailing: 12)

    static func show(hops: Int, warmups: Int, profiles: Int, since: Date,
                     onAnswer: @escaping (SupportPromptState.Answer) -> Void,
                     onClosed: @escaping @MainActor () -> Void) {
        guard panel == nil else { return }
        let location = NSEvent.mouseLocation
        guard let screen = NSScreen.screens.first(where: { $0.frame.contains(location) }) ?? NSScreen.main else {
            return onClosed()
        }
        let p = NSPanel(contentRect: .zero, styleMask: [.nonactivatingPanel, .borderless], backing: .buffered, defer: false)
        p.isReleasedWhenClosed = false  // Swift owns it via `panel`
        p.isFloatingPanel = true
        p.level = .floating
        p.hasShadow = false  // the card draws its own; a window shadow would outline the transparent margin
        p.backgroundColor = .clear
        p.isOpaque = false
        p.hidesOnDeactivate = false
        p.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary]
        let host = NSHostingView(rootView: SupportPromptView(hops: hops, profiles: profiles, since: since, warmups: warmups))
        p.contentView = host
        let size = host.fittingSize
        let visible = screen.visibleFrame  // card lands 12pt in from the top-right corner (= the insets)
        p.setFrame(NSRect(x: visible.maxX - size.width, y: visible.maxY - size.height,
                          width: size.width, height: size.height), display: false)
        p.orderFrontRegardless()
        panel = p
        self.onAnswer = onAnswer
        self.onClosed = onClosed
        AccessibilityNotification.Announcement(
            "AgentsSessionHopper: \(hops.formatted()) hops, conversations kept going. Tip a coffee on Ko-fi? Options are in the AgentsSessionHopper menu: right-click its icon."
        ).post()
        Task {  // unanswered 5 min, or 2 min without input (walked off): fade away as "Ask me in 2 weeks"
            for _ in 0..<20 {
                try? await Task.sleep(for: .seconds(15))
                guard panel === p else { return }
                if SupportPrompt.idleSeconds() > 120 { break }
            }
            respond(.snooze)
            close()
        }
    }

    /// One answer per card (button or menu). Records it; the caller animates and closes.
    static func respond(_ answer: SupportPromptState.Answer) {
        onAnswer?(answer)
        onAnswer = nil
    }

    static func close() {
        guard let p = panel else { return }
        panel = nil
        onAnswer = nil
        let closed = onClosed
        onClosed = nil
        NSAnimationContext.runAnimationGroup({ ctx in
            ctx.duration = 0.15
            p.animator().alphaValue = 0
        }, completionHandler: {
            MainActor.assumeIsolated {  // AppKit calls it on the main thread; the SDK just doesn't say so
                // close + drop the view: a hidden panel keeps rendering its loops
                p.contentView = nil
                p.close()
                closed?()
            }
        })
    }

    /// Snooze: slide the window so the (SwiftUI-shrinking) card ends on the menu-bar icon.
    static func flyToStatusItem(duration: TimeInterval) {
        guard let p = panel, let target = statusItemWindow()?.frame else { return }
        let card = NSRect(x: p.frame.minX + insets.leading, y: p.frame.minY + insets.bottom,
                          width: p.frame.width - insets.leading - insets.trailing,
                          height: p.frame.height - insets.top - insets.bottom)
        NSAnimationContext.runAnimationGroup { ctx in
            ctx.duration = duration
            ctx.timingFunction = CAMediaTimingFunction(controlPoints: 0.55, 0, 0.8, 0.2)
            p.animator().setFrameOrigin(NSPoint(x: p.frame.minX + target.midX - card.midX,
                                                y: p.frame.minY + target.midY - card.midY))
        }
    }

    /// One accent-coloured flash behind the menu-bar icon, as the snoozed card lands in it.
    static func pulseStatusItem() {
        guard let view = statusItemWindow()?.contentView else { return }
        view.wantsLayer = true
        view.layer?.cornerRadius = 5
        let pulse = CAKeyframeAnimation(keyPath: "backgroundColor")
        let red = NSColor(red: 1.00, green: 0.37, blue: 0.36, alpha: 0.9).cgColor  // Ko-fi red #FF5E5B
        pulse.values = [NSColor.clear.cgColor, red, NSColor.clear.cgColor]
        pulse.keyTimes = [0, 0.3, 1]
        pulse.duration = 0.9
        view.layer?.add(pulse, forKey: "supportPulse")
    }

    /// Keeps the menu-bar window hanging from the menu bar. MenuBarExtra re-places its window from the status
    /// item's window frame on every content resize (probe, 2026-12-12), so a pin that re-read that frame only ever
    /// agreed with SwiftUI, or gave up. On macOS 27 that frame is a stand-in MenuBarAgent keeps up to date, and the
    /// label changes width in the same update that removes a card (suspected wrong read; the log line below shows it).
    /// So the top is taken when the window opens, and every later resize or move goes back to it.
    private static var popoverTop: CGFloat?   // nil = not open
    static func pinPopover(_ w: NSWindow, _ why: String) {
        // A hidden window forgets its top: the next open takes a new one, and a pin before that (visible but not key yet,
        // e.g. on another display) skips instead of snapping to the previous open's top.
        guard w.isVisible else { popoverTop = nil; return popoverLog.notice("hidden \(why, privacy: .public): \(frames(w), privacy: .public)") }
        if why == "open" { popoverTop = w.frame.maxY }
        let before = w.frame
        guard let top = popoverTop else { return popoverLog.notice("skip \(why, privacy: .public): not opened yet, \(frames(w), privacy: .public)") }
        if abs(w.frame.maxY - top) >= 1 { w.setFrameTopLeftPoint(NSPoint(x: w.frame.minX, y: top)) }
        // notice, not debug: debug is never stored, so earlier misses left no trace. Only while the window is open.
        popoverLog.notice("\(why, privacy: .public): \(NSStringFromRect(before), privacy: .public) -> \(frames(w), privacy: .public) top \(top)")
    }

    /// MenuBarExtra (macOS 27) grows its window with the content but never shrinks it: after a card left, the
    /// content sat centred in the taller window, half the slack as a gap under the menu bar (DebugHook repro and
    /// frame logs, 2026-12-12). Shrink the window to the content, keeping its top edge.
    static func fitPopover(_ w: NSWindow, content: NSView) {
        #if DEBUG
        if DebugHook.noFit { return }
        #endif
        guard let host = w.contentView,
              let fit = fitted(window: w.frame, host: host.bounds.height, content: content.bounds.height) else { return }
        let before = w.frame
        w.setFrame(fit, display: w.isVisible)
        popoverLog.notice("fit: \(NSStringFromRect(before), privacy: .public) -> \(frames(w), privacy: .public)")
    }

    /// The window frame that fits content `content` tall in a hosting view `host` tall, same top edge; nil when it fits.
    nonisolated static func fitted(window: NSRect, host: CGFloat, content: CGFloat) -> NSRect? {
        let slack = host - content
        guard content > 0, slack >= 1 else { return nil }
        return NSRect(x: window.minX, y: window.minY + slack, width: window.width, height: window.height - slack)
    }

    /// The menu-bar window's root view (PopoverWindowReader), to log where the content sits inside the window.
    static weak var popoverContent: NSView?

    /// Window, content (root view in window coordinates), the hosting view's fitting size, status item, screen.
    static func frames(_ w: NSWindow) -> String {
        let content = popoverContent.map { NSStringFromRect($0.convert($0.bounds, to: nil)) } ?? "none"
        let fit = w.contentView.map { NSStringFromSize($0.fittingSize) } ?? "none"
        let bar = statusItemWindowSource().map { NSStringFromRect($0.frame) } ?? "none"
        let screen = (w.screen ?? NSScreen.main).map { NSStringFromRect($0.visibleFrame) } ?? "none"
        return "win \(NSStringFromRect(w.frame)) visible \(w.isVisible) content \(content) fit \(fit) bar \(bar) screen \(screen)"
    }

    static func logFrames(_ why: String) {
        popoverLog.notice("\(why, privacy: .public): \(SupportPrompt.shared.popover.map(frames) ?? "no window", privacy: .public)")
    }
    private static let popoverLog = Logger(subsystem: "com.padina.agents-session-hopper", category: "popover")

    /// Resize and move: SwiftUI can set the panel's origin again after a shrink (a card dismissed), which posts
    /// only didMove, so the top dropped below the bar even though the resize was pinned. Pin again on the next
    /// run loop too, after SwiftUI's own frame update. Called once at launch (AppDelegate); tests call it too.
    static func watchPopover() {
        // Hiding (orderOut) posts no move or resize: forget the top when the window loses key, is occluded or closes and is gone.
        for name in [NSWindow.didResignKeyNotification, NSWindow.didChangeOcclusionStateNotification, NSWindow.willCloseNotification] {
            NotificationCenter.default.addObserver(forName: name, object: nil, queue: .main) { note in
                let w = note.object as? NSWindow
                MainActor.assumeIsolated {
                    guard let w, w === SupportPrompt.shared.popover else { return }
                    DispatchQueue.main.async { MainActor.assumeIsolated { if !w.isVisible || !w.occlusionState.contains(.visible) { popoverTop = nil } } }
                }
            }
        }
        for (name, why) in [(NSWindow.didResizeNotification, "resize"), (NSWindow.didMoveNotification, "move")] {
            NotificationCenter.default.addObserver(forName: name, object: nil, queue: .main) { note in
                let w = note.object as? NSWindow
                MainActor.assumeIsolated {
                    guard let w, w === SupportPrompt.shared.popover else { return }
                    SupportPanel.pinPopover(w, why)
                    DispatchQueue.main.async { MainActor.assumeIsolated { SupportPanel.pinPopover(w, why + " later") } }
                }
            }
        }
    }

    /// The status-item window the pin logs; tests swap in a stand-in (no status item shows outside /Applications).
    static var statusItemWindowSource: () -> NSWindow? = { statusItemWindow() }

    // shortcut: MenuBarExtra exposes no status-item frame, so find its private NSStatusBarWindow by
    // class name (as StatusMenu does); nil → snooze just fades. Upgrade if Apple ships a public frame API.
    private static func statusItemWindow() -> NSWindow? {
        NSApp.windows.first { $0.className.contains("NSStatusBarWindow") && $0.isVisible }
    }
}

/// The receipt: prints out of a slot, itemises what AgentsSessionHopper did, ends in "TIP? ☕ optional".
struct SupportPromptView: View {
    let hops: Int
    let profiles: Int
    let since: Date  // first launch of this version: hops are counted from then
    var warmups = 0  // warm-up sends that started a 5-hour window
    var settled = false  // start fully printed, no entry animation (screenshot renders)

    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @Environment(\.colorSchemeContrast) private var contrast
    @State private var shown = false
    @State private var printed: CGFloat = 0  // 0 = paper inside the slot, 1 = fully out
    @State private var paperHeight: CGFloat = 0
    @State private var buttonsShown = false
    @State private var sheen: CGFloat = -1  // sheen band position across the Support button, -1…1
    @State private var answered = false
    @State private var bursting = false
    @State private var thanked = false
    @State private var leaving = false  // never / final fade: scale 0.94 + fade
    @State private var flying = false  // snooze: shrink toward the menu-bar icon

    private static let width: CGFloat = 340
    private static let radius: CGFloat = 18
    private var title: String { "\(hops.formatted()) hops since \(SupportPrompt.sinceText(since)). Conversations kept going. 🎯" }

    var body: some View {
        card
            .scaleEffect(flying ? 0.06 : leaving ? 0.94 : 1)
            .opacity(flying || leaving || !(shown || settled) ? 0 : 1)
            .padding(SupportPanel.insets)
            .task { await sheenLoop() }
    }

    private var card: some View {
        let shape = RoundedRectangle(cornerRadius: Self.radius, style: .continuous)
        return ZStack {
            receipt.opacity(thanked ? 0 : 1)
            if thanked { thanks }  // same card size: content crossfades, nothing jumps
        }
        .padding(14)
        .frame(width: Self.width)
        .background {
            ZStack {
                if contrast == .increased {
                    shape.fill(Color(nsColor: .windowBackgroundColor))
                } else {
                    shape.fill(.regularMaterial)
                    shape.fill(Theme.ink)
                }
            }
            .shadow(color: .black.opacity(0.3), radius: 16, y: 8)
        }
        .overlay(shape.strokeBorder(contrast == .increased ? AnyShapeStyle(.primary) : AnyShapeStyle(Color.primary.opacity(0.12)),
                                    lineWidth: contrast == .increased ? 2 : 1))
        .overlay { if bursting { CoffeeBurst() } }
    }

    private var receipt: some View {
        VStack(spacing: 0) {
            Capsule()  // the printer slot
                .fill(LinearGradient(colors: [.black.opacity(0.8), .black.opacity(0.35)], startPoint: .top, endPoint: .bottom))
                .frame(height: 9)
                .zIndex(1)  // the paper slides out from under the slot
                .accessibilityHidden(true)
            paper  // measured first, then printed: the card stays invisible until then (no full-paper flash)
                .background(GeometryReader { g in Color.clear.onAppear { paperHeight = g.size.height; enter() } })
                .offset(y: -(1 - (settled ? 1 : printed)) * (paperHeight + 9))  // + the torn edge
                .padding(.bottom, 9)  // room for the torn edge
                .clipped()
                .padding(.horizontal, 8)
                .padding(.top, -3)
            buttons.opacity(buttonsShown || settled ? 1 : 0)
        }
    }

    private var paper: some View {
        let ink = Color(red: 0.16, green: 0.15, blue: 0.13)
        let faded = Color(red: 0.36, green: 0.33, blue: 0.29)
        return VStack(spacing: 3) {
            Image(nsImage: AboutView.icon)
                .resizable().frame(width: 22, height: 22)
                .accessibilityHidden(true)
            Text("AGENTSSESSIONHOPPER ★ RECEIPT").font(.system(size: 11.5, weight: .bold, design: .monospaced)).tracking(1.4)
            Text(Date().formatted(date: .abbreviated, time: .omitted))
                .font(.system(size: 10, design: .monospaced)).foregroundStyle(faded)
                .padding(.bottom, 6)
            if hops > 0 { row("Hops since \(SupportPrompt.sinceText(since))", hops.formatted()) }
            if warmups > 0 { row("5-hour windows started early since \(SupportPrompt.sinceText(since))", warmups.formatted()) }
            if profiles > 0 { row("Profiles in rotation", profiles.formatted()) }
            row("App price", "$0.00")
            Divider().overlay(faded.opacity(0.5)).padding(.vertical, 3)
            HStack { Text("TIP?"); Spacer(); Text("☕ optional") }
                .font(.system(size: 11.5, weight: .bold, design: .monospaced))
            VStack(spacing: 3) {
                Text(title).font(.system(size: 13.5, weight: .semibold))
                Text("AgentsSessionHopper is free, open source and made by one person. Tip the human behind\u{00A0}the\u{00A0}hop?")  // no lone "hop?" line
                    .font(.system(size: 11.5)).foregroundStyle(faded)
            }
            .multilineTextAlignment(.center)
            .fixedSize(horizontal: false, vertical: true)
            .padding(.top, 8)
            Barcode().fill(ink).frame(height: 22).padding(.horizontal, 20).padding(.top, 8)
                .accessibilityHidden(true)
        }
        .foregroundStyle(ink)
        .padding(EdgeInsets(top: 12, leading: 13, bottom: 12, trailing: 13))
        .background(TornPaper().fill(Color(red: 0.98, green: 0.97, blue: 0.93)).padding(.bottom, -8)
            .shadow(color: .black.opacity(0.15), radius: 3, y: 2))
        .accessibilityElement(children: .combine)
    }

    private func row(_ label: String, _ value: String) -> some View {
        HStack(alignment: .lastTextBaseline, spacing: 4) {
            Text(label).fixedSize()  // the leader shrinks, never the label
            Leader().stroke(Color(red: 0.71, green: 0.68, blue: 0.62), style: StrokeStyle(lineWidth: 1, dash: [1, 3]))
                .frame(height: 1)
                .accessibilityHidden(true)
            Text(value).fixedSize()
        }
        .font(.system(size: 11.5, design: .monospaced))
    }

    private var buttons: some View {
        VStack(spacing: 6) {
            Button("Tip a coffee ☕") { answer(.support) }
                .buttonStyle(SupportButtonStyle(prominent: true))
                .overlay { sheenBand }
            HStack(spacing: 6) {
                Button("Ask me in 2 weeks") { answer(.snooze) }.buttonStyle(SupportButtonStyle())
                Button("Nope, don't ask again") { answer(.never) }.buttonStyle(SupportButtonStyle())
            }
            Text("I only ask after a successful hop — at most 3× a year.")
                .font(.system(size: 10.5)).foregroundStyle(.secondary)
                .padding(.top, 3)
        }
        .padding(.top, 4)
        .disabled(answered)
    }

    private var sheenBand: some View {
        GeometryReader { g in
            LinearGradient(colors: [.clear, .white.opacity(0.45), .clear], startPoint: .leading, endPoint: .trailing)
                .frame(width: g.size.width * 0.35)
                .offset(x: sheen * g.size.width * 0.9 + g.size.width * 0.325)
        }
        .clipShape(RoundedRectangle(cornerRadius: 9, style: .continuous))
        .allowsHitTesting(false)
        .accessibilityHidden(true)
    }

    private var thanks: some View {
        VStack(spacing: 6) {
            Text("♥").font(.system(size: 40)).foregroundStyle(Theme.kofi)
            Text("Thank you!").font(.system(size: 16, weight: .semibold))
            Text("Opening Ko-fi…").font(.system(size: 12.5)).foregroundStyle(.secondary)
        }
        .transition(.opacity)
        .accessibilityElement(children: .combine)
    }

    // MARK: motion

    private func enter() {
        guard !settled else { return }
        if reduceMotion {
            printed = 1
            buttonsShown = true
            withAnimation(.easeOut(duration: 0.15)) { shown = true }
            return
        }
        withAnimation(.easeOut(duration: 0.15)) { shown = true }
        Task {
            // Stepped jerks, ~1 s total: (target, move seconds) with a short hold after each.
            for (target, seconds) in [(0.17, 0.15), (0.43, 0.19), (0.71, 0.20), (1.0, 0.30)] as [(CGFloat, Double)] {
                withAnimation(.easeOut(duration: seconds)) { printed = target }
                try? await Task.sleep(for: .seconds(seconds + 0.06))
            }
            withAnimation(.easeOut(duration: 0.3)) { buttonsShown = true }
        }
    }

    private func sheenLoop() async {
        guard !settled, !reduceMotion else { return }
        for _ in 0..<2 {  // two passes catch the eye once; an endless shine reads as nagging
            try? await Task.sleep(for: .seconds(4))
            guard !Task.isCancelled, !answered else { return }
            sheen = -1
            withAnimation(.easeInOut(duration: 1.2)) { sheen = 1 }
        }
    }

    private func answer(_ a: SupportPromptState.Answer) {
        guard !answered else { return }
        answered = true
        SupportPanel.respond(a)
        Task {
            switch a {
            case .support:
                bursting = !reduceMotion
                try? await Task.sleep(for: .seconds(reduceMotion ? 0 : 0.35))
                withAnimation(.easeInOut(duration: 0.3)) { thanked = true }
                try? await Task.sleep(for: .seconds(2))
                withAnimation(.easeOut(duration: 0.25)) { leaving = true }
                try? await Task.sleep(for: .seconds(0.25))
            case .snooze where !reduceMotion:
                withAnimation(.timingCurve(0.55, 0, 0.8, 0.2, duration: 0.55)) { flying = true }
                SupportPanel.flyToStatusItem(duration: 0.55)
                try? await Task.sleep(for: .seconds(0.5))
                SupportPanel.pulseStatusItem()
            case .snooze, .never:
                withAnimation(.easeOut(duration: reduceMotion ? 0.15 : 0.25)) { leaving = true }
                try? await Task.sleep(for: .seconds(0.25))
            }
            SupportPanel.close()
        }
    }
}

/// Fill-the-card buttons. Custom on purpose: the app is never active while the card shows, so
/// system bordered buttons would render in their gray inactive look.
private struct SupportButtonStyle: ButtonStyle {
    var prominent = false

    func makeBody(configuration: Configuration) -> some View {
        StyledButton(cfg: configuration, prominent: prominent)
    }

    private struct StyledButton: View {
        let cfg: Configuration
        let prominent: Bool
        @State private var hover = false
        @Environment(\.isEnabled) private var enabled

        var body: some View {
            let shape = RoundedRectangle(cornerRadius: prominent ? 9 : 7, style: .continuous)
            cfg.label
                .font(.system(size: prominent ? 13 : 12, weight: prominent ? .semibold : .regular))
                .frame(maxWidth: .infinity)
                .frame(height: prominent ? 34 : 28)
                .foregroundStyle(prominent ? AnyShapeStyle(Theme.onSignal) : AnyShapeStyle(.primary))
                .background(shape.fill(prominent ? AnyShapeStyle(Theme.kofi)
                                                 : AnyShapeStyle(Color.primary.opacity(hover ? 0.14 : 0.08))))
                .contentShape(shape)
                .opacity(prominent && hover ? 0.92 : enabled ? 1 : 0.6)
                .scaleEffect(cfg.isPressed ? 0.97 : 1)
                .animation(.easeOut(duration: 0.12), value: hover)
                .onHover { hover = $0 }
        }
    }
}

/// Coffee cups and beans flying out of the card's centre, once.
private struct CoffeeBurst: View {
    @State private var fired = false

    var body: some View {
        ZStack {
            ForEach(0..<24, id: \.self) { i in
                let angle = Double(i) * 2.39996  // golden angle: an even, deterministic spread
                let distance = 90 + Double((i * 37) % 80)
                Group {
                    if i % 3 == 0 {
                        Text("☕").font(.system(size: 18))
                    } else {
                        Capsule().fill(Color(red: 0.42, green: 0.24, blue: 0.12)).frame(width: 7, height: 10)
                    }
                }
                .rotationEffect(.degrees(fired ? Double((i * 53) % 360) - 180 : 0))
                .scaleEffect(fired ? 1 : 0.5)
                .offset(x: fired ? cos(angle) * distance : 0, y: fired ? sin(angle) * distance - 20 : 0)
                .opacity(fired ? 0 : 1)
            }
        }
        .allowsHitTesting(false)
        .accessibilityHidden(true)
        .onAppear { withAnimation(.easeOut(duration: 1.2)) { fired = true } }
    }
}

/// Receipt paper with a zig-zag torn bottom edge (8pt teeth).
private struct TornPaper: Shape {
    func path(in r: CGRect) -> Path {
        var p = Path()
        let tooth: CGFloat = 12, depth: CGFloat = 8
        p.move(to: CGPoint(x: r.minX, y: r.minY))
        p.addLine(to: CGPoint(x: r.maxX, y: r.minY))
        p.addLine(to: CGPoint(x: r.maxX, y: r.maxY - depth))
        var x = r.maxX
        while x > r.minX {
            p.addLine(to: CGPoint(x: max(r.minX, x - tooth / 2), y: r.maxY))
            x -= tooth
            p.addLine(to: CGPoint(x: max(r.minX, x), y: r.maxY - depth))
        }
        p.closeSubpath()
        return p
    }
}

/// Dotted leader between a receipt label and its value.
private struct Leader: Shape {
    func path(in r: CGRect) -> Path {
        Path { $0.move(to: CGPoint(x: r.minX, y: r.midY)); $0.addLine(to: CGPoint(x: r.maxX, y: r.midY)) }
    }
}

/// Decorative barcode: fixed bar widths, so it looks the same every time.
private struct Barcode: Shape {
    func path(in r: CGRect) -> Path {
        var p = Path()
        let pattern: [CGFloat] = [2, 1, 1, 3, 2, 1, 3, 1, 1, 2, 1, 1, 2, 3, 1, 2]
        var x = r.minX, i = 0
        while x < r.maxX {
            let bar = pattern[i % pattern.count]
            if i % 2 == 0 { p.addRect(CGRect(x: x, y: r.minY, width: min(bar, r.maxX - x), height: r.height)) }
            x += bar + 1
            i += 1
        }
        return p
    }
}
