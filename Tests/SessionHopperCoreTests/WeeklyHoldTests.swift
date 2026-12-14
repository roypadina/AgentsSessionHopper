import XCTest
@testable import SessionHopperCore

/// The weekly block threshold: a profile at or above it in its weekly (7d) window is never picked until that window resets.
final class WeeklyHoldTests: XCTestCase {
    let a = profile("a"), b = profile("b")
    var order: [Profile] { [a, b] }

    func policy(_ l: [String: ProfileLimits], block: Double = 90, own: [String: Double] = [:], auto: Bool = false, now: Double = 1000) -> Policy {
        var cfg = HopperConfig()
        cfg.profiles = order.map { var p = $0; p.weeklyBlockThreshold = own[p.name]; return p }
        cfg.weeklyBlockThreshold = block
        cfg.autoMove = auto
        return Policy(config: cfg, limits: l, now: now)
    }

    func testBelowAtAboveThreshold() {
        XCTAssertNil(policy(["a": limits(nil, week: 89, resets: 5000)]).weeklyHold("a"), "below")
        XCTAssertEqual(policy(["a": limits(nil, week: 90, resets: 5000)]).weeklyHold("a")?.percent, 90, "at")
        XCTAssertEqual(policy(["a": limits(nil, week: 95, resets: 5000)]).weeklyHold("a")?.resetsAt, 5000, "above")
        // Under the 85% suggest threshold, so only the hold can make `pick` pass over a.
        XCTAssertEqual(policy(["a": limits(nil, week: 79, resets: 5000)], block: 80).pick(order)?.name, "a", "below")
        XCTAssertEqual(policy(["a": limits(nil, week: 80, resets: 5000)], block: 80).pick(order)?.name, "b", "at: held profile is skipped")
        XCTAssertEqual(policy(["a": limits(nil, week: 84, resets: 5000)], block: 80).pick(order)?.name, "b", "above")
    }

    func testResetPassedAndNoSampleAreNotHeld() {
        XCTAssertNil(policy(["a": limits(nil, week: 99, resets: 500)], now: 1000).weeklyHold("a"), "window reset since the sample")
        XCTAssertEqual(policy(["a": limits(nil, week: 99, resets: 500)], now: 1000).pick(order)?.name, "a")
        XCTAssertNil(policy([:]).weeklyHold("a"))
        XCTAssertNil(policy(["a": limits(99, resets: 5000)]).weeklyHold("a"), "only the weekly window counts, not the 5h one")
    }

    func testOffByDefaultAndAt100() {
        XCTAssertEqual(HopperConfig().weeklyBlockThreshold, 100)
        XCTAssertNil(HopperConfig().weeklyBlock("a"))
        XCTAssertNil(policy(["a": limits(nil, week: 99, resets: 5000)], block: 100).weeklyHold("a"))
        XCTAssertEqual(policy(["a": limits(nil, week: 80, resets: 5000)], block: 100).pick(order)?.name, "a")
        XCTAssertEqual(policy(["a": limits(nil, week: 80, resets: 5000)], block: 70).pick(order)?.name, "b")
    }

    func testProfileOverride() {
        let l = ["a": limits(nil, week: 92, resets: 5000), "b": limits(nil, week: 92, resets: 5000)]
        // Own 95 beats the global 90 for a; own 100 turns it off for b... and the global holds neither.
        let p = policy(l, block: 90, own: ["a": 95, "b": 100])
        XCTAssertNil(p.weeklyHold("a"))
        XCTAssertNil(p.weeklyHold("b"))
        // Own 80 holds a although the global is off.
        XCTAssertNotNil(policy(l, block: 100, own: ["a": 80]).weeklyHold("a"))
        XCTAssertNil(policy(l, block: 100, own: ["a": 80]).weeklyHold("b"))
    }

    func testPanelFallbackSkipsAHeldProfile() {
        // a is held (weekly 92% ≥ 90%) and b is at its 5-hour limit: nothing has room, and the panel starts on b, not on a.
        let l = ["a": limits(10, week: 92, resets: 5000), "b": limits(100, week: 10, resets: 5000)]
        XCTAssertNil(policy(l).pick(order))
        XCTAssertEqual(PanelWrapper.pick(order, policy: policy(l), current: nil)?.name, "b")
        // Every profile held: the panel cannot wait, so the first one.
        let both = ["a": limits(10, week: 92, resets: 5000), "b": limits(10, week: 95, resets: 5000)]
        XCTAssertEqual(PanelWrapper.pick(order, policy: policy(both), current: nil)?.name, "a")
        // Room somewhere: the policy's pick, as before.
        XCTAssertEqual(PanelWrapper.pick(order, policy: policy(["a": limits(10, week: 92, resets: 5000)]), current: nil)?.name, "b")
    }

    func testHeldProfileIsNotSuggestedAsMoveTarget() {
        // a is near its 5h limit; b would be the target but is held weekly (80% ≥ 70%): no suggestion.
        let l = ["a": limits(90, week: 10, resets: 5000), "b": limits(10, week: 80, resets: 5000)]
        XCTAssertEqual(policy(l, block: 70).evaluate(current: a, order: order, held: false), .none)
        // Without the hold the same state suggests b.
        XCTAssertEqual(policy(l, block: 100).evaluate(current: a, order: order, held: false), .suggest(to: "b", percent: 90))
    }

    func testAutoMoveSkipsHeld() {
        let l = ["a": limits(99, week: 10, resets: 5000), "b": limits(10, week: 80, resets: 5000)]
        XCTAssertEqual(policy(l, block: 100, auto: true).evaluate(current: a, order: order, held: false), .autoMove(to: "b", percent: 99))
        XCTAssertNotEqual(policy(l, block: 70, auto: true).evaluate(current: a, order: order, held: false), .autoMove(to: "b", percent: 99))
    }

    func testAllHeldPicksNothingAndWaitsForFirstWeeklyReset() {
        let l = ["a": limits(nil, week: 95, resets: 7000), "b": limits(nil, week: 91, resets: 6000)]
        let p = policy(l)
        XCTAssertNil(p.pick(order))
        let next = p.nextRoom(order)
        XCTAssertEqual(next?.profile.name, "b")
        XCTAssertEqual(next?.at, 6000)
    }

    func testHoldNoteWording() {
        let p = policy(["a": limits(nil, week: 92, resets: 5000)])
        let note = p.holdNote("a")
        XCTAssertTrue(note?.hasPrefix("Held: weekly 92% ≥ 90% · resets ") == true, note ?? "nil")
        XCTAssertNil(p.holdNote("b"))
    }

    func testConfigRoundTripAndValidation() throws {
        var c = HopperConfig()
        c.weeklyBlockThreshold = 85
        let back = try JSONDecoder().decode(HopperConfig.self, from: JSONEncoder().encode(c))
        XCTAssertEqual(back.weeklyBlockThreshold, 85)
        let old = try JSONDecoder().decode(HopperConfig.self, from: Data("{}".utf8))
        XCTAssertEqual(old.weeklyBlockThreshold, 100, "older config files keep it off")
        let dir = NSTemporaryDirectory() + "wh-\(UUID().uuidString)"
        defer { try? FileManager.default.removeItem(atPath: dir) }
        let paths = StatePaths(root: URL(fileURLWithPath: dir))
        c.weeklyBlockThreshold = 0
        XCTAssertThrowsError(try c.save(paths))
        c.weeklyBlockThreshold = 101
        XCTAssertThrowsError(try c.save(paths))
        c.weeklyBlockThreshold = 90
        XCTAssertNoThrow(try c.save(paths))
    }
}
