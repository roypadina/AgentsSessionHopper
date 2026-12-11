import XCTest
@testable import SessionHopperCore

/// Roy's example: a, b, c at priority 1; a and b allow extra usage (a's extra at 5, b's at 6), c does not.
/// Use: plan a → plan b → plan c → extra a → extra b → park.
final class ExtraUsageTests: XCTestCase {
    func make(_ edit: (inout [Profile]) -> Void = { _ in }) -> [Profile] {
        var a = profile("a"), b = profile("b")
        let c = profile("c")
        a.extraUsage = true; a.extraPriority = 5
        b.extraUsage = true; b.extraPriority = 6
        var ps = [a, b, c]
        edit(&ps)
        return ps
    }

    func policy(_ ps: [Profile], _ l: [String: ProfileLimits], auto: Bool = true, spent: [String: Double] = [:]) -> Policy {
        var c = HopperConfig()
        c.profiles = ps
        c.autoMove = auto
        return Policy(config: c, limits: l, now: 0, extraSpent: spent)
    }

    let full = limits(98)

    func testOrderOfUsePlansFirstThenExtraByPriority() {
        let ps = make()
        XCTAssertEqual(policy(ps, [:]).pick(ps)?.name, "a")
        XCTAssertEqual(policy(ps, ["a": full]).pick(ps)?.name, "b")
        XCTAssertEqual(policy(ps, ["a": full, "b": full]).pick(ps)?.name, "c")
        let allFull = ["a": full, "b": full, "c": full]
        XCTAssertEqual(policy(ps, allFull).pickSlot(ps), Slot(ps[0], extra: true))
        XCTAssertEqual(policy(ps, allFull, spent: ["a": 100]).pickSlot(ps), Slot(ps[1], extra: true))
        XCTAssertNil(policy(ps, allFull, spent: ["a": 100, "b": 100]).pick(ps))
        XCTAssertEqual(policy(ps, [:]).useOrder(ps).map { "\($0.slot.name)\($0.slot.extra ? "+" : "")" }, ["a", "b", "c", "a+", "b+"])
    }

    func testOnExtraOnlyWhenThePlanIsSpent() {
        let ps = make()
        XCTAssertFalse(policy(ps, ["a": limits(96)]).onExtra(ps[0]), "under hard")
        for p in [97.0, 98, 99.9] {
            XCTAssertTrue(policy(ps, ["a": limits(p)]).extraRoom(ps[0]), "\(p): extra usage takes the slot")
            XCTAssertFalse(policy(ps, ["a": limits(p)]).onExtra(ps[0]), "\(p): still on the plan, nothing billed")
        }
        XCTAssertTrue(policy(ps, ["a": limits(100)]).onExtra(ps[0]))
        XCTAssertFalse(policy(ps, ["c": limits(100)]).onExtra(ps[2]), "c allows no extra usage")
    }

    func testExtraPriorityCanBeReordered() {
        let ps = make { $0[1].extraPriority = 2 }
        XCTAssertEqual(policy(ps, ["a": full, "b": full]).pick(ps)?.name, "c", "every plan (1) before any extra usage (2)")
        XCTAssertEqual(policy(ps, ["a": full, "b": full, "c": full]).pickSlot(ps), Slot(ps[1], extra: true))
    }

    func testStaysOnOwnExtraWhenItIsTheBestLeft() {
        let ps = make()
        let allFull = ["a": full, "b": full, "c": full]
        XCTAssertEqual(policy(ps, allFull).evaluate(current: ps[0], order: ps, held: false), .none)
        XCTAssertEqual(policy(ps, allFull, auto: false).evaluate(current: ps[0], order: ps, held: false), .none)
        XCTAssertFalse(policy(ps, allFull).isUrgent(.none, current: ps[0]))
    }

