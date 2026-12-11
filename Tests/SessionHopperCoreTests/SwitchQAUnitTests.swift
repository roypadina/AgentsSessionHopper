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

/// Switch QA suite, unit tier U2: tables and pure policy (T-07 T-08 R-07 R-13 Q-13 L-08 L-14 K-01).
final class SwitchQATablesTests: QACase {
    let sb = Sandbox()

    // Transcript lines as in ResumePromptTests.
    let prompt = #"{"type":"user","message":{"content":"fix the tests"}}"#
    let toolUse = #"{"type":"assistant","message":{"stop_reason":"tool_use","content":[{"type":"tool_use","name":"Bash"}]}}"#
    let toolResult = #"{"type":"user","message":{"content":[{"type":"tool_result","content":"ok"}]}}"#
    let reply = #"{"type":"assistant","message":{"stop_reason":"end_turn","content":[{"type":"text","text":"Done."}]}}"#
    let noise = #"{"type":"attachment","attachment":{"type":"hook_success"}}"#

    func finished(_ lines: [String], trailingNewline: Bool = true) -> Bool {
        sb.write(lines.joined(separator: "\n") + (trailingNewline ? "\n" : ""), "t.jsonl")
        return Transcripts.turnFinished(sb.root.appendingPathComponent("t.jsonl"))
    }

    // MARK: T-07, T-08

