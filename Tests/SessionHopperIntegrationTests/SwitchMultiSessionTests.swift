import XCTest
@testable import SessionHopperCore

/// M (several sessions, `--all`) scenarios of docs/qa. One scenario file, `ROLE` per session.
final class SwitchMultiSessionTests: QACase {
    /// M-01 GUARD: idle, busy and waiting sessions each move at their own right moment.
    func test_M01_switchAllMovesIdleBusyAndWaitingSessionsAtTheirOwnMoment() throws {
        try h.addProfile("spare")
        try h.limits("spare", five: 99)
        try h.scenario("""
            case "$ROLE" in
            A) case "$SN" in
               1) boot startup; emit UserPromptSubmit; tx user go; turn_ok; mark idle-A; nap 8; exit 0;;
               *) boot resume; mark l2-A; nap 2; exit 0;;
               esac;;
            B) case "$SN" in
               1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark busy-B; wait_file "$T/finish-B"
                  turn_ok; nap 8; exit 0;;
               *) boot resume; mark l2-B; nap 2; exit 0;;
               esac;;
            C) boot startup; mark up-C; nap 2; exit 0;;
            esac
            """)
        let a = try h.start([], extraEnv: ["ROLE": "A"])
        guard h.must(h.waitFor("A idle") { h.read("idle-A") != nil }, "A never went idle") else { return }
        let b = try h.start([], extraEnv: ["ROLE": "B"])
        guard h.must(h.waitFor("B busy") { h.read("busy-B") != nil }, "B never started its turn") else { return }
        let c = try h.start(["--only", "spare"], extraEnv: ["ROLE": "C"])
        guard h.must(h.waitFor("C waiting for spare") {
            ((try? h.status())?["sessions"] as? [[String: Any]])?.contains { $0["waitingUntil"] != nil } ?? false
        }, "C never parked on the full profile") else { return }
        guard let sidA = h.sid(role: "A"), let sidB = h.sid(role: "B") else { XCTFail("HARNESS: A or B wrote no session id"); return }

        let r = try h.run(["switch", "work", "--all"])
        XCTAssertEqual(r.code, 0, r.stderr)
        XCTAssertTrue(r.stdout.contains("3 session(s) move to work when their turn ends."), r.stdout)

        // A: idle, moves at once and silently.
        h.waitFor("A launch 2") { h.launchCount(session: sidA) >= 2 }
        assertSilent(2, session: sidA)
        XCTAssertEqual(h.profileDir(2, session: sidA), h.workDir.path)
        // B: still on launch 1 while its turn runs; moves after turn_ok.
        XCTAssertEqual(h.launchCount(session: sidB), 1, "B moved before its turn ended")
        try h.write("", "finish-B")
        h.waitFor("B launch 2") { h.launchCount(session: sidB) >= 2 }
        XCTAssertTrue(h.hooks(1, session: sidB).contains("Stop"))
        XCTAssertEqual(h.profileDir(2, session: sidB), h.workDir.path)
        // C: its first launch is on work.
        h.waitFor("C first launch") { h.read("up-C") != nil }
        let sidC = h.sid(role: "C")
        XCTAssertNotNil(sidC)
        XCTAssertEqual(h.profileDir(1, session: sidC), h.workDir.path)

        XCTAssertEqual(h.wait(a).code, 0)
        XCTAssertEqual(h.wait(b).code, 0)
        XCTAssertEqual(h.wait(c).code, 0)
    }

    private let teammate = #"{"id":"t1","type":"teammate","status":"running","description":"reviewer"}"#

    /// M-02 XFAIL-C: `--all` with one session blocked by a teammate: the rest move, the blocked one is reported and bounded.
    func test_M02_switchAllWithOneSessionBlockedByATeammate() throws {
        try h.scenario("""
            [ "$SN" -ge 6 ] && exit 0
            case "$ROLE" in
            A) case "$SN" in
               1) boot startup; tx user go; tx reply; emit Stop ',"background_tasks":[]'; mark idle-A; nap 8; exit 0;;
               *) boot resume; mark l2-A; nap 2; exit 0;;
               esac;;
            B) case "$SN" in
               1) boot startup; tx user go; tx reply; emit Stop ',"background_tasks":[\(teammate)]'; mark idle-B; nap 20; exit 0;;
               *) boot resume; submit_owed; mark l2-B; nap 2; exit 0;;
               esac;;
            esac
            """)
        let a = try h.start([], extraEnv: ["ROLE": "A", QA.jobWait: "1"])
        guard h.must(h.waitFor("A idle") { h.read("idle-A") != nil }, "A never went idle") else { return }
        let b = try h.start([], extraEnv: ["ROLE": "B", QA.jobWait: "5"])
        guard h.must(h.waitFor("B idle") { h.read("idle-B") != nil }, "B never stopped") else { return }
        guard let sidA = h.sid(role: "A"), let sidB = h.sid(role: "B") else { XCTFail("HARNESS: A or B wrote no session id"); return }
        h.must(try h.run(["switch", "work", "--all"]).code == 0, "switch --all failed")
        // At once: B waits 5 s for the teammate, and a slow computer needs a good part of that for the answer.
        let waiting = try h.sessionStatus(sidB)?[QA.waitingOn] as? String
        XCTAssertEqual(waiting, "jobs", "B's status does not say it waits on jobs")
        h.waitFor("A launch 2") { h.launchCount(session: sidA) >= 2 }
        XCTAssertEqual(h.profileDir(2, session: sidA), h.workDir.path)
        h.waitFor("B launch 2 within 10 s", timeout: 10) { h.launchCount(session: sidB) >= 2 }
        let p = h.prompt(2, session: sidB) ?? ""
        let named = p.contains("teammate t1 - reviewer") || h.events(QA.evBlocked, session: sidB).contains { ($0.detail ?? "").contains("t1") }
        XCTAssertTrue(named, "neither the prompt nor a blocked event names the teammate: \(p.suffix(200))")
        _ = h.wait(a); _ = h.wait(b)
    }

