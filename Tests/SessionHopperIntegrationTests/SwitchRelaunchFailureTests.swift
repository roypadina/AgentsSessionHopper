import XCTest
@testable import SessionHopperCore

/// F (relaunch failure, dialogs, dead login) scenarios of docs/qa.
final class SwitchRelaunchFailureTests: QACase {
    private let idleLaunch1 = "boot startup; emit UserPromptSubmit; tx user go; turn_ok; mark idle"

    /// F-01 XFAIL-S: the relaunched Claude Code exits at once; the session goes back where it was.
    func test_F01_relaunchThatExitsAtOnceFallsBackToThePreviousProfile() throws {
        try skipXFailOnLinux()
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
        knownBug("F-01", "Supervisor.swift:208-217 (the child's exit code ends the session)") {
            h.waitFor("launch 3 within 3 s", timeout: 3) { h.launchCount(session: sid) >= 3 }
            let a = h.argv(3)
            XCTAssertTrue(a?.contains("--resume") ?? false, "launch 3 has no --resume: \(a ?? [])")
            XCTAssertTrue(h.profileDir(3) == nil || h.profileDir(3) == h.defaultDir.path, "launch 3 not on default: \(h.profileDir(3) ?? "nil")")
            XCTAssertFalse(h.events(QA.evRelaunchFailed, session: sid).isEmpty, "no relaunch_failed event")
            XCTAssertTrue(res.stderr.lowercased().contains("exit"), "stderr says nothing about the failed relaunch: \(res.stderr)")
            XCTAssertEqual(res.code, 0)
        }
    }

    /// F-02 XFAIL-S: an explicit move to a logged-out profile does not end the session.
    func test_F02_moveToALoggedOutProfileKeepsTheSession() throws {
        try skipXFailOnLinux()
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
        let res = h.wait(run)
        knownBug("F-02", "Supervisor.swift:242, :142-148 (the child is ended before the pre-check)") {
            XCTAssertNil(h.read("killed1"), "launch 1 was ended although the move cannot happen")
            XCTAssertEqual(h.launchCount(session: sid), 1)
            XCTAssertTrue((r.stdout + r.stderr + res.stderr).contains("work: not logged in"), "nobody said why: \(r.stdout) \(res.stderr)")
            XCTAssertTrue(h.events("park", session: sid).isEmpty, "the session was parked")
        }
    }

    /// F-05 XFAIL-C: a relaunch that never reports SessionStart is reported as stalled.
    func test_F05_relaunchThatNeverReportsSessionStartIsStalled() throws {
        try skipXFailOnLinux()
        try h.scenario("""
            case "$SN" in
            1) \(idleLaunch1); nap 8; exit 0;;
            2) mark l2; nap 6; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([], extraEnv: [QA.startWatchdog: "1"])
        guard h.must(h.waitFor("launch 1 idle") { h.read("idle") != nil }, "launch 1 never went idle") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        guard h.must(h.waitFor("launch 2 up") { h.read("l2") != nil }, "launch 2 never started") else { return }
        knownBug("F-05", "no SessionStart watchdog (SESSIONHOPPER_START_WATCHDOG unread)") {
            h.waitFor("stalled event within 3 s", timeout: 3) { !h.events(QA.evStalled, session: sid).isEmpty }
            XCTAssertEqual(h.events(QA.evStalled, session: sid).last?.detail, "no_session_start")
            XCTAssertNotNil((try? h.sessionStatus(sid))??[QA.stalledSince], "status --json has no stalledSince")
        }
        _ = h.wait(run)
    }
}
