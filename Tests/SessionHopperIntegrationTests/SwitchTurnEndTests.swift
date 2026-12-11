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

    /// E-01 XFAIL-S: Esc leaves no `Stop`; a move queued afterwards still fires, silently (the user stopped that turn).
    func test_E01_escLeavesNoStopAndALaterMoveStillFires() throws {
        try skipXFailOnLinux()
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; tx interrupt; mark interrupted; nap 6; exit 0;;
            2) boot resume; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([], extraEnv: [QA.busyStale: "0.5"])
        guard h.must(h.waitFor("launch 1 interrupted") { h.read("interrupted") != nil }, "launch 1 never got interrupted") else { return }
        let sid = h.sid
        h.quiet(1)
        let busy = try h.sessionStatus(sid)?["busy"] as? Bool
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        knownBug("E-01", "HookHandler.swift:59-63; Supervisor.swift:238, :260 (busy never clears without a Stop)") {
            XCTAssertEqual(busy, false, "busy stays after Esc")
            h.waitFor("launch 2 within 3 s", timeout: 3) { h.launchCount(session: sid) >= 2 }
            assertSilent(2)
        }
        _ = h.wait(run)
    }

    /// E-02 XFAIL-S: Esc during a turn that already has a queued move (notice delivered): the move fires.
    func test_E02_escDuringATurnWithAQueuedMoveStillFires() throws {
        try skipXFailOnLinux()
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark mid; wait_file "$T/queued"
               emit PostToolUse
               tx interrupt; mark interrupted; nap 6; exit 0;;
            2) boot resume; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([], extraEnv: [QA.busyStale: "0.5"])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        try h.write("", "queued")
        guard h.must(h.waitFor("launch 1 interrupted") { h.read("interrupted") != nil }, "launch 1 never got interrupted") else { return }
        h.must(h.hookOutputs(1, "PostToolUse").contains { $0.contains(HookHandler.agentNotice.prefix(40)) }, "the PostToolUse output lacks the notice")
        knownBug("E-02", "HookHandler.swift:59-63; Supervisor.swift:238, :260") {
            h.waitFor("launch 2 within 3 s", timeout: 3) { h.launchCount(session: sid) >= 2 }
            assertSilent(2)
        }
        _ = h.wait(run)
    }
}
