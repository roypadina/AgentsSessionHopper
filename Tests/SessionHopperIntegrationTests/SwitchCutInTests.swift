import XCTest
@testable import SessionHopperCore

/// H (hard and now cut-in) scenarios of docs/qa.
final class SwitchCutInTests: QACase {
    /// Launch 1 mid-turn, launch 2 resumes with its prompt (the R-01 shape). Extra lines run in launch 1 after `mid`.
    private func cutScenario(l1: String = "nap 10") -> String {
        """
        case "$SN" in
        1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; \(l1); exit 0;;
        2) boot resume; submit_owed; mark l2; nap 3; exit 0;;
        *) exit 0;;
        esac
        """
    }

    /// H-01 GUARD: `--now` on an idle session resumes silently.
    func test_H01_nowOnAnIdleSessionResumesSilently() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; turn_ok; mark idle; nap 10; exit 0;;
            2) boot resume; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 idle") { h.read("idle") != nil }, "launch 1 never went idle") else { return }
        let sid = h.sid
        let r = try h.run(["switch", "work", "--now", "--session", sid])
        XCTAssertEqual(r.code, 0, r.stderr)
        XCTAssertTrue(r.stdout.contains("Moving session") && r.stdout.contains("work now"), r.stdout)
        guard h.waitFor("launch 2 up", { h.read("l2") != nil }) else { _ = h.wait(run); return }
        assertSilent(2)
        XCTAssertEqual(h.profileDir(2), h.workDir.path)
        _ = h.wait(run)
    }

    /// H-02 DECISION: `switch --now` with nowhere to go is refused and nothing is killed (PD-12).
    func test_H02_nowWithNowhereToGoIsRefusedAndNothingIsKilled() throws {
        try skipXFailOnLinux()
        try h.limits("work", five: 99)
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark mid; nap 6; mark alive; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        let r = try h.run(["switch", "--now", "--session", sid])
        h.quiet()
        let launches = h.launchCount(session: sid)
        _ = h.wait(run, timeout: 25)
        knownBug("H-02", "the child is ended mid-turn, pick finds nothing, the session parks (Supervisor.swift:233-236, :136-140)") {
            XCTAssertEqual(r.code, 1, "CLI exit: \(r.stdout) \(r.stderr)")
            XCTAssertEqual(launches, 1, "launches after quiet")
            XCTAssertNotNil(h.read("alive"), "the turn did not go on")
        }
    }

    /// H-03 GUARD: a child that ignores SIGTERM is killed after the grace time and the move completes.
    func test_H03_aChildThatIgnoresTermIsKilledAfterTheGrace() throws {
        try h.scenario(cutScenario(l1: "ignore_term; mark mid; nap 10"))
        let run = try h.start([], extraEnv: [QA.killGrace: "1"])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        let firstPid = (h.read("pids") ?? "").split(separator: "\n").compactMap { Int32($0) }.first
        try h.write("", "req")
        h.must(try h.run(["switch", "work", "--now", "--session", sid]).code == 0, "switch --now failed")
        guard h.waitFor("launch 2 up", { h.read("l2") != nil }) else { _ = h.wait(run); return }
        guard let req = h.markTime("req"), let up = h.markTime("up-\(sid.prefix(8))-2") else { XCTFail("HARNESS: no req/up marks"); _ = h.wait(run); return }
        let dt = up.timeIntervalSince(req)
        XCTAssertGreaterThanOrEqual(dt, 1, "launch 2 came before the grace time (\(dt) s)")
        XCTAssertLessThanOrEqual(dt, 3, "launch 2 came after \(dt) s")
        if let p = firstPid { XCTAssertTrue(kill(p, 0) == -1 && errno == ESRCH, "the first stub is still alive") } else { XCTFail("HARNESS: no pid") }
        assertResumed(2, .cut)
        _ = h.wait(run)
    }

    /// H-04 DECISION: going back up from allowed extra usage waits for the turn end (PD-9).
    func test_H04_goingBackUpFromExtraUsageWaitsForTheTurnEnd() throws {
        try skipXFailOnLinux()
        try h.config {
            $0.autoMove = true
            $0.moveNowAtHard = true
            if let i = $0.profiles.firstIndex(where: { $0.name == "work" }) { $0.profiles[i].extraUsage = true }
        }
        try h.limits("default", five: 99, resets: Date().timeIntervalSince1970 + 4)
        try h.limits("work", five: 98)
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark busy1; nap 6; mark turn-finished; turn_ok; nap 8; exit 0;;
            2) boot resume; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1") { h.read("busy1") != nil }, "launch 1 never got busy") else { return }
        let sid = h.sid
        h.must(h.profileDir(1, session: sid) == h.workDir.path, "launch 1 did not start on work's extra usage")
        h.waitFor("launch 2", timeout: 20) { h.launchCount(session: sid) >= 2 }
        _ = h.wait(run, timeout: 25)
        knownBug("H-04", "going back up from extra usage counts as urgent: the turn is cut (Policy.swift:133, :159-166)") {
            XCTAssertNotNil(h.read("turn-finished"), "the turn was cut before it finished")
            XCTAssertTrue(h.hooks(1, session: sid).contains("Stop"), "launch 2 came before the Stop")
            XCTAssertNil(h.profileDir(2, session: sid), "launch 2 is not on default")
            XCTAssertEqual(h.events("switch").last?.trigger, "auto")
        }
    }

    /// H-05 GUARD: urgent park mid-turn, wait for the reset, relaunch: the cut work gets its prompt.
    func test_H05_urgentParkThenResetRelaunchCarriesTheCutPrompt() throws {
        try h.config { $0.moveNowAtHard = true }
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark mid; usage_at 98 $(in_s 3); nap 12; exit 0;;
            2) boot resume; submit_owed; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start(["--only", "default"], extraEnv: [QA.resetSlack: "0"])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        guard h.waitFor("launch 2 after the reset", { h.read("l2") != nil }) else { _ = h.wait(run); return }
        XCTAssertFalse(h.events("park").isEmpty, "no park event")
        XCTAssertNil(h.profileDir(2, session: sid), "launch 2 is not on default")
        assertResumed(2, .cut)
        _ = h.wait(run)
    }

    /// H-06 DECISION: an explicit switch onto a profile past its park threshold is refused unless forced (PD-10).
    func test_H06_switchOntoAProfilePastItsParkThresholdIsRefused() throws {
        try skipXFailOnLinux()
        try h.config { $0.parkBeforePaid = true; $0.waitForReset = false }
        try h.limits("work", five: 98)
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark mid; wait_file "$T/queued"; turn_ok; nap 6; exit 0;;
            2) boot resume; emit UserPromptSubmit; turn_ok; nap 3; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        let r = try h.run(["switch", "work", "--session", sid])
        try h.write("", "queued")
        h.quiet()
        let launches = h.launchCount(session: sid)
        _ = h.wait(run, timeout: 25)
        knownBug("H-06", "the move happens and the session parks at the end of its first turn there (Supervisor.swift:307-310)") {
            XCTAssertEqual(r.code, 1, "CLI exit: \(r.stdout) \(r.stderr)")
            let said = (r.stdout + r.stderr).lowercased()
            XCTAssertTrue(said.contains("98") && said.contains("force"), "no usage and force option named: \(said)")
            XCTAssertEqual(launches, 1, "launches")
        }
    }

    /// H-07 GUARD: `hold on --all` stops urgent cut-ins for every session.
    func test_H07_holdAllStopsUrgentCutIns() throws {
        try h.config { $0.autoMove = true; $0.moveNowAtHard = true }
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark mid; wait_file "$T/held"; usage 98; mark u98; nap 5; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        h.must(try h.run(["hold", "on", "--all"]).code == 0, "hold on --all failed")
        try h.write("", "held")
        guard h.must(h.waitFor("usage 98") { h.read("u98") != nil }, "the usage never arrived") else { _ = h.wait(run); return }
        h.quiet()
        XCTAssertEqual(h.launchCount(session: sid), 1, "a cut-in happened under hold --all")
        XCTAssertTrue(h.events("switch").isEmpty, "switch events: \(h.events("switch").map { $0.trigger ?? "?" })")
        _ = h.wait(run)
    }

    /// H-08 GUARD: `--now` wins over a queued confirm to another target: one relaunch.
    func test_H08_nowWinsOverAQueuedConfirmToAnotherTarget() throws {
        try h.addProfile("spare")
        try h.scenario(cutScenario(l1: "mark mid; nap 10"))
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "spare", "--session", sid]).code == 0, "switch spare failed")
        h.must(h.waitFor("the queued confirm") { h.sessionFiles(sid).contains("pending") }, "no pending move")
        h.must(try h.run(["switch", "work", "--now", "--session", sid]).code == 0, "switch work --now failed")
        guard h.waitFor("launch 2 up", { h.read("l2") != nil }) else { _ = h.wait(run); return }
        XCTAssertEqual(h.profileDir(2, session: sid), h.workDir.path, "launch 2 is not on work")
        assertResumed(2, .cut)
        h.quiet()
        XCTAssertEqual(h.launchCount(session: sid), 2, "a third launch")
        _ = h.wait(run)
    }
}
