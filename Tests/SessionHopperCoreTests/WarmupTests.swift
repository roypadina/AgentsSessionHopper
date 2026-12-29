import XCTest
@testable import SessionHopperCore

/// Warm-up rule with an injected clock and calendar; the tick runs in-process against a stub `claude`.
final class WarmupTests: XCTestCase {
    let cal: Calendar = { var c = Calendar(identifier: .gregorian); c.timeZone = TimeZone(identifier: "Asia/Jerusalem")!; return c }()
    let h: Double = 3600

    /// Reasons print clock times in the process time zone (`ProfileLimits.clock`); CI runs in UTC.
    override class func setUp() {
        super.setUp()
        NSTimeZone.default = TimeZone(identifier: "Asia/Jerusalem")!
    }

    /// 2026-12-07 is a Monday.
    func at(_ hour: Int, _ minute: Int = 0, day: Int = 7, month: Int = 12) -> Double {
        cal.date(from: DateComponents(year: 2026, month: month, day: day, hour: hour, minute: minute))!.timeIntervalSince1970
    }

    /// Fixed 07:00, lead 2 h, reset-follow on.
    func eff(_ change: (inout WarmupEffective) -> Void = { _ in }) -> WarmupEffective {
        var e = WarmupEffective()
        e.enabled = true
        e.mode = "fixed"
        e.time = 7 * 60
        change(&e)
        return e
    }

    func facts(_ e: WarmupEffective, now: Double, window: Warmup.WindowState = .closed, active: Bool = false,
               learned: [Int: Warmup.Learned] = [:], _ change: (inout Warmup.Facts) -> Void = { _ in }) -> Warmup.Facts {
        var f = Warmup.Facts(now: now)
        f.weekly = 10
        f.window = window
        f.active = active
        (f.local, f.cloud) = Warmup.slots(e, learned: learned, now: now, cal: cal)
        change(&f)
        return f
    }

    func decide(_ e: WarmupEffective, _ f: Warmup.Facts) -> Warmup.Verdict { Warmup.decide(e, f) }

    func isSend(_ v: Warmup.Verdict, _ trigger: String) -> Bool { if case .send(let t, _) = v { return t == trigger }; return false }

    // MARK: - Timelines (PLAN §2)

    func testExampleDayStart0800Lead2h() {
        let e = eff { $0.time = 6 * 60 }
        XCTAssertTrue(isSend(decide(e, facts(e, now: at(6))), "planned"))
        // Working, window from 06:00 ends 11:00: waits for it, then follows the reset.
        XCTAssertEqual(decide(e, facts(e, now: at(9), window: .open(until: at(11, 1)), active: true)),
                       .wait(until: at(11, 1), why: "window open until 11:01, then a window reset while you work"))
        XCTAssertTrue(isSend(decide(e, facts(e, now: at(11, 1), active: true) { $0.state.sends = [.init(t: at(6), trigger: "planned", result: "started")] }), "reset"))
        XCTAssertTrue(isSend(decide(e, facts(e, now: at(16, 1), active: true) { $0.state.sends = [.init(t: at(6), trigger: "planned", result: "started")] }), "reset"))
    }

    func testAgentsUntil0730WindowEnds0740SendsAt0741() {
        let e = eff()
        // 07:31: window still open; T1 holds at 07:41, so wait (keep-awake uses this).
        XCTAssertEqual(decide(e, facts(e, now: at(7, 31), window: .open(until: at(7, 41)))),
                       .wait(until: at(7, 41), why: "window open until 07:41, then planned start, 120 min before 09:00"))
        XCTAssertTrue(isSend(decide(e, facts(e, now: at(7, 41))), "planned"))
    }

    func testResetAt0230IsBlockedBecauseItWouldCoverThe0700Start() {
        let e = eff()
        let v = decide(e, facts(e, now: at(2, 31), active: true))
        XCTAssertEqual(v, .wait(until: at(7), why: "planned send at 07:00"))
        XCTAssertTrue(isSend(decide(e, facts(e, now: at(7))), "planned"))
    }

    func testResetAt0100SendsBecauseItEndsBeforeTheStart() {
        let e = eff()
        XCTAssertTrue(isSend(decide(e, facts(e, now: at(1, 1), active: true)), "reset"))
    }

    func testEveningResetWithNobodyWorkingSendsNothing() {
        let e = eff()
        XCTAssertEqual(decide(e, facts(e, now: at(21, 41))), .wait(until: at(7, day: 8), why: "planned send at Tue 07:00"))
    }

