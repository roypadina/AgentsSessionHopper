import XCTest
@testable import SessionHopperCore

/// T (turn-end detection) scenarios of docs/qa.
final class SwitchTurnEndTests: QACase {
    /// T-01 GUARD: a turn that has just started (busy newer than the transcript's reply) is never cut by a queued move.
    func test_T01_noMoveWhileATurnHasJustStarted() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; tx user go; tx reply; emit UserPromptSubmit; mark busy1
               wait_file "$T/finish"
               turn_ok; nap 8; exit 0;;
            2) boot resume; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 busy") { h.read("busy1") != nil }, "launch 1 never started its turn") else { return }
        let sid = h.sid
        XCTAssertEqual(try h.run(["switch", "work", "--session", sid]).code, 0)
        h.quiet()
        XCTAssertEqual(h.launchCount(session: sid), 1, "moved while the turn was running")
        XCTAssertFalse(h.hooks(1).contains("Stop"))
        try h.write("", "finish")
        h.waitFor("launch 2 after the turn ended") { h.launchCount(session: sid) >= 2 }
        XCTAssertTrue(h.hooks(1).contains("Stop"), "the move came before Stop")
        XCTAssertEqual(h.profileDir(2), h.workDir.path)
        XCTAssertEqual(h.wait(run).code, 0)
    }

    /// E-01: Esc leaves no `Stop`; a move queued afterwards still fires, silently (the user stopped that turn).
    func test_E01_escLeavesNoStopAndALaterMoveStillFires() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; tx interrupt; mark interrupted; nap 6; exit 0;;
            2) boot resume; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([], extraEnv: [QA.busyStale: "0.5"])
        guard h.must(h.waitFor("launch 1 interrupted") { h.read("interrupted") != nil }, "launch 1 never got interrupted") else { return }
        let sid = h.sid
        h.quiet(1)
        let busy = try h.sessionStatus(sid)?["busy"] as? Bool
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        XCTAssertEqual(busy, false, "busy stays after Esc")
        h.waitFor("launch 2 within 3 s", timeout: 3) { h.launchCount(session: sid) >= 2 }
        assertSilent(2)
        _ = h.wait(run)
    }

    /// E-02: Esc during a turn that already has a queued move (notice delivered): the move fires.
    func test_E02_escDuringATurnWithAQueuedMoveStillFires() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark mid; wait_file "$T/queued"
               emit PostToolUse
               tx interrupt; mark interrupted; nap 6; exit 0;;
            2) boot resume; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([], extraEnv: [QA.busyStale: "0.5"])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        try h.write("", "queued")
        guard h.must(h.waitFor("launch 1 interrupted") { h.read("interrupted") != nil }, "launch 1 never got interrupted") else { return }
        h.must(h.hookOutputs(1, "PostToolUse").contains { $0.contains(HookHandler.agentNotice.prefix(40)) }, "the PostToolUse output lacks the notice")
        h.waitFor("launch 2 within 3 s", timeout: 3) { h.launchCount(session: sid) >= 2 }
        assertSilent(2)
        _ = h.wait(run)
    }

    /// E-05b GUARD: a deciding record without a timestamp, and a last line over 512 KB, never clear `busy`: a queued move must not cut the live turn.
    func test_E05b_busyNeverClearedWithoutRecordTime() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go
               f="$T/home/.claude/projects/-w/$SID.jsonl"
               echo '{"type":"assistant","message":{"stop_reason":"end_turn","content":[]}}' >> "$f"
               { printf '{"type":"user","message":{"content":[{"type":"tool_result","content":"'; head -c 600000 /dev/zero | tr '\\0' x; echo '"}]}}'; } >> "$f"
               mark mid; nap 6; exit 0;;
            2) boot resume; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([], extraEnv: [QA.busyStale: "0.5"])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        h.quiet(2.5)
        XCTAssertLessThan(h.launchCount(session: sid), 2, "the move fired mid-turn")
        XCTAssertEqual(try h.sessionStatus(sid)?["busy"] as? Bool, true, "busy was cleared")
        _ = h.wait(run)
    }

    /// T-02 XFAIL-S: a turn that goes on after `Stop` (a blocking Stop hook) is not cut by a queued move.
    func test_T02_aTurnThatContinuesAfterStopIsNotCut() throws {
        try skipXFailOnLinux()
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx reply; mark mid; wait_file "$T/queued"
               emit Stop
               sleep 0.2; tx tool_use; emit PostToolUse
               sleep 1; mark alive-in-continuation
               tx reply; emit Stop ',"stop_hook_active":true'; mark stop2; nap 6; exit 0;;
            2) boot resume; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([], extraEnv: [QA.stopSettle: "0.5"])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        try h.write("", "queued")
        knownBug("T-02", "the first Stop clears busy and a finished transcript lets the move fire (HookHandler.swift:66-73; Supervisor.swift:238)") {
            h.waitFor("the turn to continue after the first Stop", timeout: 5) { h.read("alive-in-continuation") != nil }
            h.waitFor("launch 2", timeout: 10) { h.launchCount(session: sid) >= 2 }
            XCTAssertEqual(h.hooks(1).filter { $0 == "Stop" }.count, 2, "launch 2 came before the second Stop")
        }
        _ = h.wait(run)
    }

    /// The scenario of T-04 and T-05: launch 1 plays a finished turn, `/clear` starts a new conversation (`NEW`).
    private func clearScenario(newTurn: String) -> String {
        """
        case "$SN" in
        1) boot startup; emit UserPromptSubmit; tx user go; turn_ok
           NEW=$( (uuidgen || cat /proc/sys/kernel/random/uuid) 2>/dev/null | tr A-Z a-z); echo "$NEW" > "$T/new-id"
           SID=$NEW; emit SessionStart ',"source":"clear"'
           \(newTurn)
           mark cleared; wait_file "$T/finish"; \(newTurn.contains("tool_result") ? "tx reply;" : "") nap 8; exit 0;;
        2) boot resume; mark l2; nap 2; exit 0;;
        *) exit 0;;
        esac
        """
    }

    /// The conversation id of launch 1 after `/clear`, and the launch-2 argv (the stub files are keyed on the supervised session).
    private func newID() -> String { (h.read("new-id") ?? "").trimmingCharacters(in: .whitespacesAndNewlines) }

    /// T-04 GUARD: after `/clear` a move resumes the new conversation.
    func test_T04_afterClearAMoveResumesTheNewConversation() throws {
        try h.scenario(clearScenario(newTurn: "emit UserPromptSubmit; tx user again; turn_ok"))
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 cleared") { h.read("cleared") != nil }, "launch 1 never cleared") else { return }
        let sid = h.sid, new = newID()
        h.must(!new.isEmpty && new != sid, "no new conversation id")
        h.must(h.waitFor("the hook recorded /clear") { h.sessionFiles(sid).contains("current") }, "no current file after /clear")
        let r = try h.run(["switch", "work", "--session", sid])
        XCTAssertEqual(r.code, 0, r.stderr)
        h.waitFor("launch 2") { h.launchCount(session: sid) >= 2 }
        let a = h.argv(2, session: sid)
        if let i = a?.firstIndex(of: "--resume") { XCTAssertEqual(a?[i + 1], new) } else { XCTFail("launch 2 has no --resume: \(a ?? [])") }
        XCTAssertEqual(h.profileDir(2, session: sid), h.workDir.path)
        h.waitFor("launch 2 record") { ((try? self.h.sessionStatus(sid))??["record"] as? [String: Any])?["resume"] as? String == new }
        _ = h.wait(run)
    }

    /// T-05 XFAIL-S: after `/clear` the turn-end check reads the new conversation's transcript.
    func test_T05_afterClearTheTurnEndCheckReadsTheNewTranscript() throws {
        try skipXFailOnLinux()
        try h.scenario(clearScenario(newTurn: "tx user again; tx tool_use; tx tool_result"))
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 cleared") { h.read("cleared") != nil }, "launch 1 never cleared") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        h.quiet()
        knownBug("T-05", "watch reads the launch-time (old, finished) transcript (Supervisor.swift:120, :208, :238, :263-265)") {
            XCTAssertEqual(h.launchCount(session: sid), 1, "moved while the new conversation's turn was unfinished")
        }
        try h.write("", "finish")
        h.waitFor("launch 2 after the reply") { h.launchCount(session: sid) >= 2 }
        _ = h.wait(run)
    }

    /// T-06 GUARD: a turn that died on a non-limit API error is over: the queued move fires and the relaunch carries a prompt.
    func test_T06_aNonLimitApiErrorEndsTheTurnAndTheMoveFires() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark mid; wait_file "$T/queued"
               turn_fail overloaded; nap 6; exit 0;;
            2) boot resume; submit_owed; turn_ok; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        try h.write("", "queued")
        h.waitFor("launch 2") { h.launchCount(session: sid) >= 2 }
        h.waitFor("launch 2 submitted its prompt") { h.read("l2") != nil }
        assertResumed(2)
        XCTAssertEqual(h.profileDir(2), h.workDir.path)
        _ = h.wait(run)
    }

    /// E-03 XFAIL-S: Esc, then `switch --now` while `busy` is still stale: no "redo the interrupted step".
    func test_E03_escThenSwitchNowDoesNotAskToRedoTheStoppedStep() throws {
        try skipXFailOnLinux()
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; tx interrupt; mark interrupted; nap 6; exit 0;;
            2) boot resume; submit_owed; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])   // default BUSY_STALE (20 s): `busy` is still there when --now arrives
        guard h.must(h.waitFor("launch 1 interrupted") { h.read("interrupted") != nil }, "launch 1 never got interrupted") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--now", "--session", sid]).code == 0, "switch --now failed")
        guard h.must(h.waitFor("launch 2 up") { h.launchCount(session: sid) >= 2 }, "launch 2 never started") else { return }
        knownBug("E-03", "end() sees the stale busy and writes killed (Supervisor.swift end(), :180)") {
            assertSilent(2)
        }
        _ = h.wait(run)
    }

    /// E-04 GUARD: Esc, then the user's next prompt completes: the queued move fires at that `Stop`, not before.
    func test_E04_escThenTheNextPromptCompletesFiresTheMoveAtThatStop() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark mid; wait_file "$T/queued"
               emit PostToolUse
               tx interrupt; emit UserPromptSubmit; tx user again; tx tool_use; mark turn2
               wait_file "$T/finish"
               turn_ok; nap 6; exit 0;;
            2) boot resume; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([], extraEnv: [QA.busyStale: "0.5"])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        try h.write("", "queued")
        guard h.must(h.waitFor("launch 1 second turn") { h.read("turn2") != nil }, "launch 1 never started the second turn") else { return }
        h.quiet(1.5)
        XCTAssertEqual(h.launchCount(session: sid), 1, "moved while the second turn was running")
        XCTAssertFalse(h.hooks(1).contains("Stop"))
        try h.write("", "finish")
        h.waitFor("launch 2 after the second turn's Stop") { h.launchCount(session: sid) >= 2 }
        XCTAssertTrue(h.hooks(1).contains("Stop"), "the move came before that Stop")
        XCTAssertEqual(h.profileDir(2), h.workDir.path)
        _ = h.wait(run)
    }

    /// E-05 GUARD (first run: XFAIL-S passed, F6 fixed it): a lost `Stop` hook does not block: a finished transcript and an older busy flag mean idle.
    func test_E05_aLostStopHookDoesNotBlockTheMove() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx reply; tx stop_summary; mark lost; nap 6; exit 0;;
            2) boot resume; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([], extraEnv: [QA.busyStale: "0.5"])
        guard h.must(h.waitFor("launch 1 lost its Stop") { h.read("lost") != nil }, "launch 1 never reached the lost Stop") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        h.waitFor("launch 2 within 3 s", timeout: 3) { h.launchCount(session: sid) >= 2 }
        XCTAssertGreaterThanOrEqual(h.launchCount(session: sid), 2, "launch 2 never started")
        _ = h.wait(run)
    }

    /// E-06 XFAIL-S: an API error in the transcript with no `StopFailure` seen: the turn is over and the relaunch carries a prompt.
    func test_E06_anApiErrorWithoutStopFailureEndsTheTurn() throws {
        try skipXFailOnLinux()
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx api_error; mark errored; nap 6; exit 0;;
            2) boot resume; submit_owed; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([], extraEnv: [QA.busyStale: "0.5"])
        guard h.must(h.waitFor("launch 1 errored") { h.read("errored") != nil }, "launch 1 never hit the API error") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        knownBug("E-06", "busy stays and the transcript reads unfinished: blocked for ever (Supervisor.swift:285, Transcripts.lastTurn)") {
            h.waitFor("launch 2 within 3 s", timeout: 3) { h.launchCount(session: sid) >= 2 }
            XCTAssertGreaterThanOrEqual(h.launchCount(session: sid), 2, "launch 2 never started")
            assertResumed(2, .any)
        }
        _ = h.wait(run)
    }
}
