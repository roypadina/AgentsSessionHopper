import AppKit
import PadinaDesignSystem
import SwiftUI
import XCTest
@testable import AgentsSessionHopper
@testable import SessionHopperCore

/// Draws as the front window (tinted switches), though it is never shown.
private final class KeyLookWindow: NSWindow {
    override var isKeyWindow: Bool { true }
    override var isMainWindow: Bool { true }
    @objc func _hasActiveAppearance() -> Bool { true }
    @objc func _hasKeyAppearance() -> Bool { true }
    @objc func _hasMainAppearance() -> Bool { true }
    @objc func _hasActiveAppearanceIgnoringKeyFocus() -> Bool { true }
    @objc func hasKeyAppearance() -> Bool { true }
    @objc func hasMainAppearance() -> Bool { true }
    override var backingScaleFactor: CGFloat { 2 }
}

/// Renders the app's views offscreen (a window that is never shown) into PNGs, from sample data in a
/// temp state dir. Dev-only, skipped unless RENDER_SCREENSHOTS=<output dir>:
///   RENDER_SCREENSHOTS=$PWD/docs/screenshots swift test --filter ScreenshotRenderTests
///   Scripts/strip_png_metadata.py docs/screenshots/*.png
@MainActor
final class ScreenshotRenderTests: XCTestCase {
    /// `titleBar`: a Settings window as it looks, its buttons over the sidebar.
    private func render<V: View>(_ view: V, name: String, dir: String, cropTop: Int = 0, titleBar: Bool = false,
                                 dark: Bool? = nil, fitScroll: Bool = false) throws {
        let host = NSHostingView(rootView: view.environment(\.controlActiveState, .key))
        let size = host.fittingSize
        host.frame = NSRect(origin: .zero, size: size)
        let win = KeyLookWindow(contentRect: host.frame, styleMask: titleBar ? [.titled, .closable, .miniaturizable, .fullSizeContentView] : [.titled],
                                backing: .buffered, defer: false)
        if titleBar {
            (win.titlebarAppearsTransparent, win.titleVisibility) = (true, .hidden)
            host.sizingOptions = []
            win.standardWindowButton(.miniaturizeButton)?.isEnabled = false
            win.standardWindowButton(.zoomButton)?.isEnabled = false
        }
        // RENDER_DARK=1: the same renders in dark mode (a contrast check, not README images).
        let isDark = dark ?? (ProcessInfo.processInfo.environment["RENDER_DARK"] != nil)
        win.appearance = NSAppearance(named: isDark ? .darkAqua : .aqua)
        win.contentView = host
        if titleBar { win.setContentSize(size) }
        host.layoutSubtreeIfNeeded()
        RunLoop.main.run(until: Date().addingTimeInterval(0.8))
        if fitScroll {
            func findScroll(_ view: NSView) -> NSScrollView? {
                (view as? NSScrollView) ?? view.subviews.lazy.compactMap(findScroll).first
            }
            let scroll = try XCTUnwrap(findScroll(host), name)
            XCTAssertLessThanOrEqual(try XCTUnwrap(scroll.documentView).frame.height,
                                     scroll.documentVisibleRect.height + 1, name)
            XCTAssertFalse(win.isVisible)
        }
        let shot: NSView = titleBar ? host.superview ?? host : host
        let scale = 2
        let rep = try XCTUnwrap(NSBitmapImageRep(
            bitmapDataPlanes: nil, pixelsWide: Int(size.width) * scale, pixelsHigh: Int(size.height) * scale,
            bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false,
            colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0))
        rep.size = size
        shot.cacheDisplay(in: shot.bounds, to: rep)
        let cg = try XCTUnwrap(rep.cgImage)
        let crop = try XCTUnwrap(cg.cropping(to: CGRect(x: 0, y: cropTop * scale, width: cg.width, height: cg.height - cropTop * scale)))
        let png = try XCTUnwrap(NSBitmapImageRep(cgImage: crop).representation(using: .png, properties: [:]))
        try png.write(to: URL(fileURLWithPath: dir).appendingPathComponent(name))
    }

