import XCTest
@testable import SessionHopperCore

/// Idle guard, integration tier (docs/qa §2.20 IG).
final class GuardIntegrationTests: QACase {
    /// IG-02 (CLI part): the agent's `guard done|wait` set the state and write one event; `guard off|on` keep it.
    func test_IG02_guardDoneAndWaitSetStateNoteAndEvent() throws {
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; turn_ok
               "$SESSIONHOPPER_BIN" guard done "tests fixed" > "$T/out-done"
               mark done; wait_file "$T/next"
               "$SESSIONHOPPER_BIN" guard wait "need the key" > "$T/out-wait"; mark waited; nap 3; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("guard done") { h.read("done") != nil }, "the stub never ran guard done") else { return }
        let sid = h.sid
        XCTAssertEqual(h.read("out-done"), "guard: done (tests fixed), checks sent: 0\n")
        XCTAssertEqual(h.events("guard_done", session: sid).first?.detail, "tests fixed")
        let j = try JSONSerialization.jsonObject(with: Data(try h.run(["guard", "status", "--json", "--session", sid]).stdout.utf8)) as? [String: Any]
        XCTAssertEqual(j?["state"] as? String, "done")
        XCTAssertEqual(j?["note"] as? String, "tests fixed")
        XCTAssertTrue(h.sessionFiles(sid).contains("guard"), "the guard file survives for the supervisor")
        let gs = try h.sessionStatus(sid)?["guardState"] as? [String: Any]
        XCTAssertEqual(gs?["state"] as? String, "done", "status --json has the guard state")
        XCTAssertEqual(gs?["note"] as? String, "tests fixed")
        XCTAssertTrue(try h.run(["status"]).stdout.contains(", guard: done (tests fixed)"), "the status line shows the guard")

