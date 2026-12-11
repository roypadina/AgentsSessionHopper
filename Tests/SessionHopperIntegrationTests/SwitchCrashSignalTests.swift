import XCTest
@testable import SessionHopperCore

/// C (crash, registry), S (signals) and K-03 (kill grace) scenarios of docs/qa.
final class SwitchCrashSignalTests: QACase {
    /// K-03 GUARD: the kill grace is honoured from below: a child that needs 0.5 s to wind down is not killed early.
    func test_K03_theKillGraceIsHonouredFromBelow() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; tx user go; tx reply; emit Stop ',"background_tasks":[]'
               trap 'sleep 0.5; mark term-done; exit 0' TERM
               mark stopped; nap 8; exit 0;;
            2) boot resume; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([], extraEnv: [QA.killGrace: "3"])
        guard h.must(h.waitFor("launch 1 stopped") { h.read("stopped") != nil }, "launch 1 never ended its turn") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        guard h.must(h.waitFor("launch 2 up") { h.read("l2") != nil }, "launch 2 never started") else { return }
        XCTAssertNotNil(h.read("term-done"), "launch 1 was killed before it finished winding down")
        XCTAssertEqual(h.profileDir(2), h.workDir.path)
        _ = h.wait(run)
    }
}