    func testDayOffSendsNothing() {
        let e = eff { $0.days = [2, 3, 4, 5, 6] }   // Mon–Fri
        let sat = at(7, day: 12)
        XCTAssertEqual(decide(e, facts(e, now: sat)), .wait(until: at(7, day: 14), why: "planned send at Mon 07:00"))
        // Fixed mode, no time: nothing planned at all.
        let none = eff { $0.time = nil }
        XCTAssertEqual(decide(none, facts(none, now: at(7))), .skip("nothing planned"))
    }

    func testOnePlannedSendPerSlotEvenWithALongLead() {
        let e = eff { $0.lead = 270 }
        let f = facts(e, now: at(12, 1)) { $0.state.sends = [.init(t: at(7), trigger: "planned", result: "started")] }
        XCTAssertFalse(isSend(decide(e, f), "planned"), "the 07:00 window ended at 12:00 but the slot already sent")
    }

    // MARK: - Guards

    func testEachGuardAlone() {
        let e = eff()
        let now = at(7)
        XCTAssertEqual(Warmup.decide(e, facts(e, now: now), gateway: true), .skip("API-key profile, no 5-hour window"))
        XCTAssertEqual(decide(eff { $0.enabled = false }, facts(e, now: now)), .skip("off"))
        XCTAssertEqual(decide(e, facts(e, now: now) { $0.paused = true }), .skip("profile paused"))
        XCTAssertEqual(decide(e, facts(e, now: now) { $0.weekly = 97; $0.park = 97 }), .skip("weekly limit 97%"))
        XCTAssertTrue(isSend(decide(e, facts(e, now: now) { $0.weekly = 96; $0.park = 97 }), "planned"))
        XCTAssertEqual(decide(e, facts(e, now: now, window: .open(until: now + 4 * h))), .skip("window open until 11:00"), "ends after the planned interval")
        XCTAssertEqual(decide(e, facts(e, now: now) { $0.busyHere = true }), .skip("a session on it is busy; its next request opens the window"))
        let four = (1...4).map { WarmupState.Send(t: now - Double($0) * h, trigger: "reset", result: "started") }
        XCTAssertEqual(decide(e, facts(e, now: now) { $0.state.sends = four }), .skip("4 sends in the last 24 h"))
        XCTAssertEqual(decide(e, facts(e, now: now) { $0.state.backoffUntil = now + 300 }), .wait(until: now + 300, why: "retry after a failed send"))
        XCTAssertEqual(decide(e, facts(e, now: now) { $0.state.disabledUntil = now + h; $0.state.disabledWhy = "not logged in" }), .skip("not logged in until 08:00"))
        XCTAssertEqual(decide(e, facts(e, now: now) { $0.state.autoPaused = "x" }), .skip("auto-paused: x"))
    }

    // MARK: - Window state (correction 1: a status-line sample without five_hour is unknown)

    func testNoLiveWeeklySampleSendsNothing() {
        let e = eff()
        XCTAssertEqual(decide(e, facts(e, now: at(7, 1)) { $0.weekly = nil }), .skip("no weekly usage sample yet"))
        XCTAssertEqual(decide(e, facts(e, now: at(11, 1), active: true) { $0.weekly = nil }), .skip("no weekly usage sample yet"))
    }

    func testFailedSendCountsTowardTheCapOnlyWhenItReachedAnthropic() {
        var s = WarmupState.Profile()
        s.sends = [.init(t: at(6), trigger: "planned", result: "failed"), .init(t: at(7), trigger: "reset", result: "failed", resetsAt: at(12))]
        XCTAssertEqual(s.sends(within: 86400, now: at(8)), 1)
    }

    func testStatusLineSampleWithoutFiveHourIsUnknownNotClosed() {
        let now = at(10)
        let s = WarmupState.Profile()
        let statusLine = ProfileLimits(fiveHour: nil, sevenDay: LimitWindow(usedPercentage: 40, resetsAt: now + 86400), sampledAt: now - 600, session: "abc")
        XCTAssertEqual(Warmup.windowState(statusLine, state: s, now: now, slack: 60), .unknown(until: now - 600 + 5 * h + 60))
        // T2 does not send on unknown.
        let e = eff()
        let f = facts(e, now: now, window: Warmup.windowState(statusLine, state: s, now: now, slack: 60), active: true)
        XCTAssertFalse(isSend(decide(e, f), "reset"))
        // Five hours after the sample any window seen then has ended.
        XCTAssertEqual(Warmup.windowState(statusLine, state: s, now: now + 5 * h, slack: 60), .closed)
        // A probe reply without five_hour (Team, Ultra) is not "unknown".
        let probe = ProfileLimits(fiveHour: nil, sevenDay: LimitWindow(usedPercentage: 40, resetsAt: now + 86400), sampledAt: now - 60)
        XCTAssertEqual(Warmup.windowState(probe, state: s, now: now, slack: 60), .closed)
        // Our own verified send keeps the window open even when a later sample lost it.
        var sent = WarmupState.Profile()
        sent.sends = [.init(t: now - h, trigger: "planned", result: "started", resetsAt: now + 4 * h)]
        XCTAssertEqual(Warmup.windowState(statusLine, state: sent, now: now, slack: 60), .open(until: now + 4 * h + 60))
        XCTAssertEqual(Warmup.windowState(nil, state: s, now: now, slack: 60), .closed)
    }

