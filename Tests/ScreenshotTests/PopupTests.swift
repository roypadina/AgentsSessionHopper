import AppKit
import SwiftUI
import XCTest
@testable import AgentsSessionHopper
@testable import SessionHopperCore

/// The pop-up's content and stacking, without showing any window.
@MainActor
final class PopupTests: XCTestCase {
    private let config: HopperConfig = {
        var c = HopperConfig()
        c.profiles = [Profile(name: "work", dir: "/w", exportConfigDir: true, label: "Work"),
                      Profile(name: "personal", dir: "/p", exportConfigDir: true, label: "Personal")]
        return c
    }()

    func test_questionItem() {
        let g = Popups.sampleGroup(from: "work", to: "personal")
        let item = Popups.item(g, config: config, tilde: { $0 })
        XCTAssertEqual(item.key, "ask|work")
        XCTAssertEqual(item.kind, "usage-warning")
        XCTAssertEqual(item.title, "Work is near its usage limit")
        XCTAssertEqual(item.detail, "Continue these 2 conversations on Personal?")
        XCTAssertEqual(item.actions.map(\.id), [PopupRole.move, .notNow, .hold].map(\.rawValue))
        XCTAssertEqual(item.actions[0].title, "Move to Personal at turn end")
        XCTAssertEqual(item.badge?.value, "88")
        XCTAssertEqual(item.meta, SuggestionCard.detail(g.sessions, tilde: { $0 }))
        XCTAssertNil(item.autoClose)

        let limit = Popups.item(Popups.sampleGroup(from: "work", reason: "limit", detail: "5-hour limit reached"), config: config, tilde: { $0 })
        XCTAssertEqual(limit.title, "Work hit its usage limit")
        XCTAssertEqual(limit.kind, "usage-critical")
        XCTAssertTrue(limit.detail.hasPrefix("5-hour limit reached. "))
        XCTAssertTrue(limit.pinnedOpen)

        let login = Popups.item(Popups.sampleGroup(from: "work", reason: "login"), config: config, tilde: { $0 })
        XCTAssertEqual(login.title, "Work's Claude login expired")
        XCTAssertEqual(login.word, "LOGIN EXPIRED")

        let full = Popups.item(Popups.sampleGroup(from: "work", to: nil, folders: ["~/a"]), config: config, tilde: { $0 })
        XCTAssertEqual(full.kind, "no-room")
        XCTAssertEqual(full.actions.map(\.id), [PopupRole.notNow, .hold].map(\.rawValue), "nothing to move to: Not now is the filled one")
        XCTAssertEqual(full.detail, "No other profile has room right now.")
    }

    func test_recordItem() {
        let usage = Popups.item(AlertRecord(kind: "usage-warning", profile: "work", title: "t", body: "b"), percent: 87.6)
        XCTAssertEqual(usage.actions.map(\.id), [PopupRole.ok.rawValue])
        XCTAssertEqual(usage.badge?.value, "88")
        XCTAssertNil(usage.autoClose)
        XCTAssertNil(Popups.item(AlertRecord(kind: "usage-critical", profile: "*", title: "t", body: "b"), percent: 90).badge?.value)
        XCTAssertNil(Popups.item(AlertRecord(kind: "paid", profile: "work", title: "t", body: "b"), percent: 90).badge?.value)
        for kind in ["switch", "warmup", "test"] {
            XCTAssertEqual(Popups.item(AlertRecord(kind: kind, profile: "work", title: "t", body: "b"), percent: nil).autoClose, 12, kind)
        }
        for kind in ["paid", "usage-critical", "no-room"] {
            XCTAssertNil(Popups.item(AlertRecord(kind: kind, profile: "work", title: "t", body: "b"), percent: nil).autoClose, kind)
        }
    }

    func test_shadowed() {
        let ask = [Popups.sampleGroup(from: "work")], full = [Popups.sampleGroup(from: "work", to: nil)]
        XCTAssertTrue(Popups.shadowed(kind: "usage-warning", profile: "work", by: ask))
        XCTAssertTrue(Popups.shadowed(kind: "usage-critical", profile: "work", by: ask))
        XCTAssertTrue(Popups.shadowed(kind: "no-room", profile: "*", by: full))
        XCTAssertFalse(Popups.shadowed(kind: "no-room", profile: "*", by: ask))
        XCTAssertFalse(Popups.shadowed(kind: "usage-warning", profile: "personal", by: ask))
        XCTAssertFalse(Popups.shadowed(kind: "paid", profile: "work", by: ask))
        XCTAssertFalse(Popups.shadowed(kind: "switch", profile: "work", by: ask))
    }

    func test_stackOffsets() {
        XCTAssertEqual(AlertPanel.stackOffsets([152, 152, 152, 152], gap: 10, room: 520), [0, 162, 324, nil])
        XCTAssertEqual(AlertPanel.stackOffsets([152, 152], gap: 10, room: 100), [0, nil], "the first always shows")
    }

