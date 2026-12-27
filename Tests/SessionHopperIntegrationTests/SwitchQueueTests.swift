import XCTest
@testable import SessionHopperCore

/// Q (queue and pending lifecycle) scenarios of docs/qa.
final class SwitchQueueTests: QACase {
    /// Q-01 GUARD: a confirmed switch on an idle session moves at once, silently.
    func test_Q01_confirmedSwitchOnAnIdleSessionMovesAtOnce() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; turn_ok; mark idle; nap 8; exit 0;;
            2) boot resume; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 idle") { h.read("idle") != nil }, "launch 1 never went idle") else { return }
        let sid = h.sid
        let r = try h.run(["switch", "work", "--session", sid])
        XCTAssertEqual(r.code, 0, r.stderr)
        XCTAssertTrue(r.stdout.contains("when this turn ends"), r.stdout)
        h.waitFor("launch 2") { h.launchCount(session: sid) >= 2 }
        let a = h.argv(2)
        if let i = a?.firstIndex(of: "--resume") { XCTAssertEqual(a?[i + 1], sid) } else { XCTFail("launch 2 has no --resume: \(a ?? [])") }
        XCTAssertEqual(h.profileDir(2), h.workDir.path)
        assertSilent(2)
        let sw = h.events("switch")
        XCTAssertEqual(sw.count, 1)
        XCTAssertEqual(sw.last?.from, "default")
        XCTAssertEqual(sw.last?.to, "work")
        XCTAssertEqual(sw.last?.trigger, "confirm")
        XCTAssertEqual(sw.last?.source, "cli")
        XCTAssertEqual(h.wait(run).code, 0)
    }

    /// Reads the session's `pending` object from `status --json`.
    private func pending(_ h: Harness, _ sid: String) throws -> (session: [String: Any]?, pending: [String: Any]?) {
        let s = try h.sessionStatus(sid)
        return (s, s?["pending"] as? [String: Any])
    }

    /// Q-02 XFAIL-C: every queued move is logged when it is queued (CLI and engine), and a cancelled one says why.
    func test_Q02_everyQueuedMoveIsLoggedWhenItIsQueued() throws {
        let busy = """
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark mid; nap 6; exit 0;;
            *) exit 0;;
            esac
            """
        // (a) a confirmed move from the CLI, then a cancel.
        try h.scenario(busy)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        h.must(try pending(h, sid).pending != nil, "the move was not queued")
        // (b) the engine queues one on its own: auto-move, a busy turn, `default` at 90%.
        let h2 = try Harness()
        defer { h2.cleanup() }
        try h2.config { $0.autoMove = true }
        try h2.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; usage_at 90 4102444800; mark mid; nap 6; exit 0;;
            *) exit 0;;
            esac
            """)
        let run2 = try h2.start([])
        guard h2.must(h2.waitFor("launch 1 mid-turn (b)") { h2.read("mid") != nil }, "launch 1 never got mid-turn (b)") else { return }
        let sid2 = h2.sid
        h.waitFor("queued event (cli) within 1 s", timeout: 1) { !h.events(QA.evQueued, session: sid).isEmpty }
        let q = h.events(QA.evQueued, session: sid).last
        XCTAssertEqual(q?.to, "work")
        XCTAssertEqual(q?.trigger, "confirm")
        XCTAssertEqual(q?.source, "cli")
        XCTAssertEqual(h.launchCount(session: sid), 1, "the queued event must come before the move")
        h2.waitFor("queued event (engine) within 1 s", timeout: 1) { !h2.events(QA.evQueued, session: sid2).isEmpty }
        let q2 = h2.events(QA.evQueued, session: sid2).last
        XCTAssertEqual(q2?.to, "work")
        XCTAssertEqual(q2?.trigger, "auto")
        XCTAssertEqual(q2?.source, "engine")
        h.must((try? h.run(["switch", "--cancel", "--session", sid]))?.code == 0, "cancel failed")
        h.waitFor("cancelled event within 1 s", timeout: 1) { !h.events(QA.evCancelled, session: sid).isEmpty }
        XCTAssertEqual(h.events(QA.evCancelled, session: sid).last?.detail, "user")
        _ = h.wait(run)
        _ = h2.wait(run2)
    }

    /// Q-03 XFAIL-C: a waiting move says what it waits for, since when, and plain `status` says it too.
    func test_Q03_aWaitingMoveSaysWhatItWaitsFor() throws {
        // (a) waiting on a running job.
        try h.scenario("""
            case "$SN" in
            1) boot startup; tx user go; tx reply
               emit Stop ',"background_tasks":[{"id":"a1","type":"subagent","status":"running","description":"alpha-task"}]'
               mark stopped; nap 6; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([], extraEnv: [QA.jobWait: "60"])
        guard h.must(h.waitFor("launch 1 stopped") { h.read("stopped") != nil }, "launch 1 never ended its turn") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        let a = try pending(h, sid)
        let plain = try h.run(["status"]).stdout
        // (b) waiting on a busy turn.
        let h2 = try Harness()
        defer { h2.cleanup() }
        try h2.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark mid; nap 6; exit 0;;
            *) exit 0;;
            esac
            """)
        let run2 = try h2.start([])
        guard h2.must(h2.waitFor("launch 1 mid-turn (b)") { h2.read("mid") != nil }, "launch 1 never got mid-turn (b)") else { return }
        let sid2 = h2.sid
        h2.must(try h2.run(["switch", "work", "--session", sid2]).code == 0, "switch failed (b)")
        let b = try pending(h2, sid2)
        XCTAssertEqual(a.pending?["to"] as? String, "work")
        XCTAssertNotNil(a.session?[QA.pendingSince], "no pendingSince")
        XCTAssertEqual(a.session?[QA.waitingOn] as? String, "jobs")
        XCTAssertTrue(plain.contains("waiting") && (plain.contains("a1") || plain.contains("alpha-task")), "plain status: \(plain)")
        XCTAssertEqual(b.pending?["to"] as? String, "work")
        XCTAssertNotNil(b.session?[QA.pendingSince], "no pendingSince (turn)")
        XCTAssertEqual(b.session?[QA.waitingOn] as? String, "turn")
        _ = h.wait(run)
        _ = h2.wait(run2)
    }

    /// A busy turn on launch 1 that waits for `usage-go`, then reports `usage <pct>` and waits for `finish` before it ends.
    private func busyThenUsage(_ pct: Int) -> String {
        """
        case "$SN" in
        1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark mid
           wait_file "$T/usage-go"; usage \(pct); mark usaged
           wait_file "$T/finish"; turn_ok; nap 8; exit 0;;
        2) boot resume; mark l2; nap 2; exit 0;;
        *) exit 0;;
        esac
        """
    }

    /// Q-04 GUARD: the engine never replaces a user's queued target on the non-urgent path.
    func test_Q04_engineNeverReplacesAUsersQueuedTarget() throws {
        try h.addProfile("spare")
        try h.config { $0.autoMove = true }
        try h.scenario(busyThenUsage(90))
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "spare", "--session", sid]).code == 0, "switch failed")
        try h.write("", "usage-go")
        guard h.must(h.waitFor("usage reported") { h.read("usaged") != nil }, "usage never reported") else { return }
        h.quiet(1.5)   // a few engine ticks with the engine's own pick (work) on offer
        XCTAssertEqual(try pending(h, sid).pending?["to"] as? String, "spare", "the engine replaced the user's target")
        try h.write("", "finish")
        h.waitFor("launch 2") { h.launchCount(session: sid) >= 2 }
        XCTAssertEqual(h.profileDir(2), h.home.appendingPathComponent(".claude-spare").path)
        let sw = h.events("switch")
        XCTAssertEqual(sw.count, 1)
        XCTAssertEqual(sw.last?.to, "spare")
        XCTAssertEqual(sw.last?.trigger, "confirm")
        _ = h.wait(run)
    }

    /// Q-05 XFAIL-S: an urgent engine move honours the user's queued target.
    func test_Q05_urgentEngineMoveHonoursTheUsersQueuedTarget() throws {
        try skipXFailOnLinux()
        try h.addProfile("spare")
        try h.config { $0.autoMove = true; $0.moveNowAtHard = true }
        try h.scenario(busyThenUsage(98))
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "spare", "--session", sid]).code == 0, "switch failed")
        h.must(try pending(h, sid).pending != nil, "the move was not queued")
        try h.write("", "usage-go")
        let spare = h.home.appendingPathComponent(".claude-spare").path
        knownBug("Q-05", "urgent branch writes ctl without looking at pending (Supervisor evaluate)") {
            h.waitFor("a cut-in launch", timeout: 5) { h.launchCount(session: sid) >= 2 }
            XCTAssertEqual(h.profileDir(2), spare, "the cut-in landed off the user's target")
            XCTAssertFalse((1...h.launchCount(session: sid)).contains { h.profileDir($0) == h.workDir.path }, "a launch landed on work")
        }
        try h.write("", "finish")
        _ = h.wait(run)
    }

    /// Q-06 GUARD: `switch --cancel` before the turn ends: no move.
    func test_Q06_cancelBeforeTheTurnEndsMeansNoMove() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark mid
               wait_file "$T/queued"; emit PostToolUse; mark notified
               wait_file "$T/finish"; turn_ok; mark ended; nap 8; exit 0;;
            *) boot resume; mark l2; nap 2; exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        try h.write("", "queued")
        guard h.must(h.waitFor("notice delivered") { h.read("notified") != nil }, "the notice hook never ran"),
              h.must(h.sessionFiles(sid).contains("warned"), "no warned file after the notice") else { return }
        let r = try h.run(["switch", "--cancel", "--session", sid])
        XCTAssertEqual(r.code, 0, r.stderr)
        XCTAssertTrue(r.stdout.contains("Cancelled: session \(sid.prefix(8)) won't move to work at turn end."), r.stdout)
        let files = h.sessionFiles(sid)
        XCTAssertFalse(files.contains("pending"))
        XCTAssertFalse(files.contains("warned"))
        let sug = try? JSONSerialization.jsonObject(with: Data(contentsOf: h.state.appendingPathComponent("sessions/\(sid).suggest"))) as? [String: Any]
        XCTAssertEqual(sug?["dismissed"] as? Bool, true, "the suggestion is not dismissed")
        try h.write("", "finish")
        guard h.must(h.waitFor("turn ended") { h.read("ended") != nil }, "launch 1 never ended its turn") else { return }
        h.quiet()
        XCTAssertEqual(h.launchCount(session: sid), 1, "moved after a cancel")
        _ = h.wait(run)
    }

    /// Q-09 DECISION (PD-12): `switch` with nowhere to go is refused; the session keeps running.
    func test_Q09_switchWithNowhereToGoIsRefused() throws {
        try skipXFailOnLinux()
        try h.limits("work", five: 99)
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; turn_ok; mark idle; nap 4; exit 0;;
            *) boot resume; mark l2; nap 1; exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 idle") { h.read("idle") != nil }, "launch 1 never went idle") else { return }
        let sid = h.sid
        let r = try h.run(["switch", "--session", sid])
        h.quiet()
        knownBug("Q-09", "switch with no room is accepted, then the session parks or restarts (PD-12)") {
            XCTAssertEqual(r.code, 1, r.stdout + r.stderr)
            XCTAssertTrue((r.stdout + r.stderr).contains("no profile has room"), r.stdout + r.stderr)
            XCTAssertEqual(h.launchCount(session: sid), 1, "the session was restarted")
            XCTAssertTrue(h.events("park").isEmpty, "the session parked")
        }
        _ = h.wait(run)
    }

    /// One sandbox per Q-10 variant: a queued `spare` target that stops being usable.
    private func q10(_ name: String, _ spoil: (Harness) throws -> Void) throws {
        let h = try Harness()
        defer { h.cleanup() }
        try h.addProfile("spare")
        try h.config { $0.waitForReset = false }   // today's bug can park on the full target; do not wait for its reset
        try h.scenario("""
            [ "$SN" -ge 6 ] && exit 0
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark mid
               wait_file "$T/finish"; turn_ok; mark ended; nap 8; exit 0;;
            *) boot resume; mark l-$SN; nap 2; exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn (\(name))") { h.read("mid") != nil }, "launch 1 never got mid-turn (\(name))") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "spare", "--session", sid]).code == 0, "switch failed (\(name))")
        h.must(try pending(h, sid).pending != nil, "the move was not queued (\(name))")
        try spoil(h)
        try h.write("", "finish")
        guard h.must(h.waitFor("Stop hook (\(name))") { h.hooks(1).contains("Stop") }, "launch 1 never ended its turn (\(name))") else { return }
        h.quiet()
        let cancelled = h.events(QA.evCancelled, session: sid).last
        let files = h.sessionFiles(sid)
        knownBug("Q-10", "an unusable queued target is executed (Supervisor.swift:127-136) (\(name))") {
            XCTAssertEqual(h.launchCount(session: sid), 1, "\(name): relaunched \(h.launchCount(session: sid) - 1) time(s)")
            XCTAssertFalse((cancelled?.detail ?? "").isEmpty, "\(name): no cancelled event with a reason")
            XCTAssertTrue(files.contains("suggest"), "\(name): no suggestion left")
        }
        _ = h.wait(run)
    }

    /// Q-10 XFAIL-S: a queued named target that became unusable is dropped, not executed.
    func test_Q10_aQueuedTargetThatBecameUnusableIsDropped() throws {
        try skipXFailOnLinux()
        try q10("paused") { h in h.must(try h.run(["profiles", "pause", "spare", "forever"]).code == 0, "pause failed") }
        try q10("removed") { h in try h.config { $0.profiles.removeAll { $0.name == "spare" } } }
        try q10("full") { h in try h.limits("spare", five: 99) }
    }

    /// One sandbox per Q-11 variant. `usage` reports from the stub; `args` are the CLI args; `spoil` removes the reason.
    private func q11(_ name: String, args: [String] = [], config: (inout HopperConfig) -> Void, usageCall: String,
                     spoil: (Harness) throws -> Void) throws {
        let h = try Harness()
        defer { h.cleanup() }
        try h.config(config)
        try h.scenario("""
            [ "$SN" -ge 6 ] && exit 0
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; \(usageCall); mark mid
               wait_file "$T/finish"; turn_ok; mark ended; nap 8; exit 0;;
            *) boot resume; mark l-$SN; nap 2; exit 0;;
            esac
            """)
        let run = try h.start(args)
        guard h.must(h.waitFor("launch 1 mid-turn (\(name))") { h.read("mid") != nil }, "launch 1 never got mid-turn (\(name))") else { return }
        let sid = h.sid
        guard h.must(h.waitFor("engine queued a move (\(name))") { h.sessionFiles(sid).contains("pending") }, "the engine queued nothing (\(name))") else { return }
        try spoil(h)
        knownBug("Q-11", "evaluate never withdraws a queued engine move (Supervisor.swift:272, :298-310) (\(name))") {
            h.waitFor("pending withdrawn before the Stop (\(name))", timeout: 4) { !h.sessionFiles(sid).contains("pending") }
            try? h.write("", "finish")
            h.must(h.waitFor("Stop hook (\(name))") { h.hooks(1).contains("Stop") }, "launch 1 never ended its turn (\(name))")
            h.quiet()
            XCTAssertEqual(h.launchCount(session: sid), 1, "\(name): the stale move fired")
            XCTAssertTrue(h.events("park").isEmpty && h.events("switch").isEmpty, "\(name): a move or park was logged")
        }
        _ = h.wait(run)
    }

    /// Q-11 XFAIL-S: a stale engine-queued move is withdrawn when its reason is gone.
    func test_Q11_aStaleEngineQueuedMoveIsWithdrawn() throws {
        try skipXFailOnLinux()
        // (a) auto move, the window resets.
        try q11("a auto", config: { $0.autoMove = true }, usageCall: "usage_at 90 $(in_s 2)") { h in h.quiet(3) }
        // (b) park, the window resets.
        try q11("b park", args: ["--only", "default"], config: { $0.waitForReset = false }, usageCall: "usage_at 98 $(in_s 2)") { h in h.quiet(3) }
        // (c) auto move, then auto-move is turned off.
        try q11("c off", config: { $0.autoMove = true }, usageCall: "usage 90") { h in
            h.must(try h.run(["config", "auto-move", "off"]).code == 0, "config failed")
        }
    }

    /// Q-12 GUARD: requests that make no sense are refused by the CLI.
    func test_Q12_requestsThatMakeNoSenseAreRefused() throws {
        try h.addProfile("spare")
        h.must(try h.run(["profiles", "pause", "spare", "forever"]).code == 0, "pause failed")
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; turn_ok; mark idle; wait_file "$T/finish"; nap 1; exit 0;;
            *) boot resume; mark l2; nap 1; exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 idle") { h.read("idle") != nil }, "launch 1 never went idle") else { return }
        let sid = h.sid
        let cases: [(String, [String])] = [
            ("session already runs on default", ["default"]),
            ("unknown profile 'nosuch'", ["nosuch"]),
            ("spare is paused", ["spare"])
        ]
        for (text, a) in cases {
            let r = try h.run(["switch"] + a + ["--session", sid])
            XCTAssertEqual(r.code, 1, "\(a): \(r.stdout)\(r.stderr)")
            XCTAssertTrue((r.stdout + r.stderr).contains(text), "\(a): \(r.stdout)\(r.stderr)")
            if a == ["spare"] { XCTAssertTrue((r.stdout + r.stderr).contains("profiles unpause spare"), r.stderr) }
        }
        XCTAssertFalse(h.sessionFiles(sid).contains("pending"))
        h.quiet()
        XCTAssertEqual(h.launchCount(session: sid), 1)
        try h.write("", "finish")
        _ = h.wait(run)
    }

    /// Q-14 GUARD: `hold on` drops an engine-queued move and keeps a user-confirmed one.
    func test_Q14_holdDropsAnEngineMoveAndKeepsAConfirmedOne() throws {
        // Run 1: the engine queues `auto`.
        try h.config { $0.autoMove = true }
        try h.scenario(busyThenUsage(90))
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn") { h.read("mid") != nil }, "launch 1 never got mid-turn") else { return }
        let sid = h.sid
        try h.write("", "usage-go")
        guard h.must(h.waitFor("the engine queued a move") { h.sessionFiles(sid).contains("pending") }, "no engine move queued") else { return }
        XCTAssertEqual(try h.run(["hold", "on", "--session", sid]).code, 0)
        XCTAssertFalse(h.sessionFiles(sid).contains("pending"), "the engine move survived the hold")
        try h.write("", "finish")
        h.quiet()
        XCTAssertEqual(h.launchCount(session: sid), 1, "moved although held")
        _ = h.wait(run)
        // Run 2: the user confirms.
        let h2 = try Harness()
        defer { h2.cleanup() }
        try h2.config { $0.autoMove = true }
        try h2.scenario(busyThenUsage(90))
        let run2 = try h2.start([])
        guard h2.must(h2.waitFor("launch 1 mid-turn (2)") { h2.read("mid") != nil }, "launch 1 never got mid-turn (2)") else { return }
        let sid2 = h2.sid
        h2.must(try h2.run(["switch", "work", "--session", sid2]).code == 0, "switch failed")
        XCTAssertEqual(try h2.run(["hold", "on", "--session", sid2]).code, 0)
        XCTAssertTrue(h2.sessionFiles(sid2).contains("pending"), "the confirmed move was dropped by the hold")
        try h2.write("", "usage-go")
        try h2.write("", "finish")
        h2.waitFor("launch 2 after the Stop") { h2.launchCount(session: sid2) >= 2 }
        XCTAssertEqual(h2.profileDir(2), h2.workDir.path)
        _ = h2.wait(run2)
    }

    /// One sandbox per Q-15 variant: `file` (ctl or pending) holds `not json`.
    private func q15(_ ext: String) throws {
        let h = try Harness()
        defer { h.cleanup() }
        try h.config { $0.autoMove = true; $0.moveNowAtHard = true }
        try h.scenario(busyThenUsage(98))
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 mid-turn (\(ext))") { h.read("mid") != nil }, "launch 1 never got mid-turn (\(ext))") else { return }
        let sid = h.sid
        let file = h.state.appendingPathComponent("sessions/\(sid).\(ext)")
        try Data("not json".utf8).write(to: file)
        knownBug("Q-15", "an undecodable \(ext) file is never removed (Supervisor.swift:233, :272, :281)") {
            h.waitFor("the corrupt \(ext) removed within 2 s", timeout: 2) { !FileManager.default.fileExists(atPath: file.path) }
            try? h.write("", "usage-go")
            h.waitFor("a later urgent move (\(ext))", timeout: 3) { h.launchCount(session: sid) >= 2 }
            XCTAssertEqual(h.profileDir(2), h.workDir.path)
        }
        try h.write("", "usage-go")
        try h.write("", "finish")
        _ = h.wait(run)
    }

    /// Q-15 XFAIL-S: a corrupt control file is removed and reported.
    func test_Q15_aCorruptControlFileIsRemoved() throws {
        try skipXFailOnLinux()
        try q15("ctl")
        try q15("pending")
    }

    // MARK: a queued move is checked again when it runs (#88)

    /// Launch 1 has the engine queue a move to `work` mid-turn; then `work` fills up and the turn ends with `end`.
    private func queuedThenFilled(end: String) throws -> (run: Harness.Running, sid: String)? {
        try h.config { $0.autoMove = true }
        try h.addProfile("spare")
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; usage_at 90 4102444800; wait_file "$T/go"; \(end); nap 8; exit 0;;
            2) boot resume; submit_owed && turn_ok; nap 1; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("the queued move") { h.events(QA.evQueued).last?.to == "work" }, "no move to work was queued") else { return nil }
        try h.limits("work", five: 99)
        FileIO.touch(h.t.appendingPathComponent("go"))
        return (run, h.sid)
    }

    func test_queuedAutoMoveIsDroppedWhenItsTargetFilledUp() throws {
        guard let (run, sid) = try queuedThenFilled(end: "turn_ok") else { return }
        h.waitFor("launch 2") { h.launchCount(session: sid) >= 2 }
        XCTAssertEqual(h.events("switch").map(\.to), ["spare"])
        XCTAssertEqual(h.events("cancelled").last?.detail, "recheck")
        _ = h.wait(run)
    }

    func test_limitStopPicksAgainInsteadOfRunningAnOldEngineMove() throws {
        guard let (run, sid) = try queuedThenFilled(end: "turn_fail") else { return }
        h.waitFor("launch 2") { h.launchCount(session: sid) >= 2 }
        XCTAssertEqual(h.events("switch").map(\.to), ["spare"])
        XCTAssertEqual(h.events("switch").last?.trigger, "limit_stop")
        _ = h.wait(run)
    }

    func test_confirmedMoveToAFullProfileStillRuns() throws {
        try h.config { $0.autoMove = true }
        try h.limits("work", five: 99)
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark mid; wait_file "$T/go"; turn_ok; nap 8; exit 0;;
            *) boot resume; nap 1; exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("mid-turn") { h.read("mid") != nil }, "never got mid-turn") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        FileIO.touch(h.t.appendingPathComponent("go"))
        h.waitFor("launch 2") { h.launchCount(session: sid) >= 2 }
        XCTAssertEqual(h.events("switch").first?.to, "work")
        XCTAssertEqual(h.events("switch").first?.trigger, "confirm")
        _ = h.wait(run)
    }

    /// The user moved here a moment ago; a pause that was taken back must not move the session away, full or not.
    func test_queuedMoveOffAPausedProfileIsDroppedAfterUnpause() throws {
        try h.config { $0.autoMove = true }
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; turn_ok; mark idle; nap 8; exit 0;;
            2) boot resume; emit UserPromptSubmit; tx user go; tx tool_use; usage_at 90 4102444800; mark mid; wait_file "$T/go"; turn_ok; nap 3; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("idle") { h.read("idle") != nil }, "never went idle") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        guard h.must(h.waitFor("launch 2 mid-turn") { h.read("mid") != nil }, "launch 2 never got mid-turn") else { return }
        func pause(_ until: Double?) throws { try h.config { c in for i in c.profiles.indices where c.profiles[i].name == "work" { c.profiles[i].pausedUntil = until } } }
        try pause(Profile.pausedForever)
        guard h.must(h.waitFor("the queued move") { h.events(QA.evQueued).last?.trigger == "paused" }, "the pause queued no move") else { return }
        try pause(nil)
        FileIO.touch(h.t.appendingPathComponent("go"))
        h.waitFor("the drop") { h.events("cancelled").last?.detail == "recheck" }
        _ = h.wait(run)
        XCTAssertEqual(h.launchCount(session: sid), 2, "moved off a profile that is not paused any more")
    }
}
