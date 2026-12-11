import XCTest
@testable import SessionHopperCore

/// X (concurrency and races) and K-02 (hook speed) scenarios of docs/qa.
final class SwitchRaceTests: QACase {
    private var spareDir: String { h.home.appendingPathComponent(".claude-spare").path }

    /// Idle session whose launch 1 ends slowly on TERM (marks `term-seen-<s8>-1`): a window in which the move is in flight.
    private func inFlight() throws -> (run: Harness.Running, sid: String)? {
        try h.addProfile("spare")
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; turn_ok; slow_exit; mark idle; nap 12; exit 0;;
            2) boot resume; mark l2; nap 8; exit 0;;
            3) boot resume; mark l3; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 idle") { h.read("idle") != nil }, "launch 1 never went idle") else { return nil }
        let sid = h.sid
        guard h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch work failed"),
              h.must(h.waitFor("launch 1 saw TERM") { h.read("term-seen-\(sid.prefix(8))-1") != nil }, "the move never reached launch 1") else { return nil }
        return (run, sid)
    }

    /// X-01 GUARD: two switches before the turn ends: the last target wins, one relaunch.
    func test_X01_theLastOfTwoSwitchesWins() throws {
        try h.addProfile("spare")
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark mid; wait_file "$T/go"; turn_ok; nap 8; exit 0;;
            2) boot resume; mark l2; nap 3; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch work failed")
        h.must(try h.run(["switch", "spare", "--session", sid]).code == 0, "switch spare failed")
        try h.write("", "go")
        h.waitFor("launch 2") { h.launchCount(session: sid) >= 2 }
        XCTAssertEqual(h.profileDir(2, session: sid), spareDir, "launch 2 is not on spare")
        h.quiet()
        XCTAssertEqual(h.launchCount(session: sid), 2, "more than one relaunch")
        XCTAssertEqual(h.events("switch").count, 1, "switch events: \(h.events("switch").map { $0.to ?? "?" })")
        _ = h.wait(run)
    }

    /// X-02 XFAIL-S: a switch requested while a move is in flight is executed afterwards or refused, never dropped.
    func test_X02_aSwitchDuringAMoveIsNotDropped() throws {
        try skipXFailOnLinux()
        guard let (run, sid) = try inFlight() else { return }
        let r = try h.run(["switch", "spare", "--session", sid])
        knownBug("X-02", "exit 0, then the relaunch wipes the pending move (Supervisor.swift:187)") {
            if r.code == 0 {
                h.waitFor("launch 3 on spare", timeout: 5) { h.launchCount(session: sid) >= 3 }
                XCTAssertEqual(h.profileDir(3, session: sid), spareDir, "exit 0 but the move to spare never happened: \(r.stdout)")
            }
        }
        _ = h.wait(run)
    }

    /// X-03 XFAIL-S: `switch --cancel` during an in-flight move does not claim success while the move still happens.
    func test_X03_cancelDuringAMoveDoesNotClaimSuccess() throws {
        try skipXFailOnLinux()
        guard let (run, sid) = try inFlight() else { return }
        let r = try h.run(["switch", "--cancel", "--session", sid])
        h.quiet(3)
        let moved = h.launchCount(session: sid) >= 2 && h.profileDir(2, session: sid) == h.workDir.path
        knownBug("X-03", "pending stays on disk while end() waits for the child, so cancel prints Cancelled (Supervisor.swift:238-244; Session.swift:103-111)") {
            XCTAssertFalse(r.stdout.contains("Cancelled") && moved, "said Cancelled, yet launch 2 runs on work: \(r.stdout)")
        }
        _ = h.wait(run)
    }

    /// X-04 GUARD: many hooks at once with a queued move.
    func test_X04_manyHooksAtOnceWithAQueuedMove() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark mid; wait_file "$T/go"
               for i in $(seq 1 20); do
                 ( printf '{"hook_event_name":"PostToolUse","session_id":"%s"}' "$SID" | "$SESSIONHOPPER_BIN" hook > "$T/x04-out-$i"; echo $? > "$T/x04-rc-$i" ) &
               done
               wait; mark done; nap 6; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        h.must(h.sessionFiles(sid).contains("pending"), "no pending move")
        try h.write("", "go")
        guard h.must(h.waitFor("the 20 hooks") { h.read("done") != nil }, "the hooks never finished") else { return }
        let rcs = (1...20).map { h.read("x04-rc-\($0)")?.trimmingCharacters(in: .whitespacesAndNewlines) }
        XCTAssertEqual(rcs, Array(repeating: "0", count: 20), "hook exit codes")
        let outs = (1...20).compactMap { h.read("x04-out-\($0)") }
        XCTAssertTrue(outs.contains { $0.contains(HookHandler.agentNotice.prefix(40)) }, "no hook output holds the notice")
        XCTAssertTrue(h.sessionFiles(sid).contains("warned"))
        _ = h.wait(run)
    }

    /// X-05 GUARD: cancelling an engine-queued move says that the engine may queue it again.
    func test_X05_cancelOfAnEngineMoveSaysItMayComeBack() throws {
        try h.config { $0.autoMove = true }
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; usage_at 90 4102444800; mark mid; nap 6; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        guard h.must(h.waitFor("the engine queued a move") { h.sessionFiles(sid).contains("pending") }, "no engine move queued") else { _ = h.wait(run); return }
        let r = try h.run(["switch", "--cancel", "--session", sid])
        XCTAssertEqual(r.code, 0, r.stderr)
        XCTAssertTrue(r.stdout.contains("may queue it again"), r.stdout)
        XCTAssertTrue(r.stdout.contains("sessionhopper hold on"), r.stdout)
        _ = h.wait(run)
    }

    /// X-06 GUARD: a limit stop while a confirmed move waits: it leaves at once with the limit prompt, source stays cli.
    func test_X06_aLimitStopWhileAMoveWaitsLeavesWithTheLimitPrompt() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark mid; wait_file "$T/go"; turn_fail rate_limit; nap 8; exit 0;;
            2) boot resume; submit_owed; mark l2; nap 3; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        try h.write("", "go")
        guard h.waitFor("launch 2", { h.read("l2") != nil }) else { _ = h.wait(run); return }
        assertResumed(2, .limit, session: sid)
        XCTAssertEqual(h.profileDir(2, session: sid), h.workDir.path)
        XCTAssertEqual(h.events("switch").last?.source, "cli", "the event lost its cli source")
        _ = h.wait(run)
    }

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
