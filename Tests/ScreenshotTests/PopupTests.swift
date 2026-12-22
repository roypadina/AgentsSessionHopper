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

    /// P-04: going back up says so: no "near its usage limit", no usage badge, both names and what the current slot is.
    func test_P04_betterQuestionSaysRoomAgainAndShowsNoUsage() {
        let g = Popups.sampleGroup(from: "work", to: "personal", percent: 0, reason: Suggestion.better, detail: "pay per use", folders: ["~/a"])
        let item = Popups.item(g, config: config, tilde: { $0 })
        XCTAssertEqual(item.title, "Personal has room again")
        XCTAssertEqual(item.detail, "Continue this conversation on Personal instead of Work (pay per use)?")
        XCTAssertNil(item.badge)
        XCTAssertEqual(item.word, "ROOM AGAIN")
        XCTAssertEqual(SuggestionCard.headline(g.suggestion, count: 1, config: config), "Personal has room again. Continue this conversation on Personal instead of Work (pay per use)?")
    }

    /// A pause is not a usage limit: both cards say "paused" and show no percent.
    func test_pausedQuestionSaysPausedAndShowsNoUsage() {
        let g = Popups.sampleGroup(from: "work", to: "personal", percent: 100, reason: "paused", folders: ["~/a"])
        let item = Popups.item(g, config: config, tilde: { $0 })
        XCTAssertEqual(item.title, "Work is paused")
        XCTAssertEqual(item.word, "PAUSED")
        XCTAssertNil(item.badge)
        XCTAssertNil(item.flow?.from.percent)
        XCTAssertEqual(SuggestionCard.headline(g.suggestion, count: 1, config: config), "Work is paused. Continue this conversation on Personal?")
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

    // MARK: Group block

    static func rows(_ n: Int) -> [PopupBlockRow] {
        let kinds: [AlertKind] = [.switched, .usageWarning, .noRoom, .paid, .warmup, .usageCritical]
        return (0..<n).map { i in
            let item = Popups.sample(kinds[i % kinds.count])
            return PopupBlockRow(id: "r\(i)", content: item.content, urgent: item.pinnedOpen)
        }
    }

    /// One pop-up stays the single panel; two or more are the block. Under the pointer the form holds until it leaves.
    func test_singleItemUsesSinglePanel() {
        XCTAssertNil(AlertPanel.mode(count: 0, current: nil))
        XCTAssertEqual(AlertPanel.mode(count: 1, current: nil), false, "one pop-up: the single panel")
        XCTAssertEqual(AlertPanel.mode(count: 2, current: nil), true)
        XCTAssertEqual(AlertPanel.mode(count: 1, current: (block: true, held: false)), false, "back to single once alone")
        XCTAssertEqual(AlertPanel.mode(count: 3, current: (block: false, held: true)), false, "never turns into the block under the pointer")
        XCTAssertEqual(AlertPanel.mode(count: 1, current: (block: true, held: true)), true)
        XCTAssertNil(AlertPanel.mode(count: 0, current: (block: true, held: true)), "nothing left: closes even under the pointer")
    }

    /// A held single pop-up whose item is gone gives way: never a dead panel over a live alert.
    func test_heldSingleGoneGivesWay() {
        XCTAssertEqual(AlertPanel.singleKey(shown: "a", held: true, keys: ["a", "b"]), "a", "held: stays")
        XCTAssertEqual(AlertPanel.singleKey(shown: "a", held: true, keys: ["b"]), "b", "answered under the pointer: the live one shows")
        XCTAssertEqual(AlertPanel.singleKey(shown: "a", held: false, keys: ["b", "a"]), "b")
        XCTAssertEqual(AlertPanel.singleKey(shown: nil, held: false, keys: ["c"]), "c")
    }

    /// A row's open/closed state goes with it: the same key back later starts as new.
    func test_blockStateForgetsClosedRows() {
        let limit = PopupBlockRow(id: "ask|work", content: Popups.sample(.usageCritical).content, urgent: true)
        let s = PopupBlockState()
        s.toggle(limit)
        XCTAssertFalse(s.isOpen(limit))
        s.keep([])
        XCTAssertTrue(s.isOpen(limit), "back after it closed: urgent starts open again")
    }

    /// At most 5 rows, the rest under "+N more"; fewer when the screen is short, never fewer than one.
    func test_blockRowsAndOverflow() {
        let content = Self.rows(8).map(\.content)
        XCTAssertEqual(PopupBlockLayout.shown(content, room: 10_000), 5)
        XCTAssertEqual(PopupBlockLayout.shown(Array(content.prefix(3)), room: 10_000), 3)
        XCTAssertEqual(PopupBlockLayout.shown(content, room: 100), 1, "the first always shows")
        let closed = content.map { ($0, false) }
        XCTAssertEqual(PopupBlockLayout.height(closed, shown: 5), 40 + 5 * 57 + 45, "header, 5 rows, +N more")
        XCTAssertEqual(PopupBlockLayout.height(Array(closed.prefix(2)), shown: 2), 40 + 2 * 57, "no +N more when all show")

        let model = BlockModel()
        model.rows = Self.rows(7)
        XCTAssertEqual(model.title, "7 alerts")
        XCTAssertEqual(model.shown, 5, "the 2 oldest wait under +N more; their auto-close starts only once shown")
    }

    /// "Dismiss All" runs every row's close (alerts: OK, questions: Not now), also rows under "+N more"; a row with no close is left alone.
    func test_dismissAllRunsEveryClose() {
        var rows = Self.rows(8)  // 5 shown, 3 under "+N more"
        XCTAssertTrue(rows.allSatisfy { $0.content.close != nil }, "every alert and question can be dismissed")
        XCTAssertEqual(rows.first { $0.id == "r0" }?.content.close?.id, PopupRole.ok.rawValue)
        XCTAssertEqual(Popups.sample(.usageWarning).content.close?.id, PopupRole.notNow.rawValue, "a question: Not now, never Hold or Move")
        rows[3].content.close = nil
        var ran: [String] = []
        PopupBlockView.dismissAll(rows) { id, button in ran.append("\(id ?? "-"):\(button)") }
        XCTAssertEqual(ran.count, 7)
        XCTAssertFalse(ran.contains { $0.hasPrefix("r3:") }, "no close: skipped")
        XCTAssertTrue(ran.contains { $0.hasPrefix("r7:") }, "a row under +N more is cleared too")
    }

    /// Click opens a row and closes the one opened before; a second click closes it.
    func test_accordion() {
        let rows = Self.rows(3).map { PopupBlockRow(id: $0.id, content: $0.content) }
        let s = PopupBlockState()
        var changes = 0
        s.onChange = { changes += 1 }
        XCTAssertFalse(rows.contains(where: s.isOpen), "click to expand: every row starts closed")
        s.toggle(rows[0])
        XCTAssertEqual(rows.map(s.isOpen), [true, false, false])
        s.toggle(rows[1])
        XCTAssertEqual(rows.map(s.isOpen), [false, true, false], "one open at a time")
        s.toggle(rows[1])
        XCTAssertEqual(rows.map(s.isOpen), [false, false, false])
        XCTAssertEqual(changes, 3, "every change resizes the block")
        s.toggle(rows[2])
        s.keep(["r0"])
        XCTAssertFalse(s.isOpen(rows[2]), "a row that left forgets it was open")
    }

    /// At-limit and no-room rows start open and close on their own click; Always expanded opens every row.
    func test_urgentStartsExpanded() {
        let warn = PopupBlockRow(id: "w", content: Popups.sample(.usageWarning).content)
        let limit = PopupBlockRow(id: "l", content: Popups.sample(.usageCritical).content, urgent: Popups.sample(.usageCritical).pinnedOpen)
        let full = PopupBlockRow(id: "n", content: Popups.sample(.noRoom).content, urgent: Popups.sample(.noRoom).pinnedOpen)
        XCTAssertTrue(limit.urgent && full.urgent)
        let s = PopupBlockState()
        XCTAssertEqual([warn, limit, full].map(s.isOpen), [false, true, true])
        s.toggle(warn)
        XCTAssertEqual([warn, limit, full].map(s.isOpen), [true, true, true], "opening a row never closes an urgent one")
        s.toggle(limit)
        XCTAssertFalse(s.isOpen(limit))
        s.toggle(limit)
        XCTAssertTrue(s.isOpen(limit))
        let always = PopupBlockState()
        always.always = true
        XCTAssertTrue([warn, limit, full].allSatisfy(always.isOpen))
        s.toggle(limit)
        s.always = true
        XCTAssertTrue(s.isOpen(limit), "Always expanded has no chevron: a row closed before opens again")
    }

    /// The block fits the visible frame with every shown row open, its top fixed under the menu bar.
    func test_blockFitsVisibleFrame() {
        let worst = PopupRenderTests.samples.map { PopupBlockRow(id: $0.name, content: $0.item.content, urgent: $0.item.pinnedOpen) }
        for visible in [CGRect(x: 0, y: 0, width: 1440, height: 875), CGRect(x: 0, y: 40, width: 1280, height: 560), CGRect(x: 100, y: 0, width: 800, height: 380)] {
            let room = visible.height - 2 * PopupBlockLayout.margin
            let shown = PopupBlockLayout.shown(worst.map(\.content), room: room)
            let open = PopupBlockLayout.height(worst.map { ($0.content, true) }, shown: shown)
            XCTAssertLessThanOrEqual(open, room, "\(visible): every shown row open still fits")
            for height in [PopupBlockLayout.height(worst.map { ($0.content, false) }, shown: shown), open] {
                let f = PopupBlockLayout.frame(height: height, in: visible)
                XCTAssertTrue(visible.contains(f), "\(visible): \(f) inside")
                XCTAssertEqual(f.maxY, visible.maxY - PopupBlockLayout.margin, "top edge fixed")
                XCTAssertEqual(f.midX, visible.midX)
            }
        }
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
        XCTAssertTrue(full.to.caption.hasPrefix("Waiting for reset at 16:00"), full.to.caption)  // + "(<rel>)" while 16:00 is ahead
        XCTAssertEqual(full.all.map(\.name), ["Work", "Personal", "Team", "Research", "Client", "Backup"])
        XCTAssertTrue(full.all[1].caption.hasPrefix("reset at 17:10"), full.all[1].caption)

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
