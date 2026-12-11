import XCTest
@testable import SessionHopperCore

/// T (turn-end detection) scenarios of docs/qa.
final class SwitchTurnEndTests: QACase {
    /// T-01 GUARD: a turn that has just started (busy newer than the transcript's reply) is never cut by a queued move.
    func test_T01_noMoveWhileATurnHasJustStarted() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; tx user go; tx reply; emit UserPromptSubmit; mark busy1
               wait_file "$T/finish"
               turn_ok; nap 8; exit 0;;
            2) boot resume; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 busy") { h.read("busy1") != nil }, "launch 1 never started its turn") else { return }
        let sid = h.sid
        XCTAssertEqual(try h.run(["switch", "work", "--session", sid]).code, 0)
        h.quiet()
        XCTAssertEqual(h.launchCount(session: sid), 1, "moved while the turn was running")
        XCTAssertFalse(h.hooks(1).contains("Stop"))
        try h.write("", "finish")
        h.waitFor("launch 2 after the turn ended") { h.launchCount(session: sid) >= 2 }
        XCTAssertTrue(h.hooks(1).contains("Stop"), "the move came before Stop")
        XCTAssertEqual(h.profileDir(2), h.workDir.path)
        XCTAssertEqual(h.wait(run).code, 0)
    }
}