    /// Every expand state of a stack: an opened panel pushes the ones below down, the ones above stay, no two overlap,
    /// all inside the screen; panels that don't fit wait hidden, in order.
    func test_stackNeverOverlaps() {
        let gap: CGFloat = 10
        // Island, Capsule question, Handoff, Capsule paid: (rest, open) heights.
        let panels: [(rest: CGFloat, open: CGFloat)] = [(40, 172), (56, 176), (207, 207), (56, 176)]
        for room: CGFloat in [2000, 600, 420] {
            for mask in 0..<(1 << panels.count) {
                let heights = panels.indices.map { mask & (1 << $0) != 0 ? panels[$0].open : panels[$0].rest }
                let offsets = AlertPanel.stackOffsets(heights, rest: panels.map(\.rest), gap: gap, room: room)
                let shown = offsets.enumerated().compactMap { i, o in o.map { (top: $0, bottom: $0 + heights[i], i: i) } }
                XCTAssertEqual(shown.map(\.i), Array(0..<shown.count), "hidden panels are the last ones")
                for (a, b) in zip(shown, shown.dropFirst()) {
                    XCTAssertGreaterThanOrEqual(b.top, a.bottom + gap, "room \(room) mask \(mask): \(b.i) overlaps \(a.i)")
                }
                for s in shown where heights[s.i] == panels[s.i].rest || s.top + panels[s.i].open <= room {
                    XCTAssertLessThanOrEqual(s.bottom, room, "room \(room) mask \(mask): \(s.i) below the screen")
                }
                // Opening a panel never moves it or anything above it.
                let rest = AlertPanel.stackOffsets(panels.map(\.rest), gap: gap, room: room)
                for s in shown where rest[s.i] != nil && (0...s.i).allSatisfy({ heights[$0] == panels[$0].rest || $0 == s.i }) {
                    XCTAssertEqual(s.top, rest[s.i], "room \(room) mask \(mask): \(s.i) moved")
                }
            }
        }
    }

    func test_visualHeight() {
        let warn = PanelState(item: Popups.sample(.usageWarning), style: .capsule)
        XCTAssertEqual(warn.visualHeight, 56)
        warn.pointerInside = true
        XCTAssertEqual(warn.visualHeight, warn.geometry.open.height, "pointed at: open, pushes the stack")
        XCTAssertEqual(warn.restHeight, 56, "fits on screen at rest")
        warn.pointerInside = false
        warn.isKey = true
        XCTAssertEqual(warn.visualHeight, warn.geometry.open.height)
        let critical = PanelState(item: Popups.sample(.usageCritical), style: .capsule)
        XCTAssertEqual(critical.visualHeight, critical.geometry.open.height)
        let news = PanelState(item: Popups.sample(.switched), style: .hairline)
        XCTAssertEqual(news.visualHeight, news.geometry.open.height)
    }

    /// Every kind has a Settings row label and a sample in its own tone.
    func test_samplesCoverEveryKind() {
        XCTAssertEqual(Set(PopupStyleSection.order), Set(AlertKind.allCases), "every kind has a Settings row")
        for kind in AlertKind.allCases {
            XCTAssertFalse(PopupStyleSection.label(kind).isEmpty)
            XCTAssertEqual(Popups.sample(kind).kind, kind.rawValue)
        }
    }

    /// Handoff's accounts: the move question's from/to with usage, no room's every profile and its reset, a move alert's target.
    func test_handoffFlow() throws {
        let ask = try XCTUnwrap(Popups.sample(.usageWarning).flow)
        XCTAssertEqual([ask.from.name, ask.to.name], ["Work", "Personal"])
        XCTAssertEqual([ask.from.percent, ask.to.percent], [88, 12])
        XCTAssertEqual(ask.verb, "suggested")
        XCTAssertEqual(ask.subject, "~/Code/api, ~/Code/app")

        let full = try XCTUnwrap(Popups.sample(.noRoom).flow)
        XCTAssertEqual(full.verb, "no target")
        XCTAssertNil(full.to.percent, "no target: a wait tile, no bar")
        XCTAssertEqual(full.to.caption, "Waiting for reset at 16:00", "the earliest reset")
        XCTAssertEqual(full.all.map(\.name), ["Work", "Personal", "Team", "Research", "Client", "Backup"])
        XCTAssertEqual(full.all[1].caption, "17:10")

        let moved = try XCTUnwrap(Popups.sample(.switched).flow)
        XCTAssertEqual([moved.from.name, moved.to.name, moved.verb], ["Work", "Personal", "moved"])
        XCTAssertNil(Popups.sample(.warmup).flow)
        XCTAssertNil(Popups.item(Popups.sampleRecord(.switched), percent: nil).flow, "no usage given: Handoff shows the text only")
        XCTAssertEqual(PopupShape.handoff.geometry(Popups.sample(.noRoom).content).open.height,
                       PopupShape.handoff.geometry(Popups.sample(.usageWarning).content).open.height + 10 + 2 * 33 + 6, "two rows of accounts")
    }

