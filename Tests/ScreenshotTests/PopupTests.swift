import AppKit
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
        XCTAssertEqual(item.actions.map(\.role), [.move, .notNow, .hold])
        XCTAssertEqual(item.actions[0].title, "Move to Personal at turn end")
        XCTAssertEqual(item.numeral, "88")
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
        XCTAssertEqual(full.actions.map(\.role), [.notNow, .hold], "nothing to move to: Not now is the filled one")
        XCTAssertEqual(full.detail, "No other profile has room right now.")
    }

    func test_recordItem() {
        let usage = Popups.item(AlertRecord(kind: "usage-warning", profile: "work", title: "t", body: "b"), percent: 87.6)
        XCTAssertEqual(usage.actions.map(\.role), [.ok])
        XCTAssertEqual(usage.numeral, "88")
        XCTAssertNil(usage.autoClose)
        XCTAssertNil(Popups.item(AlertRecord(kind: "usage-critical", profile: "*", title: "t", body: "b"), percent: 90).numeral)
        XCTAssertNil(Popups.item(AlertRecord(kind: "paid", profile: "work", title: "t", body: "b"), percent: 90).numeral)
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
        XCTAssertEqual(AlertPanel.stackOffsets([152, 152, 152, 152], gap: 10, room: 520), [0, 162, 324, 324])
        XCTAssertEqual(AlertPanel.stackOffsets([152, 152], gap: 10, room: 100), [0, 0])
    }

    func test_visualHeight() {
        let warn = PanelState(item: Popups.sample(.usageWarning), style: .capsule)
        XCTAssertEqual(warn.visualHeight, 56)
        warn.isKey = true
        XCTAssertEqual(warn.visualHeight, AlertStyle.capsule.expanded.height)
        XCTAssertEqual(PanelState(item: Popups.sample(.usageCritical), style: .capsule).visualHeight, AlertStyle.capsule.expanded.height)
        XCTAssertEqual(PanelState(item: Popups.sample(.switched), style: .hairline).visualHeight, AlertStyle.hairline.expanded.height)
    }

    /// Every kind has a Settings row label and a sample in its own tone.
    func test_samplesCoverEveryKind() {
        XCTAssertEqual(Set(PopupStyleSection.order), Set(AlertKind.allCases), "every kind has a Settings row")
        for kind in AlertKind.allCases {
            XCTAssertFalse(PopupStyleSection.label(kind).isEmpty)
            XCTAssertEqual(Popups.sample(kind).kind, kind.rawValue)
        }
    }
}