    /// M-04 XFAIL-C: mass limit stop: every session leaves once and none returns.
    func test_M04_massLimitStopEverySessionLeavesOnceAndNoneReturns() throws {
        try QAPingPong.config(h, moveNow: true)
        try h.scenario(QAPingPong.scenario(workTurn: "true"))
        let runs = try ["A", "B", "C"].map { try h.start([], extraEnv: ["ROLE": $0]) }
        for r in runs { _ = h.wait(r) }
        h.quiet()
        let sids = ["A", "B", "C"].compactMap { h.sid(role: $0) }
        guard h.must(sids.count == 3, "a session wrote no id"),
              h.must(h.events("switch").filter { $0.from == "default" && $0.to == "work" }.count >= 3, "not every session left default") else { return }
        let sw = h.events("switch")
        XCTAssertEqual(sw.filter { $0.from == "default" && $0.to == "work" }.count, 3, "default to work moves")
        XCTAssertTrue(sw.filter { $0.from == "work" && $0.to == "default" }.isEmpty, "work to default moves: \(sw.filter { $0.from == "work" }.count)")
    }

    /// M-03 GUARD: `--all --now`: each relaunch gets the prompt its own state needs.
    func test_M03_switchAllNowGivesEachRelaunchItsOwnPrompt() throws {
        try h.scenario("""
            case "$ROLE" in
            A) case "$SN" in
               1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark busy-A; nap 20; exit 0;;
               *) boot resume; submit_owed; mark l2-A; nap 2; exit 0;;
               esac;;
            B) case "$SN" in
               1) boot startup; emit UserPromptSubmit; tx user go; turn_ok; mark idle-B; nap 20; exit 0;;
               *) boot resume; mark l2-B; nap 2; exit 0;;
               esac;;
            esac
            """)
        let a = try h.start([], extraEnv: ["ROLE": "A"])
        guard h.must(h.waitFor("A mid-tool") { h.read("busy-A") != nil }, "A never started its turn") else { return }
        let b = try h.start([], extraEnv: ["ROLE": "B"])
        guard h.must(h.waitFor("B idle") { h.read("idle-B") != nil }, "B never went idle"),
              let sidA = h.sid(role: "A"), let sidB = h.sid(role: "B") else { return }
        h.must(try h.run(["switch", "work", "--all", "--now"]).code == 0, "switch --all --now failed")
        h.waitFor("A launch 2") { h.read("l2-A") != nil }
        h.waitFor("B launch 2") { h.read("l2-B") != nil }
        assertResumed(2, .cut, session: sidA)
        assertSilent(2, session: sidB)
        _ = h.wait(a); _ = h.wait(b)
    }

    /// M-05 GUARD: one session's hold never touches another's.
    func test_M05_oneSessionsHoldNeverTouchesAnother() throws {
        try h.config { $0.autoMove = true }
        // Both start before any usage exists (a started-late session would pick work itself), then both see 90%.
        try h.scenario("""
            case "$ROLE" in
            A) boot startup; emit UserPromptSubmit; tx user go; turn_ok; "$SESSIONHOPPER_BIN" hold on > /dev/null; mark ready-A
               wait_file "$T/usage"; usage 90; mark u90-A; nap 6; exit 0;;
            B) case "$SN" in
               1) boot startup; emit UserPromptSubmit; tx user go; turn_ok; mark ready-B
                  wait_file "$T/usage"; usage 90; mark u90-B; nap 15; exit 0;;
               *) boot resume; mark l2-B; nap 2; exit 0;;
               esac;;
            esac
            """)
        let a = try h.start([], extraEnv: ["ROLE": "A"])
        let b = try h.start([], extraEnv: ["ROLE": "B"])
        guard h.must(h.waitFor("both ready") { h.read("ready-A") != nil && h.read("ready-B") != nil }, "a session never got ready"),
              let sidA = h.sid(role: "A"), let sidB = h.sid(role: "B") else { return }
        try h.write("", "usage")
        guard h.must(h.waitFor("both at 90%") { h.read("u90-A") != nil && h.read("u90-B") != nil }, "a session never reported usage") else { return }
        h.waitFor("B launch 2") { h.launchCount(session: sidB) >= 2 }
        XCTAssertEqual(h.profileDir(2, session: sidB), h.workDir.path)
        h.quiet()
        XCTAssertEqual(h.launchCount(session: sidA), 1, "the held session moved")
        XCTAssertFalse(h.sessionFiles(sidA).contains("pending"), "the held session has a pending move")
        XCTAssertTrue(h.events(QA.evQueued, session: sidA).isEmpty, "a move was queued for the held session")
        _ = h.wait(a); _ = h.wait(b)
    }

