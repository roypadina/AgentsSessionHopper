import XCTest
@testable import SessionHopperCore

/// J (background jobs, teammates, stale job lists) scenarios of docs/qa.
final class SwitchJobsTests: QACase {
    private let teammate = #"{"id":"t1","type":"teammate","status":"running","description":"reviewer"}"#
    private let alpha = #"{"id":"a1","type":"subagent","status":"running","description":"alpha-task"}"#
    private let beta = #"{"id":"b1","type":"subagent","status":"running","description":"beta-task"}"#

    /// J-01 XFAIL-C: a teammate that never ends cannot hold a queued move forever.
    func test_J01_jobThatNeverEndsCannotHoldAMoveForever() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; tx user go; tx reply; emit Stop ',"background_tasks":[\(teammate)]'; mark stopped; nap 15; exit 0;;
            2) boot resume; submit_owed; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([], extraEnv: [QA.jobWait: "1"])
        guard h.must(h.waitFor("launch 1 stopped") { h.read("stopped") != nil }, "launch 1 never ended its turn") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        h.waitFor("launch 2 within 10 s", timeout: 10) { h.read("l2") != nil }
        assertResumed(2, .any, jobs: ["teammate t1 - reviewer"])
        _ = h.wait(run)
    }

    /// J-02 XFAIL-C: SubagentStop clears the finished subagent, so the queued move runs at once and silently.
    func test_J02_finishedJobStopsBlockingWhenReported() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; tx user go; tx reply
               emit Stop ',"background_tasks":[\(alpha)]'
               emit SubagentStop ',"agent_id":"a1","background_tasks":[]'
               mark stopped; nap 6; exit 0;;
            2) boot resume; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([], extraEnv: [QA.jobWait: "60", QA.stopSettle: "0.3"])
        guard h.must(h.waitFor("launch 1 stopped") { h.read("stopped") != nil }, "launch 1 never ended its turn") else { return }
        let sid = h.sid
        h.must(h.hooks(1).contains("SubagentStop"), "the SubagentStop hook did not run")
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        h.waitFor("launch 2 within 1 s", timeout: 1) { h.launchCount(session: sid) >= 2 }
        assertSilent(2)
        _ = h.wait(run)
    }

    /// Turn 1 ends with subagent A listed; turn 2 is mid-flight. Optionally A finishes and B starts. Then `switch --now`.
    private func cutInAfterAJobList(subagentStop: Bool) throws -> Harness.Running? {
        let sub = subagentStop ? #"emit SubagentStop ',"agent_id":"a1","background_tasks":[\#(beta)]'"# : ":"
        try h.scenario("""
            case "$SN" in
            1) boot startup; tx user go; tx reply; emit Stop ',"background_tasks":[\(alpha)]'
               emit UserPromptSubmit; tx user again; tx tool_use
               \(sub)
               mark mid; nap 8; exit 0;;
            2) boot resume; submit_owed; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return nil }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--now", "--session", sid]).code == 0, "switch --now failed")
        guard h.waitFor("launch 2 up", { h.read("l2") != nil }) else { return run }
        h.must(h.prompt(2)?.contains(QA.cutMarker) ?? false, "the cut-in relaunch carries no cut prompt")
        return run
    }

    /// J-04 XFAIL-C: the cut-in prompt lists what ran at the cut (B), not the last Stop's list (A).
    func test_J04_cutInListsWhatRanAtTheCut() throws {
        let run = try cutInAfterAJobList(subagentStop: true)
        defer { if let run { _ = h.wait(run) } }
        h.must(h.hooks(1).contains("SubagentStop"), "the SubagentStop hook did not run")
        let p = h.prompt(2) ?? ""
        XCTAssertTrue(p.contains("beta-task"), "B is not listed: \(p.suffix(200))")
        XCTAssertFalse(p.contains("alpha-task"), "A is listed although it finished: \(p.suffix(200))")
    }

    /// J-05 XFAIL-C: with no newer signal the old list is not presented as "still running".
    func test_J05_oldJobListIsNotPresentedAsStillRunning() throws {
        let run = try cutInAfterAJobList(subagentStop: false)
        defer { if let run { _ = h.wait(run) } }
        let p = h.prompt(2) ?? ""
        XCTAssertFalse(p.contains(QA.jobsHeader + "\n- subagent a1 - alpha-task"), "stale list under the plain header: \(p.suffix(200))")
    }

    /// J-05 GUARD (G3-G5 review): Esc after a job list from an earlier turn, then `switch --now`: the list stays labelled stale.
    func test_J05_escThenSwitchNowKeepsTheOldJobListStale() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; tx user go; tx reply; emit Stop ',"background_tasks":[\(alpha)]'
               emit UserPromptSubmit; tx user again; tx tool_use; tx interrupt
               mark mid; nap 8; exit 0;;
            2) boot resume; submit_owed; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 interrupted") { h.read("mid") != nil }, "launch 1 never got interrupted") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--now", "--session", sid]).code == 0, "switch --now failed")
        guard h.must(h.waitFor("launch 2 up") { h.read("l2") != nil }, "launch 2 never came up") else { return }
        let p = h.prompt(2) ?? ""
        XCTAssertFalse(p.contains(QA.jobsHeader + "\n- subagent a1 - alpha-task"), "stale list under the plain header: \(p.suffix(200))")
        XCTAssertTrue(p.contains("Background jobs at the last turn end"), "no stale header: \(p.suffix(300))")
        _ = h.wait(run)
    }

    /// J-06 XFAIL-S: a limit-stop move is not blocked by the job list.
    func test_J06_limitStopMoveIsNotBlockedByJobs() throws {
        try h.config { $0.autoMove = true }
        try h.scenario("""
            case "$SN" in
            1) boot startup; tx user go; tx reply; emit Stop ',"background_tasks":[\(teammate)]'
               emit UserPromptSubmit; tx user again; turn_fail rate_limit
               mark failed1; nap 6; exit 0;;
            2) boot resume; submit_owed; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        // the move may kill launch 1 before it touches failed1, so launch 2 up counts as "limit hit" too
        guard h.must(h.waitFor("launch 1 limit stop") { h.read("failed1") != nil || h.read("l2") != nil }, "launch 1 never hit the limit") else { return }
        let sid = h.sid
        h.waitFor("launch 2 within 3 s", timeout: 3) { h.read("l2") != nil }
        XCTAssertEqual(h.profileDir(2), h.workDir.path)
        assertResumed(2, .limit, jobs: ["teammate t1 - reviewer"])
        _ = h.wait(run)
    }

    /// SC-01 XFAIL-S: an idle move with scheduled wakeups restores them (schedules-only prompt) and a turn starts.
    func test_SC01_idleMoveRestoresScheduledWakeups() throws {
        try skipXFailOnLinux()
        let cron = #"{"id":"c1","schedule":"*/10 * * * *","recurring":true,"prompt":"check the build"}"#
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx reply
               emit Stop ',"background_tasks":[],"session_crons":[\(cron)]'
               mark stopped; nap 8; exit 0;;
            2) boot resume; submit_owed; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 stopped") { h.read("stopped") != nil }, "launch 1 never ended its turn") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        guard h.must(h.waitFor("launch 2 up") { h.launchCount(session: sid) >= 2 }, "launch 2 never started") else { return }
        h.must(h.profileDir(2) == h.workDir.path, "launch 2 not on work")
        knownBug("SC-01", "Supervisor.swift:180-185 (an idle move sends no prompt, so wakeups die)") {
            XCTAssertTrue(h.prompt(2)?.contains("check the build") ?? false, "no cron line in the prompt: \(h.prompt(2) ?? "nil")")
            XCTAssertTrue(h.prompt(2)?.contains("CronList") ?? false, "no CronList instruction")
            assertResumed(2, .schedules, crons: ["check the build"])
        }
        _ = h.wait(run)
    }

    /// J-07 GUARD (first run: XFAIL-S passed, F1's job-wait bound covers parks): a park is not blocked by the job list beyond the bound.
    func test_J07_aParkIsNotBlockedByTheJobListBeyondTheBound() throws {
        try h.config { $0.waitForReset = false }
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx reply; emit Stop ',"background_tasks":[\(teammate)]'
               usage 98; wait_file "$(sf pending)"
               emit UserPromptSubmit; tx user again; tx reply; emit Stop ',"background_tasks":[\(teammate)]'
               nap 4; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start(["--only", "default"], extraEnv: [QA.jobWait: "1"])
        let r = h.wait(run)
        XCTAssertEqual(r.code, 2, "exit code (stderr: \(r.stderr.suffix(200)))")
        XCTAssertFalse(h.events("park").isEmpty, "no park event")
    }

    /// J-08: a hook from the previous child that lands after the relaunch must not block the new launch's move. `late` is the late hook.
    private func lateHook(_ name: String, _ late: String, pendingBefore: Bool) throws {
        let h = try Harness()
        defer { h.cleanup() }
        if pendingBefore { try h.write("", "keepbusy") }   // launch 2 stays mid-turn, so the queued move waits
        try h.scenario("""
            case "$SN" in
            1) boot startup; tx user go; tx reply
               ( sleep 2.5; \(late); mark late-done ) &
               mark l1; nap 8; exit 0;;
            2) boot resume; submit_owed
               if [ -e "$T/keepbusy" ]; then mark l2; wait_file "$T/finish2"; turn_ok; else turn_ok; mark l2; fi
               nap 6; exit 0;;
            3) boot resume; submit_owed; mark l3; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 up (\(name))") { h.read("l1") != nil }, "launch 1 never started") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--now", "--session", sid]).code == 0, "switch --now failed (\(name))")
        guard h.must(h.waitFor("launch 2 ended its turn (\(name))") { h.read("l2") != nil }, "launch 2 never ended its turn") else { return }
        if pendingBefore { h.must(try h.run(["switch", "default", "--session", sid]).code == 0, "switch default failed (\(name))") }
        guard h.must(h.waitFor("the late hook (\(name))") { h.read("late-done") != nil }, "the late hook never landed") else { return }
        if !pendingBefore {
            let order = (h.read("hooks.log") ?? "").split(separator: "\n").map(String.init)
            let s8 = String(sid.prefix(8))
            h.must((order.lastIndex(of: "\(s8) 1 \(late.split(separator: " ")[1])") ?? -1) > (order.lastIndex(of: "\(s8) 2 Stop") ?? Int.max),
                   "the late hook did not land after launch 2's Stop (\(name))")
        }
        if !pendingBefore { h.must(try h.run(["switch", "default", "--session", sid]).code == 0, "switch default failed (\(name))") }
        try h.write("", "finish2")
        h.waitFor("launch 3 soon (\(name))", timeout: 4) { h.launchCount(session: sid) >= 3 }
        XCTAssertGreaterThanOrEqual(h.launchCount(session: sid), 3, "\(name): launch 3 never started")
        _ = h.wait(run)
    }

    func test_J08_aLateHookFromThePreviousChildDoesNotBlockTheNewLaunch() throws {
        let job = #"{"id":"z","type":"shell","status":"running"}"#
        try lateHook("late Stop with a job", #"emit Stop ',"background_tasks":[\#(job)]'"#, pendingBefore: false)
        try lateHook("late UserPromptSubmit", "emit UserPromptSubmit ''", pendingBefore: false)
        try lateHook("late PostToolUse", "emit PostToolUse ''", pendingBefore: true)
    }

    /// J-11 DECISION: asking to move a session that leads teammates warns that they stop with the move (PD-2).
    func test_J11_switchWarnsThatTeammatesStopWithTheMove() throws {
        try skipXFailOnLinux()
        try h.scenario("""
            case "$SN" in
            1) boot startup; tx user go; tx reply; emit Stop ',"background_tasks":[\(teammate)]'; mark stopped; nap 6; exit 0;;
            2) boot resume; submit_owed; mark l2; nap 1; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([], extraEnv: [QA.jobWait: "1"])
        guard h.must(h.waitFor("launch 1 stopped") { h.read("stopped") != nil }, "launch 1 never ended its turn") else { return }
        let r = try h.run(["switch", "work", "--session", h.sid])
        h.must(r.code == 0, "switch failed")
        knownBug("J-11", "no warning that teammates stop with the move (PD-2)") {
            XCTAssertTrue(r.stdout.lowercased().contains("teammate"), "stdout names no teammate: \(r.stdout)")
        }
        _ = h.wait(run)
    }

    /// SC-02 GUARD: a cut-in move lists the scheduled tasks in its prompt.
    func test_SC02_cutInMoveListsTheScheduledTasks() throws {
        let cron = #"{"id":"c1","schedule":"*/10 * * * *","recurring":true,"prompt":"check the build"}"#
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx reply
               emit Stop ',"background_tasks":[],"session_crons":[\(cron)]'
               emit UserPromptSubmit; tx user again; tx tool_use; mark mid; nap 8; exit 0;;
            2) boot resume; submit_owed; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--now", "--session", sid]).code == 0, "switch --now failed")
        guard h.waitFor("launch 2 up", { h.read("l2") != nil }) else { return }
        XCTAssertTrue(h.prompt(2)?.contains(QA.cronsHeader) ?? false, "no schedules header: \(h.prompt(2) ?? "nil")")
        assertResumed(2, .cut, crons: ["*/10 * * * *", "check the build"])
        _ = h.wait(run)
    }

    /// SC-03: park, wait for the reset, relaunch: the scheduled wakeups are restored too.
    func test_SC03_parkThenResetRestoresScheduledWakeups() throws {
        let cron = #"{"id":"c1","schedule":"*/10 * * * *","recurring":true,"prompt":"check the build"}"#
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx reply
               emit Stop ',"background_tasks":[],"session_crons":[\(cron)]'
               emit UserPromptSubmit; tx user again; tx tool_use
               usage_at 98 $(in_s 3); wait_file "$(sf pending)"
               tx reply; emit Stop ',"background_tasks":[],"session_crons":[\(cron)]'
               mark stopped; nap 8; exit 0;;
            2) boot resume; submit_owed; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start(["--only", "default"], extraEnv: [QA.resetSlack: "0"])
        guard h.must(h.waitFor("launch 2 after the reset") { h.read("l2") != nil || h.launchCount() >= 2 }, "the session never came back after the park") else { return }
        h.must(!h.events("park").isEmpty, "no park event")
        h.waitFor("launch 2 took its prompt", timeout: 3) { h.read("submitted-\(h.sid.prefix(8))-2") != nil }
        assertResumed(2, .schedules, crons: ["check the build"])
        _ = h.wait(run)
    }
}
