import XCTest
@testable import SessionHopperCore

/// G (config changes mid-session) scenarios of docs/qa.
final class SwitchHoldConfigTests: QACase {
    /// Launch 1 on default: a turn that stays busy until `go`, then ends. Launch 2 just comes up.
    private func goScenario(before: String = "true") -> String {
        """
        case "$SN" in
        1) boot startup; emit UserPromptSubmit; tx user go; \(before); mark mid
           i=0; while [ ! -e "$T/go" ] && [ $i -lt 300 ]; do nap 0.1; i=$((i+1)); done
           turn_ok; nap 6; exit 0;;
        2) boot resume; mark l2; nap 2; exit 0;;
        *) exit 0;;
        esac
        """
    }

    /// G-01 GUARD: a threshold change applies at the next evaluation.
    func test_G01_aThresholdChangeAppliesAtTheNextEvaluation() throws {
        try h.config { $0.suggestThreshold = 95 }
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; usage 90; mark u90; nap 8; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("usage 90") { h.read("u90") != nil }, "the usage never arrived") else { return }
        h.quiet()
        guard h.must(h.events("suggest").isEmpty, "a suggestion at 90% with threshold 95") else { _ = h.wait(run); return }
        h.must(try h.run(["config", "suggest", "85"]).code == 0, "config suggest failed")
        h.waitFor("a suggest event") { !h.events("suggest").isEmpty }
        _ = h.wait(run)
    }

    /// G-02 GUARD: turning auto-move on turns an open suggestion into a queued move.
    func test_G02_autoMoveOnTurnsASuggestionIntoAQueuedMove() throws {
        try h.scenario(goScenario(before: "usage 90"))
        let run = try h.start([])
        guard h.must(h.waitFor("busy turn at 90%") { h.read("mid") != nil }, "launch 1 never got going") else { return }
        let sid = h.sid
        guard h.must(h.waitFor("the suggestion") { h.sessionFiles(sid).contains("suggest") }, "no suggestion") else { try h.write("", "go"); _ = h.wait(run); return }
        h.must(try h.run(["config", "auto-move", "on"]).code == 0, "config auto-move on failed")
        let files = h.env.paths.session(sid)
        h.waitFor("the pending move") { FileIO.decode(PendingMove.self, from: files.pending) != nil }
        XCTAssertEqual(FileIO.decode(PendingMove.self, from: files.pending)?.trigger, "auto")
        h.waitFor("the suggestion gone") { !h.sessionFiles(sid).contains("suggest") }
        try h.write("", "go")
        h.waitFor("launch 2") { h.read("l2") != nil }
        _ = h.wait(run)
    }

    /// G-03 GUARD: a changed continue-prompt template is used by the next relaunch.
    func test_G03_aChangedContinuePromptIsUsedByTheNextRelaunch() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark mid; nap 10; exit 0;;
            2) boot resume; submit_owed; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        try h.write("QA-G03 {from} to {to}. {reason}", "prompt.txt")
        h.must(try h.run(["config", "prompt", "--file", h.t.appendingPathComponent("prompt.txt").path]).code == 0, "config prompt failed")
        h.must(try h.run(["switch", "work", "--now", "--session", sid]).code == 0, "switch --now failed")
        guard h.waitFor("launch 2 up", { h.read("l2") != nil }) else { _ = h.wait(run); return }
        XCTAssertTrue(h.prompt(2)?.hasPrefix("[sessionhopper] QA-G03 default to work.") ?? false, "\(h.prompt(2) ?? "nil")")
        assertResumed(2)
        _ = h.wait(run)
    }

    /// G-04 GUARD: removing the current profile from the config neither crashes nor moves the session.
    func test_G04_removingTheCurrentProfileDoesNotMoveTheSession() throws {
        try h.scenario(goScenario(before: "tx tool_use"))
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        try h.config { $0.profiles.removeAll { $0.name == "default" } }
        h.quiet()
        XCTAssertEqual(h.launchCount(session: sid), 1, "the session moved during quiet")
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch work failed")
        try h.write("", "go")
        h.waitFor("launch 2") { h.read("l2") != nil }
        XCTAssertEqual(h.profileDir(2, session: sid), h.workDir.path, "launch 2 is not on work")
        _ = h.wait(run)
    }

    /// G-05 XFAIL-S: an unreadable config at relaunch time does not end the session.
    func test_G05_anUnreadableConfigAtRelaunchDoesNotEndTheSession() throws {
        try skipXFailOnLinux()
        try h.scenario(goScenario(before: "tx tool_use"))
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch work failed")
        h.must(h.waitFor("the pending move") { h.sessionFiles(sid).contains("pending") }, "no pending move")
        try "{ not json".write(to: h.env.paths.config, atomically: true, encoding: .utf8)
        try h.write("", "go")
        let r = h.wait(run, timeout: 25)
        knownBug("G-05", "the child is ended, the empty config has no target, the session parks with exit 2 (Supervisor.swift:117-140)") {
            XCTAssertEqual(r.code, 0, "the session ended with exit \(r.code)")
            XCTAssertTrue(h.events("park").isEmpty, "the session was parked")
            XCTAssertTrue(r.stderr.lowercased().contains("config"), "stderr names no config problem: \(r.stderr)")
        }
    }

    /// G-06 GUARD: turning move-now on mid-turn cuts in at the next evaluation.
    func test_G06_moveNowOnMidTurnCutsInAtTheNextEvaluation() throws {
        try h.config { $0.autoMove = true }
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; usage 98; mark mid; nap 10; exit 0;;
            2) boot resume; submit_owed; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        guard h.must(h.waitFor("the queued auto move") { h.sessionFiles(sid).contains("pending") }, "no queued auto move") else { _ = h.wait(run); return }
        h.must(try h.run(["config", "move-now", "on"]).code == 0, "config move-now on failed")
        guard h.waitFor("launch 2 up", { h.read("l2") != nil }) else { _ = h.wait(run); return }
        XCTAssertEqual(h.events("switch").last?.trigger, "hard")
        _ = h.wait(run)
    }
}
