import XCTest
@testable import SessionHopperCore

final class PolicyTests: XCTestCase {
    let a = profile("a"), b = profile("b"), c = profile("c")
    var order: [Profile] { [a, b, c] }

    func test_reachesAtAveragePace() {
        let s: Double = 1_000_000
        // 5h window opened 2 h before the sample at 40% (20%/h): 85% comes 2 h 15 min after it, before the reset.
        let five = ProfileLimits(fiveHour: LimitWindow(usedPercentage: 40, resetsAt: s + 3 * 3600),
                                 sevenDay: LimitWindow(usedPercentage: 10, resetsAt: s + 86400), sampledAt: s)
        XCTAssertEqual(five.reaches(85, now: s), s + 2.25 * 3600)
        // 4 h in at 40% (10%/h), resets in 1 h: no window gets to 85% first.
        let slow = ProfileLimits(fiveHour: LimitWindow(usedPercentage: 40, resetsAt: s + 3600), sevenDay: nil, sampledAt: s)
        XCTAssertNil(slow.reaches(85, now: s))
        // Opened 5 min ago: too early to tell a pace.
        let fresh = ProfileLimits(fiveHour: LimitWindow(usedPercentage: 30, resetsAt: s + 5 * 3600 - 300), sevenDay: nil, sampledAt: s)
        XCTAssertNil(fresh.reaches(85, now: s))
        // Already past it: the sample time.
        XCTAssertEqual(five.reaches(30, now: s), s)
    }

    func policy(_ l: [String: ProfileLimits], auto: Bool = false, park: Bool = true, now: Double = 1000) -> Policy {
        var cfg = HopperConfig()
        cfg.profiles = order
        cfg.autoMove = auto
        cfg.parkBeforePaid = park
        return Policy(config: cfg, limits: l, now: now)
    }

    func testOrderBeatsHeadroom() {
        XCTAssertEqual(policy(["a": limits(80), "b": limits(0)]).pick(order)?.name, "a")
    }

    func testSkipsFullProfileAndPrefersUnderSuggest() {
        XCTAssertEqual(policy(["a": limits(99), "b": limits(90), "c": limits(10)]).pick(order)?.name, "c")
        XCTAssertEqual(policy(["a": limits(99), "b": limits(90), "c": limits(98)]).pick(order)?.name, "b", "past-suggest beats nothing")
        XCTAssertNil(policy(["a": limits(99), "b": limits(97), "c": limits(98)]).pick(order))
    }

    func testUnknownAndResetCountAsRoom() {
        XCTAssertEqual(policy(["a": limits(99)]).pick(order)?.name, "b", "no sample = unknown = room")
        XCTAssertEqual(policy(["a": limits(99, resets: 500)], now: 1000).pick(order)?.name, "a", "window reset since the sample")
    }

    func testFullestLiveWindowCounts() {
        let l = ProfileLimits(fiveHour: LimitWindow(usedPercentage: 20, resetsAt: 2000),
                              sevenDay: LimitWindow(usedPercentage: 91, resetsAt: 9000), sampledAt: 0)
        XCTAssertEqual(l.percent(now: 1000), 91)
        XCTAssertEqual(l.blocking(now: 1000)?.name, "7d")
        XCTAssertEqual(l.percent(now: 9500), nil)
    }

    func testNextRoomIsTheLatestResetOfAFullProfile() {
        let p = policy(["a": ProfileLimits(fiveHour: LimitWindow(usedPercentage: 99, resetsAt: 2000),
                                           sevenDay: LimitWindow(usedPercentage: 98, resetsAt: 5000), sampledAt: 0),
                        "b": limits(99, resets: 3000), "c": limits(100, resets: 4000)])
        XCTAssertEqual(p.nextRoom(order)?.profile.name, "b", "a frees only when its 7d window resets too")
        XCTAssertEqual(p.nextRoom(order)?.at, 3000)
        XCTAssertNil(policy(["a": limits(99)]).nextRoom([a]), "no reset time known")
        XCTAssertEqual(policy(["a": limits(99, resets: 2000)]).nextRoom([a])?.at, 2000)
    }

