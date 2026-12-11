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
        try skipXFailOnLinux()
        try h.scenario("""
            [ "$SN" -ge 6 ] && exit 0
            case "$ROLE" in
            A) case "$SN" in
               1) boot startup; tx user go; tx reply; emit Stop ',"background_tasks":[]'; mark idle-A; nap 8; exit 0;;
               *) boot resume; mark l2-A; nap 2; exit 0;;
               esac;;
            B) case "$SN" in
               1) boot startup; tx user go; tx reply; emit Stop ',"background_tasks":[\(teammate)]'; mark idle-B; nap 8; exit 0;;
               *) boot resume; submit_owed; mark l2-B; nap 2; exit 0;;
               esac;;
            esac
            """)
        let a = try h.start([], extraEnv: ["ROLE": "A", QA.jobWait: "1"])
        guard h.must(h.waitFor("A idle") { h.read("idle-A") != nil }, "A never went idle") else { return }
        let b = try h.start([], extraEnv: ["ROLE": "B", QA.jobWait: "1"])
        guard h.must(h.waitFor("B idle") { h.read("idle-B") != nil }, "B never stopped") else { return }
        guard let sidA = h.sid(role: "A"), let sidB = h.sid(role: "B") else { XCTFail("HARNESS: A or B wrote no session id"); return }
        h.must(try h.run(["switch", "work", "--all"]).code == 0, "switch --all failed")
        h.waitFor("A launch 2") { h.launchCount(session: sidA) >= 2 }
        XCTAssertEqual(h.profileDir(2, session: sidA), h.workDir.path)
        let waiting = try h.sessionStatus(sidB)?[QA.waitingOn] as? String
        knownBug("M-02", "Supervisor.swift:238, :260 (a teammate blocks the move with no bound and nothing to see)") {
            XCTAssertEqual(waiting, "jobs", "B's status does not say it waits on jobs")
            h.waitFor("B launch 2 within 3 s", timeout: 3) { h.launchCount(session: sidB) >= 2 }
            let p = h.prompt(2, session: sidB) ?? ""
            let named = p.contains("teammate t1 - reviewer") || h.events(QA.evBlocked, session: sidB).contains { ($0.detail ?? "").contains("t1") }
            XCTAssertTrue(named, "neither the prompt nor a blocked event names the teammate: \(p.suffix(200))")
        }
        _ = h.wait(a); _ = h.wait(b)
    }

    /// M-04 XFAIL-C: mass limit stop: every session leaves once and none returns.
    func test_M04_massLimitStopEverySessionLeavesOnceAndNoneReturns() throws {
        try skipXFailOnLinux()
        try QAPingPong.config(h, moveNow: true)
        try h.scenario(QAPingPong.scenario(workTurn: "true"))
        let runs = try ["A", "B", "C"].map { try h.start([], extraEnv: ["ROLE": $0]) }
        for r in runs { _ = h.wait(r) }
        h.quiet()
        let sids = ["A", "B", "C"].compactMap { h.sid(role: $0) }
        guard h.must(sids.count == 3, "a session wrote no id"),
              h.must(h.events("switch").filter { $0.from == "default" && $0.to == "work" }.count >= 3, "not every session left default") else { return }
        knownBug("M-04", "Policy.swift:133, :159-166; Supervisor.swift:281-285, :327-345 (the same ping-pong, three sessions at once)") {
            let sw = h.events("switch")
            XCTAssertEqual(sw.filter { $0.from == "default" && $0.to == "work" }.count, 3, "default to work moves")
            XCTAssertTrue(sw.filter { $0.from == "work" && $0.to == "default" }.isEmpty, "work to default moves: \(sw.filter { $0.from == "work" }.count)")
        }
    }
}
