import XCTest
@testable import SessionHopperCore

/// Switch QA suite, unit tier (hooks and Control). Plan IDs in the test names; see docs/qa/switch-test-plan.md.
final class SwitchQAUnitTests: QACase {
    let sb = Sandbox()
    let sid = "11111111-1111-1111-1111-111111111111"
    var env: HopperEnvironment { sb.env(["SESSIONHOPPER_SESSION_ID": sid, "SESSIONHOPPER_PROFILE": "work"]) }
    var f: SessionFiles { env.paths.session(sid) }

    @discardableResult
    func hook(_ body: String) -> String? { HookHandler.handle(input: Data(body.utf8), env: env, installedProfile: nil) }

    func ev(_ name: String, _ extra: String = "") -> String {
        #"{"hook_event_name":"\#(name)","session_id":"\#(sid)"\#(extra)}"#
    }

    let sub = #","agent_id":"a1","agent_type":"general-purpose""#

    func pend(_ to: String, _ trigger: String, _ source: String) throws {
        try FileIO.encode(PendingMove(to: to, trigger: trigger, source: source), to: f.pending)
    }

    func live() throws {
        try FileIO.encode(SessionRecord(session: sid, resume: sid, pid: getpid(), child: getpid(), profile: "work", cwd: "/", started: "t"), to: f.record)
    }

    func context(_ out: String?) -> String? { ((json(out)?["hookSpecificOutput"] as? [String: Any])?["additionalContext"]) as? String }
    func message(_ out: String?) -> String? { json(out)?["systemMessage"] as? String }

    // MARK: W-03, W-05, W-07

    func test_W03_subagentToolHookKeepsTheNotice() throws {
        try skipXFailOnLinux()
        try pend("personal", "confirm", "cli")
        let first = hook(ev("PostToolUse", sub))
        let afterSub = FileIO.exists(f.warned)
        let main = hook(ev("PostToolUse"))
        knownBug("W-03", "HookHandler.swift:64-65, :120-123") {
            XCTAssertNil(first, "a subagent hook got output: \(first ?? "")")
            XCTAssertFalse(afterSub, "a subagent hook consumed the notice (warned set)")
            XCTAssertEqual(self.context(main), HookHandler.agentNotice, "the main agent never got the notice")
        }
    }

    func test_W05_parkAndPauseNoticesGoToTheUserOnly() throws {
        try pend(PendingMove.park, "park", "engine")
        let park = hook(ev("PostToolUse"))
        XCTAssertTrue(message(park)?.contains("past its limit threshold") ?? false, park ?? "nil")
        XCTAssertNil(json(park)?["hookSpecificOutput"], "the agent is not told to stop early")
        FileIO.remove(f.warned)
        try pend(PendingMove.park, "paused", "engine")
        let paused = hook(ev("PostToolUse"))
        XCTAssertTrue(message(paused)?.contains("account is paused") ?? false, paused ?? "nil")
        XCTAssertNil(json(paused)?["hookSpecificOutput"])
    }

    func test_W07_userLineNamesTheTargetOrTheNextProfile() throws {
        try pend("personal", "confirm", "cli")
        XCTAssertTrue(message(hook(ev("PostToolUse")))?.contains("moves to personal when this turn ends") ?? false)
        FileIO.remove(f.warned)
        try pend(PendingMove.anywhere, "confirm", "cli")
        XCTAssertTrue(message(hook(ev("PostToolUse")))?.contains("moves to the next profile with room when this turn ends") ?? false)
    }

    // MARK: Q-07, Q-08, O-10

