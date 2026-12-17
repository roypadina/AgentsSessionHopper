import XCTest
@testable import SessionHopperCore

/// A Claude profile that is not logged in has no usage sample, and "usage unknown" must never read as room.
final class SignedOutPolicyTests: XCTestCase {
    let a = profile("a"), b = profile("b")
    let key = Profile(name: "key", dir: "/p/a", exportConfigDir: true, kind: Gateway.anthropic)

    func policy(_ l: [String: ProfileLimits], signedOut: Set<String>, manual: Bool = false, now: Double = 1000) -> Policy {
        var cfg = HopperConfig()
        cfg.profiles = [a, b, key]
        if manual { cfg.gatewayUse = "manual" }
        return Policy(config: cfg, limits: l, now: now, signedOut: signedOut)
    }

    func testANotLoggedInProfileIsNeverPicked() {
        // b has no sample ("usage unknown"); before the fix that was room.
        XCTAssertEqual(policy(["a": limits(99)], signedOut: []).pick([a, b])?.name, "b")
        XCTAssertNil(policy(["a": limits(99)], signedOut: ["b"]).pick([a, b]))
        XCTAssertEqual(policy([:], signedOut: ["a"]).pick([a, b])?.name, "b")
    }

    func testNoResetWaitsForANotLoggedInProfile() {
        let p = policy(["a": limits(99, resets: 5000)], signedOut: ["b"])
        XCTAssertEqual(p.nextRoom([a, b])?.profile.name, "a")
        XCTAssertNil(policy([:], signedOut: ["a", "b"]).nextRoom([a, b]))
    }

    func testManualGatewayStaysClosedWhenTheOnlyRoomyClaudeProfileIsNotLoggedIn() {
        XCTAssertNil(policy(["a": limits(99)], signedOut: ["b"], manual: true).pick([a, b, key]))
        XCTAssertEqual(policy(["a": limits(99)], signedOut: ["b"]).pick([a, b, key])?.name, "key", "gateway last: the key is the fallback")
    }

    func testNoSuggestionPointsAtANotLoggedInProfile() {
        var p = policy(["a": limits(90)], signedOut: ["b"])
        p.config.autoMove = true
        XCTAssertEqual(p.evaluate(current: a, order: [a, b], held: false), .none)
    }
}
