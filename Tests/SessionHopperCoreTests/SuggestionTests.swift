import XCTest
@testable import SessionHopperCore

/// P: the engine's move questions (docs/qa §2.21): which wording, withdrawn when stale, dismissed ones stay dismissed.
final class SuggestionTests: QACase {
    let plan = profile("plan"), fallback = profile("fallback")
    let api = Profile(name: "api", dir: "/p/api", exportConfigDir: true, kind: Gateway.anthropic, keyFile: "/k")

    func policy(_ l: [String: ProfileLimits], order: [Profile], now: Double = 1000) -> Policy {
        var cfg = HopperConfig()
        cfg.profiles = order
        return Policy(config: cfg, limits: l, now: now)
    }

    func s(to: String?, reason: String = "threshold", dismissed: Bool = false) -> Suggestion {
        var x = Suggestion(from: "api", to: to, percent: 0, reason: reason)
        x.dismissed = dismissed
        return x
    }

    /// P-01: what the engine does with the open question.
    func test_P01_planKeepsReplacesWithdrawsAndNeverTouchesLimitStops() {
        XCTAssertEqual(Suggestion.plan(old: nil, new: s(to: "plan")), .write(s(to: "plan")))
        XCTAssertEqual(Suggestion.plan(old: nil, new: nil), .keep)
        XCTAssertEqual(Suggestion.plan(old: s(to: "plan"), new: s(to: "plan")), .keep, "the same question stays as it is")
        XCTAssertEqual(Suggestion.plan(old: s(to: "plan", dismissed: true), new: s(to: "plan")), .keep, "a Not now holds")
        XCTAssertEqual(Suggestion.plan(old: s(to: "plan", dismissed: true), new: s(to: "other")), .write(s(to: "other")), "another target is a new question")
        XCTAssertEqual(Suggestion.plan(old: s(to: "plan", reason: "threshold"), new: s(to: "plan", reason: Suggestion.better)), .write(s(to: "plan", reason: Suggestion.better)))
        XCTAssertEqual(Suggestion.plan(old: s(to: nil, dismissed: true), new: s(to: "plan")), .keep, "a dismissed question without a target covers every target")
        for r in ["threshold", "paused", Suggestion.better] {
            XCTAssertEqual(Suggestion.plan(old: s(to: "plan", reason: r), new: nil), .remove, "\(r): the policy no longer asks")
            XCTAssertEqual(Suggestion.plan(old: s(to: "plan", reason: r, dismissed: true), new: nil), .remove)
        }
        for r in ["limit", "login"] {
            XCTAssertEqual(Suggestion.plan(old: s(to: "plan", reason: r), new: nil), .keep, "\(r) belongs to its stop")
            XCTAssertEqual(Suggestion.plan(old: s(to: "plan", reason: r), new: s(to: "x")), .keep)
        }
    }

    /// P-02: going back up is `better`; near the limit with a peer is not; a target that filled up is no suggestion at all.
    func test_P02_goingBackUpIsBetterAndOnlyWhileTheTargetHasRoom() {
        let order = [plan, api]
        let low = policy(["plan": limits(20)], order: order)
        guard case .suggest(let to, _) = low.evaluate(current: api, order: order, held: false) else { return XCTFail("no go-back-up suggestion") }
        XCTAssertEqual(to, "plan")
        XCTAssertTrue(low.isBetter("plan", than: api, order: order))
        XCTAssertEqual(low.slotKind(api), "pay per use")
        XCTAssertEqual(policy(["plan": limits(92)], order: order).evaluate(current: api, order: order, held: false), .none, "filled up meanwhile: nothing to ask")
        // a peer of the same priority near its limit is a usage warning, not "better"
        let peers = [plan, fallback]
        let near = policy(["plan": limits(90), "fallback": limits(10)], order: peers)
        guard case .suggest(let t2, _) = near.evaluate(current: plan, order: peers, held: false) else { return XCTFail("no peer suggestion") }
        XCTAssertEqual(t2, "fallback")
        XCTAssertFalse(near.isBetter("fallback", than: plan, order: peers))
        XCTAssertEqual(near.slotKind(plan), "fallback")
    }

    /// P-03: the words: no usage figure, the display of both profiles, what the current slot is.
    func test_P03_betterWordsNameBothProfilesAndNoUsageFigure() {
        var x = Suggestion(from: "api", to: "plan", percent: 0, reason: Suggestion.better, detail: "pay per use")
        let hook = HookHandler.suggestionText(x)
        XCTAssertEqual(hook, "[sessionhopper] plan has room again. This session runs on api (pay per use).")
        XCTAssertFalse(hook.contains("%") || hook.contains("near its usage limit"))
        x.detail = nil
        XCTAssertTrue(HookHandler.suggestionText(x).contains("(fallback)"))
        // an ordinary suggestion still says what it did
        XCTAssertTrue(HookHandler.suggestionText(Suggestion(from: "plan", to: "fallback", percent: 90, reason: "threshold")).contains("near its usage limit (90%)"))
    }
}