    func test_Q07_aCancelledOrDroppedMoveIsRetracted() throws {
        try skipXFailOnLinux()
        try live()
        try pend("personal", "confirm", "cli")
        XCTAssertNotNil(context(hook(ev("PostToolUse"))), "HARNESS: setup: the notice was delivered")
        XCTAssertNotNil(try Control.cancelMove(session: sid, env: env), "HARNESS: setup: a move was pending")
        let afterCancel = hook(ev("PostToolUse"))
        let again = hook(ev("PostToolUse"))
        // Variant: hold on drops an engine auto move.
        try pend("personal", "auto", "engine")
        XCTAssertNotNil(context(hook(ev("PostToolUse"))), "HARNESS: setup: the second notice was delivered")
        try Control.setHold(session: sid, on: true, env: env)
        XCTAssertFalse(FileIO.exists(f.pending), "HARNESS: setup: hold dropped the auto move")
        let afterHold = hook(ev("PostToolUse"))
        knownBug("Q-07", "Session.swift:103-111, :127-129; HookHandler.swift:120-138") {
            for (what, out) in [("cancel", afterCancel), ("hold", afterHold)] {
                let c = self.context(out)
                XCTAssertNotNil(c, "\(what): no retraction for the agent: \(out ?? "nil")")
                XCTAssertTrue(c?.lowercased().contains("normal") ?? false, "\(what): says to carry on normally")
            }
            XCTAssertNil(again, "once")
        }
    }

    func test_Q08_aNewMoveIsAnnouncedAgainAfterADrop() throws {
        try skipXFailOnLinux()
        // Variant a: the first move is dropped by hold.
        try live()
        try pend("personal", "auto", "engine")
        XCTAssertNotNil(context(hook(ev("PostToolUse"))), "HARNESS: setup: notice for A delivered")
        try Control.setHold(session: sid, on: true, env: env)
        XCTAssertFalse(FileIO.exists(f.pending), "HARNESS: setup: A dropped")
        try pend("home", "confirm", "cli")
        let a = hook(ev("PostToolUse"))
        // Variant b: B replaces A without a cancel (a fresh session state).
        FileIO.remove(f.warned)
        FileIO.remove(f.pending)
        try pend("personal", "confirm", "cli")
        XCTAssertNotNil(context(hook(ev("PostToolUse"))), "HARNESS: setup: notice for A delivered (b)")
        try pend("home", "confirm", "cli")
        let b = hook(ev("PostToolUse"))
        knownBug("Q-08", "Session.swift:95, :127-129; Supervisor.swift:239-240; HookHandler.swift:122") {
            for (what, out) in [("hold then new move", a), ("replaced move", b)] {
                XCTAssertEqual(self.context(out), HookHandler.agentNotice, "\(what): the new move is silent")
                XCTAssertTrue(self.message(out)?.contains("moves to home") ?? false, "\(what): the user line names B: \(self.message(out) ?? "nil")")
            }
        }
    }

    func test_O10_holdOnAlsoCancelsAnEngineQueuedLimitStop() throws {
        try skipXFailOnLinux()
        try live()
        try pend("personal", "limit_stop", "engine")
        XCTAssertTrue(FileIO.exists(f.pending), "HARNESS: setup: pending written")
        try Control.setHold(session: sid, on: true, env: env)
        knownBug("O-10", "Session.swift:127") {
            XCTAssertFalse(FileIO.exists(self.f.pending), "hold left the engine's limit_stop move")
        }
    }

    // MARK: T-03, J-03, J-09, J-10, SC-04

    func test_T03_mainThreadToolActivityAfterStopMarksTheTurnBusy() throws {
        try skipXFailOnLinux()
        hook(ev("UserPromptSubmit"))
        hook(ev("Stop"))
        XCTAssertFalse(FileIO.exists(f.busy), "HARNESS: setup: Stop ended the turn")
        hook(ev("PostToolUse"))
        let mainBusy = FileIO.exists(f.busy)
        FileIO.remove(f.busy)
        hook(ev("PostToolUse", sub))
        let subBusy = FileIO.exists(f.busy)
        knownBug("T-03", "HookHandler.swift:64-65") {
            XCTAssertTrue(mainBusy, "a main-thread PostToolUse after Stop did not mark the turn busy")
        }
        XCTAssertFalse(subBusy, "a background subagent's hook must not mark the turn busy")
    }