    func test_renderProfileFileSheets() throws {
        let (model, root) = try sampleModel()
        defer { try? FileManager.default.removeItem(at: root) }
        let output = ProcessInfo.processInfo.environment["RENDER_PROFILE_FILES"]
            .map { URL(fileURLWithPath: $0) } ?? root.appendingPathComponent("profile-file-renders")
        try FileManager.default.createDirectory(at: output, withIntermediateDirectories: true)
        let exported = try ProfileFile.export(env: model.env)
        let home = model.env.home
        var incoming = HopperConfig()
        incoming.profiles = [try XCTUnwrap(model.config.profile(named: "personal")),
                             Profile(name: "archive", dir: home.appendingPathComponent(".claude-work").path, exportConfigDir: true),
                             Profile(name: "team", dir: home.appendingPathComponent(".claude-team").path, exportConfigDir: true)]
        incoming.profiles[2].extraUsage = true
        let file = try ProfileFile.read(ProfileFile.export(config: incoming, home: home).data)
        let snapshot = try ProfileImport.snapshot(model.env.paths)
        let facts = ProfileImport.facts(for: file, in: snapshot, env: model.env, storedKey: { _, _ in .absent })
        let input = ImportProfileSheet.Input(file: file, source: snapshot, facts: facts)
        for dark in [false, true] {
            let suffix = dark ? "dark" : "light"
            try render(ExportProfileSheet(file: exported, save: {}), name: "export-profiles-\(suffix).png",
                       dir: output.path, dark: dark, fitScroll: true)
            try render(ImportProfileSheet(model: model, input: input), name: "import-profiles-\(suffix).png",
                       dir: output.path, dark: dark, fitScroll: true)
        }
    }

    func test_profileFileApplyAndUndoReloadTheModel() async throws {
        let (model, root) = try sampleModel()
        defer { try? FileManager.default.removeItem(at: root) }
        let env = model.env
        let original = model.config
        var incoming = HopperConfig()
        incoming.profiles = [Profile(name: "team", dir: env.home.appendingPathComponent(".claude-team").path, exportConfigDir: true)]
        let file = try ProfileFile.read(ProfileFile.export(config: incoming, home: env.home).data)
        let snapshot = try ProfileImport.snapshot(env.paths)
        let facts = ProfileImport.facts(for: file, in: snapshot, env: env, storedKey: { _, _ in .absent })
        let plan = ProfileImport.plan(file, in: snapshot, facts: facts, env: env)
        async let first = try? model.applyProfileFile(plan)
        async let second = try? model.applyProfileFile(plan)
        let results = await [first, second].compactMap { $0 }
        XCTAssertEqual(results.count, 1)
        XCTAssertEqual(results.first?.logins.map(\.state), [.notChecked])
        XCTAssertEqual(model.config.profiles.map(\.name), original.profiles.map(\.name) + ["team"])
        let warning = try await model.undoProfileFile(XCTUnwrap(ProfileImport.planUndo(env: env)))
        XCTAssertNil(warning)
        XCTAssertEqual(model.config, original)
    }

