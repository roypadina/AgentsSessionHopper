import XCTest
@testable import SessionHopperCore

final class HookTests: XCTestCase {
    let sb = Sandbox()
    let sid = "11111111-1111-1111-1111-111111111111"
    var env: HopperEnvironment { sb.env(["SESSIONHOPPER_SESSION_ID": sid, "SESSIONHOPPER_PROFILE": "work"]) }
    var f: SessionFiles { env.paths.session(sid) }

    @discardableResult
    func hook(_ body: String, installed: String? = nil, env e: HopperEnvironment? = nil) -> String? {
        HookHandler.handle(input: Data(body.utf8), env: e ?? env, installedProfile: installed)
    }

    func ev(_ name: String, _ extra: String = "") -> String {
        #"{"hook_event_name":"\#(name)","session_id":"\#(sid)"\#(extra)}"#
    }

    func testCancelDropsAPendingMoveAndCountsAsNotNow() throws {
        try FileIO.encode(SessionRecord(session: sid, resume: sid, pid: getpid(), child: getpid(), profile: "work", cwd: "/", started: "t"), to: f.record)
        XCTAssertNil(try Control.cancelMove(session: sid, env: env), "nothing pending")
        try FileIO.encode(PendingMove(to: "home", trigger: "confirm", source: "cli"), to: f.pending)
        FileIO.touch(f.warned)
        XCTAssertEqual(try Control.cancelMove(session: String(sid.prefix(8)), env: env)?.to, "home")
        XCTAssertFalse(FileIO.exists(f.pending))
        XCTAssertFalse(FileIO.exists(f.warned), "a later move is announced to the agent again")
        XCTAssertEqual(FileIO.decode(Suggestion.self, from: f.suggest)?.dismissed, true, "counts as Not now, so it isn't asked again at once")
        XCTAssertThrowsError(try Control.cancelMove(session: "nope", env: env))
    }

