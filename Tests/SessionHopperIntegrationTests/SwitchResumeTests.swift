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

    /// W-08 GUARD: a cancelled move forgets the wind-down notice, so a later idle move resumes silently.
    /// (a) `hold on` drops an engine-queued move; (b) a queued move to the session's own profile is dropped as stale.
    func test_W08_cancelledMoveClearsWindDownMarker() throws {
        for variant in ["hold", "stale"] {
            let h = try Harness()
            defer { h.cleanup() }
            if variant == "hold" { try h.config { $0.autoMove = true } }
            try h.scenario("""
                case "$SN" in
                1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; \(variant == "hold" ? "usage_at 90 4102444800;" : "") mark mid
                   wait_file "$T/go"; emit PostToolUse; mark notified
                   wait_file "$T/finish"; turn_ok; mark ended; nap 12; exit 0;;
                2) boot resume; mark l2; nap 2; exit 0;;
                *) exit 0;;
                esac
                """)
            let run = try h.start([])
            guard h.must(h.waitFor("launch 1 mid-turn (\(variant))") { h.read("mid") != nil }, "launch 1 never got mid-turn (\(variant))") else { return }
            let sid = h.sid
            if variant == "stale" {
                try FileIO.encode(PendingMove(to: "default", trigger: "auto", source: "engine"), to: h.state.appendingPathComponent("sessions/\(sid).pending"))
            }
            guard h.must(h.waitFor("a queued move (\(variant))") { h.sessionFiles(sid).contains("pending") }, "no queued move (\(variant))") else { return }
            try h.write("", "go")
            guard h.must(h.waitFor("notice delivered (\(variant))") { h.read("notified") != nil }, "the notice hook never ran (\(variant))"),
                  h.must(h.sessionFiles(sid).contains("warned"), "no warned file after the notice (\(variant))") else { return }
            if variant == "hold" {
                XCTAssertEqual(try h.run(["hold", "on", "--session", sid]).code, 0)
                XCTAssertFalse(h.sessionFiles(sid).contains("warned"), "hold left the wind-down marker")
            }
            try h.write("", "finish")
            guard h.must(h.waitFor("turn ended (\(variant))") { h.read("ended") != nil }, "launch 1 never ended its turn (\(variant))") else { return }
            h.quiet()
            XCTAssertFalse(h.sessionFiles(sid).contains("warned"), "\(variant): the wind-down marker survived the cancelled move")
            XCTAssertEqual(h.launchCount(session: sid), 1, "\(variant): moved")
            if variant == "hold" { XCTAssertEqual(try h.run(["hold", "off", "--session", sid]).code, 0) }
            _ = try h.run(["switch", "work", "--now", "--session", sid])
            guard h.waitFor("launch 2 up (\(variant))", { h.read("l2") != nil }) else { return }
            // Local harness, so not assertSilent (it reads the class's own `h`).
            XCTAssertFalse(h.argv(2, session: sid)?.contains { $0.hasPrefix("[sessionhopper]") } ?? true, "\(variant): launch 2 carries a prompt: \(h.prompt(2, session: sid) ?? "nil")")
            XCTAssertNil(h.read("submitted-\(sid.prefix(8))-2"), "\(variant): launch 2 started a turn")
            _ = h.wait(run)
        }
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

    // MARK: - B10: resume rest

    /// R-05 DECISION: a stalled relaunch is retried once, then sent back, then left alone with an alert (PD-4).
    func test_R05_stalledRelaunchIsRetriedOnceThenSentBack() throws {
        try skipXFailOnLinux()
        try h.scenario("""
            [ "$SN" -ge 6 ] && exit 0
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark mid; nap 15; exit 0;;
            4) boot resume; submit_owed; mark l4; nap 3; exit 0;;
            *) mark "l$SN"; nap 15; exit 0;;
            esac
            """)
        let run = try h.start([], extraEnv: [QA.turnWatchdog: "1", QA.startWatchdog: "1"])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--now", "--session", sid]).code == 0, "switch failed")
        guard h.must(h.waitFor("launch 2 up") { h.read("l2") != nil }, "launch 2 never started") else { return }
        h.must(h.prompt(2) != nil, "launch 2 carries no prompt")
        knownBug("R-05", "Supervisor.swift (no retry or fallback for a stalled relaunch; PD-4 not implemented)") {
            h.waitFor("retry and fallback launches", timeout: 8) { h.launchCount(session: sid) >= 4 }
            h.quiet()
            XCTAssertEqual(h.launchCount(session: sid), 4, "launches: \(h.launchCount(session: sid))")
            let dirs = (1...4).map { h.profileDir($0, session: sid) ?? "default" }
            XCTAssertEqual(dirs, ["default", h.workDir.path, h.workDir.path, "default"], "\(dirs)")
            for n in 2...4 { XCTAssertNotNil(h.prompt(n, session: sid), "relaunch \(n) lost the prompt") }
            XCTAssertEqual(h.events(QA.evStalled, session: sid).count, 2, "stalled events")
            XCTAssertTrue(h.events("switch", session: sid).contains { $0.trigger == "fallback" }, "no switch with trigger fallback")
        }
        if run.process.isRunning { run.process.terminate() }
        _ = h.wait(run)
    }

    /// R-06 XFAIL-S: the reason text matches the cause (an overloaded error is not a usage limit).
    func test_R06_reasonTextMatchesTheCause() throws {
        try skipXFailOnLinux()
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; turn_fail overloaded; mark failed; nap 8; exit 0;;
            2) boot resume; submit_owed; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 failed its turn") { h.read("failed") != nil }, "launch 1 never played the failure") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--now", "--session", sid]).code == 0, "switch failed")
        guard h.must(h.waitFor("launch 2 up") { h.read("l2") != nil }, "launch 2 never started") else { return }
        guard h.must(h.prompt(2) != nil, "launch 2 carries no prompt") else { return }
        knownBug("R-06", "Supervisor.swift:177, :183 (any interrupted flag reads as a usage limit)") {
            let p = h.prompt(2) ?? ""
            XCTAssertFalse(p.contains(QA.limitMarker) || p.contains("usage limit"), "names a usage limit: \(p.prefix(160))")
            XCTAssertFalse(p.contains(QA.loginMarker), "names a login problem: \(p.prefix(160))")
        }
        _ = h.wait(run)
    }

    /// R-08 XFAIL-S: a move before the transcript exists sends the first prompt again.
    func test_R08_moveBeforeTheTranscriptExistsResendsTheFirstPrompt() throws {
        try skipXFailOnLinux()
        try h.write("", "no-transcript")
        try h.scenario("""
            case "$SN" in
            1) boot startup; mark l1; nap 8; exit 0;;
            2) boot startup; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start(["fix the flaky tests"])
        guard h.must(h.waitFor("launch 1 up") { h.read("l1") != nil }, "launch 1 never started") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--now", "--session", sid]).code == 0, "switch failed")
        guard h.must(h.waitFor("launch 2 up") { h.read("l2") != nil }, "launch 2 never started") else { return }
        let a = h.argv(2, session: sid) ?? []
        h.must(a.contains("--session-id"), "launch 2 does not start the conversation again: \(a)")
        XCTAssertEqual(a.firstIndex(of: "--session-id").map { a[$0 + 1] }, sid)
        knownBug("R-08", "Supervisor.swift:164, :171; LaunchPlan.swift:57-61 (relaunchArgs drops the trailing prompt)") {
            XCTAssertEqual(a.last, "fix the flaky tests", "argv: \(a)")
        }
        _ = h.wait(run)
    }

    /// R-09 GUARD: a plain `--resume` by the user of a cut-off conversation sends no prompt.
    func test_R09_plainResumeOfACutOffConversationIsSilent() throws {
        let id = UUID().uuidString.lowercased()
        let dir = h.t.appendingPathComponent("home/.claude/projects/-w")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        try """
            {"type":"user","message":{"content":"go"}}
            {"type":"assistant","message":{"stop_reason":"tool_use","content":[]}}
            {"type":"user","message":{"content":[{"type":"tool_result","content":"ok"}]}}

            """.write(to: dir.appendingPathComponent("\(id).jsonl"), atomically: true, encoding: .utf8)
        try h.scenario("""
            case "$SN" in
            1) boot resume; mark l1; nap 1; exit 0;;
            *) exit 0;;
            esac
            """)
        let r = try h.run(["--resume", id])
        XCTAssertEqual(r.code, 0, r.stderr)
        XCTAssertEqual(h.launchCount(session: id), 1)
        assertSilent(1, session: id)
    }

    /// R-10 DECISION: a supervisor that ended while a prompt was owed leaves a marker; the next `--resume` delivers it (PD-5).
    func test_R10_supervisorEndedWhileAPromptWasOwedLeavesAMarker() throws {
        try skipXFailOnLinux()
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; slow_exit; mark mid; nap 20; exit 0;;
            2) boot resume; submit_owed; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        let s8 = String(sid.prefix(8))
        h.must(try h.run(["switch", "work", "--now", "--session", sid]).code == 0, "switch failed")
        guard h.must(h.waitFor("launch 1 saw the TERM") { h.read("term-seen-\(s8)-1") != nil }, "the cut never reached launch 1") else { return }
        kill(run.process.processIdentifier, SIGTERM)
        let first = h.wait(run)
        h.must(first.code == 143, "the supervisor did not end with 143: \(first.code)")
        h.must(h.launchCount(session: sid) == 1, "a launch 2 started under the dying supervisor")
        let second = try h.run(["--resume", sid])
        knownBug("R-10", "Supervisor.swift:98, :180 (defer removes every session file; a fresh supervisor never sends a prompt)") {
            XCTAssertEqual(h.launchCount(session: sid), 2, "no launch under the second run")
            XCTAssertNotNil(h.prompt(2, session: sid), "the second run's launch carries no continue prompt")
            XCTAssertTrue(second.stderr.lowercased().contains("continu"), "stderr does not say interrupted work is continued: \(second.stderr)")
        }
    }

    /// R-11 GUARD: a second move before the prompt was taken still carries it when the transcript shows the cut.
    func test_R11_secondMoveBeforeThePromptWasTakenStillCarriesIt() throws {
        try h.addProfile("spare")
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; tx tool_result; mark mid; nap 8; exit 0;;
            2) mark l2; nap 8; exit 0;;
            3) boot resume; submit_owed; mark l3; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--now", "--session", sid]).code == 0, "first switch failed")
        guard h.must(h.waitFor("launch 2 up") { h.read("l2") != nil }, "launch 2 never started") else { return }
        h.must(try h.run(["switch", "spare", "--now", "--session", sid]).code == 0, "second switch failed")
        guard h.waitFor("launch 3 up", { h.read("l3") != nil }) else { return }
        XCTAssertNotNil(h.prompt(3), "launch 3 is silent")
        _ = h.wait(run)
    }

    /// R-12 GUARD: the relaunch environment is the new profile's, not the caller's.
    func test_R12_relaunchEnvironmentIsTheNewProfiles() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; turn_ok; mark idle; nap 8; exit 0;;
            2) boot resume; mark l2; nap 8; exit 0;;
            3) boot resume; mark l3; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([], extraEnv: ["CLAUDECODE": "1", "CLAUDE_CODE_SESSION_ID": "x"])
        guard h.must(h.waitFor("launch 1 idle") { h.read("idle") != nil }, "launch 1 never went idle") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch work failed")
        guard h.must(h.waitFor("launch 2 up") { h.read("l2") != nil }, "launch 2 never started") else { return }
        h.must(try h.run(["switch", "default", "--session", sid]).code == 0, "switch default failed")
        guard h.waitFor("launch 3 up", { h.read("l3") != nil }) else { return }
        let e2 = h.childEnv(2, session: sid), e3 = h.childEnv(3, session: sid)
        XCTAssertEqual(e2["CLAUDE_CONFIG_DIR"], h.workDir.path)
        XCTAssertEqual(e2["SESSIONHOPPER_PROFILE"], "work")
        XCTAssertEqual(e2["SESSIONHOPPER_SESSION_ID"], sid)
        XCTAssertEqual(e2["CLAUDE_CODE_DISABLE_ACCOUNT_DIALOG"], "1")
        XCTAssertNil(e2["CLAUDECODE"], "CLAUDECODE leaked into launch 2")
        XCTAssertNil(e2["CLAUDE_CODE_SESSION_ID"], "CLAUDE_CODE_SESSION_ID leaked into launch 2")
        XCTAssertNil(e3["CLAUDE_CONFIG_DIR"], "launch 3 still has a config dir: \(e3["CLAUDE_CONFIG_DIR"] ?? "")")
        XCTAssertEqual(e3["SESSIONHOPPER_PROFILE"], "default")
        _ = h.wait(run)
    }

    /// R-14 GUARD: turn files of the old launch are gone when the new one starts.
    func test_R14_turnFilesOfTheOldLaunchAreGoneWhenTheNewOneStarts() throws {
        let files = "suggest suggest-shown warned killed interrupted busy jobs pending ctl"
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; usage 90; sleep 0.6; emit PostToolUse
               mark suggested; wait_file "$T/queued"; emit PostToolUse; mark mid; nap 8; exit 0;;
            2) for x in \(files); do [ -e "$(sf $x)" ] && echo "$x" >> "$T/stale-$S8"; done
               boot resume; submit_owed; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 suggested") { h.read("suggested") != nil }, "launch 1 never got the suggestion") else { return }
        let sid = h.sid
        h.must(h.sessionFiles(sid).isSuperset(of: ["suggest", "suggest-shown"]), "no shown suggestion: \(h.sessionFiles(sid).sorted())")
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "confirm switch failed")
        try h.write("", "queued")
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got the notice") else { return }
        let before = h.sessionFiles(sid)
        h.must(before.isSuperset(of: ["suggest-shown", "warned", "pending"]), "setup left no leftovers: \(before.sorted())")
        h.must(try h.run(["switch", "work", "--now", "--session", sid]).code == 0, "cut-in switch failed")
        guard h.waitFor("launch 2 up", { h.read("l2") != nil }) else { return }
        XCTAssertNil(h.read("stale-\(sid.prefix(8))"), "old turn files at the start of launch 2: \(h.read("stale-\(sid.prefix(8))") ?? "")")
        _ = h.wait(run)
    }

    /// R-15 GUARD: the caller's `--settings` hooks stay merged on relaunch.
    func test_R15_callersSettingsHooksStayMergedOnRelaunch() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; turn_ok; mark idle; nap 8; exit 0;;
            2) boot resume; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let caller = #"{"hooks":{"Stop":[{"hooks":[{"type":"command","command":"echo caller"}]}]}}"#
        let run = try h.start(["--settings", caller])
        guard h.must(h.waitFor("launch 1 idle") { h.read("idle") != nil }, "launch 1 never went idle") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        guard h.waitFor("launch 2 up", { h.read("l2") != nil }) else { return }
        let a = h.argv(2, session: sid) ?? []
        XCTAssertEqual(a.filter { $0 == "--settings" }.count, 1, "argv: \(a)")
        guard let i = a.firstIndex(of: "--settings"), i + 1 < a.count,
              let obj = try? JSONSerialization.jsonObject(with: Data(a[i + 1].utf8)) as? [String: Any] else {
            XCTFail("the --settings value is not JSON: \(a)"); return
        }
        let stop = (obj["hooks"] as? [String: Any])?["Stop"] as? [[String: Any]] ?? []
        let cmds = stop.flatMap { ($0["hooks"] as? [[String: Any]] ?? []).compactMap { $0["command"] as? String } }
        XCTAssertTrue(cmds.contains("echo caller"), "caller hook lost: \(cmds)")
        XCTAssertTrue(cmds.contains { $0.contains(Harness.binary.path) && $0.contains("hook") }, "our Stop hook missing: \(cmds)")
        _ = h.wait(run)
    }
}
