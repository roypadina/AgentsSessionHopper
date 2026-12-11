import XCTest
@testable import SessionHopperCore

/// C (crash, registry), S (signals) and K-03 (kill grace) scenarios of docs/qa.
final class SwitchCrashSignalTests: QACase {
    private let idle = "boot startup; emit UserPromptSubmit; tx user go; turn_ok; mark idle"

    private func stubPids(_ h: Harness? = nil) -> [Int32] {
        ((h ?? self.h).read("pids") ?? "").split(separator: "\n").compactMap { Int32($0) }
    }

    /// A finished conversation on disk, so `--resume <id>` is accepted.
    private func plantTranscript(_ id: String) throws {
        let dir = h.t.appendingPathComponent("home/.claude/projects/-w")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        try """
            {"type":"user","message":{"content":"go"}}
            {"type":"assistant","message":{"stop_reason":"end_turn","content":[{"type":"text","text":"Done."}]}}

            """.write(to: dir.appendingPathComponent("\(id).jsonl"), atomically: true, encoding: .utf8)
    }

    private func terminate(_ run: Harness.Running) -> Harness.Result {
        kill(run.process.processIdentifier, SIGTERM)
        return h.wait(run)
    }

    /// C-01 GUARD: a SIGKILLed supervisor's session is not listed, not addressable, and skipped by `--all`.
    func test_C01_aKilledSupervisorsSessionIsNotListedNorAddressable() throws {
        try h.scenario("""
            case "$SN" in
            1) \(idle); nap 20; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 idle") { h.read("idle") != nil }, "launch 1 never went idle") else { return }
        let sid = h.sid
        kill(run.process.processIdentifier, SIGKILL)
        _ = h.wait(run)
        stubPids().forEach { kill($0, SIGKILL) }
        h.must(h.sessionFiles(sid).contains("json"), "the record did not stay on disk")
        XCTAssertNil(try h.sessionStatus(sid), "the dead session is listed")
        let sw = try h.run(["switch", "work", "--session", sid])
        XCTAssertEqual(sw.code, 1, sw.stdout)
        XCTAssertTrue(sw.stderr.contains("no live session"), sw.stderr)
        _ = try h.run(["switch", "work", "--all"])
        XCTAssertFalse(h.sessionFiles(sid).contains("pending"), "--all queued a move for a dead session")
    }

    /// C-02 XFAIL-S: a stale record whose pid now belongs to another process does not block `--resume`.
    func test_C02_aStaleRecordWithAReusedPidDoesNotBlockResume() throws {
        try skipXFailOnLinux()
        let x = UUID().uuidString.lowercased()
        try plantTranscript(x)
        try FileManager.default.createDirectory(at: h.env.paths.sessionsDir, withIntermediateDirectories: true)
        try FileIO.encode(SessionRecord(session: x, resume: x, pid: getpid(), child: getpid(), profile: "default", cwd: "/", started: "t"),
                          to: h.env.paths.session(x).record)
        try h.scenario("boot resume; mark l1; nap 1; exit 0")
        let r = try h.run(["--resume", x])
        knownBug("C-02", "Supervisor.swift:97, Transcripts.swift:252 (liveness is kill(pid, 0) only; a reused pid counts as live)") {
            XCTAssertEqual(r.code, 0, "exit \(r.code): \(r.stderr)")
            XCTAssertEqual(h.launchCount(session: x), 1, "no launch")
        }
    }

    /// C-03 GUARD: a really live session cannot be resumed a second time.
    func test_C03_aLiveSessionCannotBeResumedASecondTime() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; mark started; nap 20; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 started") { h.read("started") != nil }, "launch 1 never started") else { return }
        let sid = h.sid
        let second = try h.run(["--resume", sid])
        XCTAssertEqual(second.code, 1, second.stderr)
        XCTAssertTrue(second.stderr.contains("open in another process"), second.stderr)
        XCTAssertEqual(stubPids().count, 1, "a second stub was started")
        _ = terminate(run)
    }

    /// C-04 XFAIL-S: the same pid rule for Claude Code's own `sessions/<pid>.json`.
    func test_C04_aReusedPidInClaudeCodesOwnRegistryDoesNotBlockResume() throws {
        try skipXFailOnLinux()
        let x = UUID().uuidString.lowercased()
        try plantTranscript(x)
        let dir = h.defaultDir.appendingPathComponent("sessions")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        try #"{"pid":\#(getpid()),"sessionId":"\#(x)"}"#.write(to: dir.appendingPathComponent("\(getpid()).json"), atomically: true, encoding: .utf8)
        try h.scenario("boot resume; mark l1; nap 1; exit 0")
        let r = try h.run(["--resume", x])
        knownBug("C-04", "Transcripts.swift:252-262 (liveness is kill(pid, 0) only)") {
            XCTAssertEqual(r.code, 0, "exit \(r.code): \(r.stderr)")
            XCTAssertEqual(h.launchCount(session: x), 1, "no launch")
        }
    }

    /// C-05 GUARD: leftover turn files of a dead supervisor do not act on a fresh `--resume`.
    func test_C05_leftoverTurnFilesDoNotActOnAFreshResume() throws {
        let x = UUID().uuidString.lowercased()
        try plantTranscript(x)
        try FileManager.default.createDirectory(at: h.env.paths.sessionsDir, withIntermediateDirectories: true)
        let f = h.env.paths.session(x)
        try FileIO.encode(PendingMove(to: "work", trigger: "confirm", source: "cli"), to: f.pending)
        try FileIO.write("", to: f.busy)
        try FileIO.write("the interrupted step", to: f.killed)
        try h.scenario("""
            case "$SN" in
            1) boot resume; mark l1; nap 8; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start(["--resume", x])
        guard h.must(h.waitFor("launch 1 up") { h.read("l1") != nil }, "launch 1 never started") else { return }
        h.quiet()
        XCTAssertEqual(h.launchCount(session: x), 1, "a leftover file moved the session")
        XCTAssertNil(h.profileDir(1, session: x), "launch 1 is not on the policy's pick (default)")
        assertSilent(1, session: x)
        _ = terminate(run)
    }