    // MARK: - Planned slots and learning

    func testFixedSlotsFollowDaysAndDST() {
        let e = eff { $0.days = [6] }   // Fridays
        // Israel moves the clocks on Friday 2026-03-27 at 02:00; 07:00 stays 07:00 local.
        let now = at(5, day: 27, month: 3)
        let s = Warmup.slots(e, learned: [:], now: now, cal: cal).local
        XCTAssertEqual(s.map(\.p), [at(7, day: 27, month: 3)])
        XCTAssertEqual(s.first?.s, at(9, day: 27, month: 3))
    }

    /// Starts on six past Mondays: learned median; 03:30 does not count (before the 04:00 day start), 15:00 neither.
    func testLearnMedianLearningAndOff() {
        let now = at(5)   // Mon 7 Dec
        let mondays = [30, 23, 16, 9, 2].map { at(8, 40 + $0 % 7, day: $0, month: 11) } + [at(9, 20, day: 26, month: 10)]
        let extra = [at(3, 30, day: 30, month: 11), at(15, day: 23, month: 11)]
        let l = Warmup.learn(starts: mondays + extra, since: at(0, day: 20, month: 10), now: now, cal: cal)
        guard case .learned(let m, let k, let n, _, let hi) = l[2]! else { return XCTFail("\(l[2]!)") }
        XCTAssertEqual(k, 6); XCTAssertEqual(n, 6); XCTAssertEqual(hi, 9 * 60 + 20)
        XCTAssertEqual(m, 8 * 60 + 42)  // five at 08:42 and one at 09:20
        // Sundays: dates in range, no starts → usually off.
        if case .off = l[1]! {} else { XCTFail("\(l[1]!)") }
        // Data from three days ago only: still learning.
        let fresh = Warmup.learn(starts: [], since: now - 3 * 86400, now: now, cal: cal)
        XCTAssertEqual(fresh[2], .learning(have: 0))
        XCTAssertEqual(Warmup.learn(starts: [], since: nil, now: now, cal: cal)[2], .learning(have: 0))
        // Learned Monday: send 2 h before 08:42.
        var e = eff { $0.mode = "smart"; $0.time = nil }
        XCTAssertEqual(Warmup.slots(e, learned: l, now: now, cal: cal).local.first { $0.s > now }?.p, at(6, 42))
        // Learning with a fallback time: that time; without: nothing.
        e.time = 7 * 60
        XCTAssertEqual(Warmup.slots(e, learned: fresh, now: now, cal: cal).local.first { $0.p > now }?.p, at(7))
        e.time = nil
        XCTAssertTrue(Warmup.slots(e, learned: fresh, now: now, cal: cal).local.isEmpty)
        // A day's start runs from 04:00: at 03:00 Tuesday the "day" is still Monday.
        XCTAssertEqual(Warmup.describe(l, fallback: nil)[1], "Mon 08:42 (6 of 6, 08:42-09:20)")
    }

    // MARK: - Vacation

    func testTwoUnusedMorningsPausePlannedSends() {
        var s = WarmupState.Profile()
        s.sends = [.init(t: at(7, day: 5), trigger: "planned", result: "started"), .init(t: at(7, day: 6), trigger: "planned", result: "started")]
        XCTAssertTrue(Warmup.vacation(s, lastPrompt: at(22, day: 4), cal: cal))
        XCTAssertFalse(Warmup.vacation(s, lastPrompt: at(9, day: 5), cal: cal), "a prompt since resumes it")
        let e = eff()
        XCTAssertEqual(decide(e, facts(e, now: at(7)) { $0.state = s; $0.vacation = true }),
                       .skip("planned sends paused: two unused mornings (resumes at your next prompt)"))
    }

    // MARK: - Delivery modes

    func testScheduledDeliverySendsNoPlannedPingButKeepsClearOfItsSlot() {
        let e = eff { $0.delivery = "scheduled"; $0.scheduledTime = 6 * 60 }
        XCTAssertEqual(decide(e, facts(e, now: at(7))), .skip("nothing planned"), "no local T1 in scheduled mode")
        // A reset at 02:31 while working: a new window would still be open at the 06:00 job → blocked.
        XCTAssertEqual(decide(e, facts(e, now: at(2, 31), active: true)), .skip("nothing planned"))
        // 00:59: the window would end 05:59, before the job → sends.
        XCTAssertTrue(isSend(decide(e, facts(e, now: at(0, 59), active: true)), "reset"))
        let noFollow = eff { $0.delivery = "scheduled"; $0.scheduledTime = 6 * 60; $0.followResetsWhenScheduled = false }
        XCTAssertFalse(isSend(decide(noFollow, facts(noFollow, now: at(0, 59), active: true)), "reset"))
    }

