import XCTest
@testable import SessionHopperCore

/// Scenario text shared by the ping-pong cases (L-01, L-02, M-04). `workTurn` is what the stub does on `work` after `submit_owed`.
enum QAPingPong {
    static func scenario(workTurn: String) -> String {
        """
        [ "$SN" -ge 6 ] && exit 0
        case "$CLAUDE_CONFIG_DIR" in
        *-work) boot resume; usage 98; submit_owed; \(workTurn); nap 2.5; exit 0;;
        *) if [ "$SN" = 1 ]; then boot startup; else boot resume; fi
           emit UserPromptSubmit; usage 17; turn_fail rate_limit; mark failed-$S8-$SN; nap 6; exit 0;;
        esac
        """
    }

    static func config(_ h: Harness, moveNow: Bool) throws {
        try h.config {
            $0.autoMove = true
            $0.moveNowAtHard = moveNow
            if let i = $0.profiles.firstIndex(where: { $0.name == "work" }) { $0.profiles[i].extraUsage = true }
        }
        try h.limits("work", five: 98)
    }
}

/// L (limit stops, ping-pong, user targets) scenarios of docs/qa.
final class SwitchLimitTests: QACase {
    /// L-01 XFAIL-C: no ping-pong after a limit stop the usage sample cannot explain (urgent path).
    func test_L01_noPingPongAfterALimitStopOnTheUrgentPath() throws {
        try skipXFailOnLinux()
        try QAPingPong.config(h, moveNow: true)
        try h.scenario(QAPingPong.scenario(workTurn: "true"))
        let r = try h.run([])
        let sid = h.sid
        guard h.must(h.launchCount(session: sid) >= 2, "launch 2 never started"),
              h.must(h.profileDir(2, session: sid) == h.workDir.path, "launch 2 is not on work") else { return }
        knownBug("L-01", "Policy.swift:133, :159-166; Supervisor.swift:281-285, :327-345 (onLimit records nothing about default)") {
            XCTAssertEqual(h.launchCount(session: sid), 2, "ping-pong: \(h.launchCount(session: sid)) launches")
            let ev = h.events()
            let limitAt = ev.firstIndex { $0.type == "limit" }
            XCTAssertNotNil(limitAt, "no limit event")
            let back = ev.enumerated().filter { $0.offset > (limitAt ?? -1) && $0.element.type == "switch" && $0.element.to == "default" }
            XCTAssertTrue(back.isEmpty, "switch back to default after the limit: \(back.map { $0.element.trigger ?? "?" })")
            XCTAssertLessThanOrEqual(h.events("extra").count, 1, "paid extra launches")
        }
        _ = r
    }

    /// L-02 XFAIL-C: the same with move-now off (turn-end path).
    func test_L02_noPingPongOnTheTurnEndPath() throws {
        try skipXFailOnLinux()
        try QAPingPong.config(h, moveNow: false)
        try h.scenario(QAPingPong.scenario(workTurn: "turn_ok"))
        _ = try h.run([])
        let sid = h.sid
        guard h.must(h.launchCount(session: sid) >= 2, "launch 2 never started"),
              h.must(h.profileDir(2, session: sid) == h.workDir.path, "launch 2 is not on work") else { return }
        h.quiet()
        knownBug("L-02", "Supervisor.swift:303-306 (an auto move is queued and fires at the turn end)") {
            XCTAssertEqual(h.launchCount(session: sid), 2, "ping-pong: \(h.launchCount(session: sid)) launches")
        }
    }

    /// L-03 XFAIL-C: a user's `--now` target is not undone by the urgent rule.
    func test_L03_userNowTargetIsNotUndoneByTheUrgentRule() throws {
        try skipXFailOnLinux()
        try QAPingPong.config(h, moveNow: true)
        try h.limits("default", five: 10)
        try h.scenario("""
            [ "$SN" -ge 6 ] && exit 0
            case "$CLAUDE_CONFIG_DIR" in
            *-work) boot resume; usage 98; mark l2-$S8; nap 2.5; exit 0;;
            *) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark mid; nap 8; exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--now", "--session", sid]).code == 0, "switch --now failed")
        guard h.must(h.waitFor("launch 2") { h.launchCount(session: sid) >= 2 }, "launch 2 never started") else { _ = h.wait(run); return }
        h.must(h.profileDir(2, session: sid) == h.workDir.path, "launch 2 is not on work")
        _ = h.wait(run)
        h.quiet()
        knownBug("L-03", "Supervisor.swift:281-285 vs :298, :304 (userTarget guards only the non-urgent branches)") {
            XCTAssertEqual(h.launchCount(session: sid), 2, "back on default: \(h.launchCount(session: sid)) launches")
            let away = h.events("switch").filter { $0.from == "work" && ($0.trigger == "hard" || $0.trigger == "auto") }
            XCTAssertTrue(away.isEmpty, "the urgent rule moved the session off the user's target: \(away.map { $0.trigger ?? "?" })")
        }
    }
}
