import XCTest
@testable import SessionHopperCore

/// P (docs/qa §2.21): the engine's move questions follow the usage they were asked about.
final class SuggestionIntegrationTests: QACase {
    private func fill(_ pct: Double) throws { for p in ["default", "work"] { try h.limits(p, five: pct) } }

    /// P-05: an API-key session whose subscription has room is asked to go back up ("better", no usage figure); the question is
    /// withdrawn when the subscription fills up, comes back when it has room again, and a "Not now" holds until then.
    func test_P05_goBackUpSuggestionIsWithdrawnWhenTheTargetFillsUpAndNotNowHolds() throws {
        try h.addGateway("api")
        try fill(92)
        try h.scenario("""
            case "$SN" in
            1) boot startup; prompt_as human "x"; turn_ok; mark up; nap 40; exit 0;;
            *) boot resume; mark l2; nap 60; exit 0;;
            esac
            """)
        let run = try h.start([], extraEnv: [QA.userTargetGrace: "0"])
        guard h.must(h.waitFor("launch 1") { h.read("up") != nil }, "launch 1 never came up") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "api", "--now", "--session", sid]).code == 0, "switch failed")
        guard h.must(h.waitFor("launch 2 on the API-key profile") { h.read("l2") != nil }, "launch 2 never started") else { return }
        func suggestion() -> [String: Any]? { FileIO.jsonObject(FileIO.read(h.state.appendingPathComponent("sessions/\(sid).suggest"))) }
        func suggested() -> Bool { suggestion() != nil }
        h.quiet(2)
        XCTAssertFalse(suggested(), "the subscription is over its suggest threshold: nothing to ask")

        try fill(20)
        guard h.must(h.waitFor("the go-back-up question") { suggested() }, "no suggestion with room on the subscription") else { return }
        XCTAssertEqual(suggestion()?["reason"] as? String, "better")
        XCTAssertEqual(suggestion()?["to"] as? String, "default")
        XCTAssertEqual(suggestion()?["detail"] as? String, "pay per use")
        XCTAssertTrue(try h.run(["status"]).stdout.contains("default has room again"), "status words")

        try fill(92)
        XCTAssertTrue(h.waitFor("the question to be withdrawn") { !suggested() }, "a stale question stayed on screen")

        try fill(20)
        guard h.must(h.waitFor("the question again") { suggested() }, "no suggestion when it has room again") else { return }
        // Not now
        var dismissed = try XCTUnwrap(FileIO.decode(Suggestion.self, from: h.state.appendingPathComponent("sessions/\(sid).suggest")))
        dismissed.dismissed = true
        try FileIO.encode(dismissed, to: h.state.appendingPathComponent("sessions/\(sid).suggest"))
        h.quiet(4)
        XCTAssertEqual(suggestion()?["dismissed"] as? Bool, true, "a dismissed question was asked again")
        try fill(92)
        XCTAssertTrue(h.waitFor("the dismissed question to be withdrawn too") { !suggested() })
        kill(run.process.processIdentifier, SIGTERM)
        _ = h.wait(run)
    }
}
