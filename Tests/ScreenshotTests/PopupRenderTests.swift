import AppKit
import SwiftUI
import XCTest
@testable import AgentsSessionHopper
@testable import SessionHopperCore

/// Review renders of every pop-up style, offscreen (no window is ever shown):
///   RENDER_STYLES=1 swift test --filter PopupRenderTests
/// → build/popup-styles/*.png + index.html (gitignored). Uses only sample data and a temp state dir.
@MainActor
final class PopupRenderTests: XCTestCase {
    static let repo = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()

    @discardableResult
    static func png<V: View>(_ view: V, size: CGSize, to url: URL, dark: Bool) throws -> NSBitmapImageRep {
        let host = NSHostingView(rootView: view.environment(\.controlActiveState, .key))
        host.frame = CGRect(origin: .zero, size: size)
        let window = NSWindow(contentRect: host.frame, styleMask: [.borderless], backing: .buffered, defer: true)
        window.appearance = NSAppearance(named: dark ? .darkAqua : .aqua)
        window.contentView = host  // never ordered front: nothing appears on screen
        host.layoutSubtreeIfNeeded()
        RunLoop.main.run(until: Date().addingTimeInterval(0.15))
        let rep = try XCTUnwrap(NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: Int(size.width * 2), pixelsHigh: Int(size.height * 2),
                                                 bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false,
                                                 colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0))
        rep.size = size
        host.cacheDisplay(in: host.bounds, to: rep)
        try XCTUnwrap(rep.representation(using: .png, properties: [:])).write(to: url)
        return rep
    }

    /// A sample group block (newest first: moved, near limit, no room, …) and its height.
    static func block(rows n: Int, always: Bool = false, clickFirst: Bool = false) -> (view: some View, height: CGFloat) {
        let model = BlockModel()
        model.rows = Array(PopupTests.rows(n).reversed())
        model.state.always = always
        if clickFirst, let first = model.rows.first(where: { !$0.urgent }) { model.state.toggle(first) }
        return (AlertBlockContent(model: model) { _, _ in }, model.height)
    }

    /// The review samples: every case, plus "worst" (8 sessions, long names, folders and detail).
    static var samples: [(name: String, item: PopupItem)] {
        let c = HopperConfig()
        let longFolders = (1...8).map { "~/Code/customer-integrations/service-\($0)-with-a-long-name" }
        return [
            ("switch", Popups.sample(.switched)),
            ("warmup", Popups.sample(.warmup)),
            ("test", Popups.item(AlertRecord(kind: "test", profile: "*", title: "AgentsSessionHopper test alert", body: "Alerts reach you here."), percent: nil)),
            ("paid", Popups.sample(.paid)),
            ("long", Popups.item(AlertRecord(kind: "test", profile: "*", title: "Quarterly planning sync with the whole customer integrations team", body: "Alerts reach you here."), percent: nil)),
            ("usage-warning", Popups.item(Popups.sampleRecord(.usageWarning), percent: 88)),
            ("ask-warning", Popups.sample(.usageWarning)),
            ("ask-critical", Popups.sample(.usageCritical)),
            ("ask-login", Popups.item(Popups.sampleGroup(percent: 61, reason: "login"), config: Popups.sampleConfig, tilde: { $0 }, usage: Popups.sampleUsage(work: 61))),
            ("ask-no-room", Popups.sample(.noRoom)),
            ("worst", Popups.item(Popups.sampleGroup(from: "Engineering team account", to: "Personal backup account", percent: 99, reason: "limit",
                                                     detail: "Claude Code stopped: the weekly limit for Opus models was reached on this account",
                                                     folders: longFolders), config: c, tilde: { $0 }, usage: { _ in (99, nil) })),
        ]
    }

    /// The group block with "Dismiss All" in the header and a ✕ on every row, light and dark (closed rows, then one row open):
    ///   RENDER_STYLES=1 swift test --filter test_renderDismissControls → build/popup-styles/dismiss-controls/*.png + index.html
    func test_renderDismissControls() throws {
        try XCTSkipUnless(ProcessInfo.processInfo.environment["RENDER_STYLES"] == "1", "dev-only")
        AboutView.iconOverride = NSImage(contentsOf: Self.repo.appendingPathComponent("Assets/icons/AppIcon-1024.png"))
        let dir = Self.repo.appendingPathComponent("build/popup-styles/dismiss-controls")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        var figures: [String] = []
        for (name, click) in [("closed", false), ("open", true)] {
            let (view, height) = Self.block(rows: 3, clickFirst: click)
            for dark in [false, true] {
                let file = "stack-\(name)-\(dark ? "dark" : "light").png"
                try Self.png(view.padding(20), size: CGSize(width: PopupBlockLayout.width + 40, height: height + 40), to: dir.appendingPathComponent(file), dark: dark)
                figures.append("<figure class=\"\(dark ? "dark" : "light")\"><img src=\"\(file)\" width=\"\(Int(PopupBlockLayout.width + 40))\"><figcaption>\(file)</figcaption></figure>")
            }
        }
        try """
            <!doctype html><meta charset="utf-8"><title>AgentsSessionHopper: dismiss controls</title>
            <style>body{font:13px -apple-system,sans-serif;margin:24px;background:#f4f4f6}.row{display:flex;flex-wrap:wrap;gap:16px}
            figure{margin:0;padding:16px;border-radius:10px}.light{background:#dfe4ec}.dark{background:#1c1f26;color:#ccc}
            figcaption{margin-top:6px;font:11px ui-monospace,monospace}</style>
            <h1>AgentsSessionHopper: notice stack</h1><p>"Dismiss All" in the header, a ✕ on every row (VoiceOver: "Dismiss &lt;title&gt;"). Sample data; offscreen render.</p>
            <div class="row">\(figures.joined())</div>
            """.write(to: dir.appendingPathComponent("index.html"), atomically: true, encoding: .utf8)
        print("wrote \(dir.path)/index.html")
    }

    func test_renderPopupStyles() throws {
        try XCTSkipUnless(ProcessInfo.processInfo.environment["RENDER_STYLES"] == "1", "dev-only")
        AboutView.iconOverride = NSImage(contentsOf: Self.repo.appendingPathComponent("Assets/icons/AppIcon-1024.png"))  // a renderer has no app icon
        let dir = Self.repo.appendingPathComponent("build/popup-styles")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        func figure(_ name: String, _ width: CGFloat, dark: Bool, caption: String? = nil) -> String {
            "<figure class=\"\(dark ? "dark" : "light")\"><img src=\"\(name).png\" width=\"\(Int(width))\"><figcaption>\(caption ?? name)</figcaption></figure>"
        }
        var sections: [String] = []

        // The default ladder: each kind's usual pop-up in its default style, as shown (not forced open).
        var ladder: [String] = []
        for kind in PopupStyleSection.order {
            let style = kind.defaultStyle
            for dark in [false, true] {
                let name = "ladder-\(kind.rawValue)-\(dark ? "dark" : "light")"
                let state = PanelState(item: Popups.sample(kind), style: style)
                try Self.png(AlertContent(state: state, onAction: { _ in }),
                             size: state.panelSize, to: dir.appendingPathComponent("\(name).png"), dark: dark)
                ladder.append(figure(name, state.panelSize.width, dark: dark, caption: "\(PopupStyleSection.label(kind)) → \(style.rawValue)"))
            }
        }
        sections.append("<h2>Default ladder (as shown, not forced open)</h2><div class=\"row\">\(ladder.joined())</div>")

        // The group block: click to expand (one row clicked open, the no-room row open as urgent), always expanded,
        // and more rows than fit (+N more).
        var blockFigures: [String] = []
        for (name, n, always, click) in [("block-click", 3, false, true), ("block-closed", 3, false, false),
                                         ("block-always", 3, true, false), ("block-more", 7, false, false)] {
            for dark in [false, true] {
                let file = "\(name)-\(dark ? "dark" : "light")"
                let view = Self.block(rows: n, always: always, clickFirst: click)
                try Self.png(view.view, size: CGSize(width: PopupBlockLayout.width, height: view.height), to: dir.appendingPathComponent("\(file).png"), dark: dark)
                blockFigures.append(figure(file, PopupBlockLayout.width, dark: dark))
            }
        }
        sections.append("<h2>Group block</h2><div class=\"row\">\(blockFigures.joined())</div>")

        // Every shape × theme × sample; compact shapes collapsed (c) and open (x) unless critical (always open).
        // A new shape or theme shows up here by itself.
        sections.append("<h2>Every style</h2>")
        for theme in PopupTheme.all {
            for shape in PopupShape.allCases {
                let style = try XCTUnwrap(AlertStyle(rawValue: shape.rawValue))
                for (sample, item) in Self.samples {
                    let state = PanelState(item: item, style: style)
                    let g = state.geometry, size = state.panelSize
                    let forms = g.collapsed != nil && !item.pinnedOpen ? ["c", "x"] : ["x"]
                    var cells: [String] = []
                    for form in forms {
                        for dark in [false, true] {
                            let name = "\(theme.id)-\(shape.rawValue)-\(sample)-\(form)-\(dark ? "dark" : "light")"
                            let rep = try Self.png(AlertContent(state: state, forceExpanded: form == "x", onAction: { _ in })
                                                       .environment(\.popupTheme, theme),
                                                   size: size, to: dir.appendingPathComponent("\(name).png"), dark: dark)
                            if form == "c", let collapsed = g.collapsed {
                                // Click-through guard: the area only the open shape covers must be fully transparent.
                                let probe = shape == .island ? CGPoint(x: g.inset + 10, y: collapsed.height + 50)
                                                             : CGPoint(x: size.width / 2, y: collapsed.height + 60)
                                let alpha = rep.colorAt(x: Int(probe.x * 2), y: Int(probe.y * 2))?.alphaComponent ?? 1
                                XCTAssertEqual(alpha, 0, "\(name): collapsed panel paints outside its shape, clicks there would not pass through")
                            }
                            cells.append(figure(name, size.width, dark: dark))
                        }
                    }
                    sections.append("<h3>\(theme.id) · \(shape.rawValue) · \(sample)</h3><div class=\"row\">\(cells.joined())</div>")
                }
            }
        }

        // Settings › Alerts › Pop-up Style.
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("hopper-popup-\(UUID().uuidString.prefix(6))")
        defer { try? FileManager.default.removeItem(at: root) }
        let model = AppModel(env: HopperEnvironment(home: root.appendingPathComponent("home"), stateDir: root, selfPath: "/nonexistent/sessionhopper"),
                             autoRefresh: false)
        var settings: [String] = []
        let settingsSize = CGSize(width: SettingsView.width, height: 420)
        for dark in [false, true] {
            let name = "settings-popup-style-\(dark ? "dark" : "light")"
            try Self.png(Form { PopupStyleSection(config: model.config, update: model.update) }.formStyle(.grouped).background(Color(nsColor: .windowBackgroundColor)),
                         size: settingsSize, to: dir.appendingPathComponent("\(name).png"), dark: dark)
            settings.append(figure(name, settingsSize.width, dark: dark))
        }
        sections.insert("<h2>Settings › Alerts › Pop-up Style</h2><div class=\"row\">\(settings.joined())</div>", at: 2)

        // The new and changed Guide and What's New pages, as the guide window shows them (560 × 520).
        var guide: [String] = []
        let labels = GuideApp.news.map { GuidePageLabel(badge: GuideSchedule.badge($0, seen: "0").text) }
        for (list, isNews, ids) in [(GuideApp.news, true, ["alert-styles", "alert-style-cases"]), (GuideApp.tour, false, ["confirm", "alert-styles"])] {
            for id in ids {
                let i = try XCTUnwrap(list.firstIndex { $0.id == id })
                for dark in [false, true] {
                    let model = GuideModel(pages: list, labels: isNews ? labels : nil, isNews: isNews)
                    model.page = i
                    let name = "\(isNews ? "news" : "tour")-\(id)-\(dark ? "dark" : "light")"
                    try Self.png(GuideView(model: model, close: {}).background(Color(nsColor: .windowBackgroundColor)),
                                 size: CGSize(width: 560, height: 520), to: dir.appendingPathComponent("\(name).png"), dark: dark)
                    guide.append(figure(name, 560, dark: dark))
                }
            }
        }
        sections.insert("<h2>Guide and What's New (stamped NEXT)</h2><div class=\"row\">\(guide.joined())</div>", at: 0)

        let html = """
            <!doctype html><meta charset="utf-8"><title>AgentsSessionHopper pop-up styles</title>
            <style>body{font:13px -apple-system,sans-serif;margin:24px;background:#f4f4f6}h2{margin:36px 0 8px}h3{margin:24px 0 8px}
            .row{display:flex;flex-wrap:wrap;gap:16px;align-items:flex-start}figure{margin:0;padding:16px;border-radius:10px}
            .light{background:#dfe4ec}.dark{background:#1c1f26;color:#ccc}figcaption{margin-top:6px;font:11px ui-monospace,monospace}</style>
            <h1>AgentsSessionHopper pop-up styles</h1>
            <p>Defaults: moved, usage warning, limit hit or login expired, and no room (incl. the move question) → Handoff; warm-up →
            Island; paid → Capsule. c = collapsed, x = open. Critical pop-ups are always open. Material renders flat offscreen.</p>
            \(sections.joined(separator: "\n"))
            """
        try html.write(to: dir.appendingPathComponent("index.html"), atomically: true, encoding: .utf8)
        print("wrote \(dir.path)/index.html")
    }
}