    func testTurnStateFollowsPromptAndStop() {
        hook(ev("UserPromptSubmit"))
        XCTAssertTrue(FileIO.exists(f.busy))
        hook(ev("Stop", #","background_tasks":[{"id":"b9","type":"shell","status":"running","command":"npm   test"},{"id":"x","status":"completed"}]"#))
        XCTAssertFalse(FileIO.exists(f.busy))
        XCTAssertEqual(FileIO.readString(f.jobs), "shell b9 - npm test\n")
        hook(ev("Stop", #","background_tasks":[]"#))
        XCTAssertFalse(FileIO.exists(f.jobs))
    }

    /// A plugin's own monitor runs as long as the session: counted as work, it would hold every move for good.
    func testAPluginsMonitorIsNoBackgroundWork() throws {
        // A plugin of a local marketplace is read where it lies, here inside an app; others from Claude Code's plugin cache.
        let base = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: base) }
        let root = base.appendingPathComponent("My App.app/Contents/Resources/claude-plugin/events")
        try FileManager.default.createDirectory(at: root.appendingPathComponent("monitors"), withIntermediateDirectories: true)
        try Data(#"[{"name":"events","command":"\"${CLAUDE_PLUGIN_ROOT}/bin/events\" listen","description":"events"}]"#.utf8)
            .write(to: root.appendingPathComponent("monitors/monitors.json"))
        func monitor(_ arguments: String) -> String {
            #"{"id":"m1","type":"monitor","status":"running","description":"events","command":"\"\#(root.path)/bin/events\" \#(arguments)"}"#
        }
        for (event, sub) in [("Stop", ""), ("SubagentStop", #","agent_id":"a1""#)] {
            hook(ev(event, #"\#(sub),"background_tasks":[\#(monitor("listen"))]"#))
            XCTAssertFalse(FileIO.hasContent(f.jobs), event)
            hook(ev(event, #"\#(sub),"background_tasks":[\#(monitor("watch-build")),\#(monitor("listen"))]"#))
            XCTAssertEqual(FileIO.readString(f.jobs), "monitor m1 - events\n", "\(event): the agent's own monitor is work")
        }
    }

    /// A path with ".." once kept the search for the plugin's folder going for ever: the hook hung until its timeout.
    func testAMonitorWithARelativePathIsWork() {
        for command in ["tail -f ../../logs/x.log", "cd /a/b/../.. && ls", "cat /tmp/x/../y", "tail -f //host/a", "tail -f /"] {
            hook(ev("Stop", #","background_tasks":[{"id":"m1","type":"monitor","status":"running","description":"log","command":"\#(command)"}]"#))
            XCTAssertEqual(FileIO.readString(f.jobs), "monitor m1 - log\n", command)
        }
    }

    func testRateLimitStopFailure() {
        hook(ev("UserPromptSubmit"))
        hook(ev("StopFailure", #","error":"rate_limit","error_details":"429 Too Many Requests""#))
        XCTAssertFalse(FileIO.exists(f.busy), "the turn is over")
        XCTAssertTrue(FileIO.exists(f.interrupted))
        XCTAssertEqual(FileIO.readString(f.limited), "429 Too Many Requests")
    }

    func testLimitSuggestionNamesTheLimit() {
        let s = Suggestion(from: "work", to: "personal", percent: 60, reason: "limit", detail: "Fable limit reached")
        XCTAssertEqual(HookHandler.suggestionText(s), "[sessionhopper] work hit its usage limit (Fable limit reached). personal has room.")
    }

    func testLoginFailureIsRecorded() {
        hook(ev("UserPromptSubmit"))
        hook(ev("StopFailure", #","error":"authentication_failed""#))
        XCTAssertEqual(FileIO.readString(f.loginFailed), "authentication_failed")
        XCTAssertFalse(FileIO.exists(f.limited))
        XCTAssertTrue(FileIO.exists(f.interrupted))
    }

    func testOtherFailureIsNotALimit() {
        hook(ev("StopFailure", #","error":"overloaded""#))
        XCTAssertFalse(FileIO.exists(f.limited))
        hook(ev("StopFailure", #","error_type":"rate_limit""#))
        XCTAssertFalse(FileIO.exists(f.limited), "the documented field is `error`, not `error_type`")
    }

    func testPendingMoveNoticeOnce() throws {
        XCTAssertNil(hook(ev("UserPromptSubmit")), "nothing to say without a pending move")
        try FileIO.encode(PendingMove(to: "personal", trigger: "confirm", source: "cli"), to: f.pending)
        let out = json(hook(ev("PostToolUse")))
        XCTAssertEqual((out?["hookSpecificOutput"] as? [String: Any])?["additionalContext"] as? String, HookHandler.agentNotice)
        XCTAssertTrue((out?["systemMessage"] as? String)?.contains("moves to personal") ?? false)
        XCTAssertNil(hook(ev("PostToolUse")), "once")
    }

    func testSuggestionShownToUserOnce() throws {
        try FileIO.encode(Suggestion(from: "work", to: "personal", percent: 88, reason: "threshold"), to: f.suggest)
        let msg = json(hook(ev("UserPromptSubmit")))?["systemMessage"] as? String
        XCTAssertTrue(msg?.contains("work is near its usage limit (88%). personal has room.") ?? false, msg ?? "nil")
        XCTAssertNil(json(hook(ev("UserPromptSubmit")))?["hookSpecificOutput"], "the agent is not told about a mere suggestion")
        XCTAssertNil(hook(ev("PostToolUse")))
    }

    func testOtherConversationIgnoredAndClearFollowed() {
        let other = "22222222-2222-2222-2222-222222222222"
        hook(#"{"hook_event_name":"UserPromptSubmit","session_id":"\#(other)"}"#)
        XCTAssertFalse(FileIO.exists(f.busy), "a nested claude that inherited the env is not ours")
        hook(#"{"hook_event_name":"SessionStart","source":"clear","session_id":"\#(other)"}"#)
        XCTAssertEqual(FileIO.readString(f.current), other)
        hook(#"{"hook_event_name":"UserPromptSubmit","session_id":"\#(other)"}"#)
        XCTAssertTrue(FileIO.exists(f.busy), "after /clear the new id is the conversation")
        let copy = "33333333-3333-3333-3333-333333333333"
        hook(#"{"hook_event_name":"SessionStart","source":"fork","session_id":"\#(copy)"}"#)
        XCTAssertEqual(FileIO.readString(f.current), copy, "a copy made at the account dialog is followed like /clear")
    }

    func testInstalledHookLogsLimitOnlyWhenUnsupervised() {
        let plain = sb.env()
        hook(ev("StopFailure", #","error":"rate_limit""#), installed: "work", env: plain)
        XCTAssertEqual(EventLog.read(plain.paths).map(\.type), ["limit"])
        XCTAssertEqual(EventLog.read(plain.paths).first?.from, "work")
        hook(ev("UserPromptSubmit"), installed: "work", env: plain)
        XCTAssertFalse(FileIO.exists(f.busy))
        // Supervised session on a profile with installed hooks: the injected copy does the work.
        hook(ev("UserPromptSubmit"), installed: "work")
        XCTAssertFalse(FileIO.exists(f.busy))
        hook(ev("StopFailure", #","error":"rate_limit""#), installed: "work")
        XCTAssertEqual(EventLog.read(plain.paths).count, 1)
    }

    func testGarbageInputIsHarmless() {
        XCTAssertNil(hook("not json"))
        XCTAssertNil(hook("{}"))
    }
}

final class StatusLineTests: XCTestCase {
    let sb = Sandbox()
    let input = #"{"session_id":"s","model":{"display_name":"Opus"},"rate_limits":{"five_hour":{"used_percentage":42.4,"resets_at":4102444800},"seven_day":{"used_percentage":61,"resets_at":4102444800}}}"#

    func testRecordsLimitsAndPrintsDefault() {
        let env = sb.env(["SESSIONHOPPER_PROFILE": "work"])
        let out = StatusLineBridge.run(input: Data(input.utf8), env: env, installedProfile: nil)
        XCTAssertEqual(out, "work · 5h 42% · 7d 61%\n")
        XCTAssertEqual(LimitStore.read("work", env.paths)?.fiveHour?.usedPercentage, 42.4)
    }

    func testChainsUserCommandWithSameStdin() {
        let seen = sb.root.appendingPathComponent("seen.json").path
        let env = sb.env(["SESSIONHOPPER_PROFILE": "work", "SESSIONHOPPER_USER_STATUSLINE": "cat > '\(seen)'; echo mine"])
        XCTAssertEqual(StatusLineBridge.run(input: Data(input.utf8), env: env, installedProfile: nil), "mine\n")
        XCTAssertEqual(try String(contentsOfFile: seen, encoding: .utf8), input)
    }

    func testSlowUserCommandTimesOut() {
        let env = sb.env(["SESSIONHOPPER_USER_STATUSLINE": "sleep 30"])
        let t = Date()
        _ = Shell.run("sleep 30", timeout: 0.5)
        XCTAssertLessThan(Date().timeIntervalSince(t), 5)
        _ = env
    }

    func testNoRateLimitsLeavesSampleAlone() throws {
        let env = sb.env(["SESSIONHOPPER_PROFILE": "work"])
        try LimitStore.write(limits(50), profile: "work", env.paths)
        _ = StatusLineBridge.run(input: Data(#"{"model":{}}"#.utf8), env: env, installedProfile: nil)
        XCTAssertEqual(LimitStore.read("work", env.paths)?.fiveHour?.usedPercentage, 50)
    }

    // MARK: old numbers from a redraw (#88)

    /// One status line of `session`: (used %, resets_at) per window.
    private func report(_ session: String, five: (Double, Double)? = nil, week: (Double, Double)? = nil, spend: (Double, Double)? = nil) {
        let w = [("five_hour", five), ("seven_day", week), ("spend_limit", spend)].compactMap { n, v in
            v.map { #""\#(n)":{"used_percentage":\#($0.0),"resets_at":\#($0.1)}"# }
        }.joined(separator: ",")
        _ = StatusLineBridge.run(input: Data(#"{"session_id":"\#(session)","rate_limits":{\#(w)}}"#.utf8), env: sb.env(["SESSIONHOPPER_PROFILE": "work"]), installedProfile: nil)
    }
    private var paths: StatePaths { sb.env([:]).paths }
    private var stored: ProfileLimits? { LimitStore.read("work", paths) }
    private let r = FileIO.now().rounded() + 3600

    func testAnIdleSessionsOldNumbersDoNotReplaceNewerOnes() {
        report("busy", five: (100, r), week: (33, r + 86_400))
        report("idle", five: (40, r - 7200), week: (7, r + 86_400))
        XCTAssertEqual(stored?.fiveHour, LimitWindow(usedPercentage: 100, resetsAt: r), "a window that already reset is ignored")
        XCTAssertEqual(stored?.sevenDay?.usedPercentage, 33, "lower inside one window is older")
        report("idle2", week: (35, r + 86_400))
        XCTAssertEqual(stored?.sevenDay?.usedPercentage, 35, "higher is news, also from a session not seen before")
        XCTAssertEqual(stored?.fiveHour?.usedPercentage, 100, "a window the report leaves out is kept")
    }

    func testAnUnchangedRedrawWritesNothing() throws {
        report("a", five: (40, r))
        try LimitStore.write(ProfileLimits(fiveHour: LimitWindow(usedPercentage: 5, resetsAt: r), sevenDay: nil, sampledAt: 1), profile: "work", paths)
        let seen = FileIO.read(paths.seenLimits("work"))
        report("a", five: (40, r))
        XCTAssertEqual(stored?.fiveHour?.usedPercentage, 5, "a fresh probe after a limit reset is not undone by a redraw")
        XCTAssertEqual(stored?.sampledAt, 1, "old numbers are not stamped as new")
        XCTAssertEqual(FileIO.read(paths.seenLimits("work")), seen)
    }

    func testAnEqualValueFromANewReplyRefreshesTheSampleTime() throws {
        report("a", five: (39, r))
        try LimitStore.write(ProfileLimits(fiveHour: LimitWindow(usedPercentage: 40, resetsAt: r), sevenDay: nil, sampledAt: 1), profile: "work", paths)
        report("a", five: (40, r))
        XCTAssertGreaterThan(stored?.sampledAt ?? 0, 1)
    }

    func testALimitResetSeenByOneSessionIsTaken() {
        report("a", five: (95, r))
        report("a", five: (5, r))
        XCTAssertEqual(stored?.fiveHour?.usedPercentage, 5)
    }

    func testResetTimesAMinuteApartAreOneWindow() {
        report("a", five: (90, r))
        report("b", five: (10, r + 59))
        XCTAssertEqual(stored?.fiveHour?.usedPercentage, 90)
        report("c", five: (10, r + 61))
        XCTAssertEqual(stored?.fiveHour?.usedPercentage, 10, "a later window")
    }

    func testAGuessedResetGivesWayToARealSample() {
        var a = OneShot.Attempt(); a.exit = 1
        OneShot.markFull(Profile(name: "work", dir: "/x", exportConfigDir: true), .limit(until: nil, weekly: false), attempt: a, paths: paths, now: FileIO.now())
        XCTAssertEqual(stored?.fiveHour?.usedPercentage, 100, "setup")
        report("a", five: (20, FileIO.now() + 1200))
        XCTAssertEqual(stored?.fiveHour?.usedPercentage, 20)
    }

    func testTheLastSpendReportWins() {
        report("a", spend: (100, r))
        report("b", spend: (30, r))
        XCTAssertEqual(stored?.spendLimit?.usedPercentage, 30, "the cap can be raised at any time")
        report("a", spend: (100, r))
        XCTAssertEqual(stored?.spendLimit?.usedPercentage, 30, "a redraw is still ignored")
    }

    func testParallelReportsKeepTheHighest() {
        let paths = paths, r = r
        DispatchQueue.concurrentPerform(iterations: 40) { i in
            let l = ProfileLimits(fiveHour: LimitWindow(usedPercentage: Double(i + 1), resetsAt: r), sevenDay: nil, sampledAt: FileIO.now(), session: "s\(i)")
            _ = LimitStore.report(l, profile: "work", paths)
        }
        XCTAssertEqual(stored?.fiveHour?.usedPercentage, 40)
        XCTAssertEqual(FileIO.decode([String: ProfileLimits].self, from: paths.seenLimits("work"))?.count, 40, "no session's report is lost")
    }

    // A command that exits without reading its input must not kill this process with SIGPIPE (1 MB overfills the pipe).
    func testShellRunSurvivesACommandThatIgnoresItsInput() {
        XCTAssertEqual(Shell.run("true", stdin: Data(count: 1 << 20), timeout: 5).status, 0)
    }

    func testShellTimeoutStillAppliesWhenTheCommandClosesStdout() {
        let start = ProcessInfo.processInfo.systemUptime
        let result = Shell.run("exec 1>&-; exec /bin/sleep 2", timeout: 0.2)
        XCTAssertEqual(result.status, 124)
        XCTAssertLessThan(ProcessInfo.processInfo.systemUptime - start, 1)
    }

    func testInstalledModeUsesSavedStatusLine() throws {
        let env = sb.env()
        try FileIO.write(#"{"type":"command","command":"echo saved"}"#, to: env.paths.savedStatusLine("p1"))
        XCTAssertEqual(StatusLineBridge.run(input: Data(input.utf8), env: env, installedProfile: "p1"), "saved\n")
        XCTAssertNotNil(LimitStore.read("p1", env.paths))
    }

    func testEffectiveUserStatusLinePrecedence() throws {
        let dir = sb.profileDir(".claude-w", settings: #"{"statusLine":{"type":"command","command":"user-cmd","padding":2}}"#)
        let p = Profile(name: "w", dir: dir.path, exportConfigDir: true)
        let cwd = sb.root.appendingPathComponent("proj").path
        XCTAssertEqual(StatusLineBridge.effectiveUserStatusLine(cwd: cwd, profile: p, paths: sb.env().paths)?["command"] as? String, "user-cmd")
        sb.write(#"{"statusLine":{"type":"command","command":"local-cmd"}}"#, "proj/.claude/settings.local.json")
        XCTAssertEqual(StatusLineBridge.effectiveUserStatusLine(cwd: cwd, profile: p, paths: sb.env().paths)?["command"] as? String, "local-cmd")
    }
}
