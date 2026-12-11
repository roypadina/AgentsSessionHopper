import XCTest
@testable import SessionHopperCore

/// J (background jobs, teammates, stale job lists) scenarios of docs/qa.
final class SwitchJobsTests: QACase {
    private let teammate = #"{"id":"t1","type":"teammate","status":"running","description":"reviewer"}"#
    private let alpha = #"{"id":"a1","type":"subagent","status":"running","description":"alpha-task"}"#
    private let beta = #"{"id":"b1","type":"subagent","status":"running","description":"beta-task"}"#

    /// J-01 XFAIL-C: a teammate that never ends cannot hold a queued move forever.
    func test_J01_jobThatNeverEndsCannotHoldAMoveForever() throws {
        try skipXFailOnLinux()
        try h.scenario("""
            case "$SN" in
            1) boot startup; tx user go; tx reply; emit Stop ',"background_tasks":[\(teammate)]'; mark stopped; nap 6; exit 0;;
            2) boot resume; submit_owed; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([], extraEnv: [QA.jobWait: "1"])
        guard h.must(h.waitFor("launch 1 stopped") { h.read("stopped") != nil }, "launch 1 never ended its turn") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        knownBug("J-01", "Supervisor.swift:238, :260; HookHandler.swift:67-69") {
            h.waitFor("launch 2 within 3 s", timeout: 3) { h.launchCount(session: sid) >= 2 }
            assertResumed(2, .any, jobs: ["teammate t1 - reviewer"])
        }
        _ = h.wait(run)
    }

    /// J-02 XFAIL-C: SubagentStop clears the finished subagent, so the queued move runs at once and silently.
    func test_J02_finishedJobStopsBlockingWhenReported() throws {
        try skipXFailOnLinux()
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
        let run = try h.start([], extraEnv: [QA.jobWait: "60"])
        guard h.must(h.waitFor("launch 1 stopped") { h.read("stopped") != nil }, "launch 1 never ended its turn") else { return }
        let sid = h.sid
        h.must(h.hooks(1).contains("SubagentStop"), "the SubagentStop hook did not run")
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        knownBug("J-02", "LaunchPlan.swift:6; HookHandler.swift:58-85 (SubagentStop not registered, not handled)") {
            h.waitFor("launch 2 within 1 s", timeout: 1) { h.launchCount(session: sid) >= 2 }
            assertSilent(2)
        }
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
        try skipXFailOnLinux()
        let run = try cutInAfterAJobList(subagentStop: true)
        defer { if let run { _ = h.wait(run) } }
        h.must(h.hooks(1).contains("SubagentStop"), "the SubagentStop hook did not run")
        knownBug("J-04", "Supervisor.swift:358-360 (end() copies jobs from the previous Stop)") {
            let p = h.prompt(2) ?? ""
            XCTAssertTrue(p.contains("beta-task"), "B is not listed: \(p.suffix(200))")
            XCTAssertFalse(p.contains("alpha-task"), "A is listed although it finished: \(p.suffix(200))")
        }
    }

    /// J-05 XFAIL-C: with no newer signal the old list is not presented as "still running".
    func test_J05_oldJobListIsNotPresentedAsStillRunning() throws {
        try skipXFailOnLinux()
        let run = try cutInAfterAJobList(subagentStop: false)
        defer { if let run { _ = h.wait(run) } }
        knownBug("J-05", "LaunchPlan.swift:107 (plain header over a stale list)") {
            let p = h.prompt(2) ?? ""
            XCTAssertFalse(p.contains(QA.jobsHeader + "\n- subagent a1 - alpha-task"), "stale list under the plain header: \(p.suffix(200))")
        }
    }

    /// J-06 XFAIL-S: a limit-stop move is not blocked by the job list.
    func test_J06_limitStopMoveIsNotBlockedByJobs() throws {
        try skipXFailOnLinux()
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
        guard h.must(h.waitFor("launch 1 limit stop") { h.read("failed1") != nil }, "launch 1 never hit the limit") else { return }
        let sid = h.sid
        knownBug("J-06", "Supervisor.swift:238, :260, :344 (idle() needs empty jobs for every pending kind)") {
            h.waitFor("launch 2 within 3 s", timeout: 3) { h.launchCount(session: sid) >= 2 }
            XCTAssertEqual(h.profileDir(2), h.workDir.path)
            assertResumed(2, .limit, jobs: ["teammate t1 - reviewer"])
        }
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
}
