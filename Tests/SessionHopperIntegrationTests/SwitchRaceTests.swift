import XCTest
@testable import SessionHopperCore

/// X (concurrency and races) and K-02 (hook speed) scenarios of docs/qa.
final class SwitchRaceTests: QACase {
    /// K-02 GUARD: the hook command stays fast: twenty hooks with a pending move take under 2 s (Claude Code gives each 10 s).
    func test_K02_theHookCommandStaysFast() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark mid; wait_file "$T/queued"
               mark k0
               for i in $(seq 1 20); do
                 printf '{"hook_event_name":"PostToolUse","session_id":"%s"}' "$SID" | "$SESSIONHOPPER_BIN" hook > /dev/null
               done
               mark k1; nap 3; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        h.must(h.waitFor("the pending move") { h.sessionFiles(sid).contains("pending") }, "no pending move")
        try h.write("", "queued")
        guard h.must(h.waitFor("the twenty hooks") { h.read("k1") != nil }, "the hooks never finished") else { return }
        guard let k0 = h.markTime("k0"), let k1 = h.markTime("k1") else { XCTFail("HARNESS: no k0/k1 marks"); return }
        XCTAssertLessThan(k1.timeIntervalSince(k0), 2, "twenty hooks took too long")
        _ = h.wait(run)
    }
}
