import XCTest
@testable import SessionHopperCore

/// Q (queue and pending lifecycle) scenarios of docs/qa.
final class SwitchQueueTests: QACase {
    /// Q-01 GUARD: a confirmed switch on an idle session moves at once, silently.
    func test_Q01_confirmedSwitchOnAnIdleSessionMovesAtOnce() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; turn_ok; mark idle; nap 8; exit 0;;
            2) boot resume; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 idle") { h.read("idle") != nil }, "launch 1 never went idle") else { return }
        let sid = h.sid
        let r = try h.run(["switch", "work", "--session", sid])
        XCTAssertEqual(r.code, 0, r.stderr)
        XCTAssertTrue(r.stdout.contains("when this turn ends"), r.stdout)
        h.waitFor("launch 2") { h.launchCount(session: sid) >= 2 }
        let a = h.argv(2)
        if let i = a?.firstIndex(of: "--resume") { XCTAssertEqual(a?[i + 1], sid) } else { XCTFail("launch 2 has no --resume: \(a ?? [])") }
        XCTAssertEqual(h.profileDir(2), h.workDir.path)
        assertSilent(2)
        let sw = h.events("switch")
        XCTAssertEqual(sw.count, 1)
        XCTAssertEqual(sw.last?.from, "default")
        XCTAssertEqual(sw.last?.to, "work")
        XCTAssertEqual(sw.last?.trigger, "confirm")
        XCTAssertEqual(sw.last?.source, "cli")
        XCTAssertEqual(h.wait(run).code, 0)
    }
}