    func testSpendLimitCountsAsAWindow() {
        let l = ProfileLimits.fromStatusLine(json(#"{"rate_limits":{"spend_limit":{"used_percentage":98,"resets_at":5000}}}"#)!, now: 1000)
        XCTAssertEqual(l?.percent(now: 1000), 98)
        XCTAssertNil(policy(["a": l!, "b": limits(99), "c": limits(99)]).pick(order), "past the spend limit is paid usage")
    }

    func testRelativeResetTime() {
        let table: [(min: Double, rel: String?)] = [(5, "5M"), (99, "99M"), (100, "~2H"), (119, "~2H"), (150, "~3H"), (204, "~3H"), (0, nil), (-3, nil)]
        for (m, rel) in table { XCTAssertEqual(ProfileLimits.relative(1000 + m * 60, now: 1000), rel, "\(m) min") }
        let t = ProfileLimits.clock(1000 + 90 * 60, now: 1000)
        XCTAssertEqual(ProfileLimits.resetAt(1000 + 90 * 60, now: 1000), "reset at \(t) (90M)")
        XCTAssertEqual(ProfileLimits.resetAt(900, now: 1000), "reset at \(ProfileLimits.clock(900, now: 1000))", "past: no relative part")
    }

    func testLabelShowsResetAndStaleAge() {
        let l = ProfileLimits(fiveHour: LimitWindow(usedPercentage: 86, resetsAt: 100_000), sevenDay: nil, sampledAt: 1000)
        let reset = { (now: Double) in ProfileLimits.resetAt(100_000, now: now) }
        XCTAssertEqual(ProfileLimits.label(l, now: 1100), "5h 86% · \(reset(1100))", "fresh: no age")
        XCTAssertEqual(ProfileLimits.label(l, now: 1000 + 45 * 60), "5h 86% · \(reset(1000 + 45 * 60)) · sampled 45 min ago")
        XCTAssertEqual(ProfileLimits.label(l, now: 1000 + 3 * 3600), "5h 86% · \(reset(1000 + 3 * 3600)) · sampled 3 h ago")
        XCTAssertEqual(ProfileLimits.label(l, now: 100_500), "reset since last seen · sampled 27 h ago")
        XCTAssertEqual(ProfileLimits.label(nil, now: 0), "unknown")
    }

    func testBelowSuggestDoesNothing() {
        XCTAssertEqual(policy(["a": limits(84)]).evaluate(current: a, order: order, held: false), .none)
    }

    func testSuggestByDefault() {
        XCTAssertEqual(policy(["a": limits(88), "b": limits(40)]).evaluate(current: a, order: order, held: false), .suggest(to: "b", percent: 88))
    }

    func testNoSuggestWhenNobodyHasRoom() {
        XCTAssertEqual(policy(["a": limits(88), "b": limits(90), "c": limits(86)]).evaluate(current: a, order: order, held: false), .none)
    }

    func testAutoMoveOnlyWhenOptedIn() {
        XCTAssertEqual(policy(["a": limits(88)], auto: true).evaluate(current: a, order: order, held: false), .autoMove(to: "b", percent: 88))
    }

    func testParkPastHardThreshold() {
        XCTAssertEqual(policy(["a": limits(97), "b": limits(10)]).evaluate(current: a, order: order, held: false), .park(percent: 97))
    }

    func testAutoMovePastHardMovesInsteadOfParking() {
        XCTAssertEqual(policy(["a": limits(98), "b": limits(90), "c": limits(99)], auto: true).evaluate(current: a, order: order, held: false),
                       .autoMove(to: "b", percent: 98), "under hard beats parking")
        XCTAssertEqual(policy(["a": limits(98), "b": limits(99), "c": limits(99)], auto: true).evaluate(current: a, order: order, held: false),
                       .park(percent: 98))
    }

    func testHoldNeverParksOrAutoMoves() {
        XCTAssertEqual(policy(["a": limits(99)], auto: true).evaluate(current: a, order: order, held: true), .suggest(to: "b", percent: 99))
        XCTAssertEqual(policy(["a": limits(99), "b": limits(99), "c": limits(99)]).evaluate(current: a, order: order, held: true), .none)
    }

    func testParkOffJustSuggests() {
        XCTAssertEqual(policy(["a": limits(99)], park: false).evaluate(current: a, order: order, held: false), .suggest(to: "b", percent: 99))
    }

    func testConfigOrder() throws {
        var cfg = HopperConfig()
        cfg.profiles = order
        XCTAssertEqual(try cfg.order(prefer: ["c"], only: false).map(\.name), ["c", "a", "b"])
        XCTAssertEqual(try cfg.order(prefer: ["c", "b"], only: true).map(\.name), ["c", "b"])
        XCTAssertThrowsError(try cfg.order(prefer: ["zz"], only: false))
    }

    func testConfigDefaultsAndValidation() throws {
        let cfg = try JSONDecoder().decode(HopperConfig.self, from: Data(#"{"autoMove":true}"#.utf8))
        XCTAssertEqual(cfg.suggestThreshold, 85)
        XCTAssertEqual(cfg.hardThreshold, 97)
        XCTAssertTrue(cfg.parkBeforePaid)
        XCTAssertTrue(cfg.autoMove)
        XCTAssertFalse(HopperConfig().autoMove, "move without asking is opt-in")
        XCTAssertFalse(HopperConfig().moveNowAtHard, "cutting into a turn is opt-in")
        var bad = HopperConfig()
        bad.suggestThreshold = 98
        let sb = Sandbox()
        XCTAssertThrowsError(try bad.save(sb.env().paths))
    }

    func testLimitsFromStatusLine() {
        let input = json(#"{"session_id":"s1","rate_limits":{"five_hour":{"used_percentage":23.5,"resets_at":1738425600},"spend_limit":{"used_percentage":99}}}"#)!
        let l = ProfileLimits.fromStatusLine(input, now: 5)
        XCTAssertEqual(l?.fiveHour, LimitWindow(usedPercentage: 23.5, resetsAt: 1738425600))
        XCTAssertNil(l?.sevenDay)
        XCTAssertEqual(l?.session, "s1")
        XCTAssertNil(ProfileLimits.fromStatusLine(json(#"{"model":{"id":"x"}}"#)!, now: 5), "no rate_limits before the first response")
        XCTAssertEqual(ProfileLimits.fromStatusLine(json(#"{"rate_limits":{"spend_limit":{"used_percentage":50}}}"#)!, now: 5)?.percent(now: 5), 50,
                       "a gateway spend limit counts: past it is paid usage")
    }

    func testPickerPagesAndPicks() {
        let rows = (1...25).map { "row \($0)" }
        var input = ["m", "12"]
        var shown = ""
        let pick = Picker.choose(count: rows.count, row: { rows[$0] }, read: { input.isEmpty ? nil : input.removeFirst() }, write: { shown += $0 })
        XCTAssertEqual(pick, 11)
        XCTAssertTrue(shown.contains(" 1. row 1\n") && shown.contains("20. row 20\n"))
        XCTAssertFalse(shown.contains("row 21"))
        input = [""]
        XCTAssertNil(Picker.choose(count: rows.count, row: { rows[$0] }, read: { input.isEmpty ? nil : input.removeFirst() }, write: { _ in }))
        input = ["30"]
        XCTAssertNil(Picker.choose(count: rows.count, row: { rows[$0] }, read: { input.isEmpty ? nil : input.removeFirst() }, write: { _ in }), "only rows on screen")
    }
}

final class ProfileThresholdTests: XCTestCase {
    func policy(_ l: [String: ProfileLimits], _ change: (inout HopperConfig) -> Void) -> Policy {
        var cfg = HopperConfig()
        cfg.profiles = [profile("a"), profile("b"), profile("c")]
        change(&cfg)
        return Policy(config: cfg, limits: l, now: 1000)
    }

    func testOwnSuggestThresholdMovesEarlier() {
        let l = ["a": limits(75), "b": limits(10), "c": limits(10)]
        XCTAssertEqual(policy(l) { _ in }.evaluate(current: profile("a"), order: [profile("a"), profile("b"), profile("c")], held: false), .none)
        let p = policy(l) { $0.profiles[0].suggestThreshold = 70; $0.profiles[0].hardThreshold = 90 }
        XCTAssertEqual(p.evaluate(current: p.config.profiles[0], order: p.config.profiles, held: false), .suggest(to: "b", percent: 75))
    }

    func testTargetIsMeasuredAgainstItsOwnThreshold() {
        // b is at 60%: room under the global 85, but not under its own 50, so the move goes to c.
        let p = policy(["a": limits(90), "b": limits(60), "c": limits(10)]) { $0.profiles[1].suggestThreshold = 50; $0.profiles[1].hardThreshold = 55 }
        XCTAssertEqual(p.evaluate(current: p.config.profiles[0], order: p.config.profiles, held: false), .suggest(to: "c", percent: 90))
    }

    func testOwnThresholdsMustBeOrdered() {
        var c = HopperConfig()
        c.profiles = [profile("a")]
        c.profiles[0].suggestThreshold = 95
        c.profiles[0].hardThreshold = 90
        XCTAssertThrowsError(try c.save(StatePaths(root: FileManager.default.temporaryDirectory.appendingPathComponent("x-\(UUID())"))))
    }
}