    func test_T07_turnFinishedTableAddedRows() {
        let interrupt = #"{"type":"user","message":{"content":"[Request interrupted by user]"}}"#
        let interruptTool = #"{"type":"user","message":{"content":[{"type":"text","text":"[Request interrupted by user for tool use]"}]}}"#
        XCTAssertTrue(finished([prompt, toolUse, toolResult, interrupt]), "interrupt marker after a tool call")
        XCTAssertTrue(finished([prompt, toolUse, interruptTool]), "interrupt for tool use after a tool call")
        XCTAssertTrue(finished([prompt, reply, #"{"type":"user","message":{"content":"{\"type\":\"us"#], trailingNewline: false), "a reply then a truncated last line")
        XCTAssertTrue(finished([]), "an empty file")
        XCTAssertTrue(finished([prompt, reply, #"{"type":"user","message":{"content":"<system-reminder>x</system-reminder>"}}"#]), "a reply then a user text starting with <")
        XCTAssertTrue(finished([prompt, reply, #"{"type":"user","message":{"content":"/clear"}}"#]), "a reply then a user text starting with /")
        // Mirror rows: the same tails with the turn really cut stay unfinished.
        XCTAssertFalse(finished([prompt, toolUse, toolResult]), "mirror: tool result is cut")
        XCTAssertFalse(finished([prompt, toolUse, toolResult, #"{"type":"user","message":{"content":"<x>y</x>"}}"#]), "mirror: a < prompt does not decide, the cut shows")
    }

    func test_T08_aLongTailOfUndecidingRecordsIsNotFinished() throws {
        try skipXFailOnLinux()
        XCTAssertFalse(finished([prompt, toolUse, toolResult]), "HARNESS: setup: the short transcript is cut off")
        let tail = Array(repeating: noise, count: 600_000 / (noise.utf8.count + 1) + 1)
        let long = finished([prompt, toolUse, toolResult] + tail)
        knownBug("T-08", "Transcripts.swift:124-146") {
            XCTAssertFalse(long, "nothing recognisable in the last 512 KB reads as finished")
        }
    }

    // MARK: R-07, R-13

    func test_R07_promptComposition() {
        let jobs = ["shell b1 - tail -f build.log"], crons = ["*/5 * * * * (recurring) - ping"]
        let login = "login expired", limit = "stopped on a usage limit", cut = "restarted Claude Code in the middle"
        for loginFailed in [false, true] { for limitStop in [false, true] { for j in [[], jobs] { for c in [[], crons] {
            let p = LaunchPlan.continuePrompt(jobs: j, crons: c, limitStop: limitStop, loginFailed: loginFailed)
            let tag = "login=\(loginFailed) limit=\(limitStop) jobs=\(j.count) crons=\(c.count)"
            XCTAssertTrue(p.hasPrefix("[sessionhopper] "), tag)
            let want = loginFailed ? login : limitStop ? limit : cut
            for (k, needle) in [("login", login), ("limit", limit), ("cut", cut)] {
                XCTAssertEqual(p.contains(needle), needle == want, "\(tag): reason text \(k)")
            }
            XCTAssertEqual(p.contains("Background jobs that were still running:\n- \(jobs[0])"), !j.isEmpty, tag)
            XCTAssertEqual(p.contains("Scheduled tasks before the move"), !c.isEmpty, tag)
            if !j.isEmpty, !c.isEmpty { XCTAssertLessThan(p.range(of: "Background jobs")!.lowerBound, p.range(of: "Scheduled tasks")!.lowerBound, "jobs block before crons: \(tag)") }
            XCTAssertFalse(p.contains("{"), "an unreplaced placeholder: \(tag)")
        } } } }
        let own = LaunchPlan.continuePrompt(jobs: jobs, crons: crons, limitStop: true, from: "a", to: "b", template: "R={reason}|J={jobs}|C={crons}|{from}>{to}")
        XCTAssertTrue(own.hasPrefix("[sessionhopper] R="), own)
        for token in ["{reason}", "{jobs}", "{crons}", "{from}", "{to}"] { XCTAssertFalse(own.contains(token), "own template keeps \(token)") }
        XCTAssertTrue(own.contains("|a>b"), own)
        XCTAssertTrue(own.contains(jobs[0]) && own.contains(crons[0]) && own.contains(limit), own)
        // Blank own template = the default.
        XCTAssertTrue(LaunchPlan.continuePrompt(jobs: [], limitStop: false, template: "  \n").contains("Re-read the end of the conversation"))
        // describe caps the description at 160 characters.
        let line = HookHandler.describe(["type": "shell", "id": "b9", "command": String(repeating: "x ", count: 300)])
        let desc = line.dropFirst("shell b9 - ".count).dropLast()
        XCTAssertTrue(line.hasPrefix("shell b9 - "), line)
        XCTAssertLessThanOrEqual(desc.count, 160, "job description cap")
        XCTAssertGreaterThan(desc.count, 100, "the cap trims, it does not empty")
    }

    func test_R13_relaunchArgsTable() {
        XCTAssertEqual(LaunchPlan.relaunchArgs(["fix the tests"]), [], "case 1: prompt dropped")
        XCTAssertEqual(LaunchPlan.relaunchArgs(["--model", "opus"]), ["--model", "opus"], "case 2: flag value kept")
        XCTAssertEqual(LaunchPlan.relaunchArgs(["--model", "opus", "fix"]), ["--model", "opus"], "case 3: prompt dropped, flag kept")
        // Known limit (LaunchPlan.swift:55-56, "shortcut"): a boolean flag followed by a word keeps the word.
        XCTAssertEqual(LaunchPlan.relaunchArgs(["--verbose", "word"]), ["--verbose", "word"], "case 4: documented shortcut")
    }

    // MARK: Q-13

    func test_Q13_anAmbiguousSessionPrefixMatchesNothing() throws {
        try skipXFailOnLinux()
        let env = sb.env()
        let ids = ["aaaa1111-0000-0000-0000-000000000000", "aaaa2222-0000-0000-0000-000000000000"]
        for (i, id) in ids.enumerated() {
            try FileIO.encode(SessionRecord(session: id, resume: id, pid: getpid(), child: getpid(), profile: "work", cwd: "/", started: "t\(i)"), to: env.paths.session(id).record)
        }
        XCTAssertEqual(Sessions.find(ids[0], env.paths)?.record.session, ids[0], "HARNESS: setup: full id finds the first")
        XCTAssertEqual(Sessions.find(ids[1], env.paths)?.record.session, ids[1], "HARNESS: setup: full id finds the second")
        let ambiguous = Sessions.find("aaaa", env.paths)
        let empty = Sessions.find("", env.paths)
        knownBug("Q-13", "Session.swift:76-78") {
            XCTAssertNil(ambiguous, "a prefix of two sessions matched \(ambiguous?.record.session ?? "")")
            XCTAssertNil(empty, "the empty string matched \(empty?.record.session ?? "")")
        }
    }

    // MARK: L-08

    func test_L08_aLowerSampleOfTheSameWindowKeepsTheHigherOne() throws {
        try skipXFailOnLinux()
        let env = sb.env(["SESSIONHOPPER_PROFILE": "work"])
        let r = FileIO.now() + 3600
        func sample(_ pct: Int, _ resets: Double) {
            let input = #"{"session_id":"s","rate_limits":{"five_hour":{"used_percentage":\#(pct),"resets_at":\#(resets)}}}"#
            _ = StatusLineBridge.run(input: Data(input.utf8), env: env, installedProfile: nil)
        }
        sample(96, r)
        XCTAssertEqual(LimitStore.read("work", env.paths)?.fiveHour?.usedPercentage, 96, "HARNESS: setup: 96 recorded")
        sample(10, r)
        let same = LimitStore.read("work", env.paths)?.fiveHour?.usedPercentage
        sample(10, r + 18_000)
        let later = LimitStore.read("work", env.paths)?.fiveHour?.usedPercentage
        knownBug("L-08", "StatusLineBridge.swift:14-15 (PD-8)") {
            XCTAssertEqual(same, 96, "last writer wins: a lower sample of the same window overwrote it")
            XCTAssertEqual(later, 10, "a sample with a later resets_at replaces it")
        }
    }

    // MARK: L-14

    func test_L14_policyDoesNotLeaveThePickedProfileForAThird() {
        let names = ["a", "b", "c"]
        var counter: [String] = [], cases = 0
        let usages: [Double?] = [nil, 50, 90, 98]
        for ua in usages { for ub in usages { for uc in usages {
            for extra in [false, true] { for prio in 0..<8 {
                var order = names.map { profile($0) }
                for i in 0..<3 { order[i].priority = (prio >> i) & 1 == 0 ? 1 : 2; order[i].extraUsage = extra }
                var cfg = HopperConfig()
                cfg.profiles = order
                cfg.autoMove = true
                let us = [ua, ub, uc]
                var lim: [String: ProfileLimits] = [:]
                for (i, u) in us.enumerated() { if let u { lim[names[i]] = limits(u) } }
                let pol = Policy(config: cfg, limits: lim, now: 1000)
                for cur in names {
                    guard let t = pol.pick(order, excluding: cur) else { continue }
                    cases += 1
                    let d = pol.evaluate(current: t, order: order, held: false)
                    let to: String? = { switch d { case .suggest(let to, _), .autoMove(let to, _): return to; default: return nil } }()
                    if let to, to != cur {
                        counter.append("usage \(us) extra=\(extra) prio=\(prio) cur=\(cur): pick -> \(t.name), then evaluate -> \(to)")
                    }
                }
            } }
        } } }
        XCTAssertGreaterThan(cases, 1000, "HARNESS: the grid ran")
        XCTAssertTrue(counter.isEmpty, "\(counter.count) counter-examples of \(cases); first: \(counter.prefix(3))")
    }

    // MARK: K-01

    func test_K01_aWindowStopsCountingExactlyAtResetsAt() {
        let r: Double = 5000
        let l = ProfileLimits(fiveHour: LimitWindow(usedPercentage: 98, resetsAt: r), sevenDay: nil, sampledAt: 0)
        XCTAssertEqual(l.percent(now: r - 1), 98)
        XCTAssertNil(l.percent(now: r), "at resets_at the window no longer counts")
        let order = [profile("a")]
        func policy(_ now: Double) -> Policy {
            var cfg = HopperConfig(); cfg.profiles = order
            return Policy(config: cfg, limits: ["a": l], now: now)
        }
        XCTAssertNil(policy(r - 1).pick(order), "pick skips the full profile just before R")
        XCTAssertEqual(policy(r).pick(order)?.name, "a", "pick takes it at R")
        let next = policy(r - 1).nextRoom(order)
        XCTAssertEqual(next?.profile.name, "a")
        XCTAssertEqual(next?.at, r, "nextRoom is R")
    }
}
