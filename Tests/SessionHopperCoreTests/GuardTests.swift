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
        XCTAssertEqual(d { $0.wakeAge = 31; $0.canRelaunch = false }, .wait)
        XCTAssertEqual(d { $0.waiterAlive = false }, .relaunch, "no waiter")
        XCTAssertEqual(d { $0.waiterAlive = false; $0.canRelaunch = false }, .wait, "no SessionStart / already relaunched")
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
            #"{"type":"assistant","promptId":"typed","message":{}}"#, "not json",
        ]
        try lines.joined(separator: "\n").write(to: url, atomically: true, encoding: .utf8)
        let want: [String: Transcripts.PromptOrigin] = ["typed": .human, "queued": .human, "peer": .peer, "task": .taskNotification,
                                                        "cron": .system, "bare": .human, "weird": .other]
        for (id, o) in want { XCTAssertEqual(Transcripts.promptOrigin(url, promptId: id), o, id) }
        XCTAssertNil(Transcripts.promptOrigin(url, promptId: "missing"))
        XCTAssertNil(Transcripts.promptOrigin(nil, promptId: "typed"))
    }
}