    /// M-06 GUARD: `--all` when every session is already on the target changes nothing.
    func test_M06_switchAllWhenEverySessionIsOnTheTargetChangesNothing() throws {
        try h.scenario("""
            boot startup; mark up-$ROLE; nap 5; exit 0
            """)
        let runs = try ["A", "B"].map { try h.start(["-P", "work"], extraEnv: ["ROLE": $0]) }
        guard h.must(h.waitFor("both up") { h.read("up-A") != nil && h.read("up-B") != nil }, "a session never started"),
              let sidA = h.sid(role: "A"), let sidB = h.sid(role: "B") else { return }
        let r = try h.run(["switch", "work", "--all"])
        XCTAssertEqual(r.code, 0, r.stderr)
        XCTAssertTrue(r.stdout.contains("No session to move: every live session is on work already."), r.stdout)
        h.quiet(1)
        for sid in [sidA, sidB] {
            XCTAssertFalse(h.sessionFiles(sid).contains("pending") || h.sessionFiles(sid).contains("ctl"), "a move file exists")
            XCTAssertEqual(h.launchCount(session: sid), 1, "a session was relaunched")
        }
        for run in runs { _ = h.wait(run) }
    }

    /// M-07 GUARD (slow tier): ten sessions moving at once leave a clean log.
    func test_M07_tenSessionsMovingAtOnceLeaveACleanLog() throws {
        try slowOnly()
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; turn_ok; mark idle-$ROLE; nap 30; exit 0;;
            2) boot resume; mark l2-$ROLE; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let roles = (0..<10).map { "R\($0)" }
        let runs = try roles.map { try h.start([], extraEnv: ["ROLE": $0]) }
        guard h.must(h.waitFor("ten idle sessions") { roles.allSatisfy { h.read("idle-\($0)") != nil } }, "a session never went idle") else { return }
        let sids = roles.compactMap { h.sid(role: $0) }
        guard h.must(Set(sids).count == 10, "ten distinct session ids") else { return }
        h.must(try h.run(["switch", "work", "--all"]).code == 0, "switch --all failed")
        h.waitFor("ten second launches", timeout: 10) { sids.allSatisfy { h.launchCount(session: $0) >= 2 } }
        for sid in sids { XCTAssertEqual(h.profileDir(2, session: sid), h.workDir.path, "\(sid.prefix(8)) is not on work") }
        let lines = ((try? String(contentsOf: h.env.paths.events, encoding: .utf8)) ?? "").split(separator: "\n")
        let parsed = lines.compactMap { try? JSONSerialization.jsonObject(with: Data($0.utf8)) as? [String: Any] }
        XCTAssertEqual(parsed.count, lines.count, "a line of events.jsonl is not JSON")
        XCTAssertEqual(parsed.filter { $0["type"] as? String == "switch" }.count, 10, "switch lines")
        let files = (try? FileManager.default.contentsOfDirectory(atPath: h.state.appendingPathComponent("sessions").path)) ?? []
        XCTAssertTrue(files.allSatisfy { f in sids.contains { f.hasPrefix($0 + ".") } }, "a session file belongs to no session: \(files)")
        for sid in sids { XCTAssertEqual(FileIO.decode(SessionRecord.self, from: h.env.paths.session(sid).record)?.session, sid, "record holds another id") }
        for run in runs { _ = h.wait(run) }
    }

    /// M-08 GUARD: `--all` moves held sessions too.
    func test_M08_switchAllMovesHeldSessionsToo() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; turn_ok; "$SESSIONHOPPER_BIN" hold on > /dev/null; mark held; nap 15; exit 0;;
            2) boot resume; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("held") { h.read("held") != nil }, "launch 1 never held itself") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--all"]).code == 0, "switch --all failed")
        h.waitFor("launch 2") { h.launchCount(session: sid) >= 2 }
        XCTAssertEqual(h.profileDir(2, session: sid), h.workDir.path, "launch 2 is not on work")
        XCTAssertTrue(h.sessionFiles(sid).contains("hold"), "the hold was dropped")
        _ = h.wait(run)
    }
}
