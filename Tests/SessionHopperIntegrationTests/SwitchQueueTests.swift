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

    /// Reads the session's `pending` object from `status --json`.
    private func pending(_ h: Harness, _ sid: String) throws -> (session: [String: Any]?, pending: [String: Any]?) {
        let s = try h.sessionStatus(sid)
        return (s, s?["pending"] as? [String: Any])
    }

    /// Q-02 XFAIL-C: every queued move is logged when it is queued (CLI and engine), and a cancelled one says why.
    func test_Q02_everyQueuedMoveIsLoggedWhenItIsQueued() throws {
        try skipXFailOnLinux()
        let busy = """
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark mid; nap 6; exit 0;;
            *) exit 0;;
            esac
            """
        // (a) a confirmed move from the CLI, then a cancel.
        try h.scenario(busy)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        h.must(try pending(h, sid).pending != nil, "the move was not queued")
        // (b) the engine queues one on its own: auto-move, a busy turn, `default` at 90%.
        let h2 = try Harness()
        defer { h2.cleanup() }
        try h2.config { $0.autoMove = true }
        try h2.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; usage_at 90 4102444800; mark mid; nap 6; exit 0;;
            *) exit 0;;
            esac
            """)
        let run2 = try h2.start([])
        guard h2.must(h2.waitFor("launch 1 mid-turn (b)") { h2.read("mid") != nil }, "launch 1 never got mid-turn (b)") else { return }
        let sid2 = h2.sid
        knownBug("Q-02", "Session.swift:93-95; Supervisor.swift:153, :305, :310, :344 (a move is logged only when it executes)") {
            h.waitFor("queued event (cli) within 1 s", timeout: 1) { !h.events(QA.evQueued, session: sid).isEmpty }
            let q = h.events(QA.evQueued, session: sid).last
            XCTAssertEqual(q?.to, "work")
            XCTAssertEqual(q?.trigger, "confirm")
            XCTAssertEqual(q?.source, "cli")
            XCTAssertEqual(h.launchCount(session: sid), 1, "the queued event must come before the move")
            h2.waitFor("queued event (engine) within 1 s", timeout: 1) { !h2.events(QA.evQueued, session: sid2).isEmpty }
            let q2 = h2.events(QA.evQueued, session: sid2).last
            XCTAssertEqual(q2?.to, "work")
            XCTAssertEqual(q2?.trigger, "auto")
            XCTAssertEqual(q2?.source, "engine")
            h.must((try? h.run(["switch", "--cancel", "--session", sid]))?.code == 0, "cancel failed")
            h.waitFor("cancelled event within 1 s", timeout: 1) { !h.events(QA.evCancelled, session: sid).isEmpty }
            XCTAssertEqual(h.events(QA.evCancelled, session: sid).last?.detail, "user")
        }
        _ = h.wait(run)
        _ = h2.wait(run2)
    }

    /// Q-03 XFAIL-C: a waiting move says what it waits for, since when, and plain `status` says it too.
    func test_Q03_aWaitingMoveSaysWhatItWaitsFor() throws {
        try skipXFailOnLinux()
        // (a) waiting on a running job.
        try h.scenario("""
            case "$SN" in
            1) boot startup; tx user go; tx reply
               emit Stop ',"background_tasks":[{"id":"a1","type":"subagent","status":"running","description":"alpha-task"}]'
               mark stopped; nap 6; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([], extraEnv: [QA.jobWait: "60"])
        guard h.must(h.waitFor("launch 1 stopped") { h.read("stopped") != nil }, "launch 1 never ended its turn") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        let a = try pending(h, sid)
        let plain = try h.run(["status"]).stdout
        // (b) waiting on a busy turn.
        let h2 = try Harness()
        defer { h2.cleanup() }
        try h2.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark mid; nap 6; exit 0;;
            *) exit 0;;
            esac
            """)
        let run2 = try h2.start([])
        guard h2.must(h2.waitFor("launch 1 mid-turn (b)") { h2.read("mid") != nil }, "launch 1 never got mid-turn (b)") else { return }
        let sid2 = h2.sid
        h2.must(try h2.run(["switch", "work", "--session", sid2]).code == 0, "switch failed (b)")
        let b = try pending(h2, sid2)
        knownBug("Q-03", "main.swift:196 (\"moving to work at turn end\": no age, no reason)") {
            XCTAssertEqual(a.pending?["to"] as? String, "work")
            XCTAssertNotNil(a.session?[QA.pendingSince], "no pendingSince")
            XCTAssertEqual(a.session?[QA.waitingOn] as? String, "jobs")
            XCTAssertTrue(plain.contains("waiting") && (plain.contains("a1") || plain.contains("alpha-task")), "plain status: \(plain)")
            XCTAssertEqual(b.pending?["to"] as? String, "work")
            XCTAssertNotNil(b.session?[QA.pendingSince], "no pendingSince (turn)")
            XCTAssertEqual(b.session?[QA.waitingOn] as? String, "turn")
        }
        _ = h.wait(run)
        _ = h2.wait(run2)
    }
}