        XCTAssertTrue(try h.run(["guard", "off", "--session", sid]).stdout.hasPrefix("guard: off (tests fixed)"))
        XCTAssertTrue(try h.run(["guard", "on", "--session", sid]).stdout.hasPrefix("guard: done (tests fixed)"), "on returns to the earlier state")
        try h.write("", "next")
        guard h.must(h.waitFor("guard wait") { h.read("waited") != nil }, "the stub never ran guard wait") else { return }
        XCTAssertEqual(h.events("guard_wait", session: sid).first?.detail, "need the key")
        XCTAssertTrue(try h.run(["guard", "status", "--session", sid]).stdout.hasPrefix("guard: wait (need the key)"))
        let bad = try h.run(["guard", "frobnicate", "--session", sid])
        XCTAssertEqual(bad.code, 1)
        XCTAssertEqual(try h.run(["guard", "status"]).code, 1, "outside a session")
        _ = h.wait(run)
    }

    /// IG-32: `config guard-idle` has a floor of 2, defaults to 20 and round-trips through the `config` output.
    func test_IG32_configGuardIdleFloorDefaultAndRoundTrip() throws {
        XCTAssertTrue(try h.run(["config"]).stdout.contains("idle guard:          on, checks an unfinished session idle for 20 min"))
        let low = try h.run(["config", "guard-idle", "1.5"])
        XCTAssertEqual(low.code, 1)
        XCTAssertTrue(low.stderr.contains("at least 2"), low.stderr)
        XCTAssertEqual(try h.run(["config", "guard-idle", "abc"]).code, 1)
        XCTAssertEqual(try h.run(["config", "guard-idle", "300"]).code, 1, "Settings offers 2 to 240")
        XCTAssertEqual(try h.run(["config", "guard", "yes"]).code, 1, "a typo must not switch the guard off")
        XCTAssertTrue(try h.run(["config", "guard-idle", "45"]).stdout.contains("idle for 45 min"))
        XCTAssertTrue(try h.run(["config", "guard", "off"]).stdout.contains("idle guard:          off, checks an unfinished session idle for 45 min"))
        XCTAssertTrue(try h.run(["config", "guard", "on"]).stdout.contains("idle guard:          on"))
    }

    // MARK: - supervisor (stub tier: seconds, not minutes; "must not nudge" waits 10 s = 5 idle periods)

    var extras: [Harness] = []
    override func tearDown() {
        extras.forEach { $0.cleanup() }
        super.tearDown()
    }

    static let knobs = ["SESSIONHOPPER_GUARD_IDLE": "2", "SESSIONHOPPER_GUARD_JITTER": "0", "SESSIONHOPPER_GUARD_SPACING": "0",
                        "SESSIONHOPPER_GUARD_POLL": "0.1"]
    static let quietFor: TimeInterval = 10

    /// Launch 1: `first` (default: a typed prompt and a finished turn), then wait for `finish`. Later launches: `later`.
    /// The test drives the stub by writing shell lines to `do` (`play`).
    func script(first: String = #"prompt_as human "fix the tests"; turn_ok"#,
                later: String = #"boot resume; prompt_as human "[sessionhopper] answered"; turn_ok; mark l$SN; drive; exit 0"#) -> String {
        """
        drive() { while [ ! -e "$T/finish" ]; do
          if [ -e "$T/do" ]; then mv "$T/do" "$T/do.run"; . "$T/do.run"; rm -f "$T/do.run"; touch "$T/did"; fi
          idle 1; done; }
        case "$SN" in
        1) boot startup; \(first); mark ready; drive; exit 0;;
        *) \(later);;
        esac
        """
    }

    @discardableResult
    func launch(_ hh: Harness? = nil, first: String? = nil, later: String? = nil, args: [String] = [], env: [String: String] = [:]) throws -> Harness.Running {
        let x = hh ?? h!
        try x.scenario(script(first: first ?? #"prompt_as human "fix the tests"; turn_ok"#,
                              later: later ?? #"boot resume; prompt_as human "[sessionhopper] answered"; turn_ok; mark l$SN; drive; exit 0"#))
        return try x.start(args, extraEnv: Self.knobs.merging(env) { $1 })
    }

    func another() throws -> Harness {
        let x = try Harness()
        extras.append(x)
        return x
    }

    func ready(_ x: Harness) -> Bool { x.must(x.waitFor("the stub's first turn") { x.read("ready") != nil }, "the stub never got ready (launches: \(x.launches))") }

    func play(_ cmds: String) throws { try play(h, cmds) }
    func play(_ y: Harness, _ cmds: String) throws {
        try y.write(cmds, "do")
        y.waitFor("the stub to run \(cmds.prefix(40))") { y.read("did") != nil }
        try? FileManager.default.removeItem(at: y.t.appendingPathComponent("did"))
    }

    func finish(_ x: Harness, _ run: Harness.Running) { try? x.write("", "finish"); _ = x.wait(run) }
    func gstate(_ x: Harness? = nil) -> GuardState { let y = x ?? h!; return GuardStore.read(y.env.paths.session(y.sid)) }
    func nudges(_ x: Harness? = nil) -> [HopperEvent] { (x ?? h!).events("guard_nudge") }
    func date(_ e: HopperEvent) -> Date { ISO8601DateFormatter().date(from: e.ts) ?? .distantPast }

    /// IG-01: an armed idle session is woken in place: both commands in the wake text, no relaunch.
    func test_IG01_anArmedIdleSessionIsWokenInPlace() throws {
        let run = try launch()
        guard ready(h) else { return }
        guard h.must(h.waitFor("a guard_nudge") { !nudges().isEmpty }, "no nudge") else { return }
        XCTAssertEqual(nudges().first?.detail, "wake")
        XCTAssertTrue(h.waitFor("the wake turn") { h.read("wake-turn-1") != nil })
        let text = h.read("wake-1.txt") ?? ""
        XCTAssertTrue(text.hasPrefix("[sessionhopper] guard"), text)
        XCTAssertTrue(text.contains("guard done") && text.contains("guard wait"), text)
        XCTAssertEqual(h.launchCount(), 1, "woken in place, not relaunched")
        finish(h, run)
    }

    /// IG-03: a done session stays quiet; a new typed prompt re-arms it and starts the counter over.
    func test_IG03_aNewTypedPromptReArmsADoneSession() throws {
        let run = try launch(first: #"prompt_as human "fix the tests"; turn_ok; "$SESSIONHOPPER_BIN" guard done "all fixed" > /dev/null"#)
        guard ready(h) else { return }
        h.quiet(Self.quietFor)
        XCTAssertTrue(nudges().isEmpty, "a done session was nudged")
        XCTAssertEqual(gstate().state, .done, "the prompt before `guard done` must not have re-armed it")
        try play(#"prompt_as human "now the docs"; turn_ok"#)
        guard h.must(h.waitFor("a nudge after the new prompt") { !nudges().isEmpty }, "no nudge") else { return }
        XCTAssertEqual(gstate().state, .armed)
        XCTAssertNil(gstate().note, "arming clears the note")
        finish(h, run)
    }

    /// IG-05: no prompt yet (a fresh launch, and a `--resume`): unarmed, never nudged.
    func test_IG05_noPromptYetMeansUnarmedAndNeverNudged() throws {
        let other = try another()
        // a dead supervisor's armed state must not arm a session that is only being reopened
        try other.write(#"{"state":"armed","off":false,"nudges":0,"relaunched":false,"since":0}"#, "state/sessions/33333333-3333-3333-3333-333333333333.guard")
        let a = try launch(first: "true")
        let b = try launch(other, first: "true", args: ["--resume", "33333333-3333-3333-3333-333333333333"])
        guard ready(h), ready(other) else { return }
        h.quiet(Self.quietFor)
        for x in [h!, other] {
            XCTAssertEqual(gstate(x).state, .unarmed)
            XCTAssertTrue(nudges(x).isEmpty)
        }
        finish(h, a); finish(other, b)
    }

    /// IG-06: what arms a done session. Task reports, cron and /loop fires and `[sessionhopper]` text do not; a peer and a typed prompt do.
    func test_IG06_armingByPromptSource() throws {
        let run = try launch(first: #"prompt_as human "fix the tests"; turn_ok; "$SESSIONHOPPER_BIN" guard done "d" > /dev/null"#)
        guard ready(h) else { return }
        for (who, text) in [("human", "[sessionhopper] continue"), ("task", "<task-notification> report"),
                            ("cron", "reply with just CRONPING"), ("cron", "reply with just LOOPPING")] {
            try play(#"prompt_as \#(who) "\#(text)"; turn_ok"#)
            h.waitFor("the \(who) prompt to be classified") { gstate().candidate == nil }
            XCTAssertEqual(gstate().state, .done, "\(who) \"\(text)\" armed the session")
        }
        XCTAssertTrue(nudges().isEmpty)
        try play(#"prompt_as peer "Another Claude session sent a message"; turn_ok"#)
        XCTAssertTrue(h.waitFor("the peer message to arm") { self.gstate().state == .armed || !self.nudges().isEmpty }, "a peer message did not arm")
        try play(#""$SESSIONHOPPER_BIN" guard done "again" > /dev/null"#)
        XCTAssertEqual(gstate().state, .done)
        try play(#"prompt_as human "next task"; turn_ok"#)
        XCTAssertTrue(h.waitFor("the typed prompt to arm") { self.gstate().state == .armed || self.gstate().nudges > 0 }, "a typed prompt did not arm")
        finish(h, run)
    }

    /// IG-07: three checks with distinct texts, then one give-up and silence; a typed prompt starts over.
    func test_IG07_threeChecksThenGiveUpThenSilence() throws {
        let run = try launch()
        guard ready(h) else { return }
        guard h.must(h.waitFor("the give-up") { !h.events("guard_giveup").isEmpty }, "no give-up") else { return }
        h.quiet(Self.quietFor)
        XCTAssertEqual(nudges().count, 3)
        XCTAssertEqual(h.events("guard_giveup").count, 1)
        let alerts = Alerts.read(h.env.paths).filter { $0.kind == "guard" }
        XCTAssertEqual(alerts.count, 1, "one alert for the give-up")
        XCTAssertTrue(alerts.first?.mac ?? false, "the Mac alert is on by default")
        XCTAssertEqual(gstate().state, .gaveup)
        XCTAssertEqual(Set((1...3).map { h.read("wake-\($0).txt") ?? "" }).count, 3, "the three checks must differ")
        try play(#"prompt_as human "still there?"; turn_ok"#)
        guard h.must(h.waitFor("a fresh check after a typed prompt") { self.nudges().count == 4 }, "the guard did not start over") else { return }
        finish(h, run)
    }

    /// IG-08: never during a turn.
    func test_IG08_neverDuringATurn() throws {
        let run = try launch(first: #"prompt_as human "a long task""#)
        guard ready(h) else { return }
        h.quiet(Self.quietFor)
        XCTAssertTrue(nudges().isEmpty, "nudged mid-turn")
        finish(h, run)
    }

    /// IG-09: background jobs, or session crons, at the last Stop: no nudge.
    func test_IG09_backgroundJobsOrCronsMeanNoNudge() throws {
        let other = try another()
        let job = #"{"id":"b1","type":"shell","status":"running","command":"npm test"}"#
        let cron = #"{"id":"c1","schedule":"*/10 * * * *","recurring":true,"prompt":"check the build"}"#
        let a = try launch(first: #"prompt_as human "x"; tx reply; emit Stop ',"background_tasks":[\#(job)]'"#)
        let b = try launch(other, first: #"prompt_as human "x"; tx reply; emit Stop ',"background_tasks":[],"session_crons":[\#(cron)]'"#)
        guard ready(h), ready(other) else { return }
        h.quiet(Self.quietFor)
        XCTAssertTrue(nudges().isEmpty && nudges(other).isEmpty, "nudged with background work or a schedule")
        finish(h, a); finish(other, b)
    }

    /// IG-10: the move machinery wins. Each sub-case trips only its own rule (checked by what is on disk).
    func test_IG10_moveMachineryWinsOverTheGuard() throws {
        let hold = try another(), queued = try another()
        // hold: no usage sample, nothing queued, so only `held` applies
        let a = try launch(hold, first: "true")
        // a queued move that waits for the settle time after an empty job list: idle, not busy, no jobs, only `pending` applies
        let b = try launch(queued, first: #"prompt_as human "x"; turn_ok; emit_sub SubagentStop ',"background_tasks":[]'"#,
                           env: ["SESSIONHOPPER_STOP_SETTLE": "20"])
        guard ready(hold), ready(queued) else { return }
        hold.must(try hold.run(["hold", "on", "--session", hold.sid]).code == 0, "hold failed")
        queued.must(try queued.run(["switch", "work", "--session", queued.sid]).code == 0, "switch failed")
        try play(hold, #"prompt_as human "x"; turn_ok"#)
        let qs = queued.sessionFiles(queued.sid), hs = hold.sessionFiles(hold.sid)
        hold.must(!hs.contains("suggest") && !hs.contains("pending") && hs.contains("hold"), "only the hold rule should apply: \(hs)")
        queued.must(qs.contains("pending") && !qs.contains("suggest") && !qs.contains("busy"), "only the pending move should apply: \(qs)")
        hold.quiet(Self.quietFor)
        XCTAssertEqual(queued.launchCount(), 1, "the move fired before the check could be tested")
        XCTAssertTrue(nudges(hold).isEmpty, "nudged a held session")
        XCTAssertTrue(nudges(queued).isEmpty, "nudged next to a queued move")
        XCTAssertTrue(queued.waitFor("the queued move to fire") { queued.launchCount() >= 2 }, "the move did not fire as it does today")
        finish(hold, a); finish(queued, b)
    }

    /// IG-11: cost rules. Extra usage and an API-key profile each trip only their own rule (the engine queues and suggests nothing there).
    func test_IG11_costRulesMeanNoNudge() throws {
        let api = try another()
        try h.config { $0.waitForReset = false; if let i = $0.profiles.firstIndex(where: { $0.name == "default" }) { $0.profiles[i].extraUsage = true } }
        try api.addGateway("api")
        let b = try launch(first: #"prompt_as human "x"; usage 100; turn_ok"#, args: ["--only", "default"])
        let c = try launch(api, args: ["--only", "api"])
        guard ready(h), ready(api) else { return }
        h.waitFor("the extra-usage event") { !h.events("extra").isEmpty }
        for x in [h!, api] {
            let files = x.sessionFiles(x.sid)
            x.must(!files.contains("suggest") && !files.contains("pending") && !files.contains("hold"), "only the cost rule should apply: \(files)")
        }
        h.quiet(Self.quietFor)
        XCTAssertTrue(nudges().isEmpty, "nudged on extra usage")
        XCTAssertTrue(nudges(api).isEmpty, "nudged an API-key profile")
        finish(h, b); finish(api, c)
    }

    /// IG-12: a limit stop is the limit path's, a plain API-error stop is stuck work.
    func test_IG12_limitStopNoNudgeButAnApiErrorStopGetsOne() throws {
        let err = try another()
        let a = try launch(first: #"prompt_as human "x"; turn_fail rate_limit"#)
        let b = try launch(err, first: #"prompt_as human "x"; turn_fail server_error"#)
        guard ready(h), ready(err) else { return }
        guard err.must(err.waitFor("a nudge after the API error") { !self.nudges(err).isEmpty }, "no nudge after a plain API error") else { return }
        h.quiet(Self.quietFor)
        XCTAssertTrue(nudges().isEmpty, "nudged after a limit stop")
        finish(h, a); finish(err, b)
    }

    /// IG-14: no live waiter (a Claude Code too old for `asyncRewake`): one same-profile relaunch with the guard prompt, once.
    func test_IG14_noWaiterMeansOneSameProfileRelaunch() throws {
        try h.write("2.1.0 (Claude Code)", "claude-version")
        let run = try launch()
        guard ready(h) else { return }
        guard h.must(h.waitFor("the guard relaunch") { self.h.launchCount() >= 2 }, "no relaunch") else { return }
        XCTAssertEqual(nudges().first?.detail, "relaunch")
        XCTAssertEqual(h.profileDir(2), h.profileDir(1), "the guard must not change account")
        XCTAssertTrue(h.prompt(2)?.hasPrefix("[sessionhopper] guard") ?? false, h.prompt(2) ?? "nil")
        XCTAssertTrue(h.events("switch").isEmpty)
        h.quiet(Self.quietFor)
        XCTAssertEqual(h.launchCount(), 2, "at most one guard relaunch per request")
        XCTAssertEqual(nudges().count, 1)
        XCTAssertTrue(gstate().relaunched)
        finish(h, run)
    }

    /// IG-16: the last launch never reported SessionStart: the guard does not relaunch (a dialog would only show again).
    func test_IG16_noSessionStartMeansNoGuardRelaunch() throws {
        try h.write("2.1.0 (Claude Code)", "claude-version")
        let run = try launch(later: "mark l$SN; drive; exit 0", env: ["SESSIONHOPPER_GUARD_IDLE": "3"])
        guard ready(h) else { return }
        h.must(try h.run(["switch", "work", "--session", h.sid]).code == 0, "switch failed")
        guard h.must(h.waitFor("launch 2") { self.h.launchCount() >= 2 }, "launch 2 never started") else { return }
        h.quiet(Self.quietFor)
        XCTAssertEqual(h.launchCount(), 2)
        XCTAssertTrue(nudges().isEmpty)
        finish(h, run)
    }

    /// IG-17: transcript activity resets the idle clock: the first check comes a full idle period after the last record.
    func test_IG17_transcriptActivityResetsTheIdleClock() throws {
        let run = try launch(first: #"prompt_as human "x"; for i in 1 2 3 4 5 6; do tx reply; sleep 1; done; turn_ok; mark lastappend"#,
                             env: ["SESSIONHOPPER_GUARD_IDLE": "4"])
        guard ready(h) else { return }
        guard h.must(h.waitFor("a nudge") { !self.nudges().isEmpty }, "no nudge") else { return }
        let last = try XCTUnwrap(h.markTime("ready"))
        XCTAssertGreaterThanOrEqual(date(nudges()[0]).timeIntervalSince(last), 2, "the first check came before the idle period after the last record")
        finish(h, run)
    }

    /// IG-19: three idle sessions: nudges at least GUARD_SPACING apart.
    func test_IG19_nudgesAreSpacedAcrossSessions() throws {
        try h.scenario(script(first: #"prompt_as human "fix the tests"; turn_ok"#))
        var runs: [Harness.Running] = []
        for role in ["A", "B", "C"] {
            runs.append(try h.start([], extraEnv: Self.knobs.merging(["SESSIONHOPPER_GUARD_SPACING": "6", "ROLE": role]) { $1 }))
        }
        guard h.must(h.waitFor("three nudges") { self.nudges().count >= 3 }, "fewer than three nudges") else { return }
        let ts = nudges().map(date).sorted()
        for (x, y) in zip(ts, ts.dropFirst()) { XCTAssertGreaterThanOrEqual(y.timeIntervalSince(x), 5, "nudges closer than GUARD_SPACING") }
        try h.write("", "finish")
        runs.forEach { _ = h.wait($0) }
    }

    /// IG-20: guard off in the config (nothing injected), and `guard off|on` in the session.
    func test_IG20_guardOffInTheConfigAndInTheSession() throws {
        let off = try another()
        try off.config { $0.idleGuard = false }
        let a = try launch(first: #"prompt_as human "x"; turn_ok; "$SESSIONHOPPER_BIN" guard off > /dev/null"#)
        let b = try launch(off)
        guard ready(h), ready(off) else { return }
        XCTAssertFalse((off.argv(1) ?? []).joined(separator: " ").contains("asyncRewake"), "guard off in the config still injected the waiter")
        XCTAssertNil(off.childEnv(1)["SESSIONHOPPER_GUARD"])
        XCTAssertTrue((h.argv(1) ?? []).joined(separator: " ").contains("asyncRewake"), "the waiter entry is missing with the guard on")
        XCTAssertEqual(h.childEnv(1)["SESSIONHOPPER_GUARD"], "1")
        h.quiet(Self.quietFor)
        XCTAssertTrue(nudges().isEmpty && nudges(off).isEmpty, "nudged while off")
        h.must(try h.run(["guard", "on", "--session", h.sid]).code == 0, "guard on failed")
        XCTAssertTrue(h.waitFor("a nudge after guard on") { !self.nudges().isEmpty }, "guard on did not restore the guard")
        finish(h, a); finish(off, b)
    }

    /// IG-21: out of scope: `-p`, stream input and a session with no terminal get no waiter, no scope flag and no guard file.
    func test_IG21_printModeAndScriptsAreOutOfScope() throws {
        let cases: [([String], [String: String])] = [(["-p", "hello"], [:]), (["--input-format", "stream-json"], [:]),
                                                     (["--input-format=stream-json"], [:]), ([], ["SESSIONHOPPER_ASSUME_TTY": "0"])]
        for (i, (args, extra)) in cases.enumerated() {
            let x = i == 0 ? h! : try another()
            try x.scenario(#"boot startup; mark up; nap 1; exit 0"#)
            let r = try x.run(args, extraEnv: Self.knobs.merging(extra) { $1 })
            XCTAssertEqual(r.code, 0, r.stderr)
            XCTAssertFalse((x.argv(1) ?? []).joined(separator: " ").contains("asyncRewake"), "\(args) \(extra)")
            XCTAssertNil(x.childEnv(1)["SESSIONHOPPER_GUARD"], "\(args) \(extra)")
            XCTAssertFalse(x.sessionFiles(x.sid).contains("guard"))
        }
    }

    /// IG-22: waiter hygiene: a newer waiter replaces the older (exit 0), a wake is claimed by exactly one waiter, nothing is left after exit.
    func test_IG22_waiterHygiene() throws {
        let run = try launch()
        guard ready(h) else { return }
        let sid = h.sid
        guard h.must(h.waitFor("a nudge") { !self.nudges().isEmpty }, "no nudge") else { return }
        h.waitFor("the wake turn") { h.read("wake-turn-1") != nil }
        let files = ((try? FileManager.default.contentsOfDirectory(atPath: h.t.path)) ?? [])
        let exits = files.filter { $0.hasPrefix("wkexit-") && !$0.hasSuffix(".played") }.map { h.read($0)?.trimmingCharacters(in: .whitespacesAndNewlines) ?? "" }
        XCTAssertEqual(exits.filter { $0 == "2" }.count + files.filter { $0.hasSuffix(".played") }.count, Int((h.read("wake-count") ?? "0").trimmingCharacters(in: .whitespacesAndNewlines)) ?? -1,
                       "every wake was taken by exactly one waiter")
        XCTAssertTrue(exits.contains("0"), "the older waiter was not replaced: \(exits)")
        finish(h, run)
        XCTAssertTrue(h.sessionFiles(sid).isEmpty, "files left after exit: \(h.sessionFiles(sid))")
    }

    /// IG-23: a move queued between the claim and the wake's UserPromptSubmit waits for the wake turn's Stop.
    func test_IG23_aMoveQueuedBetweenClaimAndWakeTurnWaits() throws {
        try h.write("5", "wake-ups-delay")
        let run = try launch()
        guard ready(h) else { return }
        let sid = h.sid
        guard h.must(h.waitFor("the wake to be claimed") { h.sessionFiles(sid).contains("woke") }, "no claim") else { return }
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        h.quiet(3)
        XCTAssertEqual(h.launchCount(), 1, "the move cut into the wake")
        guard h.must(h.waitFor("launch 2") { self.h.launchCount() >= 2 }, "the move never fired") else { return }
        XCTAssertNotNil(h.read("wake-turn-1"))
        XCTAssertEqual(h.hooks(1).filter { $0 == "Stop" }.count, 2, "the move came before the wake turn's Stop")
        XCTAssertFalse(h.prompt(2)?.contains(QA.cutMarker) ?? false, "a cut prompt after a wake that finished")
        finish(h, run)
    }

    /// IG-24: `/clear` starts a new conversation with no request.
    func test_IG24_clearStartsUnarmed() throws {
        let run = try launch(first: "true")
        guard ready(h) else { return }
        try play(#"prompt_as human "x"; turn_ok; SID=22222222-2222-2222-2222-222222222222; boot clear"#)
        h.quiet(Self.quietFor)
        XCTAssertEqual(gstate().state, .unarmed)
        XCTAssertTrue(nudges().isEmpty)
        // and the new conversation is guarded: the next request arms it from its own transcript
        try play(#"prompt_as human "work in the new conversation"; turn_ok"#)
        XCTAssertTrue(h.waitFor("a nudge in the new conversation") { !self.nudges().isEmpty }, "no nudge after /clear and a new request")
        XCTAssertTrue(h.waitFor("the wake turn") { h.read("wake-turn-1") != nil })
        XCTAssertEqual(h.read("wake-1.txt")?.hasPrefix("[sessionhopper] guard"), true)
        finish(h, run)
    }

    /// IG-25: Esc ended the turn: no nudge until the next prompt.
    func test_IG25_escMeansNoNudge() throws {
        let run = try launch(first: #"prompt_as human "x"; tx interrupt"#, env: ["SESSIONHOPPER_BUSY_STALE": "2"])
        guard ready(h) else { return }
        let sid = h.sid
        h.waitFor("the stale busy flag to clear") { !h.sessionFiles(sid).contains("busy") }
        h.quiet(Self.quietFor)
        XCTAssertTrue(nudges().isEmpty, "nudged after Esc")
        finish(h, run)
    }

    /// IG-28: a guard relaunch that exits at once: one same-profile retry, no profile block, the session lives.
    func test_IG28_aFailedGuardRelaunchRetriesOnTheSameProfile() throws {
        try h.write("2.1.0 (Claude Code)", "claude-version")
        let run = try launch(later: #"case "$SN" in 2) exit 1;; *) boot resume; prompt_as human "[sessionhopper] ok"; turn_ok; mark l$SN; drive; exit 0;; esac"#)
        guard ready(h) else { return }
        guard h.must(h.waitFor("the retry (launch 3)") { h.read("l3") != nil }, "the session did not come back") else { return }
        XCTAssertEqual(h.events("relaunch_failed").count, 1)
        XCTAssertEqual(h.profileDir(3), h.profileDir(1), "the retry changed account")
        XCTAssertTrue(h.events("switch").isEmpty)
        finish(h, run)
    }

    /// IG-29: a Claude Code older than 2.1.345, or one whose version is unknown: no waiter in argv, the nudge is a relaunch.
    func test_IG29_oldOrUnknownVersionGetsNoWaiter() throws {
        let unknown = try another()
        try h.write("2.1.344 (Claude Code)", "claude-version")
        try unknown.write("who knows", "claude-version")
        let a = try launch(), b = try launch(unknown)
        guard ready(h), ready(unknown) else { return }
        for x in [h!, unknown] {
            XCTAssertFalse((x.argv(1) ?? []).joined(separator: " ").contains("asyncRewake"))
            XCTAssertEqual(x.childEnv(1)["SESSIONHOPPER_GUARD"], "1", "the guard itself stays on")
            XCTAssertTrue(x.waitFor("a relaunch nudge") { x.launchCount() >= 2 })
            XCTAssertEqual(nudges(x).first?.detail, "relaunch")
        }
        finish(h, a); finish(unknown, b)
    }

    /// IG-30: a wake claimed but never delivered: counted, no relaunch, no second wake; a queued move still fires after TAKE_WAIT.
    func test_IG30_aClaimedButUndeliveredWakeIsHeldNotRelaunched() throws {
        try h.write("", "wake-hold")
        let run = try launch(env: ["SESSIONHOPPER_GUARD_TAKE_WAIT": "20"])
        guard ready(h) else { return }
        let sid = h.sid
        guard h.must(h.waitFor("the wake to be claimed and held") { h.read("wake-held-1") != nil }, "no claim") else { return }
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        h.quiet(Self.quietFor)
        XCTAssertEqual(h.launchCount(), 1, "relaunched, or the move fired inside TAKE_WAIT")
        XCTAssertEqual(nudges().map(\.detail), ["wake"], "one counted wake, no second one, no relaunch")
        XCTAssertTrue(h.waitFor("the queued move after TAKE_WAIT") { self.h.launchCount() >= 2 }, "the move never fired")
        finish(h, run)
    }

    /// IG-31: a wake written while a turn runs is dropped, never claimed.
    func test_IG31_aWakeIsNotClaimedWhileATurnRuns() throws {
        let run = try launch(first: #"prompt_as human "x"; turn_ok"#, env: ["SESSIONHOPPER_GUARD_IDLE": "600"])
        guard ready(h) else { return }
        let sid = h.sid
        try play(#"prompt_as human "typing now""#)
        try h.write("[sessionhopper] guard late", "state/sessions/\(sid).wake")
        XCTAssertTrue(h.waitFor("the untaken wake to be dropped") { !h.sessionFiles(sid).contains("wake") })
        h.quiet(2)
        XCTAssertFalse(h.sessionFiles(sid).contains("woke"), "a waiter claimed it mid-turn")
        XCTAssertNil(h.read("wake-turn-1"))
        finish(h, run)
    }

    /// IG-35: the headline case end to end: an armed session is moved, the new launch goes idle, and its own waiter wakes it.
    func test_IG35_aMovedSessionIsStillGuardedOnTheNewLaunch() throws {
        let run = try launch(later: "boot resume; mark l$SN; drive; exit 0", env: ["SESSIONHOPPER_GUARD_IDLE": "4"])
        guard ready(h) else { return }
        h.must(try h.run(["switch", "work", "--session", h.sid]).code == 0, "switch failed")
        guard h.must(h.waitFor("launch 2") { self.h.launchCount() >= 2 }, "launch 2 never started") else { return }
        XCTAssertTrue(nudges().isEmpty, "nudged before the move")
        guard h.must(h.waitFor("a wake on launch 2") { h.read("wake-turn-1") != nil }, "the moved session was never woken") else { return }
        // The engine writes the wake first and the event after it, so the turn can start before the event is there.
        h.waitFor("the guard_nudge") { !self.nudges().isEmpty }
        XCTAssertEqual(nudges().first?.detail, "wake")
        XCTAssertEqual(h.launchCount(), 2, "woken in place on launch 2")
        XCTAssertTrue(h.hooks(2).contains("UserPromptSubmit"), "the wake turn ran on launch 2")
        XCTAssertEqual(gstate().state, .armed, "the armed state survived the move")
        finish(h, run)
    }

    /// IG-36: a wake Claude Code holds and never delivers: no relaunch, but the user is told after a full idle period.
    func test_IG36_aHeldWakeEndsInAGiveUpAndAnAlert() throws {
        try h.write("", "wake-hold")
        let run = try launch()
        guard ready(h) else { return }
        guard h.must(h.waitFor("the give-up") { !h.events("guard_giveup").isEmpty }, "a held wake never gave up") else { return }
        h.quiet(Self.quietFor)
        XCTAssertEqual(h.launchCount(), 1, "relaunched over a held wake")
        XCTAssertEqual(nudges().count, 1)
        XCTAssertEqual(h.events("guard_giveup").count, 1)
        XCTAssertEqual(Alerts.read(h.env.paths).filter { $0.kind == "guard" }.count, 1)
        finish(h, run)
    }
}
