import XCTest
@testable import SessionHopperCore

/// F (relaunch failure, dialogs, dead login) scenarios of docs/qa.
final class SwitchRelaunchFailureTests: QACase {
    private let idleLaunch1 = "boot startup; emit UserPromptSubmit; tx user go; turn_ok; mark idle"

    /// F-01: the relaunched Claude Code exits at once; the session falls back to the next profile with room.
    func test_F01_relaunchThatExitsAtOnceFallsBackToAnotherProfileWithRoom() throws {
        try h.scenario("""
            case "$SN" in
            1) \(idleLaunch1); nap 8; exit 0;;
            2) mark l2; exit 1;;
            3) boot resume; mark l3; sleep 0.5; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 idle") { h.read("idle") != nil }, "launch 1 never went idle") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        guard h.must(h.waitFor("launch 2 up") { h.read("l2") != nil }, "launch 2 never started") else { return }
        let res = h.wait(run)
        h.waitFor("launch 3 within 3 s", timeout: 3) { h.launchCount(session: sid) >= 3 }
        let a = h.argv(3)
        XCTAssertTrue(a?.contains("--resume") ?? false, "launch 3 has no --resume: \(a ?? [])")
        XCTAssertTrue(h.profileDir(3) == nil || h.profileDir(3) == h.defaultDir.path, "launch 3 not on default: \(h.profileDir(3) ?? "nil")")
        XCTAssertFalse(h.events(QA.evRelaunchFailed, session: sid).isEmpty, "no relaunch_failed event")
        XCTAssertTrue(res.stderr.lowercased().contains("exit"), "stderr says nothing about the failed relaunch: \(res.stderr)")
        XCTAssertEqual(res.code, 0)
    }

    /// F-02 GUARD: an explicit move to a logged-out profile does not end the session.
    func test_F02_moveToALoggedOutProfileKeepsTheSession() throws {
        FileManager.default.createFile(atPath: h.workDir.appendingPathComponent("logged-out").path, contents: nil)
        try h.scenario("""
            case "$SN" in
            1) trap 'mark killed1; exit 0' TERM; \(idleLaunch1); nap 8; exit 0;;
            *) boot resume; mark l2; nap 2; exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 idle") { h.read("idle") != nil }, "launch 1 never went idle") else { return }
        let sid = h.sid
        let r = try h.run(["switch", "work", "--session", sid])
        h.quiet()
        _ = h.wait(run)
        XCTAssertEqual(r.code, 1, "the CLI did not refuse")
        XCTAssertNil(h.read("killed1"), "launch 1 was ended although the move cannot happen")
        XCTAssertEqual(h.launchCount(session: sid), 1)
        XCTAssertTrue((r.stdout + r.stderr).contains("work: not logged in"), "nobody said why: \(r.stdout) \(r.stderr)")
        XCTAssertTrue(h.events("park", session: sid).isEmpty, "the session was parked")
    }

    /// F-02 GUARD: a switch to the profile the session is already on runs no login probe (and says so).
    func test_F02_switchToTheCurrentProfileRunsNoLoginProbe() throws {
        try h.scenario("""
            case "$SN" in
            1) \(idleLaunch1); nap 4; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 idle") { h.read("idle") != nil }, "launch 1 never went idle") else { return }
        let before = h.read("auths") ?? ""
        let r = try h.run(["switch", "default", "--session", h.sid])
        XCTAssertEqual(r.code, 1, r.stdout)
        XCTAssertEqual(h.read("auths") ?? "", before, "a probe ran for a no-op move")
        finish(run)
    }

    /// F-07 GUARD (G10): a caller env carrying `CLAUDE_SECURESTORAGE_CONFIG_DIR` (a session on the shared MCP store) must not make a
    /// logged-in profile read "logged out": every `auth status` runs with the target profile's own environment.
    func test_F07_loginCheckIgnoresTheCallersSecureStorageDir() throws {
        let leak = ["CLAUDE_SECURESTORAGE_CONFIG_DIR": "/nonexistent/foreign-store"]
        try h.scenario("""
            case "$SN" in
            1) \(idleLaunch1); nap 8; exit 0;;
            *) boot resume; mark l2; nap 2; exit 0;;
            esac
            """)
        let run = try h.start([], extraEnv: leak)
        guard h.must(h.waitFor("launch 1 idle") { h.read("idle") != nil }, "launch 1 never went idle") else { return }
        let sid = h.sid
        let r = try h.run(["switch", "work", "--session", sid], extraEnv: leak)
        XCTAssertEqual(r.code, 0, r.stderr)
        XCTAssertTrue(h.waitFor("launch 2 on work") { h.launchCount(session: sid) >= 2 }, "the move did not land: \(r.stderr)")
        XCTAssertEqual(h.profileDir(2, session: sid), h.workDir.path)
        _ = h.wait(run)
    }

    /// F-05: a relaunch that never reports SessionStart is reported as stalled and started once more on the same profile, never twice.
    func test_F05_relaunchThatNeverReportsSessionStartIsStalled() throws {
        try h.scenario("""
            case "$SN" in
            1) \(idleLaunch1); nap 12; exit 0;;
            2) mark l2; nap 12; exit 0;;
            3) mark l3; nap 6; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([], extraEnv: [QA.startWatchdog: "1"])
        guard h.must(h.waitFor("launch 1 idle") { h.read("idle") != nil }, "launch 1 never went idle") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        guard h.waitFor("the second start", { h.read("l3") != nil }) else { return finish(run) }
        XCTAssertEqual(h.events(QA.evStalled, session: sid).first?.detail, "no_session_start")
        h.waitFor("the second start reported as stalled too") { h.events(QA.evStalled, session: sid).count == 2 }
        XCTAssertNotNil((try? h.sessionStatus(sid))??[QA.stalledSince], "status --json has no stalledSince")
        h.quiet()
        XCTAssertEqual(h.launchCount(session: sid), 3, "started more than once more")
        XCTAssertEqual(h.profileDir(3, session: sid), h.workDir.path)
        XCTAssertEqual(h.events("switch", session: sid).count, 1, "the second start is not a move")
        finish(run)
    }

    /// F-05b: Claude Code's one-time "Claude in Chrome" notice holds the first launch on a profile until a key is pressed; the second
    /// start does not show it. The session comes up by itself and still gets the prompt it was owed.
    func test_F05b_oneTimeStartNoticeAfterAMoveDoesNotHangTheSession() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark mid; nap 12; exit 0;;
            *) if [ ! -e "$T/notice-seen" ]; then mark notice-seen; nap 12; exit 0; fi
               boot resume; submit_owed; mark working; nap 3; exit 0;;
            esac
            """)
        let run = try h.start([], extraEnv: [QA.startWatchdog: "1"])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--now", "--session", sid]).code == 0, "switch failed")
        h.waitFor("the session works again") { h.read("working") != nil }
        XCTAssertNotNil(h.prompt(2, session: sid))
        XCTAssertEqual(h.prompt(3, session: sid), h.prompt(2, session: sid), "the second start lost the owed prompt")
        XCTAssertNil((try? h.sessionStatus(sid))??[QA.stalledSince], "still marked as stalled")
        finish(run)
    }

    /// F-05c: a second start that exits at once still falls back to another profile, as a failed move does (F-01).
    func test_F05c_secondStartThatExitsFallsBack() throws {
        try h.scenario("""
            case "$SN" in
            1) \(idleLaunch1); nap 12; exit 0;;
            2) mark l2; nap 12; exit 0;;
            3) exit 1;;
            *) boot resume; mark l4; nap 3; exit 0;;
            esac
            """)
        let run = try h.start([], extraEnv: [QA.startWatchdog: "1"])
        guard h.must(h.waitFor("launch 1 idle") { h.read("idle") != nil }, "launch 1 never went idle") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        h.waitFor("the fallback launch") { h.read("l4") != nil }
        XCTAssertNil(h.profileDir(4, session: sid), "not back on the first profile")
        finish(run)
    }

    /// F-05d: hooks that never report (switched off by a policy) are not a hang: a launch that writes its turn is left alone.
    func test_F05d_aLaunchThatWritesItsTurnIsNotStartedAgain() throws {
        try h.scenario("""
            case "$SN" in
            1) \(idleLaunch1); nap 12; exit 0;;
            *) tx user go; tx tool_use; mark l2; nap 6; exit 0;;
            esac
            """)
        let run = try h.start([], extraEnv: [QA.startWatchdog: "1"])
        guard h.must(h.waitFor("launch 1 idle") { h.read("idle") != nil }, "launch 1 never went idle") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        h.waitFor("stalled event") { !h.events(QA.evStalled, session: sid).isEmpty }
        h.quiet()
        XCTAssertEqual(h.launchCount(session: sid), 2, "a working session was started again")
        finish(run)
    }

    // MARK: - B10: relaunch failure rest

    /// Ends a run the scenario left going (a bug can keep the child alive); our own Process only.
    private func finish(_ run: Harness.Running) {
        if run.process.isRunning { run.process.terminate() }
        _ = h.wait(run)
    }

    /// F-03 XFAIL-S: every other profile is logged out; an automatic move leaves the session running where it is.
    func test_F03_allOtherProfilesLoggedOutLeavesTheSessionWhereItIs() throws {
        try skipXFailOnLinux()
        FileManager.default.createFile(atPath: h.workDir.appendingPathComponent("logged-out").path, contents: nil)
        try h.config { $0.autoMove = true }
        try h.scenario("""
            [ "$SN" -ge 5 ] && exit 0
            if [ "$SN" = 1 ]; then boot startup; else boot resume; fi
            usage 90; mark "usage-$SN"; nap 4; exit 0
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 reported usage") { h.read("usage-1") != nil }, "launch 1 never reported usage") else { return }
        let sid = h.sid
        h.quiet()
        let n = h.launchCount(session: sid)
        let ev = h.events().filter { $0.session == sid }
        finish(run)
        knownBug("F-03", "Supervisor.swift (park after a failed pre-check ends the child; the same move is queued again)") {
            XCTAssertEqual(n, 1, "launches: \(n)")
            XCTAssertTrue(ev.contains { ($0.detail ?? "").contains("work") && $0.type != "queued" }, "no event names the skipped profile: \(ev.map(\.type))")
            XCTAssertTrue(ev.filter { $0.type == "park" }.isEmpty, "the session was parked")
        }
    }

    /// F-04 XFAIL-S: a target that does not share `projects/` is refused before the child is ended.
    func test_F04_targetWithoutSharedProjectsIsRefusedBeforeTheChildIsEnded() throws {
        try skipXFailOnLinux()
        try h.addProfile("spare", shareProjects: false)
        try h.write("", "honest-resume")
        try h.scenario("""
            case "$SN" in
            1) \(idleLaunch1); nap 8; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 idle") { h.read("idle") != nil }, "launch 1 never went idle") else { return }
        let sid = h.sid
        let r = try h.run(["switch", "spare", "--session", sid])
        h.quiet()
        let n = h.launchCount(session: sid)
        finish(run)
        knownBug("F-04", "Session.swift:86-92 (requestMove does not check that the target shares projects/)") {
            XCTAssertEqual(r.code, 1, "exit \(r.code): \(r.stdout) \(r.stderr)")
            XCTAssertTrue((r.stdout + r.stderr).contains("sessionhopper doctor"), "no pointer to doctor: \(r.stdout) \(r.stderr)")
            XCTAssertEqual(n, 1, "the child was ended and relaunched: \(n) launches")
        }
    }

    /// F-07 GUARD: a chain through a dead login still resumes the work.
    func test_F07_chainThroughADeadLoginStillResumesTheWork() throws {
        try h.config { $0.autoMove = true }
        try h.scenario("""
            [ "$SN" -ge 5 ] && exit 0
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark mid; nap 15; exit 0;;
            2) boot resume; submit_owed; mark l2; turn_fail authentication_failed; nap 15; exit 0;;  # mark first: the engine may kill this launch as soon as the hook returns
            3) boot resume; submit_owed; mark l3; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--now", "--session", sid]).code == 0, "switch failed")
        guard h.must(h.waitFor("launch 2 up") { h.read("l2") != nil }, "launch 2 never started") else { return }
        guard h.waitFor("launch 3 up", { h.read("l3") != nil }) else { finish(run); return }
        XCTAssertTrue(h.profileDir(3, session: sid) == nil || h.profileDir(3, session: sid) == h.defaultDir.path, "launch 3 not on default: \(h.profileDir(3, session: sid) ?? "nil")")
        assertResumed(3, .login)
        _ = h.wait(run)
    }

    /// F-08 GUARD (slow): a slow `claude auth status` is not read as "logged out".
    func test_F08_slowAuthStatusIsNotReadAsLoggedOut() throws {
        try slowOnly()
        try h.scenario("""
            case "$SN" in
            1) \(idleLaunch1); nap 40; exit 0;;
            *) boot resume; mark l2; nap 2; exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 idle") { h.read("idle") != nil }, "launch 1 never went idle") else { return }
        let sid = h.sid
        try h.write("16", "auth-delay")
        h.must(try h.run(["switch", "work", "--session", sid], timeout: 25).code == 0, "switch failed")
        h.waitFor("launch 2 on work", timeout: 25) { h.launchCount(session: sid) >= 2 }
        XCTAssertEqual(h.profileDir(2, session: sid), h.workDir.path, "launch 2 not on work")
        finish(run)
    }

    /// F-09 XFAIL-S: a spawn failure during a move says how to resume.
    func test_F09_spawnFailureDuringAMoveSaysHowToResume() throws {
        try skipXFailOnLinux()
        try h.scenario("""
            case "$SN" in
            1) \(idleLaunch1); nap 8; exit 0;;
            *) exit 0;;
            esac
            """)
        let stub = h.t.appendingPathComponent("claude").path
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 idle") { h.read("idle") != nil }, "launch 1 never went idle") else { return }
        let sid = h.sid
        try FileManager.default.setAttributes([.posixPermissions: 0o644], ofItemAtPath: stub)
        defer { try? FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: stub) }
        h.must(try h.run(["switch", "work", "--now", "--session", sid]).code == 0, "switch failed")
        let res = h.wait(run)
        XCTAssertNotEqual(res.code, 0, "exit code 0 after a failed spawn")
        knownBug("F-09", "Supervisor.swift:192-197 (cannot start ..., exit 127, no resume line)") {
            XCTAssertTrue(res.stderr.contains("sessionhopper --resume \(sid)"), "stderr: \(res.stderr)")
        }
    }

    /// F-10 GUARD: a gateway target without a key is skipped with its message.
    func test_F10_gatewayTargetWithoutAKeyIsSkippedWithItsMessage() throws {
        try h.addGateway("gw", keyFile: false)
        try h.config { $0.autoMove = true; $0.moveNowAtHard = true; $0.waitForReset = false }
        try h.limits("work", five: 98)
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; usage 98; mark used; nap 8; exit 0;;
            *) exit 0;;
            esac
            """)
        let r = try h.run([])
        XCTAssertEqual(r.code, 2, r.stderr)
        XCTAssertTrue(r.stderr.contains("gw: no API key ("), r.stderr)
        XCTAssertTrue(r.stderr.contains("skipping it"), r.stderr)
        XCTAssertFalse(h.events("park").isEmpty, "the session was not parked")
    }
}