    /// Every setting has a kit shape and every kit shape a setting.
    func test_shapesMatchStyles() {
        XCTAssertEqual(AlertStyle.allCases.map(\.rawValue), PopupShape.allCases.map(\.rawValue))
        XCTAssertEqual(AlertStyle.allCases.map(\.shape), PopupShape.allCases)
    }

    /// Every text token of every theme reaches 4.5:1 on what it is drawn on, light and dark, on glass (measured on the
    /// theme's `contrastBackground`, the solid colour it reads as) and on the opaque Increase Contrast surface.
    /// shortcut: the Increase Contrast hue variants are not checked: `NSAppearance(named:)` returns plain Aqua for the
    /// high-contrast names offscreen. They are deeper (light) or brighter (dark) than the checked hues.
    func test_themeContrast() {
        let looks: [(NSAppearance.Name, island: NSAppearance.Name)] = [(.aqua, .darkAqua), (.darkAqua, .darkAqua)]
        for theme in PopupTheme.all {
            for (env, islandEnv) in looks {
                let look = "\(theme.id) \(env.rawValue)"
                let signals = PopupLevel.allCases.map(theme.signal)
                let texts = [("primary", theme.primaryText), ("secondary", theme.secondaryText)] + zip(["info", "warn", "critical"], signals).map { ($0, $1) }
                for (where_, base) in [("glass", theme.contrastBackground), ("opaque", theme.opaqueSurface)] {
                    let bg = Self.rgb(base, env)
                    let button = Self.over(Self.rgb(theme.softFill, env), bg)  // a soft-fill button or tile on it
                    for (name, ink) in texts {
                        Self.check(Self.rgb(ink, env), on: bg, "\(look): \(name) text on \(where_)")
                    }
                    Self.check(Self.rgb(theme.primaryText, env), on: button, "\(look): button text on \(where_)")
                }
                for (level, fill) in zip(PopupLevel.allCases, signals) {
                    Self.check(Self.rgb(theme.onSignal, env), on: Self.rgb(fill, env), "\(look): text on the filled \(level) button")
                }
                let island = Self.rgb(theme.islandFill, islandEnv)
                for (name, ink) in [("text", theme.islandText)] + texts.dropFirst() {
                    Self.check(Self.rgb(ink, islandEnv), on: island, "\(look): Island \(name)")
                }
            }
        }
    }

    /// The contrast test sees what the screen sees: dynamic tokens resolve per appearance.
    func test_themeResolvesPerAppearance() {
        let info = PopupTheme.nativeGlass.info
        XCTAssertNotEqual(Self.rgb(info, .aqua).r, Self.rgb(info, .darkAqua).r)
        XCTAssertEqual(Self.rgb(PopupTheme.nativeGlass.primaryText, .darkAqua).r, 1, accuracy: 0.01)
        XCTAssertEqual(Self.rgb(PopupTheme.nativeGlass.primaryText, .aqua).r, 0, accuracy: 0.01)
    }

    typealias RGBA = (r: Double, g: Double, b: Double, a: Double)

    private static func rgb(_ color: Color, _ look: NSAppearance.Name) -> RGBA {
        var out: RGBA = (0, 0, 0, 0)
        NSAppearance(named: look)!.performAsCurrentDrawingAppearance {
            let c = NSColor(color).usingColorSpace(.sRGB)!
            out = (c.redComponent, c.greenComponent, c.blueComponent, c.alphaComponent)
        }
        return out
    }

    /// `top` composited over an opaque `bottom` (sRGB, as the screen blends).
    private static func over(_ top: RGBA, _ bottom: RGBA) -> RGBA {
        (top.r * top.a + bottom.r * (1 - top.a), top.g * top.a + bottom.g * (1 - top.a), top.b * top.a + bottom.b * (1 - top.a), 1)
    }

    private static func check(_ ink: RGBA, on bg: RGBA, _ what: String) {
        func lum(_ c: RGBA) -> Double {
            func lin(_ v: Double) -> Double { v <= 0.04045 ? v / 12.92 : pow((v + 0.055) / 1.055, 2.4) }
            return 0.2126 * lin(c.r) + 0.7152 * lin(c.g) + 0.0722 * lin(c.b)
        }
        let a = lum(over(ink, bg)), b = lum(bg)
        let ratio = (max(a, b) + 0.05) / (min(a, b) + 0.05)
        XCTAssertGreaterThanOrEqual(ratio, 4.5, "\(what): \(String(format: "%.2f", ratio)):1")
    }
}