    func testBothDeliveryUsesTheEarlierSlot() {
        let e = eff { $0.delivery = "both"; $0.scheduledTime = 5 * 60 }   // job 05:00, local 07:00
        XCTAssertTrue(isSend(decide(e, facts(e, now: at(7))), "planned"))
        // 00:30 reset while working: window to 05:30 covers the 05:00 job → blocked (local 07:00 alone would allow it).
        XCTAssertFalse(isSend(decide(e, facts(e, now: at(0, 30), active: true)), "reset"))
    }

    func testScheduledCheck() {
        let job = at(6)
        let now = at(9)
        XCTAssertEqual(Warmup.scheduledCheck(cloud: [job], sample: ProfileLimits(fiveHour: LimitWindow(usedPercentage: 3, resetsAt: at(11)), sevenDay: nil, sampledAt: at(8)), now: now),
                       "scheduled 06:00: matched (window began 06:00)")
        XCTAssertEqual(Warmup.scheduledCheck(cloud: [job], sample: ProfileLimits(fiveHour: LimitWindow(usedPercentage: 3, resetsAt: at(12, 30)), sevenDay: nil, sampledAt: at(8)), now: now),
                       "scheduled 06:00: window began 07:30, not at the scheduled time")
        XCTAssertEqual(Warmup.scheduledCheck(cloud: [job], sample: ProfileLimits(fiveHour: LimitWindow(usedPercentage: 3, resetsAt: at(5)), sevenDay: nil, sampledAt: at(4)), now: now),
                       "scheduled 06:00: not seen yet (no usage sample since)")
    }

    // MARK: - Verification and self-check

    func attempt(_ lines: [String]) -> OneShot.Attempt {
        var a = OneShot.Attempt()
        lines.forEach { a.read(line: $0, now: 0) }
        return a
    }

