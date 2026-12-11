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
        XCTAssertNotNil(h.prompt(2), "no continue prompt after the wind-down notice")
        assertResumed(2, .windDown)
        _ = h.wait(run)
    }

    /// W-04 XFAIL-C: subagent hooks come first; the notice must reach the main agent, then the move resumes with a prompt.
    func test_W04_subagentHooksDoNotConsumeTheNotice() throws {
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
        for o in h.hookOutputs(1, "sub:PostToolUse") {
            XCTAssertTrue(o.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty, "a subagent got output: \(o.prefix(80))")
        }
        XCTAssertTrue(h.hookOutputs(1, "PostToolUse").first?.contains(HookHandler.agentNotice.prefix(40)) ?? false, "the main agent never got the notice")
        XCTAssertNotNil(h.prompt(2), "no continue prompt after the wind-down notice")
        assertResumed(2, .windDown)
        _ = h.wait(run)
    }

    private let jobB1 = #"{"id":"b1","type":"subagent","status":"running","description":"beta-task"}"#

    /// R-02 XFAIL-S: an owed prompt survives a relaunch that never started a turn.
    func test_R02_owedPromptSurvivesARelaunchThatStartedNoTurn() throws {
        try h.addProfile("spare")
        try h.scenario("""
            case "$SN" in
            1) boot startup; tx user go; tx reply; emit Stop ',"background_tasks":[\(jobB1)]'; mark stopped; nap 8; exit 0;;
            2) mark l2; nap 8; exit 0;;
            3) boot resume; submit_owed; mark l3; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 stopped") { h.read("stopped") != nil }, "launch 1 never ended its turn") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--now", "--session", sid]).code == 0, "first switch failed")
        guard h.must(h.waitFor("launch 2 up") { h.read("l2") != nil }, "launch 2 never started") else { return }
        guard h.must(h.prompt(2)?.contains("b1") ?? false, "launch 2 did not get the prompt listing b1") else { return }
        h.must(try h.run(["switch", "spare", "--now", "--session", sid]).code == 0, "second switch failed")
        guard h.waitFor("launch 3 up", { h.read("l3") != nil }) else { return }
        XCTAssertNotNil(h.prompt(3), "launch 3 is silent: the owed prompt was lost")
        XCTAssertTrue(h.prompt(3)?.contains("b1") ?? false, "launch 3 does not list b1")
        _ = h.wait(run)
    }

    /// R-02b GUARD (F4 review): an owed prompt that launch 2 took (and whose turn finished) is not sent again at the next move.
    func test_R02b_takenPromptIsNotResent() throws {
        try h.addProfile("spare")
        try h.scenario("""
            case "$SN" in
            1) boot startup; tx user go; tx reply; emit Stop ',"background_tasks":[\(jobB1)]'; mark stopped; nap 8; exit 0;;
            2) boot resume; submit_owed; tx reply; emit Stop; mark l2; nap 8; exit 0;;
            3) boot resume; mark l3; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([], extraEnv: [QA.turnWatchdog: "1"])
        guard h.must(h.waitFor("launch 1 stopped") { h.read("stopped") != nil }, "launch 1 never ended its turn") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--now", "--session", sid]).code == 0, "first switch failed")
        guard h.must(h.waitFor("launch 2 up") { h.read("l2") != nil }, "launch 2 never started") else { return }
        guard h.must(h.prompt(2)?.contains("b1") ?? false, "launch 2 did not get the prompt listing b1") else { return }
        h.must(try h.run(["switch", "spare", "--now", "--session", sid]).code == 0, "second switch failed")
        guard h.waitFor("launch 3 up", { h.read("l3") != nil }) else { return }
        XCTAssertNil(h.prompt(3), "launch 3 got the prompt launch 2 already took")
        Thread.sleep(forTimeInterval: 2)
        XCTAssertTrue(h.events(QA.evStalled, session: sid).isEmpty, "a stalled event for a relaunch that owed nothing")
        _ = h.wait(run)
    }

    /// R-03 XFAIL-S: same, when Claude Code closed the dangling turn with "No response requested.".
    func test_R03_owedPromptSurvivesANoResponseRequestedRecord() throws {
        try h.addProfile("spare")
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; tx tool_result; mark mid; nap 8; exit 0;;
            2) boot resume; tx no_response; mark l2; nap 8; exit 0;;
            3) boot resume; submit_owed; mark l3; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--now", "--session", sid]).code == 0, "first switch failed")
        guard h.must(h.waitFor("launch 2 up") { h.read("l2") != nil }, "launch 2 never started") else { return }
        guard h.must(h.prompt(2)?.contains(QA.cutMarker) ?? false, "launch 2 got no cut prompt") else { return }
        h.must(try h.run(["switch", "spare", "--now", "--session", sid]).code == 0, "second switch failed")
        guard h.waitFor("launch 3 up", { h.read("l3") != nil }) else { return }
        XCTAssertNotNil(h.prompt(3), "launch 3 is silent: the owed prompt was lost")
        _ = h.wait(run)
    }

    /// R-04 XFAIL-C: a relaunch that owes a prompt and starts no turn is reported as stalled.
    func test_R04_relaunchThatOwesAPromptAndStartsNoTurnIsStalled() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark mid; nap 8; exit 0;;
            2) mark l2; nap 6; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([], extraEnv: [QA.turnWatchdog: "1"])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--now", "--session", sid]).code == 0, "switch failed")
        guard h.must(h.waitFor("launch 2 up") { h.read("l2") != nil }, "launch 2 never started") else { return }
        h.waitFor("stalled event within 3 s", timeout: 3) { !h.events(QA.evStalled, session: sid).isEmpty }
        let e = h.events(QA.evStalled, session: sid).last
        XCTAssertEqual(e?.detail, "no_turn")
        XCTAssertTrue([e?.from, e?.to].contains("work"), "event names no profile: \(String(describing: e))")
        XCTAssertNotNil((try? h.sessionStatus(sid))??[QA.stalledSince], "status --json has no stalledSince")
        XCTAssertTrue(((try? h.run(["status"]))?.stdout ?? "").contains("stalled"), "plain status does not say stalled")
        _ = h.wait(run)
    }

    /// W-06 GUARD: a park needs no continue prompt when nothing was cut (the agent was never told to stop early).
    func test_W06_aParkNeedsNoContinuePrompt() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use
               usage_at 98 $(in_s 3); wait_file "$(sf pending)"
               emit PostToolUse; mark noticed
               tx tool_result; turn_ok; nap 8; exit 0;;
            2) boot resume; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start(["--only", "default"], extraEnv: [QA.resetSlack: "0"])
        guard h.must(h.waitFor("launch 1 showed the park line") { h.read("noticed") != nil }, "launch 1 never reached the notice") else { return }
        let sid = h.sid
        h.must(h.hookOutputs(1, "PostToolUse").contains { $0.contains("past its limit threshold") }, "the park notice was not shown")
        guard h.must(h.waitFor("launch 2 after the park") { h.read("l2") != nil }, "the session never came back after the park") else { return }
        h.must(!h.events("park", session: sid).isEmpty, "no park event")
        assertSilent(2)
        _ = h.wait(run)
    }
}
