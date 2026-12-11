import XCTest
@testable import SessionHopperCore

/// M (several sessions, `--all`) scenarios of docs/qa. One scenario file, `ROLE` per session.
final class SwitchMultiSessionTests: QACase {
    /// M-01 GUARD: idle, busy and waiting sessions each move at their own right moment.
    func test_M01_switchAllMovesIdleBusyAndWaitingSessionsAtTheirOwnMoment() throws {
        try h.addProfile("spare")
        try h.limits("spare", five: 99)
        try h.scenario("""
            case "$ROLE" in
            A) case "$SN" in
               1) boot startup; emit UserPromptSubmit; tx user go; turn_ok; mark idle-A; nap 8; exit 0;;
               *) boot resume; mark l2-A; nap 2; exit 0;;
               esac;;
            B) case "$SN" in
               1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark busy-B; wait_file "$T/finish-B"
                  turn_ok; nap 8; exit 0;;
               *) boot resume; mark l2-B; nap 2; exit 0;;
               esac;;
            C) boot startup; mark up-C; nap 2; exit 0;;
            esac
            """)
        let a = try h.start([], extraEnv: ["ROLE": "A"])
        guard h.must(h.waitFor("A idle") { h.read("idle-A") != nil }, "A never went idle") else { return }
        let b = try h.start([], extraEnv: ["ROLE": "B"])
        guard h.must(h.waitFor("B busy") { h.read("busy-B") != nil }, "B never started its turn") else { return }
        let c = try h.start(["--only", "spare"], extraEnv: ["ROLE": "C"])
        guard h.must(h.waitFor("C waiting for spare") {
            ((try? h.status())?["sessions"] as? [[String: Any]])?.contains { $0["waitingUntil"] != nil } ?? false
        }, "C never parked on the full profile") else { return }
        guard let sidA = h.sid(role: "A"), let sidB = h.sid(role: "B") else { XCTFail("HARNESS: A or B wrote no session id"); return }

        let r = try h.run(["switch", "work", "--all"])
        XCTAssertEqual(r.code, 0, r.stderr)
        XCTAssertTrue(r.stdout.contains("3 session(s) move to work when their turn ends."), r.stdout)

        // A: idle, moves at once and silently.
        h.waitFor("A launch 2") { h.launchCount(session: sidA) >= 2 }
        assertSilent(2, session: sidA)
        XCTAssertEqual(h.profileDir(2, session: sidA), h.workDir.path)
        // B: still on launch 1 while its turn runs; moves after turn_ok.
        XCTAssertEqual(h.launchCount(session: sidB), 1, "B moved before its turn ended")
        try h.write("", "finish-B")
        h.waitFor("B launch 2") { h.launchCount(session: sidB) >= 2 }
        XCTAssertTrue(h.hooks(1, session: sidB).contains("Stop"))
        XCTAssertEqual(h.profileDir(2, session: sidB), h.workDir.path)
        // C: its first launch is on work.
        h.waitFor("C first launch") { h.read("up-C") != nil }
        let sidC = h.sid(role: "C")
        XCTAssertNotNil(sidC)
        XCTAssertEqual(h.profileDir(1, session: sidC), h.workDir.path)

        XCTAssertEqual(h.wait(a).code, 0)
        XCTAssertEqual(h.wait(b).code, 0)
        XCTAssertEqual(h.wait(c).code, 0)
    }
}
