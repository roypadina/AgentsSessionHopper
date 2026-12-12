import XCTest
@testable import SessionHopperCore

/// Idle guard, unit tier. Scenario IDs in the names: see docs/qa/switch-test-plan.md §2.20.
final class GuardTests: QACase {
    let sb = Sandbox()

    func testConfigDefaultsAndOldFileDecode() throws {
        let c = try JSONDecoder().decode(HopperConfig.self, from: Data(#"{"suggestThreshold":80}"#.utf8))
        XCTAssertTrue(c.idleGuard)
        XCTAssertEqual(c.guardIdleMinutes, 20)
        XCTAssertEqual(c.suggestThreshold, 80)
    }

    func testWrongTypedGuardKeysKeepTheirDefaultsAndTheRestOfTheFile() throws {
        let c = try JSONDecoder().decode(HopperConfig.self, from: Data(#"{"suggestThreshold":70,"idleGuard":"yes","guardIdleMinutes":"soon"}"#.utf8))
        XCTAssertTrue(c.idleGuard)
        XCTAssertEqual(c.guardIdleMinutes, 20)
        XCTAssertEqual(c.suggestThreshold, 70, "a hand-edited guard key must not reset the whole config")
    }

    func testSaveRefusesIdleMinutesBelowTheFloor() throws {
        var c = HopperConfig()
        c.guardIdleMinutes = 1.5
        XCTAssertThrowsError(try c.save(sb.env().paths))
        c.guardIdleMinutes = 2
        c.idleGuard = false
        try c.save(sb.env().paths)
        let back = HopperConfig.load(sb.env().paths)
        XCTAssertEqual(back.guardIdleMinutes, 2)
        XCTAssertFalse(back.idleGuard)
    }

    func testGuardFilesSurviveARelaunchButWakeFilesDoNot() {
        let f = sb.env().paths.session("s")
        XCTAssertTrue(f.all.contains(f.guard))
        XCTAssertFalse(f.turnFiles.contains(f.guard))
        for u in [f.wake, f.woke, f.waiter] { XCTAssertTrue(f.turnFiles.contains(u)) }
    }

    func testStoreUpdatesUnderLockAndSurvivesGarbage() throws {
        let paths = sb.env().paths, f = paths.session("s")
        XCTAssertEqual(GuardStore.read(f).state, .unarmed)
        DispatchQueue.concurrentPerform(iterations: 20) { _ in GuardStore.update(f, paths) { $0.nudges += 1 } }
        XCTAssertEqual(GuardStore.read(f).nudges, 20, "no lost update")
        try "not json".write(to: f.guard, atomically: true, encoding: .utf8)
        XCTAssertEqual(GuardStore.read(f), GuardState())
    }

    func test_IG18_sleepIsNotIdleAndResetsTheBase() {
        var c = IdleGuard.Clock()
        XCTAssertEqual(c.idle(uptime: 100, wall: 1000, changed: true), 0)
        XCTAssertEqual(c.idle(uptime: 160, wall: 1060, changed: false), 60)
        XCTAssertEqual(c.idle(uptime: 160, wall: 8260, changed: false), 0, "the lid was shut for 2 h: uptime stood still, idle restarts")
        XCTAssertEqual(c.idle(uptime: 200, wall: 8300, changed: false), 40)
        XCTAssertEqual(c.idle(uptime: 210, wall: 8310, changed: true), 0, "activity resets")
        // a wake's age is on the uptime clock too: a closed lid must not make a fresh wake look untaken
        var s = IdleGuard.Stamp()
        XCTAssertNil(s.age(present: false, uptime: 100))
        XCTAssertEqual(s.age(present: true, uptime: 100), 0)
        XCTAssertEqual(s.age(present: true, uptime: 104), 4)
        XCTAssertNil(s.age(present: false, uptime: 105), "a removed file forgets its age")
        XCTAssertEqual(s.age(present: true, uptime: 105), 0)
    }

    func test_IG27_decideRuleTable() {
        func d(_ f: (inout IdleGuard.Facts) -> Void) -> IdleGuard.Decision {
            var x = IdleGuard.Facts(); x.idle = 2000; x.waiterAlive = true; x.canRelaunch = true; f(&x)
            return IdleGuard.decide(x)
        }
        XCTAssertEqual(d { _ in }, .wake)
        XCTAssertEqual(d { $0.enabled = false }, .wait, "off")
        for p in [GuardState.Phase.unarmed, .done, .wait, .gaveup] { XCTAssertEqual(d { $0.phase = p }, .wait, "\(p)") }
        XCTAssertEqual(d { $0.busy = true }, .wait, "mid-turn")
        XCTAssertEqual(d { $0.jobsOrCrons = true }, .wait, "jobs or crons")
        XCTAssertEqual(d { $0.moveMachinery = true }, .wait, "move machinery")
        XCTAssertEqual(d { $0.held = true }, .wait, "hold or paused")
        XCTAssertEqual(d { $0.userStopped = true }, .wait, "Esc")
        XCTAssertEqual(d { $0.costBlocked = true }, .wait, "cost")
        XCTAssertEqual(d { $0.idle = 1199 }, .wait, "not idle long enough")
        XCTAssertEqual(d { $0.nudges = 3 }, .giveUp, "4th check due")
        XCTAssertEqual(d { $0.nudges = 3; $0.busy = true }, .wait)
        XCTAssertEqual(d { $0.spacingOK = false }, .wait, "global spacing")
        XCTAssertEqual(d { $0.woke = true }, .wait, "claimed wake: Claude Code holds it, never relaunch")
        XCTAssertEqual(d { $0.woke = true; $0.canRelaunch = true; $0.waiterAlive = false }, .wait)
        XCTAssertEqual(d { $0.wakeAge = 5 }, .wait, "wake written, waiter has not taken it yet")
        XCTAssertEqual(d { $0.wakeAge = 31 }, .relaunch, "nobody claimed it")
        XCTAssertEqual(d { $0.wakeAge = 31; $0.idle = 0 }, .relaunch, "the untaken wake is judged by its own age, not the idle clock")
        XCTAssertEqual(d { $0.wakeAge = 31; $0.canRelaunch = false }, .dropWake, "no relaunch possible: drop it, no hot loop")
        XCTAssertEqual(d { $0.wakeAge = 31; $0.canRelaunch = false; $0.nudges = 3 }, .giveUp)
        XCTAssertEqual(d { $0.wakeAge = 31; $0.spacingOK = false }, .wait)
        XCTAssertEqual(d { $0.woke = true; $0.wokeAge = 100 }, .wait, "a held wake is still fresh")
        XCTAssertEqual(d { $0.woke = true; $0.wokeAge = 2000 }, .giveUp, "held for a full idle period: tell the user, never relaunch")
        XCTAssertEqual(d { $0.waiterAlive = false }, .relaunch, "no waiter")
        XCTAssertEqual(d { $0.waiterAlive = false; $0.canRelaunch = false }, .wait, "no SessionStart / already relaunched")
    }

    func testJitterIsAQuarterOfTheIdleTimeAtMostTwoMinutes() {
        XCTAssertEqual(IdleGuard.jitterMax(idle: 120), 30, "guard-idle 2 waits 2.5 min at most, not 3.5")
        XCTAssertEqual(IdleGuard.jitterMax(idle: 1200), 120)
        XCTAssertEqual(IdleGuard.jitterMax(idle: 14400), 120)
        for id in ["a", "b", "11111111-1111-1111-1111-111111111111"] {
            let j = IdleGuard.jitter(session: id, max: IdleGuard.jitterMax(idle: 120))
            XCTAssertTrue((0..<30).contains(j), "\(j)")
            XCTAssertEqual(j, IdleGuard.jitter(session: id, max: 30), "deterministic per session")
        }
        XCTAssertEqual(IdleGuard.jitter(session: "a", max: 0), 0)
    }

    func test_IG33_theThreeChecksDifferAndKeepTheirContract() {
        let t = (1...3).map { IdleGuard.text(check: $0, idleMinutes: 20) }
        XCTAssertEqual(Set(t).count, 3)
        for x in t {
            XCTAssertTrue(x.hasPrefix("[sessionhopper] guard"))
            XCTAssertTrue(x.contains("guard done") && x.contains("guard wait"))
            XCTAssertTrue(x.contains("not from the user") && x.contains("not an error") && x.contains("middle of a request, ignore it"))
        }
        XCTAssertTrue(t[0].contains("20 min"))
        for x in t {   // finishing is said outright, and `guard wait` is only for what the user must do
            XCTAssertTrue(x.contains("When all the work is finished, run `\"$SESSIONHOPPER_BIN\" guard done"), x)
            XCTAssertTrue(x.contains("only when the user must answer or act, never for a pause you chose yourself"), x)
        }
        XCTAssertTrue(HookHandler.sessionContext(env: genv())?.contains("only when the user must answer or act, never for a pause you chose yourself") ?? false)
        XCTAssertTrue(HookHandler.sessionContext(env: genv())?.contains("When all the work is finished, run") ?? false)
        for x in t {   // an open question is never "work left": the wait rule comes first and is a hard rule
            let ask = try! XCTUnwrap(x.range(of: "asked the user a question or needs their approval"))
            XCTAssertTrue(x.contains("do not act on it: run `\"$SESSIONHOPPER_BIN\" guard wait"), x)
            XCTAssertLessThan(ask.lowerBound, try! XCTUnwrap(x.range(of: "continue")).lowerBound, "the question rule must come before any 'continue'")
        }
        XCTAssertTrue(t[2].contains("last check"))
    }

    func test_IG27_promptOriginTable() throws {
        let url = sb.root.appendingPathComponent("t.jsonl")
        func rec(_ id: String, _ extra: String) -> String { #"{"type":"user","promptId":"\#(id)",\#(extra)"message":{"content":"x"}}"# }
        let lines = [
            rec("typed", #""origin":{"kind":"human"},"promptSource":"typed","#),
            rec("queued", #""origin":{"kind":"human"},"promptSource":"queued","#),
            rec("peer", #""origin":{"kind":"peer"},"promptSource":"system","isMeta":true,"#),
            rec("task", #""origin":{"kind":"task-notification","producer":"session-task"},"promptSource":"system","#),
            rec("cron", #""promptSource":"system","isMeta":true,"#),
            rec("bare", ""),
            rec("weird", #""origin":{"kind":"future"},"#),
            // a turn's tool results share the prompt's id and carry neither origin nor promptSource (probed live)
            #"{"type":"user","promptId":"cron","message":{"content":[{"type":"tool_result","content":"ok"}]}}"#,
            #"{"type":"user","promptId":"onlytool","message":{"content":[{"type":"tool_result","content":"ok"}]}}"#,
            #"{"type":"user","promptId":"loopcmd","origin":{"kind":"human"},"message":{"content":"/loop 1m x"}}"#,
            #"{"type":"user","promptId":"loopcmd","isMeta":true,"message":{"content":[{"type":"text","text":"x"}]}}"#,
            #"{"type":"assistant","promptId":"typed","message":{}}"#, "not json",
        ]
        try lines.joined(separator: "\n").write(to: url, atomically: true, encoding: .utf8)
        let want: [String: Transcripts.PromptOrigin] = ["typed": .human, "queued": .human, "peer": .peer, "task": .taskNotification,
                                                        "cron": .system, "bare": .human, "weird": .other]
        for (id, o) in want { XCTAssertEqual(Transcripts.promptOrigin(url, promptId: id), o, id) }
        XCTAssertEqual(Transcripts.promptOrigin(url, promptId: "loopcmd"), .human)
        XCTAssertNil(Transcripts.promptOrigin(url, promptId: "onlytool"), "tool results alone say nothing about who prompted")
        XCTAssertNil(Transcripts.promptOrigin(url, promptId: "missing"))
        XCTAssertNil(Transcripts.promptOrigin(nil, promptId: "typed"))
    }

    // MARK: hook side

    let sid = "11111111-1111-1111-1111-111111111111"
    func genv(_ extra: [String: String] = [:]) -> HopperEnvironment {
        sb.env(["SESSIONHOPPER_SESSION_ID": sid, "SESSIONHOPPER_PROFILE": "work", "SESSIONHOPPER_GUARD": "1", "SESSIONHOPPER_LAUNCH": "tok",
                "SESSIONHOPPER_GUARD_POLL": "0.05"].merging(extra) { $1 })
    }
    func gf(_ e: HopperEnvironment? = nil) -> SessionFiles { (e ?? genv()).paths.session(sid) }
    @discardableResult
    func fire(_ event: String, _ extra: String = "", env e: HopperEnvironment? = nil) -> String? {
        HookHandler.handle(input: Data(#"{"hook_event_name":"\#(event)","session_id":"\#(sid)"\#(extra)}"#.utf8), env: e ?? genv(), installedProfile: nil)
    }
    func live(pid: Int32 = getpid(), env e: HopperEnvironment? = nil) throws {
        try FileIO.encode(SessionRecord(session: sid, resume: sid, pid: pid, child: pid, profile: "work", cwd: "/", started: "t"), to: gf(e).record)
        try FileIO.write("tok", to: gf(e).launch)
    }

    func testPromptsBecomeCandidatesOnlyWhenTheyCouldBeANewRequest() throws {
        func prompt(_ text: String, _ id: String = "p1", _ extra: String = "") {
            fire("UserPromptSubmit", #","prompt":"\#(text)","prompt_id":"\#(id)"\#(extra)"#)
        }
        GuardStore.update(gf(), genv().paths) { $0.state = .done; $0.note = "n" }
        prompt("[sessionhopper] continue")
        prompt("<task-notification>\\n<summary>x</summary>")
        prompt("typed by a subagent", "p2", #","agent_id":"a1""#)
        XCTAssertNil(GuardStore.read(gf()).candidate)
        prompt("fix the tests")
        var g = GuardStore.read(gf())
        XCTAssertEqual(g.candidate?.promptId, "p1")
        XCTAssertEqual(g.state, .done, "the hook never arms or clears: the supervisor decides from the transcript")
        XCTAssertEqual(g.note, "n")
        prompt("again", "p3")
        g = GuardStore.read(gf())
        XCTAssertEqual(g.candidate?.promptId, "p3", "the newest prompt is the candidate")
    }

    func testPromptDropsAPendingWakeAndUnscopedSessionsWriteNothing() throws {
        try FileIO.write("text", to: gf().wake)
        try FileIO.write("text", to: gf().woke)
        fire("UserPromptSubmit", #","prompt":"hi","prompt_id":"x""#)
        XCTAssertFalse(FileIO.exists(gf().wake) || FileIO.exists(gf().woke))
        let plain = sb.env(["SESSIONHOPPER_SESSION_ID": sid, "SESSIONHOPPER_PROFILE": "work"])
        fire("UserPromptSubmit", #","prompt":"hi","prompt_id":"y""#, env: plain)
        XCTAssertEqual(GuardStore.read(gf(plain)).candidate?.promptId, "x", "no scope flag: untouched")
        XCTAssertFalse(HookHandler.sessionContext(env: plain)?.contains("guard done") ?? true)
        XCTAssertTrue(HookHandler.sessionContext(env: genv())?.contains("guard done") ?? false)
    }

    func testClearStartsUnarmedAndKeepsGuardOff() throws {
        GuardStore.update(gf(), genv().paths) { $0.state = .armed; $0.off = true; $0.nudges = 2; $0.note = "x" }
        fire("SessionStart", #","source":"resume""#)
        XCTAssertEqual(GuardStore.read(gf()).state, .armed, "resume keeps the state")
        fire("SessionStart", #","source":"clear""#)
        let g = GuardStore.read(gf())
        XCTAssertEqual([g.state, g.nudges, g.off ? 1 : 0] as [AnyHashable], [GuardState.Phase.unarmed, 0, 1])
        XCTAssertNil(g.note)
    }

    // MARK: waiter

    func waiter(_ input: String? = nil, env e: HopperEnvironment? = nil) -> Int32 {
        HookHandler.guardWait(input: Data((input ?? #"{"hook_event_name":"Stop","session_id":"\#(sid)"}"#).utf8), env: e ?? genv())
    }

    /// Runs the waiter on another thread; returns a way to read its exit code.
    func background(_ input: String? = nil) -> () -> Int32? {
        let box = NSLock(); nonisolated(unsafe) var code: Int32?
        let e = genv()
        let data = Data((input ?? #"{"hook_event_name":"Stop","session_id":"\#(sid)"}"#).utf8)
        DispatchQueue.global().async { let c = HookHandler.guardWait(input: data, env: e); box.lock(); code = c; box.unlock() }
        return { box.lock(); defer { box.unlock() }; return code }
    }

    func until(_ what: String, _ cond: () -> Bool) {
        let end = Date().addingTimeInterval(10)
        while !cond() && Date() < end { Thread.sleep(forTimeInterval: 0.02) }
        XCTAssertTrue(cond(), what)
    }

    func testWaiterExitsAtOnceWhenItIsNotOurs() throws {
        XCTAssertEqual(waiter(env: sb.env(["SESSIONHOPPER_SESSION_ID": sid, "SESSIONHOPPER_LAUNCH": "tok"])), 0, "no scope flag")
        XCTAssertEqual(waiter(), 0, "no session record")
        XCTAssertFalse(FileIO.exists(gf().waiter), "and no file left behind")
        try live()
        XCTAssertEqual(waiter(#"{"hook_event_name":"Stop","session_id":"\#(sid)","agent_id":"a1"}"#), 0, "subagent")
        XCTAssertEqual(waiter(env: genv(["SESSIONHOPPER_LAUNCH": "old"])), 0, "an earlier launch")
        XCTAssertEqual(waiter(#"{"hook_event_name":"Stop","session_id":"other"}"#), 0, "another conversation")
        try live(pid: 2_000_000_000)
        XCTAssertEqual(waiter(), 0, "supervisor gone")
    }

    func testWaiterClaimsTheWakeOnceAndReportsItsText() throws {
        try live()
        FileIO.touch(gf().busy)
        try FileIO.write("TEXT", to: gf().wake)
        let code = background()
        until("waiter registered") { FileIO.readString(self.gf().waiter) != nil }
        Thread.sleep(forTimeInterval: 0.3)
        XCTAssertNil(code(), "no claim while a turn runs")
        XCTAssertTrue(FileIO.exists(gf().wake))
        FileIO.remove(gf().busy)
        until("exit 2") { code() == 2 }
        XCTAssertFalse(FileIO.exists(gf().wake))
        XCTAssertEqual(FileIO.readString(gf().woke), "TEXT")
    }

    func testNewestWaiterWinsAndAMovedLaunchEndsIt() throws {
        try live()
        let first = background()
        until("registered") { FileIO.readString(self.gf().waiter) != nil }
        try FileIO.write("1 tok", to: gf().waiter)   // a newer waiter's pid (in-process, every waiter shares ours)
        until("older waiter gone") { first() == 0 }
        let second = background()
        until("second registered") { FileIO.readString(self.gf().waiter) == "\(getpid()) tok" }
        Thread.sleep(forTimeInterval: 0.2)
        XCTAssertNil(second())
        try FileIO.write("other", to: gf().launch)
        until("launch token changed") { second() == 0 }
    }

    func test_IG26_settingsJSONAddsTheWaiterOnlyWhenAsked() throws {
        let plain = LaunchPlan.settingsJSON(selfPath: "/opt/x/sh", userStatusLine: nil)
        XCTAssertEqual(LaunchPlan.settingsJSON(selfPath: "/opt/x/sh", userStatusLine: nil, guardWaiter: false), plain, "off is byte-identical")
        XCTAssertFalse(plain.contains("asyncRewake"))
        let hooks = try XCTUnwrap(json(LaunchPlan.settingsJSON(selfPath: "/opt/x/sh", userStatusLine: nil, guardWaiter: true))?["hooks"] as? [String: [[String: Any]]])
        for ev in LaunchPlan.hookEvents {
            let cmds = hooks[ev]!.flatMap { $0["hooks"] as! [[String: Any]] }
            let waiters = cmds.filter { $0["asyncRewake"] as? Bool == true }
            XCTAssertEqual(waiters.count, ["Stop", "SessionStart"].contains(ev) ? 1 : 0, ev)
            if let w = waiters.first {
                XCTAssertEqual(w["command"] as? String, "'/opt/x/sh' hook --guard-wait")
                XCTAssertEqual(w["timeout"] as? Int, 86400)
            }
            XCTAssertTrue(cmds.contains { $0["command"] as? String == "'/opt/x/sh' hook" }, "our own hook stays")
        }
    }
}