    func event(status: String, reset: Double?) -> String {
        let five = reset.map { #","unifiedWindows":{"five_hour":{"utilization":0,"resetsAt":\#(Int($0))}}"# } ?? #","unifiedWindows":{"seven_day":{"utilization":0.4,"resetsAt":1}}"#
        return #"{"type":"rate_limit_event","rate_limit_info":{"status":"\#(status)"\#(five)}}"#
    }
    let ok = #"{"type":"result","subtype":"success","is_error":false,"result":"ok"}"#

    func testVerification() {
        let now = at(7, 41)
        let rec = WarmupState.Send(t: now, trigger: "planned", result: "failed")
        XCTAssertEqual(Warmup.verify(attempt([event(status: "allowed", reset: at(12, 40)), ok]), rec: rec, now: now).0.result, "started")
        XCTAssertEqual(Warmup.verify(attempt([event(status: "allowed", reset: at(9)), ok]), rec: rec, now: now).0.result, "open")
        XCTAssertEqual(Warmup.verify(attempt([event(status: "rejected", reset: at(12, 40))]), rec: rec, now: now).0.result, "rejected")
        XCTAssertEqual(Warmup.verify(attempt([event(status: "allowed", reset: nil), ok]), rec: rec, now: now).0.result, "no-window")
        var login = OneShot.Attempt(); login.exit = 1; login.stderr = "Not logged in · Please run /login"
        XCTAssertEqual(Warmup.verify(login, rec: rec, now: now).0.result, "login")
        XCTAssertEqual(Warmup.verify(OneShot.Attempt(), rec: rec, now: now).0.result, "failed")
        // Extra usage in use: not a start, even when the status says rejected.
        let over = { (status: String, using: Bool) in
            #"{"type":"rate_limit_event","rate_limit_info":{"status":"\#(status)","overageStatus":"allowed","isUsingOverage":\#(using),"unifiedWindows":{"five_hour":{"utilization":1,"resetsAt":\#(Int(self.at(12, 40)))}}}}"#
        }
        XCTAssertEqual(Warmup.verify(attempt([over("rejected", false), ok]), rec: rec, now: now).0.result, "overage")
        XCTAssertEqual(Warmup.verify(attempt([over("allowed", true), ok]), rec: rec, now: now).0.result, "overage")
        XCTAssertEqual(Warmup.verify(attempt([over("allowed_warning", false), ok]), rec: rec, now: now).0.result, "started", "overage merely allowed")
    }

    func testSelfCheckPausesAfterTwoMismatches() {
        var s = WarmupState.Profile()
        let sample = { (sampled: Double, reset: Double) in ProfileLimits(fiveHour: LimitWindow(usedPercentage: 5, resetsAt: reset), sevenDay: nil, sampledAt: sampled, session: "s") }
        s.sends = [.init(t: at(6), trigger: "planned", result: "started", resetsAt: at(11))]
        XCTAssertNil(Warmup.selfCheck(&s, sample: sample(at(6, 5), at(13))), "under 10 minutes after: not judged")
        XCTAssertNil(Warmup.selfCheck(&s, sample: sample(at(11, 30), at(16))), "after the window's end: a new window, not judged")
        XCTAssertNil(s.sends[0].checked)
        XCTAssertNil(Warmup.selfCheck(&s, sample: sample(at(8), at(11, 1))))
        XCTAssertEqual(s.sends[0].checked, true)
        s.sends.append(.init(t: at(12), trigger: "reset", result: "started", resetsAt: at(17)))
        XCTAssertNil(Warmup.selfCheck(&s, sample: sample(at(13), at(18))))
        XCTAssertEqual(s.mismatches, 1)
        s.sends.append(.init(t: at(18), trigger: "reset", result: "started", resetsAt: at(23)))
        XCTAssertNotNil(Warmup.selfCheck(&s, sample: sample(at(19), at(21))))
        XCTAssertNotNil(s.autoPaused)
        // A probe sample (no session) is never judged.
        var t = WarmupState.Profile()
        t.sends = [.init(t: at(6), trigger: "planned", result: "started", resetsAt: at(11))]
        _ = Warmup.selfCheck(&t, sample: ProfileLimits(fiveHour: LimitWindow(usedPercentage: 5, resetsAt: at(13)), sevenDay: nil, sampledAt: at(8)))
        XCTAssertNil(t.sends[0].checked)
    }

    // MARK: - Config

    func testOldConfigLoadsAndOverridesResolveFieldByField() throws {
        let old = #"{"profiles":[{"name":"a","dir":"/a","exportConfigDir":true}],"suggestThreshold":80}"#
        let c = try JSONDecoder().decode(HopperConfig.self, from: Data(old.utf8))
        XCTAssertEqual(c.warmup, WarmupSettings())
        XCTAssertFalse(c.warmup(for: c.profiles[0]).enabled)
        XCTAssertFalse(c.warmupOn)
        var d = c
        d.warmup.enabled = true
        d.warmup.leadMinutes = 90
        d.warmup.time = "06:30"
        var own = WarmupSettings(); own.leadMinutes = 60; own.delivery = "both"
        d.profiles[0].warmup = own
        let e = d.warmup(for: d.profiles[0])
        XCTAssertEqual([e.lead, e.time], [60, 390])
        XCTAssertTrue(e.enabled)
        XCTAssertEqual(e.delivery, "both")
        XCTAssertEqual(e.maxPerDay, 4)
        let gw = Profile(name: "or", dir: "/o", exportConfigDir: true, kind: Gateway.openRouter)
        XCTAssertFalse(d.warmup(for: gw).enabled, "never on an API key")
        var bad = d
        bad.warmup.mode = "sometimes"
        XCTAssertThrowsError(try bad.save(StatePaths(root: FileManager.default.temporaryDirectory.appendingPathComponent("wu-\(UUID())"))))
        XCTAssertEqual(try Warmup.parseDays("sun,Mon,fri"), [1, 2, 6])
        XCTAssertNil(try Warmup.parseDays("all"))
        XCTAssertThrowsError(try Warmup.parseDays("someday"))
    }

    // MARK: - Activity (hook)

    func testHookRecordsActivityAndStartsOnlyWhileOn() throws {
        let sb = Sandbox()
        let sid = "22222222-2222-2222-2222-222222222222"
        let env = sb.env(["SESSIONHOPPER_SESSION_ID": sid, "SESSIONHOPPER_PROFILE": "wu-a"])
        var c = HopperConfig()
        c.profiles = [Profile(name: "wu-a", dir: "/a", exportConfigDir: true)]
        try c.save(env.paths)
        let prompt = Data(#"{"hook_event_name":"UserPromptSubmit","session_id":"\#(sid)"}"#.utf8)
        _ = HookHandler.handle(input: prompt, env: env, installedProfile: nil)
        XCTAssertFalse(FileIO.exists(env.paths.warmupActivity), "warm-up off: nothing recorded")
        c.warmup.enabled = true
        try c.save(env.paths)
        _ = HookHandler.handle(input: prompt, env: env, installedProfile: nil)
        XCTAssertEqual(Warmup.starts(env.paths).count, 1, "first prompt ever counts as a start")
        _ = HookHandler.handle(input: prompt, env: env, installedProfile: nil)
        XCTAssertEqual(Warmup.starts(env.paths).count, 1, "a prompt right after is not a start")
        try FileManager.default.setAttributes([.modificationDate: Date().addingTimeInterval(-4 * h)], ofItemAtPath: env.paths.warmupActivity.path)
        _ = HookHandler.handle(input: prompt, env: env, installedProfile: nil)
        XCTAssertEqual(Warmup.starts(env.paths).count, 2, "after a 3-hour gap it is")
        Warmup.forget(env.paths)
        XCTAssertTrue(Warmup.starts(env.paths).isEmpty)
        // An API-key profile's prompts are not activity.
        c.profiles.append(Profile(name: "wu-or", dir: "/o", exportConfigDir: true, kind: Gateway.openRouter))
        try c.save(env.paths)
        let gw = sb.env(["SESSIONHOPPER_SESSION_ID": sid, "SESSIONHOPPER_PROFILE": "wu-or"])
        _ = HookHandler.handle(input: prompt, env: gw, installedProfile: nil)
        XCTAssertFalse(FileIO.exists(env.paths.warmupActivity))
        XCTAssertTrue(Warmup.starts(env.paths).isEmpty)
    }

    // MARK: - Tick with a stub claude

    final class Stub {
        let sb = Sandbox()
        let bin: URL
        var env: HopperEnvironment
        init() throws {
            bin = sb.root.appendingPathComponent("claude")
            sb.write(#"""
                #!/bin/bash
                D="$(dirname "$0")"
                echo "${CLAUDE_CONFIG_DIR:-<unset>} $*" >> "$D/launches"
                cat > /dev/null
                R=$(cat "$D/reset")
                echo "{\"type\":\"rate_limit_event\",\"rate_limit_info\":{\"status\":\"allowed\",\"unifiedWindows\":{\"five_hour\":{\"utilization\":0,\"resetsAt\":$R},\"seven_day\":{\"utilization\":0.3,\"resetsAt\":4102444800}}}}"
                echo '{"type":"result","subtype":"success","is_error":false,"result":"ok"}'
                """#, "claude")
            try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: bin.path)
            env = HopperEnvironment(home: sb.home, stateDir: sb.state, claudeBin: bin.path, selfPath: "/opt/x/sessionhopper", vars: ["PATH": "/usr/bin:/bin"])
        }
        var launches: [String] { (FileIO.readString(sb.root.appendingPathComponent("launches")) ?? "").split(separator: "\n").map(String.init) }
        func reset(_ t: Double) { sb.write("\(Int(t))", "reset") }
        func config(_ change: (inout HopperConfig) -> Void) throws {
            var c = HopperConfig.load(env.paths)
            change(&c)
            try c.save(env.paths)
        }
    }

    func testTickSendsOnlyToDueClaudeProfilesRespectsCapAndPreview() throws {
        let s = try Stub()
        let now = Date().timeIntervalSince1970
        let hhmm = Warmup.hhmm(Calendar.current.component(.hour, from: Date(timeIntervalSince1970: now)) * 60
                               + Calendar.current.component(.minute, from: Date(timeIntervalSince1970: now)))
        try s.config {
            $0.profiles = [Profile(name: "wu-a", dir: s.sb.profileDir(".claude-wu-a").path, exportConfigDir: true),
                           Profile(name: "wu-b", dir: s.sb.profileDir(".claude-wu-b").path, exportConfigDir: true),
                           Profile(name: "wu-or", dir: "/o", exportConfigDir: true, kind: Gateway.openRouter)]
            $0.warmup.enabled = true
            $0.warmup.mode = "fixed"
            $0.warmup.time = hhmm
            var off = WarmupSettings(); off.enabled = false
            $0.profiles[1].warmup = off
        }
        s.reset(floor(now / 600) * 600 + Warmup.window)
        let week = LimitWindow(usedPercentage: 30, resetsAt: 4102444800)
        try FileIO.encode(ProfileLimits(fiveHour: nil, sevenDay: week, sampledAt: now - 7200), to: s.env.paths.limits("wu-a"))
        let r = Warmup.tick(env: s.env, stop: Terminator(handleSignals: false), now: now)
        XCTAssertEqual(s.launches.count, 1, r.lines.joined())
        XCTAssertTrue(s.launches[0].contains("--model haiku"))
        XCTAssertTrue(s.launches[0].hasPrefix(s.sb.home.appendingPathComponent(".claude-wu-a").path))
        let ev = EventLog.read(s.env.paths).last
        XCTAssertEqual(ev?.type, "warmup")
        XCTAssertEqual(ev?.trigger, "planned")
        XCTAssertEqual(WarmupState.load(s.env.paths).profiles["wu-a"]?.sends.last?.result, "started")
        // Second pass: the window is open, nothing more.
        _ = Warmup.tick(env: s.env, stop: Terminator(handleSignals: false), now: now + 60)
        XCTAssertEqual(s.launches.count, 1)
        // `now` is refused while the window is open.
        let refused = Warmup.tick(env: s.env, stop: Terminator(handleSignals: false), now: now + 120, force: "wu-a", source: "cli")
        XCTAssertTrue(refused.lines.first?.contains("refused, its window is open") == true, refused.lines.joined())
        XCTAssertEqual(s.launches.count, 1)
        // Manual send on the profile that is off works (it is the user's request) and verifies.
        s.reset(now + 2 * 3600)
        let manual = Warmup.tick(env: s.env, stop: Terminator(handleSignals: false), now: now + 180, force: "wu-b", source: "cli")
        XCTAssertEqual(manual.lines, ["wu-b: already open until \(Warmup.clock(now + 2 * 3600, now: now))"])
        XCTAssertEqual(s.launches.count, 2)

        // Preview: nothing sent, logged once, not again while the would-be window lasts.
        try s.config { $0.warmup.dryRun = true }
        FileIO.remove(s.env.paths.warmupState)
        try FileIO.encode(ProfileLimits(fiveHour: nil, sevenDay: week, sampledAt: now), to: s.env.paths.limits("wu-a"))
        let p1 = Warmup.tick(env: s.env, stop: Terminator(handleSignals: false), now: now)
        XCTAssertTrue(p1.lines.first?.contains("preview: would send") == true, p1.lines.joined())
        _ = Warmup.tick(env: s.env, stop: Terminator(handleSignals: false), now: now + 60)
        XCTAssertEqual(s.launches.count, 2)
        XCTAssertEqual(EventLog.read(s.env.paths).filter { $0.detail?.hasPrefix("preview") == true }.count, 1)
        // Preview off: its would-be window no longer blocks a real send.
        try s.config { $0.warmup.dryRun = false }
        s.reset(floor(now / 600) * 600 + Warmup.window)
        XCTAssertEqual(Warmup.Context.load(s.env, now: now + 120).facts(HopperConfig.load(s.env.paths).profiles[0]).window, .closed)
        // (The preview used this slot's planned send, so ask for one by hand: not refused as "open".)
        let real = Warmup.tick(env: s.env, stop: Terminator(handleSignals: false), now: now + 120, force: "wu-a", source: "cli")
        XCTAssertEqual(s.launches.count, 3, real.lines.joined())

        // The daily cap holds in the tick too: with max 1 and one send in 24 h, nothing more goes out.
        try s.config { $0.warmup.maxPerDay = 1 }
        try FileIO.encode(ProfileLimits(fiveHour: nil, sevenDay: week, sampledAt: now), to: s.env.paths.limits("wu-a"))
        var st = WarmupState.load(s.env.paths)
        st.profiles["wu-a"]?.sends = [.init(t: now - 3600, trigger: "reset", result: "started", resetsAt: now - 60)]
        st.save(s.env.paths)
        FileIO.touch(s.env.paths.warmupActivity)   // working: reset-follow would send if the cap allowed
        _ = Warmup.tick(env: s.env, stop: Terminator(handleSignals: false), now: now + 180)
        XCTAssertEqual(s.launches.count, 3)
    }

    func testTheCallersTokenKeepsItsProfileWhenAPassIsReordered() throws {
        let s = try Stub()
        let now = Date().timeIntervalSince1970
        let key = s.sb.root.appendingPathComponent("no-key").path
        try s.config {
            $0.profiles = ["wu-a", "wu-b"].map { Profile(name: $0, dir: s.sb.profileDir(".claude-\($0)").path, exportConfigDir: true, keyFile: key) }
            $0.profiles.reverse()
        }
        s.sb.write(try String(contentsOf: s.env.paths.config, encoding: .utf8), "reordered.json")
        try s.config {
            $0.profiles.reverse()
            $0.warmup.enabled = true
            $0.warmup.mode = "fixed"
            $0.warmup.time = Warmup.hhmm(Calendar.current.component(.hour, from: Date(timeIntervalSince1970: now)) * 60
                                         + Calendar.current.component(.minute, from: Date(timeIntervalSince1970: now)))
        }
        s.sb.write(try String(contentsOf: s.bin, encoding: .utf8).replacingOccurrences(of: "cat > /dev/null", with: """
            cat > /dev/null
            echo "${CLAUDE_CODE_OAUTH_TOKEN:-none}" >> "$D/tokens"
            cp "$D/reordered.json" "\(s.env.paths.config.path)"
            """), "claude")
        try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: s.bin.path)
        s.reset(floor(now / 600) * 600 + Warmup.window)
        s.env.vars["CLAUDE_CODE_OAUTH_TOKEN"] = "made-up"
        for name in ["wu-a", "wu-b"] {
            try FileIO.encode(ProfileLimits(fiveHour: nil, sevenDay: LimitWindow(usedPercentage: 30, resetsAt: 4102444800), sampledAt: now - 7200),
                              to: s.env.paths.limits(name))
        }
        let r = Warmup.tick(env: s.env, stop: Terminator(handleSignals: false), now: now)
        XCTAssertEqual(FileIO.readString(s.sb.root.appendingPathComponent("tokens")), "made-up\nnone\n", r.lines.joined())
    }

    func testManualSendRefusedOnAWeeklyFullAccount() throws {
        let s = try Stub()
        let now = Date().timeIntervalSince1970
        try s.config { $0.profiles = [Profile(name: "wu-a", dir: s.sb.profileDir(".claude-wu-a").path, exportConfigDir: true)] }
        try FileIO.encode(ProfileLimits(fiveHour: nil, sevenDay: LimitWindow(usedPercentage: 98, resetsAt: now + 86400), sampledAt: now), to: s.env.paths.limits("wu-a"))
        let r = Warmup.tick(env: s.env, stop: Terminator(handleSignals: false), now: now, force: "wu-a", source: "cli")
        XCTAssertEqual(r.lines, ["wu-a: refused, weekly limit 98%"])
        XCTAssertTrue(s.launches.isEmpty)
    }

    func testExpiredWeeklySampleCountsAsResetAndAllowsAPlannedSend() throws {
        let s = try Stub()
        let now = Date().timeIntervalSince1970
        let c = Calendar.current, d = Date(timeIntervalSince1970: now)
        try s.config {
            $0.profiles = [Profile(name: "wu-a", dir: s.sb.profileDir(".claude-wu-a").path, exportConfigDir: true)]
            $0.warmup.enabled = true
            $0.warmup.mode = "fixed"
            $0.warmup.time = Warmup.hhmm(c.component(.hour, from: d) * 60 + c.component(.minute, from: d))
        }
        try FileIO.encode(ProfileLimits(fiveHour: nil, sevenDay: LimitWindow(usedPercentage: 99, resetsAt: now - 60), sampledAt: now - 8 * 86400),
                          to: s.env.paths.limits("wu-a"))
        let ctx = Warmup.Context.load(s.env, now: now)
        let p = ctx.config.profiles[0]
        XCTAssertEqual(ctx.facts(p).weekly, 0, "the weekly window reset")
        XCTAssertTrue(isSend(ctx.verdict(p), "planned"), "\(ctx.verdict(p))")
    }

    func testManualSendRefusedWhileOffForAWhile() throws {
        let s = try Stub()
        let now = Date().timeIntervalSince1970
        try s.config { $0.profiles = [Profile(name: "wu-a", dir: s.sb.profileDir(".claude-wu-a").path, exportConfigDir: true)] }
        var st = WarmupState()
        st.profiles["wu-a"] = WarmupState.Profile()
        st.profiles["wu-a"]?.disabledUntil = now + 3600
        st.profiles["wu-a"]?.disabledWhy = "not logged in"
        st.save(s.env.paths)
        let r = Warmup.tick(env: s.env, stop: Terminator(handleSignals: false), now: now, force: "wu-a", source: "cli")
        XCTAssertEqual(r.lines, ["wu-a: refused, not logged in until \(Warmup.clock(now + 3600, now: now))"])
        XCTAssertTrue(s.launches.isEmpty)
    }

    func testProbeGate() throws {
        let s = try Stub()
        let now = at(2, 31)
        try s.config {
            $0.profiles = [Profile(name: "wu-a", dir: s.sb.profileDir(".claude-wu-a").path, exportConfigDir: true)]
            $0.warmup.enabled = true
            $0.warmup.mode = "fixed"
            $0.warmup.time = "07:00"
        }
        let p = HopperConfig.load(s.env.paths).profiles
        // Gate: no window open, the next planned send (07:00) is within 5 h → the automatic probe waits.
        XCTAssertTrue(Warmup.gateProbes(p, env: s.env, now: now, cal: cal).isEmpty)
        XCTAssertEqual(Warmup.gateProbes(p, env: s.env, now: at(14), cal: cal).count, 1, "far from the slot: probed as usual")
        // A window open: the probe does not move it, so it runs.
        try FileIO.encode(ProfileLimits(fiveHour: LimitWindow(usedPercentage: 1, resetsAt: now + 3600), sevenDay: nil, sampledAt: now), to: s.env.paths.limits("wu-a"))
        XCTAssertEqual(Warmup.gateProbes(p, env: s.env, now: now, cal: cal).count, 1)
    }
}
