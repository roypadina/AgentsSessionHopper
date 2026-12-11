import XCTest
@testable import SessionHopperCore

/// O (hold, pause, only, extra usage) and G (config changes mid-session) scenarios of docs/qa.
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

    private func goLoop() -> String { #"i=0; while [ ! -e "$T/go" ] && [ $i -lt 300 ]; do nap 0.1; i=$((i+1)); done"# }

    /// O-01 GUARD: held means a suggestion only; after `hold off` the auto move queues and fires.
    func test_O01_heldIsASuggestionOnlyAndHoldOffQueuesTheAutoMove() throws {
        try h.config { $0.autoMove = true }
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; turn_ok; "$SESSIONHOPPER_BIN" hold on > /dev/null; usage 90; mark u90; nap 15; exit 0;;
            2) boot resume; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("usage 90 while held") { h.read("u90") != nil }, "launch 1 never sent its usage") else { return }
        let sid = h.sid
        guard h.must(h.waitFor("the suggestion") { h.sessionFiles(sid).contains("suggest") }, "no suggestion while held") else { return }
        h.quiet()
        XCTAssertFalse(h.sessionFiles(sid).contains("pending"), "a move was queued while held")
        XCTAssertTrue(h.events(QA.evQueued).isEmpty, "a queued event while held")
        h.must(try h.run(["hold", "off", "--session", sid]).code == 0, "hold off failed")
        h.waitFor("the auto move queued") { h.events(QA.evQueued).contains { $0.trigger == "auto" } }
        h.waitFor("launch 2") { h.launchCount(session: sid) >= 2 }
        XCTAssertEqual(h.events("switch").last?.trigger, "auto")
        XCTAssertEqual(h.profileDir(2, session: sid), h.workDir.path, "launch 2 is not on work")
        _ = h.wait(run)
    }

    /// O-02 GUARD: held plus a user confirm: it moves, and stays held on the new profile.
    func test_O02_heldPlusAConfirmMovesAndStaysHeld() throws {
        try h.config { $0.autoMove = true }
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; turn_ok; "$SESSIONHOPPER_BIN" hold on > /dev/null; mark held; nap 15; exit 0;;
            2) boot resume; usage 90; mark u90-2; nap 5; exit 0;;
            *) exit 0;;
            esac
            """)
        // Grace 0: the user's target is not protected on its own, so only the hold can keep the session on work.
        let run = try h.start([], extraEnv: [QA.userTargetGrace: "0"])
        guard h.must(h.waitFor("held") { h.read("held") != nil }, "launch 1 never held itself") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch work failed")
        guard h.must(h.waitFor("usage 90 on work") { h.read("u90-2") != nil }, "launch 2 never reported usage") else { return }
        h.quiet()
        XCTAssertEqual(h.launchCount(session: sid), 2, "a third launch")
        XCTAssertTrue(h.sessionFiles(sid).contains("hold"), "the hold is gone")
        XCTAssertFalse(h.sessionFiles(sid).contains("pending"), "a move was queued on work")
        _ = h.wait(run)
    }

    /// O-03 GUARD: pausing the current profile moves the session at the turn end, never mid-turn.
    func test_O03_pausingTheCurrentProfileMovesAtTheTurnEnd() throws {
        try h.config { $0.autoMove = true; $0.moveNowAtHard = true }
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark mid
               \(goLoop())
               mark alive; turn_ok; nap 8; exit 0;;
            2) boot resume; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        h.must(try h.run(["profiles", "pause", "default", "1h"]).code == 0, "profiles pause failed")
        guard h.must(h.waitFor("the paused move queued") { h.events(QA.evQueued).contains { $0.trigger == "paused" } }, "no paused move queued") else { return }
        h.quiet()
        XCTAssertEqual(h.launchCount(session: sid), 1, "moved mid-turn")
        try h.write("", "go")
        h.waitFor("launch 2") { h.launchCount(session: sid) >= 2 }
        XCTAssertNotNil(h.read("alive"), "launch 1 was ended before its turn finished")
        XCTAssertEqual(h.events("switch").last?.trigger, "paused")
        XCTAssertEqual(h.profileDir(2, session: sid), h.workDir.path, "launch 2 is not on work")
        _ = h.wait(run)
    }

    /// O-04 GUARD: paused and nothing else has room: park with the pause message, resume when the pause ends.
    func test_O04_pausedWithNoRoomParksAndResumesWhenThePauseEnds() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark mid
               wait_file "$T/paused"; wait_file "$(sf pending)"
               emit PostToolUse ''; mark hooked; turn_ok; nap 15; exit 0;;
            2) boot resume; mark l2; nap 1; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start(["--only", "default"], extraEnv: [QA.resetSlack: "0"])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        let until = FileIO.now() + 5
        try h.config { if let i = $0.profiles.firstIndex(where: { $0.name == "default" }) { $0.profiles[i].pausedUntil = until } }
        try h.write("", "paused")
        let r = h.wait(run, timeout: 40)
        XCTAssertEqual(r.code, 0, r.stderr)
        XCTAssertTrue(r.stderr.contains("parked: default is paused and no other profile has room"), r.stderr)
        let out = h.hookOutputs(1, "PostToolUse", session: sid).joined()
        XCTAssertTrue(out.contains("systemMessage") && out.contains("paused"), "no pause message from the hook: \(out)")
        XCTAssertEqual(h.events("park").first?.trigger, "paused")
        XCTAssertEqual(h.launchCount(session: sid), 2, "no relaunch after the pause")
        XCTAssertNil(h.profileDir(2, session: sid), "launch 2 is not on default")
        XCTAssertGreaterThanOrEqual(FileIO.now(), until, "relaunched before the pause ended")
    }

    /// O-05 GUARD: `--only` means no automatic move; an explicit `switch` still works.
    func test_O05_onlyMeansNoAutoMoveButAnExplicitSwitchWorks() throws {
        try h.config { $0.autoMove = true }
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; turn_ok; usage 90; mark u90; nap 15; exit 0;;
            2) boot resume; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start(["--only", "default"])
        guard h.must(h.waitFor("usage 90") { h.read("u90") != nil }, "launch 1 never sent its usage") else { return }
        let sid = h.sid
        h.quiet()
        XCTAssertFalse(h.sessionFiles(sid).contains("pending"), "an automatic move was queued")
        XCTAssertEqual(h.launchCount(session: sid), 1, "the session moved by itself")
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch work failed")
        h.waitFor("launch 2") { h.launchCount(session: sid) >= 2 }
        XCTAssertEqual(h.profileDir(2, session: sid), h.workDir.path, "launch 2 is not on work")
        _ = h.wait(run)
    }

    /// O-06 GUARD: `--hold P`: relaunches return to P unless the user names another target.
    func test_O06_holdProfileIsWhereRelaunchesReturnUnlessTheUserNamesAnother() throws {
        try h.limits("default", five: 99)
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark mid; nap 20; exit 0;;
            2) boot resume; submit_owed; turn_ok; mark idle2; nap 20; exit 0;;
            3) boot resume; mark l3; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start(["--hold", "default"])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        h.must(h.profileDir(1, session: sid) == nil, "launch 1 is not on the held default")
        h.must(try h.run(["switch", "work", "--now", "--session", sid]).code == 0, "switch work --now failed")
        guard h.must(h.waitFor("launch 2 idle on work") { h.read("idle2") != nil }, "launch 2 never finished its turn") else { return }
        h.must(h.profileDir(2, session: sid) == h.workDir.path, "launch 2 is not on work")
        h.must(try h.run(["switch", "--session", sid]).code == 0, "plain switch failed")
        h.waitFor("launch 3") { h.launchCount(session: sid) >= 3 }
        XCTAssertNil(h.profileDir(3, session: sid), "launch 3 is not back on the held default")
        _ = h.wait(run)
    }

    /// O-07 XFAIL-S: extra usage switched off mid-session takes effect at the next evaluation.
    func test_O07_extraUsageSwitchedOffMidSessionTakesEffect() throws {
        try skipXFailOnLinux()
        try h.config { $0.waitForReset = false; if let i = $0.profiles.firstIndex(where: { $0.name == "default" }) { $0.profiles[i].extraUsage = true } }
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; usage 100; mark u99
               \(goLoop())
               turn_ok; nap 3; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start(["--only", "default"])
        guard h.must(h.waitFor("usage 99") { h.read("u99") != nil }, "launch 1 never sent its usage"),
              h.must(h.waitFor("the extra event") { !h.events("extra").isEmpty }, "no extra event") else { return }
        h.must(try h.run(["profiles", "extra", "default", "off"]).code == 0, "profiles extra off failed")
        h.quiet(1)
        try h.write("", "go")
        let r = h.wait(run)
        knownBug("O-07", "watch keeps the Profile values of launch time (Supervisor.swift evaluate, Policy.allowsExtra)") {
            XCTAssertEqual(r.code, 2, "the session was not parked: exit \(r.code)")
            XCTAssertFalse(h.events("park").isEmpty, "no park event")
        }
    }

    /// O-11: "on paid extra usage" is claimed only when the plan is spent (100%), not at the park threshold.
    func test_O11_paidUsageClaimedOnlyAtPlanLimit() throws {
        try h.config { $0.waitForReset = false; if let i = $0.profiles.firstIndex(where: { $0.name == "default" }) { $0.profiles[i].extraUsage = true } }
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; usage 98; mark u96
               \(goLoop())
               usage 100; mark u100
               i=0; while [ ! -e "$T/go2" ] && [ $i -lt 300 ]; do nap 0.1; i=$((i+1)); done
               turn_ok; nap 3; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start(["--only", "default"])
        guard h.must(h.waitFor("usage 98") { h.read("u96") != nil }, "launch 1 never sent usage 98") else { return }
        h.quiet(3)
        XCTAssertTrue(h.events("extra").isEmpty, "extra event at 98%, the plan is not spent")
        XCTAssertTrue(Alerts.read(h.env.paths).filter { $0.kind == "paid" }.isEmpty, "paid alert at 98%")
        try h.write("", "go")
        guard h.must(h.waitFor("the extra event at 100") { !h.events("extra").isEmpty }, "no extra event at 100%") else { return }
        h.quiet(3)
        XCTAssertEqual(h.events("extra").count, 1, "extra events at 100%")
        try h.write("", "go2")
        _ = h.wait(run)
    }

    /// O-08 XFAIL-S: a priority change mid-session takes effect at the next evaluation.
    func test_O08_aPriorityChangeMidSessionTakesEffect() throws {
        try skipXFailOnLinux()
        try h.config { $0.autoMove = true }
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; turn_ok; mark idle; nap 12; exit 0;;
            2) boot resume; mark l2; nap 1; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start(["-P", "work"])
        guard h.must(h.waitFor("idle on work") { h.read("idle") != nil }, "launch 1 never went idle") else { return }
        let sid = h.sid
        h.must(h.profileDir(1, session: sid) == h.workDir.path, "launch 1 is not on work")
        h.must(try h.run(["profiles", "priority", "work", "2"]).code == 0, "profiles priority failed")
        knownBug("O-08", "watch keeps the Profile of launch time, so the new priority is read at the next relaunch (Supervisor.swift evaluate)") {
            h.waitFor("an auto move to default", timeout: 3) { h.launchCount(session: sid) >= 2 }
            XCTAssertEqual(h.events("switch").last?.trigger, "auto")
            XCTAssertEqual(h.events("switch").last?.to, "default")
        }
        _ = h.wait(run)
    }

    /// O-09 GUARD: a better-priority profile frees up: the session moves back up at the turn end.
    func test_O09_aBetterPriorityProfileFreesUpAndTheSessionMovesBackUpAtTurnEnd() throws {
        try h.config { $0.autoMove = true; if let i = $0.profiles.firstIndex(where: { $0.name == "work" }) { $0.profiles[i].priority = 2 } }
        let resets = FileIO.now() + 6
        try h.limits("default", five: 98, resets: resets)
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark mid
               \(goLoop())
               turn_ok; nap 8; exit 0;;
            2) boot resume; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        guard h.must(h.profileDir(1, session: sid) == h.workDir.path, "launch 1 is not on work (default was full)"),
              h.must(h.waitFor("past the reset") { FileIO.now() > resets + 1 }, "clock") else { return }
        guard h.must(h.waitFor("the move up queued") { h.events(QA.evQueued).contains { $0.trigger == "auto" } }, "no auto move queued after the reset") else { return }
        h.quiet()
        XCTAssertEqual(h.launchCount(session: sid), 1, "cut in mid-turn")
        try h.write("", "go")
        h.waitFor("launch 2") { h.launchCount(session: sid) >= 2 }
        XCTAssertNil(h.profileDir(2, session: sid), "launch 2 is not on default")
        XCTAssertEqual(h.events("switch").last?.trigger, "auto")
        _ = h.wait(run)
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