    /// C-06 GUARD: a child killed from outside ends the supervisor with 128+signal, and it cleans up.
    func test_C06_childKilledFromOutsideEndsTheSupervisorWith128PlusSignal() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark busy; exec sleep 30;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 busy") { h.read("busy") != nil }, "launch 1 never got busy") else { return }
        let sid = h.sid
        guard h.must(stubPids().count == 1, "expected one stub pid") else { return }
        kill(stubPids()[0], SIGKILL)
        let r = h.wait(run)
        XCTAssertEqual(r.code, 137)
        XCTAssertTrue(r.stderr.contains("ended mid-turn"), r.stderr)
        XCTAssertEqual(h.sessionFiles(sid), [], "session files left")
    }

    /// C-07 GUARD: `/exit` beats a queued move.
    func test_C07_exitBeatsAQueuedMove() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark busy; wait_file "$T/leave"; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 busy") { h.read("busy") != nil }, "launch 1 never got busy") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        h.must(h.waitFor("the move queued") { h.sessionFiles(sid).contains("pending") }, "no pending file")
        try h.write("", "leave")
        let r = h.wait(run)
        XCTAssertEqual(r.code, 0, r.stderr)
        XCTAssertEqual(h.launchCount(session: sid), 1, "the queued move launched again")
    }

    /// C-08 DECISION: the record carries the engine version; an old supervisor's record is flagged by doctor (PD-13).
    func test_C08_theRecordCarriesTheEngineVersionAndOldOnesAreFlagged() throws {
        try skipXFailOnLinux()
        try h.scenario("""
            case "$SN" in
            1) \(idle); nap 8; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 idle") { h.read("idle") != nil }, "launch 1 never went idle") else { return }
        let sid = h.sid
        let old = UUID().uuidString.lowercased()
        try FileIO.encode(SessionRecord(session: old, resume: old, pid: getpid(), child: getpid(), profile: "default", cwd: "/", started: "t"),
                          to: h.env.paths.session(old).record)
        h.must(try h.sessionStatus(old) != nil, "the hand-written live record is not listed")
        let version = (try h.sessionStatus(sid)?["record"] as? [String: Any])?[QA.version] as? String
        let doctor = try h.run(["doctor"]).stdout
        knownBug("C-08", "Session.swift:5-13 (SessionRecord has no version), Doctor.swift (no old-build check)") {
            XCTAssertEqual(version, HopperInfo.version, "record.version")
            XCTAssertTrue(doctor.contains("started by an older build"), "doctor: \(doctor)")
        }
        _ = terminate(run)
    }

    /// C-09 GUARD: a normal exit removes every session file (exit 0, exit 3, park).
    func test_C09_aNormalExitRemovesEverySessionFile() throws {
        for (name, body, want) in [("exit 0", "boot startup; mark started; exit 0", Int32(0)),
                                   ("exit 3", "boot startup; mark started; exit 3", Int32(3))] {
            let h2 = try Harness(); defer { h2.cleanup() }
            try h2.scenario(body)
            let r = try h2.run([])
            XCTAssertEqual(r.code, want, "\(name): \(r.stderr)")
            XCTAssertEqual(h2.sessionFiles(h2.sid), [], "\(name): session files left")
        }
        let h3 = try Harness(); defer { h3.cleanup() }
        try h3.config { $0.moveNowAtHard = true; $0.waitForReset = false }
        try h3.scenario("boot startup; emit UserPromptSubmit; usage 98; nap 5; exit 0")
        let r = try h3.run(["--only", "default"])
        XCTAssertEqual(r.code, 2, "park: \(r.stderr)")
        XCTAssertEqual(h3.sessionFiles(h3.sid), [], "park: session files left")
    }

    /// S-01 GUARD: SIGHUP is forwarded, the supervisor exits with the stub's code, files are cleaned.
    func test_S01_sighupIsForwardedAndTheSupervisorExits() throws {
        try h.scenario("""
            case "$SN" in
            1) trap 'exit 5' HUP; boot startup; mark started; nap 20; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 started") { h.read("started") != nil }, "launch 1 never started") else { return }
        let sid = h.sid
        kill(run.process.processIdentifier, SIGHUP)
        let r = h.wait(run)
        XCTAssertEqual(r.code, 5, "the stub's exit code: \(r.stderr)")
        stubPids().forEach { XCTAssertNotEqual(kill($0, 0), 0, "the stub \($0) is still alive") }
        XCTAssertEqual(h.sessionFiles(sid), [], "session files left")
    }

    /// S-02 XFAIL-S: SIGTERM during a move ends the supervisor and starts no new child.
    func test_S02_sigtermDuringAMoveEndsTheSupervisor() throws {
        try h.scenario("""
            case "$SN" in
            1) \(idle); nap 20; exit 0;;
            *) boot resume; mark l2; nap 6; exit 0;;
            esac
            """)
        let run = try h.start([])
        defer { if run.process.isRunning { kill(run.process.processIdentifier, SIGKILL); run.process.waitUntilExit() } }
        guard h.must(h.waitFor("launch 1 idle") { h.read("idle") != nil }, "launch 1 never went idle") else { return }
        let sid = h.sid
        try h.write("2", "auth-delay")
        let before = (h.read("auths") ?? "").split(separator: "\n").count
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        guard h.must(h.waitFor("the pre-check") { (h.read("auths") ?? "").split(separator: "\n").count > before + 1 }, "no auth pre-check") else { return }  // +1: the CLI's own probe comes first
        kill(run.process.processIdentifier, SIGTERM)
        #if os(macOS)
        let exitBudget: TimeInterval = 4
        #else
        let exitBudget: TimeInterval = 20   // amd64 emulation: the 2 s pre-check plus process starts take longer; the bug never exits at all
        #endif
        h.waitFor("the supervisor to exit", timeout: exitBudget) { !run.process.isRunning }
        stubPids().forEach { XCTAssertNotEqual(kill($0, 0), 0, "stub \($0) still alive") }
    }

    /// S-03 GUARD: SIGINT and SIGQUIT to the supervisor are ignored while Claude Code runs.
    func test_S03_sigintAndSigquitAreIgnoredWhileClaudeRuns() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; tx tool_use; mark busy; wait_file "$T/finish"
               turn_ok; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 busy") { h.read("busy") != nil }, "launch 1 never got busy") else { return }
        kill(run.process.processIdentifier, SIGINT)
        kill(run.process.processIdentifier, SIGQUIT)
        h.quiet()
        XCTAssertTrue(run.process.isRunning, "the supervisor died")
        stubPids().forEach { XCTAssertEqual(kill($0, 0), 0, "the stub \($0) died") }
        try h.write("", "finish")
        let r = h.wait(run)
        XCTAssertEqual(r.code, 0, r.stderr)
    }

    /// S-04 GUARD: SIGTERM while parked and waiting: exit 143, `waiting` removed, no stub started.
    func test_S04_sigtermWhileWaitingForAResetExits143() throws {
        try h.limits("default", five: 99)
        try h.scenario("exit 0")
        let run = try h.start(["--only", "default"])
        var sid = ""
        guard h.must(h.waitFor("the session waiting") {
            let s = ((try? h.status())?["sessions"] as? [[String: Any]])?.first { $0["waitingUntil"] != nil }
            sid = ((s?["record"] as? [String: Any])?["session"] as? String) ?? ""
            return !sid.isEmpty
        }, "the session never parked and waited") else { return }
        h.must(h.sessionFiles(sid).contains("waiting"), "no waiting file")
        kill(run.process.processIdentifier, SIGTERM)
        h.waitFor("the supervisor to exit", timeout: 2) { !run.process.isRunning }
        let r = h.wait(run)
        XCTAssertEqual(r.code, 143, r.stderr)
        XCTAssertEqual(h.sessionFiles(sid), [], "files left")
        XCTAssertTrue(h.launches.isEmpty, "a stub was started")
    }

    /// S-05 GUARD: SIGTERM while the child is being ended: no relaunch.
    func test_S05_sigtermWhileTheChildIsBeingEndedStartsNoRelaunch() throws {
        try h.scenario("""
            case "$SN" in
            1) \(idle); slow_exit; nap 20; exit 0;;
            *) boot resume; mark l2; nap 2; exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("launch 1 idle") { h.read("idle") != nil }, "launch 1 never went idle") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        guard h.must(h.waitFor("the child's TERM") { h.read("term-seen-\(sid.prefix(8))-1") != nil }, "the child never saw TERM") else { return }
        kill(run.process.processIdentifier, SIGTERM)
        let r = h.wait(run)
        XCTAssertEqual(r.code, 143, r.stderr)
        XCTAssertEqual(h.launchCount(session: sid), 1, "a relaunch started")
        XCTAssertNil(h.read("l2"))
    }

    /// K-03 GUARD: the kill grace is honoured from below: a child that needs 0.5 s to wind down is not killed early.
    func test_K03_theKillGraceIsHonouredFromBelow() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; tx user go; tx reply; emit Stop ',"background_tasks":[]'
               trap 'sleep 0.5; mark term-done; exit 0' TERM
               mark stopped; nap 8; exit 0;;
            2) boot resume; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([], extraEnv: [QA.killGrace: "3"])
        guard h.must(h.waitFor("launch 1 stopped") { h.read("stopped") != nil }, "launch 1 never ended its turn") else { return }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        guard h.must(h.waitFor("launch 2 up") { h.read("l2") != nil }, "launch 2 never started") else { return }
        XCTAssertNotNil(h.read("term-done"), "launch 1 was killed before it finished winding down")
        XCTAssertEqual(h.profileDir(2), h.workDir.path)
        _ = h.wait(run)
    }
}