    func test_J03_subagentStopRefreshesTheJobList() throws {
        try skipXFailOnLinux()
        hook(ev("Stop", #","background_tasks":[{"id":"old","type":"shell","status":"running","command":"sleep 99"}]"#))
        XCTAssertEqual(FileIO.readString(f.jobs), "shell old - sleep 99\n", "HARNESS: setup: jobs from the earlier Stop")
        hook(ev("UserPromptSubmit"))
        XCTAssertTrue(FileIO.exists(f.busy), "HARNESS: setup: a turn is running")
        hook(ev("SubagentStop", sub + #","background_tasks":[]"#))
        let emptied = !FileIO.exists(f.jobs)
        hook(ev("SubagentStop", sub + #","background_tasks":[{"id":"n1","type":"shell","status":"running","command":"npm test"}]"#))
        let rewritten = FileIO.readString(f.jobs)
        XCTAssertTrue(FileIO.exists(f.busy), "SubagentStop leaves busy alone")
        knownBug("J-03", "HookHandler.swift:58-85; LaunchPlan.swift:6") {
            XCTAssertTrue(emptied, "jobs not removed by SubagentStop with no tasks")
            XCTAssertEqual(rewritten, "shell n1 - npm test\n", "jobs not rewritten by SubagentStop")
            XCTAssertTrue(LaunchPlan.hookEvents.contains("SubagentStop"), "the engine does not listen to SubagentStop")
        }
    }

    func test_J09_onlyRunningAndPendingTasksCountAsJobs() {
        let tasks = ["running", "pending", "completed", "failed", "killed", "mystery"]
            .map { #"{"id":"\#($0)","type":"shell","status":"\#($0)","command":"c"}"# }
            + [#"{"id":"nostatus","type":"shell","command":"c"}"#]
        hook(ev("Stop", #","background_tasks":[\#(tasks.joined(separator: ","))]"#))
        let lines = (FileIO.readString(f.jobs) ?? "").split(separator: "\n").map(String.init)
        XCTAssertEqual(lines, ["shell running - c", "shell pending - c", "shell nostatus - c"])
    }

    func test_J10_jobLinesCarryADescriptionForEveryTaskType() throws {
        try skipXFailOnLinux()
        let cases: [(task: [String: Any], needles: [String])] = [
            (["id": "w1", "type": "workflow", "name": "deploy-flow"], ["deploy-flow"]),
            (["id": "m1", "type": "monitor", "name": "watch-ci"], ["watch-ci"]),
            (["id": "t1", "type": "mcp", "server": "github", "tool": "list_prs"], ["github", "list_prs"]),
        ]
        let lines = cases.map { HookHandler.describe($0.task) }
        knownBug("J-10", "HookHandler.swift:89-95") {
            for (c, line) in zip(cases, lines) {
                for n in c.needles { XCTAssertTrue(line.contains(n), "line for \(c.task["type"] ?? "?") lacks \(n): \(line.debugDescription)") }
            }
        }
    }

    func test_SC04_subagentStopRefreshesTheScheduledTaskList() throws {
        try skipXFailOnLinux()
        hook(ev("Stop", #","session_crons":[{"id":"c0","schedule":"0 * * * *","recurring":true,"prompt":"old"}]"#))
        XCTAssertNotNil(FileIO.readString(f.crons), "HARNESS: setup: crons from the earlier Stop")
        hook(ev("SubagentStop", sub + #","session_crons":[]"#))
        let emptied = !FileIO.exists(f.crons)
        hook(ev("SubagentStop", sub + #","session_crons":[{"id":"c1","schedule":"*/5 * * * *","recurring":true,"prompt":"ping"}]"#))
        let rewritten = FileIO.readString(f.crons)
        knownBug("SC-04", "HookHandler.swift:58-85") {
            XCTAssertTrue(emptied, "crons not removed by SubagentStop with no entries")
            XCTAssertEqual(rewritten, "*/5 * * * * (recurring) - ping\n", "crons not rewritten by SubagentStop")
        }
    }
}