    /// Sample state: three profiles, two live sessions (one with a suggestion), a few hand-offs.
    func sampleModel() throws -> (AppModel, URL) {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("hopper-shots-\(UUID().uuidString.prefix(6))")
        let home = root.appendingPathComponent("home")
        let env = HopperEnvironment(home: home, stateDir: root, selfPath: "/Applications/AgentsSessionHopper.app/Contents/Helpers/sessionhopper")
        let p = env.paths
        // Fake logins (never real emails): Claude Code keeps the account in <config dir>/.claude.json.
        for (dir, email) in [(".claude", "me@example.com"), (".claude-work", "me@work.example.com"), (".claude-spare", nil as String?)] {
            let d = home.appendingPathComponent(dir)
            try FileManager.default.createDirectory(at: d, withIntermediateDirectories: true)
            if let email { try Data(#"{"oauthAccount":{"emailAddress":"\#(email)"}}"#.utf8).write(to: d.appendingPathComponent(".claude.json")) }
        }
        var c = HopperConfig()
        c.profiles = [Profile(name: "personal", dir: home.appendingPathComponent(".claude").path, exportConfigDir: false, label: "Personal"),
                      Profile(name: "work", dir: home.appendingPathComponent(".claude-work").path, exportConfigDir: true),
                      { var w = Profile(name: "spare", dir: home.appendingPathComponent(".claude-spare").path, exportConfigDir: true, priority: 2); w.extraUsage = true; return w }(),
                      Profile(name: "openrouter", dir: home.appendingPathComponent(".claude").path, exportConfigDir: false, kind: Gateway.openRouter)]
        // Warm-up on by default with a fallback time; spare turned off on its own.
        c.warmup.enabled = true
        c.warmup.time = "07:00"
        c.profiles[2].warmup = { var w = WarmupSettings(); w.enabled = false; return w }()
        try c.save(p)
        let now = Date().timeIntervalSince1970
        try LimitStore.write(ProfileLimits(fiveHour: LimitWindow(usedPercentage: 42, resetsAt: now + 7200),
                                           sevenDay: LimitWindow(usedPercentage: 61, resetsAt: now + 300_000), sampledAt: now - 180), profile: "personal", p)
        try LimitStore.write(ProfileLimits(fiveHour: LimitWindow(usedPercentage: 88, resetsAt: now + 5400),
                                           sevenDay: LimitWindow(usedPercentage: 30, resetsAt: now + 400_000), sampledAt: now - 60), profile: "work", p)
        let me = getpid()
        let code = home.appendingPathComponent("Code").path  // under the sample home, so the Folder column shows ~/Code/…
        for (id, prof, cwd, busy) in [("1a2b3c4d-0000-0000-0000-000000000001", "work", "\(code)/app", true),
                                      ("5e6f7a8b-0000-0000-0000-000000000002", "personal", "\(code)/site", false),
                                      ("3c4d5e6f-0000-0000-0000-000000000003", "work", "\(code)/api", false)] {
            try FileIO.encode(SessionRecord(session: id, resume: id, pid: me, child: me, profile: prof, cwd: cwd, started: id), to: p.session(id).record)
            if busy { FileIO.touch(p.session(id).busy) }
        }
        // Two sessions on work ask the same thing: one card.
        for id in ["1a2b3c4d-0000-0000-0000-000000000001", "3c4d5e6f-0000-0000-0000-000000000003"] {
            try FileIO.encode(Suggestion(from: "work", to: "personal", percent: 88, reason: "threshold"), to: p.session(id).suggest)
        }
        let today = ISO8601DateFormatter().string(from: Date().addingTimeInterval(-3600))
        EventLog.append(HopperEvent(type: "limit", session: "9", cwd: "\(code)/api", from: "spare", trigger: "limit", source: "hook", ts: today), p)
        EventLog.append(HopperEvent(type: "switch", session: "9", cwd: "\(code)/api", from: "spare", to: "personal", trigger: "confirm", source: "menu", ts: today), p)
        EventLog.append(HopperEvent(type: "suggest", session: "1", cwd: "\(code)/app", from: "work", to: "personal", trigger: "threshold", source: "engine", ts: today), p)
        EventLog.append(HopperEvent(type: "park", session: "7", cwd: "\(code)/docs", from: "work", trigger: "park", source: "engine", ts: today), p)
        return (AppModel(env: env, autoRefresh: false), root)
    }

    private static func page(_ model: AppModel, _ tab: SettingsView.Tab, height: CGFloat) -> some View {
        let nav = SettingsNav()
        nav.tab = tab
        return SettingsView(model: model, nav: nav).frame(width: SettingsView.width, height: height)
    }

    func test_renderScreenshots() throws {
        guard let dir = ProcessInfo.processInfo.environment["RENDER_SCREENSHOTS"] else {
            throw XCTSkip("set RENDER_SCREENSHOTS=<dir> to render")
        }
        let (model, root) = try sampleModel()
        defer { try? FileManager.default.removeItem(at: root) }
        PDApp.icon = NSImage(contentsOf: URL(fileURLWithPath: #filePath)
            .deletingLastPathComponent().appendingPathComponent("../../Assets/icons/AppIcon-1024.png").standardizedFileURL)
        NSApplication.shared.applicationIconImage = PDApp.icon
        let endpoint = UsageData.endpoint
        UsageData.endpoint = { "http://127.0.0.1:8787" }
        defer { UsageData.endpoint = endpoint }
        try render(WelcomeView(onSetUp: {}, onDone: {}).background(Color(nsColor: .windowBackgroundColor)), name: "welcome.png", dir: dir)
        try render(PopoverView(model: model).background(Color(nsColor: .windowBackgroundColor)), name: "popover.png", dir: dir)
        // Only the images the README shows: an unshown render is an orphan file.
        for (tab, name) in [(SettingsView.Tab.handOff, "settings-handoff.png"), (.extraUsage, "settings-extra-usage.png"), (.alerts, "settings-alerts.png"), (.about, "settings-about.png")] {
            try render(Self.page(model, tab, height: 660), name: name, dir: dir, titleBar: true)
        }
        // The default move pop-up on an opaque backdrop (transparent corners lose their edge in GitHub dark mode).
        let handoff = PanelState(item: Popups.sample(.usageWarning), style: .handoff)
        try render(AlertContent(state: handoff, onAction: { _ in }).padding(24).background(Color(white: 0.88)), name: "popup-handoff.png", dir: dir)
        // Several pop-ups at once: the group block, one row clicked open (the Guide's picture, full size).
        let group = PopupRenderTests.block(rows: 3, clickFirst: true)
        try render(group.view.frame(height: group.height).padding(24).background(Color(white: 0.88)), name: "popup-group.png", dir: dir)
        // Warm-up is taller than the window: render the page whole.
        try render(Self.page(model, .warmup, height: 1010), name: "settings-warmup.png", dir: dir, titleBar: true)
        try render(RenameProfileSheet(model: model, profile: model.config.profiles[1]).background(Color(nsColor: .windowBackgroundColor)), name: "settings-rename.png", dir: dir)
        try render(AddProfileSheet(model: model, isPresented: .constant(true), kind: .openRouter).background(Color(nsColor: .windowBackgroundColor)), name: "add-openrouter.png", dir: dir)
        try render(AddProfileSheet(model: model, isPresented: .constant(true)).background(Color(nsColor: .windowBackgroundColor)), name: "add-claude.png", dir: dir)
    }

    /// Every Guide and What's New page, light and dark, as the guide window shows it (560 × 520), into RENDER_GUIDE
    /// (default: $TMPDIR/guide-renders/AgentsSessionHopper).
    func test_renderGuide() throws {
        let dir = URL(fileURLWithPath: ProcessInfo.processInfo.environment["RENDER_GUIDE"] ?? NSTemporaryDirectory() + "guide-renders/AgentsSessionHopper")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        let size = NSSize(width: 560, height: 520)
        for dark in [false, true] {
            let suffix = dark ? "-dark" : ""
            for (i, page) in GuideApp.tour.enumerated() {
                let model = GuideModel(pages: GuideApp.tour)
                model.page = i
                try renderPage(GuideView(model: model, close: {}), size: size, dark: dark, to: dir.appendingPathComponent("tour-\(page.id)\(suffix).png"))
            }
            let labels = GuideApp.news.map { GuidePageLabel(badge: GuideSchedule.badge($0, seen: "0").text) }
            for (i, page) in GuideApp.news.enumerated() {
                let model = GuideModel(pages: GuideApp.news, labels: labels, isNews: true)
                model.page = i
                try renderPage(GuideView(model: model, close: {}), size: size, dark: dark, to: dir.appendingPathComponent("news-\(page.id)\(suffix).png"))
            }
        }
    }

    /// The guide's drawn card says what the real one says.
    func test_guidePromptMatchesCard() {
        var c = HopperConfig()
        c.profiles = [Profile(name: "work", dir: "/w", exportConfigDir: true, label: "Work"),
                      Profile(name: "personal", dir: "/p", exportConfigDir: true, label: "Personal")]
        XCTAssertEqual(SuggestionCard.headline(Suggestion(from: "work", to: "personal", percent: 88, reason: "threshold"), count: 1, config: c),
                       GuidePicture.prompt)
    }

    private func renderPage(_ view: some View, size: NSSize, dark: Bool, to url: URL) throws {
        let host = NSHostingView(rootView: view.frame(width: size.width, height: size.height)
            .background(Color(nsColor: .windowBackgroundColor))  // cacheDisplay skips the window background
            .environment(\.controlActiveState, .key))
        host.frame = NSRect(origin: .zero, size: size)
        let win = NSWindow(contentRect: host.frame, styleMask: [.borderless], backing: .buffered, defer: false)
        win.appearance = NSAppearance(named: dark ? .darkAqua : .aqua)
        win.contentView = host
        host.layoutSubtreeIfNeeded()
        RunLoop.main.run(until: Date().addingTimeInterval(0.6))
        let rep = try XCTUnwrap(host.bitmapImageRepForCachingDisplay(in: host.bounds))
        host.cacheDisplay(in: host.bounds, to: rep)
        try XCTUnwrap(rep.representation(using: .png, properties: [:])).write(to: url)
    }

    /// Always runs: the views build and lay out with sample data.
    func test_viewsLayOut() throws {
        let (model, root) = try sampleModel()
        defer { try? FileManager.default.removeItem(at: root) }
        XCTAssertEqual(model.snapshot.needsAttention.count, 2)
        XCTAssertEqual(model.snapshot.attentionGroups.count, 1)
        XCTAssertEqual(model.snapshot.worstLivePercent, 88)
        XCTAssertEqual(model.severity("work"), .near)
        XCTAssertEqual(model.severity("spare"), .unknown)
        let size = NSHostingView(rootView: PopoverView(model: model)).fittingSize
        XCTAssertEqual(size.width, PopoverView.width)
        XCTAssertGreaterThan(size.height, 200)
        model.moveProfile("spare", by: -1)
        XCTAssertEqual(model.config.profiles.map(\.name), ["personal", "spare", "work", "openrouter"])
        model.moveProfiles(from: [3], to: 0)  // drag openrouter to the top
        XCTAssertEqual(model.config.profiles.map(\.name), ["openrouter", "personal", "spare", "work"])
        XCTAssertEqual(HopperConfig.load(model.env.paths).profiles.map(\.name), ["openrouter", "personal", "spare", "work"])
        model.moveProfiles(from: [0], to: 4)
        XCTAssertEqual(model.config.profiles.map(\.name), ["personal", "spare", "work", "openrouter"])
        XCTAssertEqual(model.snapshot.emails["work"], "me@work.example.com")
        model.confirmMove(model.snapshot.attentionGroups[0])
        XCTAssertEqual(model.snapshot.sessions(on: "work").map { $0.pending?.to }, ["personal", "personal"], "one answer moves both")
        XCTAssertTrue(model.snapshot.needsAttention.isEmpty)
    }

    /// The rename field takes typed text and Return saves it (an inline field in a List with .onMove once didn't).
    func test_renameSheetTakesTyping() throws {
        let (model, root) = try sampleModel()
        defer { try? FileManager.default.removeItem(at: root) }
        let host = NSHostingView(rootView: RenameProfileSheet(model: model, profile: try XCTUnwrap(model.config.profile(named: "work"))))
        host.frame = NSRect(origin: .zero, size: host.fittingSize)
        let win = NSWindow(contentRect: host.frame, styleMask: [.titled], backing: .buffered, defer: false)
        win.contentView = host
        host.layoutSubtreeIfNeeded()
        RunLoop.main.run(until: Date().addingTimeInterval(0.3))
        func fields(_ v: NSView) -> [NSTextField] { v.subviews.flatMap { ($0 as? NSTextField).map { [$0] } ?? [] + fields($0) } }
        let field = try XCTUnwrap(fields(host).first { $0.isEditable })
        XCTAssertTrue(win.makeFirstResponder(field))
        let editor = try XCTUnwrap(win.firstResponder as? NSTextView)
        editor.insertText("Main account", replacementRange: NSRange(location: NSNotFound, length: 0))
        RunLoop.main.run(until: Date().addingTimeInterval(0.1))
        editor.insertNewline(nil)  // Return = onSubmit
        RunLoop.main.run(until: Date().addingTimeInterval(0.2))
        XCTAssertEqual(model.config.profile(named: "work")?.label, "Main account")
    }

    /// One window size for every page, and the window title follows the page.
    func test_settingsWindowKeepsSizeAcrossPages() throws {
        let (model, root) = try sampleModel()
        defer { try? FileManager.default.removeItem(at: root) }
        let nav = SettingsNav()
        let win = PDSettingsWindow.make(SettingsView(model: model, nav: nav))
        RunLoop.main.run(until: Date().addingTimeInterval(0.2))
        let size = win.contentLayoutRect.size
        XCTAssertEqual(size.width, SettingsView.width)
        for tab in SettingsView.Tab.allCases {
            nav.tab = tab
            RunLoop.main.run(until: Date().addingTimeInterval(0.2))
            XCTAssertEqual(win.title, tab.rawValue)
            XCTAssertEqual(win.contentLayoutRect.size, size, tab.rawValue)
        }
    }
}
