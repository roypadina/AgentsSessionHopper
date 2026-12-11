import XCTest
@testable import SessionHopperCore

/// Idle guard, integration tier (docs/qa §2.20 IG).
final class GuardIntegrationTests: QACase {
    /// IG-02 (CLI part): the agent's `guard done|wait` set the state and write one event; `guard off|on` keep it.
    func test_IG02_guardDoneAndWaitSetStateNoteAndEvent() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; turn_ok
               "$SESSIONHOPPER_BIN" guard done "tests fixed" > "$T/out-done"
               mark done; wait_file "$T/next"
               "$SESSIONHOPPER_BIN" guard wait "need the key" > "$T/out-wait"; mark waited; nap 3; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("guard done") { h.read("done") != nil }, "the stub never ran guard done") else { return }
        let sid = h.sid
        XCTAssertEqual(h.read("out-done"), "guard: done (tests fixed), checks sent: 0\n")
        XCTAssertEqual(h.events("guard_done", session: sid).first?.detail, "tests fixed")
        let j = try JSONSerialization.jsonObject(with: Data(try h.run(["guard", "status", "--json", "--session", sid]).stdout.utf8)) as? [String: Any]
        XCTAssertEqual(j?["state"] as? String, "done")
        XCTAssertEqual(j?["note"] as? String, "tests fixed")
        XCTAssertTrue(h.sessionFiles(sid).contains("guard"), "the guard file survives for the supervisor")

        XCTAssertTrue(try h.run(["guard", "off", "--session", sid]).stdout.hasPrefix("guard: off (tests fixed)"))
        XCTAssertTrue(try h.run(["guard", "on", "--session", sid]).stdout.hasPrefix("guard: done (tests fixed)"), "on returns to the earlier state")
        try h.write("", "next")
        guard h.must(h.waitFor("guard wait") { h.read("waited") != nil }, "the stub never ran guard wait") else { return }
        XCTAssertEqual(h.events("guard_wait", session: sid).first?.detail, "need the key")
        XCTAssertTrue(try h.run(["guard", "status", "--session", sid]).stdout.hasPrefix("guard: wait (need the key)"))
        let bad = try h.run(["guard", "frobnicate", "--session", sid])
        XCTAssertEqual(bad.code, 1)
        XCTAssertEqual(try h.run(["guard", "status"]).code, 1, "outside a session")
        _ = h.wait(run)
    }

    /// IG-32: `config guard-idle` has a floor of 2, defaults to 20 and round-trips through the `config` output.
    func test_IG32_configGuardIdleFloorDefaultAndRoundTrip() throws {
        XCTAssertTrue(try h.run(["config"]).stdout.contains("idle guard:          on, checks an unfinished session idle for 20 min"))
        let low = try h.run(["config", "guard-idle", "1.5"])
        XCTAssertEqual(low.code, 1)
        XCTAssertTrue(low.stderr.contains("at least 2"), low.stderr)
        XCTAssertEqual(try h.run(["config", "guard-idle", "abc"]).code, 1)
        XCTAssertTrue(try h.run(["config", "guard-idle", "45"]).stdout.contains("idle for 45 min"))
        XCTAssertTrue(try h.run(["config", "guard", "off"]).stdout.contains("idle guard:          off, checks an unfinished session idle for 45 min"))
        XCTAssertTrue(try h.run(["config", "guard", "on"]).stdout.contains("idle guard:          on"))
    }
}