    func testMovesToBetterExtraOrBackToAPlan() {
        let ps = make()
        let allFull = ["a": full, "b": full, "c": full]
        // On b's extra (6), a's extra (5) is better.
        XCTAssertEqual(policy(ps, allFull).evaluate(current: ps[1], order: ps, held: false), .autoMove(to: "a", percent: 98))
        // On a's extra, c's plan reset: back to a plan.
        XCTAssertEqual(policy(ps, ["a": full, "b": full]).evaluate(current: ps[0], order: ps, held: false), .autoMove(to: "c", percent: 98))
        XCTAssertEqual(policy(ps, ["a": full, "b": full], auto: false).evaluate(current: ps[0], order: ps, held: false), .suggest(to: "c", percent: 98))
    }

    func testFullProfileWithoutExtraGoesToExtraElsewhere() {
        let ps = make()
        let allFull = ["a": full, "b": full, "c": full]
        XCTAssertEqual(policy(ps, allFull).evaluate(current: ps[2], order: ps, held: false), .autoMove(to: "a", percent: 98))
        // Not moving by itself: c does not allow extra and parking is on, so it parks (the park asks where to go).
        XCTAssertEqual(policy(ps, allFull, auto: false).evaluate(current: ps[2], order: ps, held: false), .park(percent: 98))
    }

    func testNotAllowedParksEvenWithGlobalParkOff() {
        var c = HopperConfig()
        var a = profile("a"), b = profile("b")
        a.extraUsage = false
        c.profiles = [a, b]
        c.parkBeforePaid = false
        b.extraUsage = nil
        let p = Policy(config: c, limits: ["a": full, "b": full], now: 0)
        XCTAssertFalse(p.allowsExtra(a))
        XCTAssertTrue(p.allowsExtra(b), "unset follows the global switch (park off = paid usage allowed)")
        XCTAssertEqual(p.evaluate(current: a, order: c.profiles, held: false), .park(percent: 98), "not allowed: ends at turn end instead of billing")
        XCTAssertEqual(p.evaluate(current: b, order: c.profiles, held: false), .none)
    }

    func testOffEverywhereKeepsOldBehaviour() {
        let ps = [profile("a"), profile("b")]
        let p = policy(ps, ["a": full, "b": full])
        XCTAssertNil(p.pick(ps))
        XCTAssertEqual(p.useOrder(ps).count, 2)
        XCTAssertEqual(policy(ps, ["a": full, "b": full], auto: false).evaluate(current: ps[0], order: ps, held: false), .park(percent: 98))
    }

    func testPausedOrGatewayHasNoExtra() {
        var ps = make()
        ps[0].pausedUntil = Profile.pausedForever
        XCTAssertEqual(policy(ps, ["a": full, "b": full, "c": full]).pickSlot(ps), Slot(ps[1], extra: true))
        var g = Profile(name: "g", dir: "/g", exportConfigDir: true, kind: Gateway.openRouter)
        g.extraUsage = true
        XCTAssertFalse(policy([g], [:]).allowsExtra(g))
    }

    func testSpentStoreRoundTrip() {
        let sb = Sandbox()
        ExtraStore.markSpent("a", until: 500, sb.env().paths)
        XCTAssertEqual(ExtraStore.spentUntil("a", sb.env().paths, now: 100), 500)
        XCTAssertNil(ExtraStore.spentUntil("a", sb.env().paths, now: 600), "expired")
        ExtraStore.clear("a", sb.env().paths)
        XCTAssertNil(ExtraStore.spentUntil("a", sb.env().paths, now: 100))
    }

    func testOldConfigsDecode() throws {
        let old = try JSONDecoder().decode(HopperConfig.self, from: Data(#"{"profiles":[{"name":"a","dir":"/a","exportConfigDir":true}]}"#.utf8))
        XCTAssertNil(old.profiles[0].extraUsage)
        XCTAssertEqual(Policy(config: old, limits: [:], now: 0).extraPriority(old.profiles[0]), Policy.defaultExtraPriority)
    }
}
