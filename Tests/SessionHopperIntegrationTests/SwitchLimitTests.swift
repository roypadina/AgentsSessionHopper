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
        try QAPingPong.config(h, moveNow: true)
        try h.scenario(QAPingPong.scenario(workTurn: "true"))
        let r = try h.run([])
        let sid = h.sid
        guard h.must(h.launchCount(session: sid) >= 2, "launch 2 never started"),
              h.must(h.profileDir(2, session: sid) == h.workDir.path, "launch 2 is not on work") else { return }
        XCTAssertEqual(h.launchCount(session: sid), 2, "ping-pong: \(h.launchCount(session: sid)) launches")
        let ev = h.events()
        let limitAt = ev.firstIndex { $0.type == "limit" }
        XCTAssertNotNil(limitAt, "no limit event")
        let back = ev.enumerated().filter { $0.offset > (limitAt ?? -1) && $0.element.type == "switch" && $0.element.to == "default" }
        XCTAssertTrue(back.isEmpty, "switch back to default after the limit: \(back.map { $0.element.trigger ?? "?" })")
        XCTAssertLessThanOrEqual(h.events("extra").count, 1, "paid extra launches")
        _ = r
    }

    /// L-02 XFAIL-C: the same with move-now off (turn-end path).
    func test_L02_noPingPongOnTheTurnEndPath() throws {
        try QAPingPong.config(h, moveNow: false)
        try h.scenario(QAPingPong.scenario(workTurn: "turn_ok"))
        _ = try h.run([])
        let sid = h.sid
        guard h.must(h.launchCount(session: sid) >= 2, "launch 2 never started"),
              h.must(h.profileDir(2, session: sid) == h.workDir.path, "launch 2 is not on work") else { return }
        h.quiet()
        XCTAssertEqual(h.launchCount(session: sid), 2, "ping-pong: \(h.launchCount(session: sid)) launches")
    }

    /// L-03 XFAIL-C: a user's `--now` target is not undone by the urgent rule.
    func test_L03_userNowTargetIsNotUndoneByTheUrgentRule() throws {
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
        XCTAssertEqual(h.launchCount(session: sid), 2, "back on default: \(h.launchCount(session: sid)) launches")
        let away = h.events("switch").filter { $0.from == "work" && ($0.trigger == "hard" || $0.trigger == "auto") }
        XCTAssertTrue(away.isEmpty, "the urgent rule moved the session off the user's target: \(away.map { $0.trigger ?? "?" })")
    }

    // MARK: B11 (limit rest)

    /// L-04 XFAIL-S: a user's confirmed target stays the user's target when a limit stop takes over the queued move.
    func test_L04_confirmedTargetSurvivesALimitStopRetag() throws {
        try h.addProfile("spare")
        try h.config { $0.autoMove = true }
        try h.limits("work", five: 90)
        try h.limits("spare", five: 10)
        try h.scenario("""
            [ "$SN" -ge 6 ] && exit 0
            case "$CLAUDE_CONFIG_DIR" in
            *-work) boot resume; usage 90; submit_owed; turn_ok; mark l2; nap 4; exit 0;;
            *-spare) boot resume; mark l3; nap 2; exit 0;;
            *) boot startup; emit UserPromptSubmit; tx user go
               emit Stop ',"background_tasks":[{"id":"b1","type":"shell","status":"running"}]'
               emit UserPromptSubmit; tx tool_use; mark busy2; wait_file "$T/queued"
               turn_fail rate_limit; nap 8; exit 0;;
            esac
            """)
        let run = try h.start([], extraEnv: [QA.jobWait: "60"])
        guard h.must(h.waitFor("busy turn with a job") { h.read("busy2") != nil }, "launch 1 never reached the busy turn") else { _ = h.wait(run); return }
        let sid = h.sid
        guard h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch work failed") else { _ = h.wait(run); return }
        try h.write("", "queued")
        try skipXFailOnLinux()
        knownBug("L-04", "retag drops the confirm trigger, userTarget is not set") {
            h.waitFor("launch 2 within 3 s", timeout: 3) { h.launchCount(session: sid) >= 2 }
            XCTAssertEqual(h.profileDir(2, session: sid), h.workDir.path, "launch 2 is not on work")
            h.quiet()
            XCTAssertEqual(h.launchCount(session: sid), 2, "a third launch: \(h.launchCount(session: sid)) launches (left the user's target)")
        }
        _ = h.wait(run)
    }

    /// L-05 XFAIL-S: burst guard, at most three engine moves in five minutes.
    func test_L05_burstGuardStopsEngineMoves() throws {
        try skipXFailOnLinux()
        try h.config { $0.autoMove = true }
        try h.scenario("""
            [ "$SN" -ge 8 ] && exit 0
            case "$CLAUDE_CONFIG_DIR" in *-work) OTHER=default;; *) OTHER=work;; esac
            if [ "$SN" = 1 ]; then boot startup; emit UserPromptSubmit; else boot resume; submit_owed; fi
            B=$(( $(date +%s) + 7200 + 2 * SN ))
            set_limits $OTHER 10 $B
            usage_at 90 $((B + 1))
            nap 1.5; turn_ok; nap 3; exit 0
            """)
        _ = try h.run([], timeout: 45)
        let sid = h.sid
        guard h.must(h.launchCount(session: sid) >= 2, "launch 2 never started") else { return }
        knownBug("L-05", "no burst guard: endless engine moves on flapping samples") {
            XCTAssertLessThanOrEqual(h.launchCount(session: sid), 4, "\(h.launchCount(session: sid)) launches")
            XCTAssertFalse(h.events(QA.evMoveGuard).isEmpty, "no move_guard event")
            XCTAssertFalse(h.events("suggest").isEmpty, "no suggestion after the guard")
        }
    }

    /// L-06 XFAIL-S: limit-stop handling ends with the next normal turn, so park-before-paid works again.
    func test_L06_limitStopHandlingEndsWithTheNextNormalTurn() throws {
        try skipXFailOnLinux()
        try h.config { $0.waitForReset = false }
        try h.scenario("""
            boot startup; emit UserPromptSubmit; usage 50; turn_fail rate_limit
            wait_file "$(sf suggest)"
            emit UserPromptSubmit; turn_ok
            emit UserPromptSubmit; usage 98; turn_ok
            nap 2; exit 0
            """)
        let r = try h.run(["--only", "default"])
        guard h.must(h.launchCount() >= 1, "launch 1 never started") else { return }
        knownBug("L-06", "limitHit is set once per launch and never cleared") {
            XCTAssertEqual(r.code, 2, "not parked at the turn end: exit \(r.code) \(r.stderr)")
        }
    }

    /// L-17 GUARD: a limit stop whose move target turns out to be logged out parks on its own profile and still waits
    /// for that profile's reset (1.31.1 review: the park must not count the limit-stopped profile as gone).
    func test_L17_parkAfterALimitStopStillWaitsForTheReset() throws {
        FileManager.default.createFile(atPath: h.workDir.appendingPathComponent("logged-out").path, contents: nil)
        try h.config { $0.autoMove = true }
        try h.scenario("""
            [ "$SN" -ge 3 ] && exit 0
            if [ "$SN" = 1 ]; then
              boot startup; emit UserPromptSubmit; usage_at 100 $(in_s 3); turn_fail rate_limit; mark failed1; nap 9; exit 0
            fi
            boot resume; turn_ok; mark resumed; nap 1; exit 0
            """)
        let r = try h.run([], extraEnv: [QA.resetSlack: "0"])
        XCTAssertTrue(r.stderr.contains("waiting for a reset: continues on default"), r.stderr)
        XCTAssertNotNil(h.read("resumed"), "never resumed on default after the reset: \(r.stderr)")
    }

    /// L-07 DECISION (PD-7): limit stop, nobody answers, the window resets: the session picks the work up by itself.
    func test_L07_limitStopResumesByItselfAfterTheReset() throws {
        try skipXFailOnLinux()
        try h.config { $0.autoMove = false }
        try h.scenario("""
            [ "$SN" -ge 4 ] && exit 0
            if [ "$SN" = 1 ]; then
              boot startup; emit UserPromptSubmit; usage_at 100 $(in_s 3); turn_fail rate_limit; mark failed1; nap 9; exit 0
            fi
            boot resume; submit_owed; turn_ok; mark l2; nap 2; exit 0
            """)
        let run = try h.start(["--only", "default"], extraEnv: [QA.resetSlack: "0"])
        guard h.must(h.waitFor("limit stop on launch 1") { h.read("failed1") != nil }, "launch 1 never hit the limit") else { _ = h.wait(run); return }
        let sid = h.sid
        knownBug("L-07", "a suggestion only; the session waits for the user") {
            h.waitFor("launch 2 within 6 s", timeout: 6) { h.launchCount(session: sid) >= 2 }
            XCTAssertEqual(h.profileDir(2, session: sid) ?? "default", h.profileDir(1, session: sid) ?? "default", "launch 2 not on default")
            assertResumed(2, .limit)
        }
        _ = h.wait(run)
    }

    /// L-09 XFAIL-S: a profile added mid-session is used by the next decision.
    func test_L09_aProfileAddedMidSessionIsUsedByTheNextDecision() throws {
        try skipXFailOnLinux()
        try h.config { $0.autoMove = true; $0.moveNowAtHard = true; if let i = $0.profiles.firstIndex(where: { $0.name == "work" }) { $0.profiles[i].extraUsage = true } }
        try h.limits("work", five: 98)
        try h.scenario("""
            [ "$SN" -ge 4 ] && exit 0
            if [ "$SN" = 1 ]; then
              boot startup; emit UserPromptSubmit
              H="${SESSIONHOPPER_HOME:-$HOME}"; mkdir -p "$H/.claude-spare"; ln -s "$H/.claude/projects" "$H/.claude-spare/projects"
              "$SESSIONHOPPER_BIN" profiles import > /dev/null
              mark imported
              usage 99; nap 3; turn_ok; nap 6; exit 0
            fi
            boot resume; nap 3; exit 0
            """)
        _ = try h.run([], timeout: 40)
        let sid = h.sid
        guard h.must(HopperConfig.load(h.env.paths).profile(named: "spare") != nil, "spare was not imported"),
              h.must(h.launchCount(session: sid) >= 2, "launch 2 never started") else { return }
        knownBug("L-09", "watch keeps the launch-time order") {
            XCTAssertEqual(h.launchCount(session: sid), 2, "\(h.launchCount(session: sid)) launches")
            XCTAssertEqual(h.profileDir(2, session: sid), h.home.appendingPathComponent(".claude-spare").path, "launch 2 is not on spare")
        }
    }

    /// Profiles default, work, gw (fake key file in the sandbox), `config gateway manual`.
    private func gatewayWorld(_ h: Harness) throws {
        try h.addGateway("gw")
        h.must(try h.run(["config", "gateway", "manual"]).code == 0, "config gateway manual failed")
    }

    private func assertNoGatewayLaunch(_ h: Harness, _ what: String) {
        XCTAssertFalse(h.launches.contains { $0.contains(".claude-gw") }, "\(what): a launch on gw: \(h.launches)")
        let envs = (1...max(1, h.launchCount())).map { h.childEnv($0) }
        XCTAssertFalse(envs.contains { $0.keys.contains { $0.hasPrefix("ANTHROPIC_") } }, "\(what): a launch with the gateway environment")
    }

    /// L-10 GUARD: `gateway manual`, no automatic move lands on an API-key profile.
    func test_L10_gatewayManualNeverReceivesAnAutomaticMove() throws {
        // a: past the park point on default, work full too
        try gatewayWorld(h)
        try h.config { $0.autoMove = true; $0.waitForReset = false }
        try h.limits("work", five: 98)
        try h.scenario("""
            [ "$SN" -ge 4 ] && exit 0
            boot startup; emit UserPromptSubmit; usage 98; nap 1.5; turn_ok; nap 3; exit 0
            """)
        _ = try h.run([])
        guard h.must(h.launchCount() >= 1, "variant a: launch 1 never started") else { return }
        assertNoGatewayLaunch(h, "a (usage 98)")
        // b: a limit stop on default
        let h2 = try Harness(); defer { h2.cleanup() }
        try gatewayWorld(h2)
        try h2.config { $0.autoMove = true; $0.waitForReset = false }
        try h2.limits("work", five: 98)
        try h2.scenario("""
            [ "$SN" -ge 4 ] && exit 0
            boot startup; emit UserPromptSubmit; usage 50; turn_fail rate_limit; nap 4; exit 0
            """)
        _ = try h2.run([])
        guard h2.must(h2.launchCount() >= 1, "variant b: launch 1 never started") else { return }
        assertNoGatewayLaunch(h2, "b (limit stop)")
    }

    /// L-11 GUARD: a session the user moved onto an API-key profile stays there while plans have room.
    func test_L11_userMovedGatewaySessionStaysWhilePlansHaveRoom() throws {
        try gatewayWorld(h)
        try h.config { $0.autoMove = true }
        try h.scenario("""
            [ "$SN" -ge 5 ] && exit 0
            case "$CLAUDE_CONFIG_DIR" in
            *-gw) boot resume; mark l2; nap 6; exit 0;;
            *) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark mid; nap 10; exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { _ = h.wait(run); return }
        let sid = h.sid
        guard h.must(try h.run(["switch", "gw", "--now", "--session", sid]).code == 0, "switch gw --now failed"),
              h.must(h.waitFor("launch 2") { h.launchCount(session: sid) >= 2 }, "launch 2 never started") else { _ = h.wait(run); return }
        h.must(h.profileDir(2, session: sid) == h.home.appendingPathComponent(".claude-gw").path, "launch 2 is not on gw")
        h.quiet()
        XCTAssertEqual(h.launchCount(session: sid), 2, "\(h.launchCount(session: sid)) launches")
        XCTAssertTrue(h.events("suggest").isEmpty, "a suggestion to go back: \(h.events("suggest").map { $0.to ?? "?" })")
        _ = h.wait(run)
    }

    /// L-12 GUARD: held session and a limit stop, it asks and never moves.
    func test_L12_heldSessionAsksOnALimitStopAndNeverMoves() throws {
        try h.config { $0.autoMove = true }
        try h.scenario("""
            [ "$SN" -ge 4 ] && exit 0
            boot startup; "$SESSIONHOPPER_BIN" hold on > /dev/null
            emit UserPromptSubmit; usage 50; turn_fail rate_limit; mark failed; nap 5; exit 0
            """)
        _ = try h.run([])
        guard h.must(h.launchCount() >= 1, "launch 1 never started") else { return }
        XCTAssertEqual(h.launchCount(), 1, "a held session moved: \(h.launches)")
        XCTAssertTrue(h.events("suggest").contains { $0.trigger == "limit" }, "no suggest event with reason limit: \(h.events().map(\.type))")
    }

    /// L-13 GUARD: a model-only limit does not mark the account's extra usage as spent.
    func test_L13_modelOnlyLimitDoesNotSpendExtraUsage() throws {
        try h.config { $0.profiles[0].extraUsage = true }
        try h.scenario("""
            boot startup; emit UserPromptSubmit; usage 100
            turn_fail rate_limit ',"error_details":"Opus weekly limit reached"'
            nap 3; exit 0
            """)
        _ = try h.run(["--only", "default"])
        guard h.must(!h.events("limit").isEmpty, "the limit stop was never handled") else { return }
        XCTAssertNil(ExtraStore.spentUntil("default", h.env.paths, now: FileIO.now()), "extra usage marked spent after a model-only limit")
    }

    /// L-15 GUARD: limit stop with auto-move on and nowhere to go, one question and no loop.
    func test_L15_limitStopWithNowhereToGoAsksOnce() throws {
        try h.config { $0.autoMove = true; if let i = $0.profiles.firstIndex(where: { $0.name == "work" }) { $0.profiles[i].extraUsage = false } }
        try h.limits("work", five: 99)
        try h.scenario("""
            [ "$SN" -ge 4 ] && exit 0
            boot startup; emit UserPromptSubmit; usage 50; turn_fail rate_limit; mark failed; nap 5; exit 0
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("limit stop") { h.read("failed") != nil }, "launch 1 never hit the limit") else { _ = h.wait(run); return }
        h.quiet(3)
        let sid = h.sid
        XCTAssertEqual(h.launchCount(session: sid), 1, "\(h.launches)")
        XCTAssertEqual(h.events("limit").count, 1, "limit events")
        XCTAssertEqual(h.events("suggest").count, 1, "suggest events")
        _ = h.wait(run)
    }

    /// L-16: a limit stop is logged and handled even when a move was already queued.
    func test_L16_limitStopIsLoggedEvenWithAQueuedMove() throws {
        try h.config { $0.profiles[0].extraUsage = true }
        try h.scenario("""
            [ "$SN" -ge 4 ] && exit 0
            case "$CLAUDE_CONFIG_DIR" in
            *-work) boot resume; mark l2; nap 2; exit 0;;
            *) boot startup; emit UserPromptSubmit; tx user go; usage 100; mark busy2; wait_file "$T/queued"
               turn_fail rate_limit; nap 8; exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("busy turn") { h.read("busy2") != nil }, "launch 1 never reached the busy turn") else { _ = h.wait(run); return }
        let sid = h.sid
        guard h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch work failed") else { _ = h.wait(run); return }
        try h.write("", "queued")
        guard h.must(h.waitFor("launch 2") { h.launchCount(session: sid) >= 2 }, "launch 2 never started") else { _ = h.wait(run); return }
        let ev = h.events()
        let limitAt = ev.firstIndex { $0.type == "limit" && $0.from == "default" }
        let switchAt = ev.firstIndex { $0.type == "switch" }
        XCTAssertNotNil(limitAt, "no limit event from default: \(ev.map(\.type))")
        if let l = limitAt, let s = switchAt { XCTAssertLessThan(l, s, "limit event after the switch") }
        XCTAssertNotNil(ExtraStore.spentUntil("default", h.env.paths, now: FileIO.now()), "extra usage not recorded as spent")
        _ = h.wait(run)
    }

    /// A park queued before the limit stop still waits for the reset and resumes by itself (#88 kept this).
    func test_aQueuedParkSurvivesALimitStop() throws {
        try h.config { $0.autoMove = true; $0.moveNowAtHard = false; $0.parkBeforePaid = true }
        try h.limits("work", five: 100)
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; usage_at 99 $(in_s 7); wait_file "$T/go"; turn_fail; nap 12; exit 0;;
            *) boot resume; submit_owed && turn_ok; nap 1; exit 0;;
            esac
            """)
        let run = try h.start([], extraEnv: ["SESSIONHOPPER_RESET_SLACK": "0"])
        guard h.must(h.waitFor("the queued park") { h.events(QA.evQueued).last?.to == PendingMove.park }, "no park was queued") else { return }
        let sid = h.sid
        try h.write("", "go")
        h.waitFor("launch 2 after the reset", timeout: 15) { h.launchCount(session: sid) >= 2 }
        XCTAssertEqual(h.events("park").count, 1)
        _ = h.wait(run)
    }
}
