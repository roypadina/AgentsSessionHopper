import XCTest
@testable import SessionHopperCore

/// W (wind-down notice) and R (resume prompt) scenarios of docs/qa. Scenario text: one test per ID.
final class SwitchResumeTests: QACase {
    /// R-01 GUARD: cut-in mid-turn resumes with the cut prompt, and the turn starts. Reference for `assertResumed(.cut)`.
    func test_R01_cutInMidTurnSendsThePromptAndTheTurnStarts() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark mid; nap 8; exit 0;;
            2) boot resume; submit_owed; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        let r = try h.run(["switch", "work", "--now", "--session", sid])
        XCTAssertEqual(r.code, 0, r.stderr)
        guard h.waitFor("launch 2 up", timeout: 10, { h.read("l2") != nil }) else { return }
        assertResumed(2, .cut)
        XCTAssertTrue(h.prompt(2)?.hasPrefix("[sessionhopper] This conversation was moved") ?? false, "\(h.prompt(2) ?? "nil")")
        XCTAssertTrue(h.sessionFiles(sid).contains("busy"), "the engine sees the resumed turn as busy")
        XCTAssertEqual(h.profileDir(2), h.workDir.path)
        let sw = h.events("switch")
        XCTAssertEqual(sw.last?.trigger, "now")
        XCTAssertEqual(sw.last?.to, "work")
        XCTAssertEqual(h.wait(run).code, 0)
    }

    /// W-02 GUARD: no notice was delivered before the turn ended, so the idle resume is silent.
    func test_W02_noNoticeDeliveredMeansASilentResume() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark mid; wait_file "$T/queued"
               [ -e "$(sf warned)" ] && mark warned-seen
               tx tool_result; turn_ok; nap 8; exit 0;;
            2) boot resume; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        let r = try h.run(["switch", "work", "--session", sid])
        XCTAssertEqual(r.code, 0, r.stderr)
        try h.write("", "queued")
        guard h.waitFor("launch 2 up", { h.read("l2") != nil }) else { return }
        h.must(h.read("warned-seen") == nil, "a hook delivered the notice before the turn ended")
        assertSilent(2)
        XCTAssertEqual(h.wait(run).code, 0)
    }

    /// W-01 XFAIL-C: notice delivered, the agent ends its turn, the move happens: today no prompt, the agent idles.
    func test_W01_noticeThenTurnEndSendsAContinuePrompt() throws {
        try skipXFailOnLinux()
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark mid; wait_file "$T/queued"
               emit PostToolUse
               [ -e "$(sf warned)" ] && mark warned-seen
               tx tool_result; turn_ok; nap 8; exit 0;;
            2) boot resume; submit_owed; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        XCTAssertEqual(try h.run(["switch", "work", "--session", sid]).code, 0)
        try h.write("", "queued")
        guard h.waitFor("launch 2 up", { h.read("l2") != nil }) else { return }
        h.must(h.read("warned-seen") != nil, "the notice was not delivered")
        h.must(h.hookOutputs(1, "PostToolUse").contains { $0.contains(HookHandler.agentNotice.prefix(40)) }, "the PostToolUse output lacks the notice")
        knownBug("W-01", "HookHandler.swift:19-25; Supervisor.swift:180; LaunchPlan.swift:98-99") {
            XCTAssertNotNil(h.prompt(2), "no continue prompt after the wind-down notice")
            assertResumed(2, .windDown)
        }
        _ = h.wait(run)
    }

    /// W-04 XFAIL-C: subagent hooks come first; the notice must reach the main agent, then the move resumes with a prompt.
    func test_W04_subagentHooksDoNotConsumeTheNotice() throws {
        try skipXFailOnLinux()
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark mid; wait_file "$T/queued"
               emit_sub PostToolUse; emit_sub PostToolUse; emit_sub PostToolUse
               emit PostToolUse
               tx tool_result; turn_ok; nap 8; exit 0;;
            2) boot resume; submit_owed; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        XCTAssertEqual(try h.run(["switch", "work", "--session", sid]).code, 0)
        try h.write("", "queued")
        guard h.waitFor("launch 2 up", { h.read("l2") != nil }) else { return }
        h.must(h.hookOutputs(1, "sub:PostToolUse").count == 3, "the three subagent hooks did not run")
        h.must(h.hookOutputs(1, "PostToolUse").count == 1, "the main PostToolUse did not run")
        knownBug("W-04", "HookHandler.swift:19-25 (notice goes to the first PostToolUse, whoever it is)") {
            for o in h.hookOutputs(1, "sub:PostToolUse") {
                XCTAssertTrue(o.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty, "a subagent got output: \(o.prefix(80))")
            }
            XCTAssertTrue(h.hookOutputs(1, "PostToolUse").first?.contains(HookHandler.agentNotice.prefix(40)) ?? false, "the main agent never got the notice")
            XCTAssertNotNil(h.prompt(2), "no continue prompt after the wind-down notice")
            assertResumed(2, .windDown)
        }
        _ = h.wait(run)
    }
}
