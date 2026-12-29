import Foundation

/// Warm-up settings (opt-in, off by default). Every field is optional: `HopperConfig.warmup` holds the default and
/// `Profile.warmup` a profile's own override, resolved field by field (profile, then default, then built-in) by
/// `HopperConfig.warmup(for:)`, like `AlertSettings.effective`.
public struct WarmupSettings: Codable, Equatable, Sendable {
    public var enabled: Bool?
    /// smart = learned start minus `leadMinutes`; fixed = `time` on `days`.
    public var mode: String?
    /// HH:MM send time: fixed mode, and smart mode while a weekday is still being learned. nil = none.
    public var time: String?
    /// Fixed mode: 1 = Sunday … 7 = Saturday. nil = every day.
    public var days: [Int]?
    public var leadMinutes: Int?
    /// Also send when a window resets while you work.
    public var followResets: Bool?
    public var maxPerDay: Int?
    /// Preview: log "would send", send nothing.
    public var dryRun: Bool?
    /// The app keeps the Mac from idle sleep up to 30 minutes before a send that is due.
    public var keepAwake: Bool?
    /// local = ASH sends the pings; scheduled = a claude.ai scheduled job you made yourself does the planned start
    /// (ASH sends no planned ping, only knows its time); both = the two, whichever lands first opens the window.
    public var delivery: String?
    /// HH:MM local time of the scheduled job (delivery scheduled / both).
    public var scheduledTime: String?
    /// Days the scheduled job runs, 1 = Sunday. nil = every day.
    public var scheduledDays: [Int]?
    /// delivery scheduled: still send local reset-follow pings (T2) while you work. Default on.
    public var followResetsWhenScheduled: Bool?
    /// The claude.ai scheduled job `warmup cloud create` made on this account (profile override only).
    public var cloudJobId: String?

    public init() {}

    public static let modes = ["smart", "fixed"]
    public static let deliveries = ["local", "scheduled", "both"]

    func validate(_ who: String) throws {
        if let m = mode, !Self.modes.contains(m) { throw HopperError("\(who): warm-up mode is smart or fixed") }
        if let d = delivery, !Self.deliveries.contains(d) { throw HopperError("\(who): warm-up delivery is local, scheduled or both") }
        for t in [time, scheduledTime].compactMap({ $0 }) where Warmup.minutes(t) == nil { throw HopperError("\(who): warm-up time \(t) is not HH:MM") }
        if let l = leadMinutes, !Warmup.leadRange.contains(l) { throw HopperError("\(who): warm-up lead is 30 to 270 minutes") }
        if let m = maxPerDay, !(1...Warmup.hardCap).contains(m) { throw HopperError("\(who): warm-up max per day is 1 to \(Warmup.hardCap)") }
        for d in (days ?? []) + (scheduledDays ?? []) where !(1...7).contains(d) { throw HopperError("\(who): warm-up days are 1 (Sunday) to 7") }
    }
}

/// One profile's warm-up settings with every default filled in.
public struct WarmupEffective: Equatable, Sendable {
    public var enabled = false
    public var mode = "smart"
    /// Minutes after midnight.
    public var time: Int?
    public var days: Set<Int>?
    public var lead = 120
    public var followResets = true
    public var maxPerDay = 4
    public var dryRun = false
    public var keepAwake = true
    public var delivery = "local"
    public var scheduledTime: Int?
    public var scheduledDays: Set<Int>?
    public var followResetsWhenScheduled = true

    /// ASH sends the planned (T1) ping.
    public var local: Bool { delivery != "scheduled" }
    /// A scheduled job covers a planned slot.
    public var cloud: Bool { delivery != "local" && scheduledTime != nil }
    /// Reset-follow (T2) pings.
    public var follows: Bool { followResets && (delivery != "scheduled" || followResetsWhenScheduled) }
}

extension HopperConfig {
    public func warmup(for p: Profile) -> WarmupEffective {
        let own = p.warmup ?? WarmupSettings(), g = warmup
        var e = WarmupEffective()
        e.enabled = own.enabled ?? g.enabled ?? e.enabled
        e.mode = own.mode ?? g.mode ?? e.mode
        e.time = (own.time ?? g.time).flatMap(Warmup.minutes)
        e.days = (own.days ?? g.days).map(Set.init)
        e.lead = min(max(own.leadMinutes ?? g.leadMinutes ?? e.lead, Warmup.leadRange.lowerBound), Warmup.leadRange.upperBound)
        e.followResets = own.followResets ?? g.followResets ?? e.followResets
        e.maxPerDay = min(max(own.maxPerDay ?? g.maxPerDay ?? e.maxPerDay, 1), Warmup.hardCap)
        e.dryRun = own.dryRun ?? g.dryRun ?? e.dryRun
        e.keepAwake = own.keepAwake ?? g.keepAwake ?? e.keepAwake
        e.delivery = own.delivery ?? g.delivery ?? e.delivery
        e.scheduledTime = (own.scheduledTime ?? g.scheduledTime).flatMap(Warmup.minutes)
        e.scheduledDays = (own.scheduledDays ?? g.scheduledDays).map(Set.init)
        e.followResetsWhenScheduled = own.followResetsWhenScheduled ?? g.followResetsWhenScheduled ?? e.followResetsWhenScheduled
        if p.isGateway { e.enabled = false }
        return e
    }

    /// Some Claude profile has warm-up on.
    public var warmupOn: Bool { profiles.contains { warmup(for: $0).enabled } }
}

/// What warm-up remembers per profile (`warmup.json`): its sends, back-off and pauses. The limit store keeps only the
/// latest sample (a status line overwrites a probe), so the cap, back-off, vacation rule and self-check read this.
public struct WarmupState: Codable, Equatable, Sendable {
    /// When warm-up first ran: the start of the data range smart mode learns from.
    public var since: Double?
    public var profiles: [String: Profile] = [:]
    public init() {}

    public struct Send: Codable, Equatable, Sendable {
        public var t: Double
        /// planned | reset | manual
        public var trigger: String
        /// started | open | preview | rejected | overage | failed | login | no-window
        public var result: String
        /// The 5-hour reset the reply reported.
        public var resetsAt: Double?
        /// Self-check done: true = a later session saw the same window, false = a different one.
        public var checked: Bool?
        public var success: Bool { ["started", "open", "preview"].contains(result) }
    }

    public struct Profile: Codable, Equatable, Sendable {
        public var sends: [Send] = []
        public var failures = 0
        public var backoffUntil: Double?
        public var disabledUntil: Double?
        public var disabledWhy: String?
        /// Self-check failed twice: off until `warmup on <profile>`.
        public var autoPaused: String?
        public var mismatches = 0
        /// Preview mode: the window a real send would have opened, so preview does not "send" every minute.
        public var previewUntil: Double?
        public init() {}

        /// A failed send counts when its reply carried a reset: it reached Anthropic.
        func sends(within seconds: Double, now: Double) -> Int { sends.filter { now - $0.t < seconds && ($0.result != "failed" || $0.resetsAt != nil) }.count }
        /// The last planned send that worked.
        var lastPlanned: Double? { sends.last { $0.trigger == "planned" && $0.success }?.t }
    }

    public static func load(_ paths: StatePaths) -> WarmupState { FileIO.decode(WarmupState.self, from: paths.warmupState) ?? WarmupState() }
    public func save(_ paths: StatePaths) { try? FileIO.encode(self, to: paths.warmupState) }
}

/// Opt-in warm-up: per Claude account, one tiny `claude -p` (the usage-refresh probe) so its 5-hour window starts
/// before you do. Pure rule (`decide`) plus a tick that sends what is due. See docs/wiki/Warm-up.md.
public enum Warmup {
    public static let window: Double = 5 * 3600
    public static let hardCap = 6
    public static let leadRange = 30...270
    /// A prompt this long after the previous one is a new day's start.
    static let quietGap: Double = 3 * 3600
    /// "Working": a prompt this recent.
    static let activeFor: Double = 2 * 3600
    /// Keep the Mac awake for a send at most this far ahead.
    public static let awakeAhead: Double = 30 * 60
    static let keepDays: Double = 90

    /// "06:30" → 390.
    public static func minutes(_ s: String) -> Int? {
        let p = s.split(separator: ":")
        guard p.count == 2, let h = Int(p[0]), let m = Int(p[1]), (0..<24).contains(h), (0..<60).contains(m) else { return nil }
        return h * 60 + m
    }

    public static func hhmm(_ minutes: Int) -> String { String(format: "%02d:%02d", minutes / 60, minutes % 60) }

    // MARK: - Learning the start (smart mode)

    public enum Learned: Equatable, Sendable {
        /// Fewer than 3 dates of this weekday in the data.
        case learning(have: Int)
        /// Usual start (minutes after midnight), from k of the last m dates, earliest and latest.
        case learned(minute: Int, k: Int, m: Int, lo: Int, hi: Int)
        /// Usually no start on this weekday (a weekend, a day off).
        case off(k: Int, m: Int)
    }

    /// weekday (1 = Sunday) → what the starts say. A day runs 04:00 to 04:00; its start is its first start line
    /// between 04:00 and 14:00. Per weekday the last 6 dates before today inside the data range count.
    public static func learn(starts: [Double], since: Double?, now: Double, cal: Calendar) -> [Int: Learned] {
        var firstOfDay: [Double: Int] = [:]   // day start epoch → minute
        for t in starts {
            let d = Date(timeIntervalSince1970: t)
            let c = cal.dateComponents([.hour, .minute], from: d)
            guard let h = c.hour, let m = c.minute, (4..<14).contains(h) else { continue }
            let day = cal.startOfDay(for: d).timeIntervalSince1970
            let minute = h * 60 + m
            if firstOfDay[day].map({ minute < $0 }) ?? true { firstOfDay[day] = minute }
        }
        let rangeStart = ([since].compactMap { $0 } + starts).min().map { cal.startOfDay(for: Date(timeIntervalSince1970: $0)) }
        let today = cal.startOfDay(for: Date(timeIntervalSince1970: now - 4 * 3600))
        var out: [Int: Learned] = [:]
        for w in 1...7 { out[w] = .learning(have: 0) }
        guard let rangeStart else { return out }
        var byWeekday: [Int: [Date]] = [:]
        var d = cal.date(byAdding: .day, value: -1, to: today)!
        while d >= rangeStart, byWeekday.values.map(\.count).reduce(0, +) < 42 {
            let w = cal.component(.weekday, from: d)
            if byWeekday[w, default: []].count < 6 { byWeekday[w, default: []].append(d) }
            d = cal.date(byAdding: .day, value: -1, to: d)!
        }
        for (w, dates) in byWeekday {
            let m = dates.count
            let found = dates.compactMap { firstOfDay[$0.timeIntervalSince1970] }.sorted()
            let k = found.count
            if m < 3 { out[w] = .learning(have: m) }
            else if Double(k) >= max(2, Double(m) / 2) {
                let median = k % 2 == 1 ? found[k / 2] : (found[k / 2 - 1] + found[k / 2]) / 2
                out[w] = .learned(minute: median, k: k, m: m, lo: found.first!, hi: found.last!)
            } else { out[w] = .off(k: k, m: m) }
        }
        return out
    }

    // MARK: - Planned slots

    /// A planned local send `p` and the usual start `s` it is for (`p` + lead).
    public struct Slot: Equatable, Sendable { public var p: Double; public var s: Double }

    /// Planned local slots and scheduled-job times from yesterday to the day after tomorrow.
    public static func slots(_ e: WarmupEffective, learned: [Int: Learned], now: Double, cal: Calendar) -> (local: [Slot], cloud: [Double]) {
        var local: [Slot] = [], cloud: [Double] = []
        let today = cal.startOfDay(for: Date(timeIntervalSince1970: now))
        func at(_ day: Date, _ minute: Int) -> Double? {
            cal.date(bySettingHour: minute / 60, minute: minute % 60, second: 0, of: day)?.timeIntervalSince1970
        }
        for offset in -1...2 {
            guard let day = cal.date(byAdding: .day, value: offset, to: today) else { continue }
            let w = cal.component(.weekday, from: day)
            if e.local {
                if e.mode == "fixed" {
                    if let t = e.time, e.days?.contains(w) ?? true, let p = at(day, t) { local.append(Slot(p: p, s: p + Double(e.lead) * 60)) }
                } else {
                    switch learned[w] ?? .learning(have: 0) {
                    case .learned(let minute, _, _, _, _):
                        if let s = at(day, minute) { local.append(Slot(p: s - Double(e.lead) * 60, s: s)) }
                    case .learning:
                        if let t = e.time, let p = at(day, t) { local.append(Slot(p: p, s: p + Double(e.lead) * 60)) }
                    case .off: break
                    }
                }
            }
            if e.delivery != "local", let t = e.scheduledTime, e.scheduledDays?.contains(w) ?? true, let c = at(day, t) { cloud.append(c) }
        }
        return (local.sorted { $0.p < $1.p }, cloud.sorted())
    }

    // MARK: - The rule

    public enum WindowState: Equatable, Sendable {
        case closed
        /// Open until then (reset + slack).
        case open(until: Double)
        /// A session reported no 5-hour window: maybe open, at most until then (sample + 5 h + slack).
        case unknown(until: Double)
    }

    /// The 5-hour window as far as anything says. A status-line sample with no `five_hour` is unknown, not closed
    /// (seen live while a busy session's window was open at 0%); a window open then has ended 5 h after the sample.
    public static func windowState(_ l: ProfileLimits?, state: WarmupState.Profile, now: Double, slack: Double) -> WindowState {
        var until: Double?
        var unknown: Double?
        if let p = state.previewUntil, p > now { until = p }
        // Our own verified send: still open even if a later sample lost the window.
        if let r = state.sends.last(where: { $0.result == "started" || $0.result == "open" })?.resetsAt, r + slack > now { until = max(until ?? 0, r + slack) }
        if let l {
            if let five = l.fiveHour {
                if let r = five.resetsAt { if r + slack > now { until = max(until ?? 0, r + slack) } }
                else { unknown = l.sampledAt + window + slack }
            } else if l.session != nil {
                unknown = l.sampledAt + window + slack
            }
        }
        if let until { return .open(until: until) }
        if let u = unknown, u > now { return .unknown(until: u) }
        return .closed
    }

    public struct Facts: Sendable {
        public var now: Double
        public var paused = false
        /// The weekly (7-day) percentage (0 once its window reset; nil = never sampled), and this profile's park threshold.
        public var weekly: Double?
        public var park: Double = 97
        public var window: WindowState = .closed
        /// A live session on this profile is busy.
        public var busyHere = false
        /// Some Claude session is busy or a prompt came in the last 2 h.
        public var active = false
        public var state = WarmupState.Profile()
        public var local: [Slot] = []
        public var cloud: [Double] = []
        /// Two planned sends in a row with no prompt since: planned sends pause until the next prompt.
        public var vacation = false
        public init(now: Double) { self.now = now }
    }

    public enum Verdict: Equatable, Sendable {
        /// trigger: planned | reset
        case send(trigger: String, why: String)
        case wait(until: Double, why: String)
        case skip(String)
    }

    /// The next planned slot after `t` that a new window must not cover: a local planned send (when on) or the
    /// scheduled job.
    static func nextPlanned(_ f: Facts, _ e: WarmupEffective, after t: Double) -> Double? {
        ((e.local && !f.vacation ? f.local.map(\.p) : []) + (e.cloud ? f.cloud : [])).filter { $0 > t }.min()
    }

    static func trigger(_ e: WarmupEffective, _ f: Facts, at t: Double) -> (String, String)? {
        if e.local, !f.vacation, let slot = f.local.first(where: { $0.p <= t && t < $0.s + 3600 }), (f.state.lastPlanned ?? 0) < slot.p {
            return ("planned", "planned start, \(Int(e.lead)) min before \(clock(slot.s, now: f.now))")
        }
        if e.follows, f.active, !(nextPlanned(f, e, after: t).map { $0 < t + window } ?? false) {
            return ("reset", "a window reset while you work")
        }
        return nil
    }

    /// Guards (all must pass), then one trigger. Pure: the clock and all state come in `f`.
    public static func decide(_ e: WarmupEffective, _ f: Facts, gateway: Bool = false) -> Verdict {
        let now = f.now
        guard !gateway else { return .skip("API-key profile, no 5-hour window") }
        guard e.enabled else { return .skip("off") }
        if let why = accountBlock(f) { return .skip(why) }
        if let d = f.state.disabledUntil, d > now { return .skip("\(f.state.disabledWhy ?? "off for now") until \(clock(d, now: now))") }
        switch f.window {
        case .open(let until):
            let why = "window open until \(clock(until, now: now))"
            return trigger(e, f, at: until).map { .wait(until: until, why: "\(why), then \($0.1)") } ?? .skip(why)
        case .unknown(let until):
            let why = "window unknown (a session reported none) until \(clock(until, now: now))"
            return trigger(e, f, at: until).map { .wait(until: until, why: "\(why), then \($0.1)") } ?? .skip(why)
        case .closed: break
        }
        if f.busyHere { return .skip("a session on it is busy; its next request opens the window") }
        if f.state.sends(within: 86400, now: now) >= min(e.maxPerDay, hardCap) { return .skip("\(e.maxPerDay) sends in the last 24 h") }
        if let b = f.state.backoffUntil, b > now { return .wait(until: b, why: "retry after a failed send") }
        if let (t, why) = trigger(e, f, at: now) {
            // shortcut: the limit store keeps no reply status, so any weekly sample will do; the usage refresh makes one.
            guard f.weekly != nil else { return .skip("no weekly usage sample yet") }
            return .send(trigger: t, why: why)
        }
        if e.local, !f.vacation, let p = f.local.map(\.p).filter({ $0 > now }).min() { return .wait(until: p, why: "planned send at \(clock(p, now: now))") }
        if e.local, f.vacation { return .skip("planned sends paused: two unused mornings (resumes at your next prompt)") }
        return .skip("nothing planned")
    }

    /// The account guards `decide` and `warmup now` share: auto-paused, profile paused, weekly at the park threshold.
    static func accountBlock(_ f: Facts) -> String? {
        if let why = f.state.autoPaused { return "auto-paused: \(why)" }
        if f.paused { return "profile paused" }
        if let w = f.weekly, w >= f.park { return "weekly limit \(Int(w.rounded()))%" }
        return nil
    }

    /// Two planned sends on different days, both working, and no prompt since the earlier one.
    public static func vacation(_ s: WarmupState.Profile, lastPrompt: Double?, cal: Calendar) -> Bool {
        let planned = s.sends.filter { $0.trigger == "planned" && $0.success }
        guard planned.count >= 2 else { return false }
        let a = planned[planned.count - 2], b = planned[planned.count - 1]
        guard !cal.isDate(Date(timeIntervalSince1970: a.t), inSameDayAs: Date(timeIntervalSince1970: b.t)) else { return false }
        return (lastPrompt ?? 0) < a.t
    }

    /// Self-check: a session sample at least 10 minutes after a verified send, taken before that window's end, must
    /// show the same reset. Two that don't → auto-pause (the day Anthropic meters `claude -p` apart). Returns the
    /// auto-pause reason when it just happened.
    public static func selfCheck(_ s: inout WarmupState.Profile, sample l: ProfileLimits?) -> String? {
        guard let l, l.session != nil, let i = s.sends.lastIndex(where: { $0.result == "started" }), s.sends[i].checked == nil,
              let r = s.sends[i].resetsAt, l.sampledAt >= s.sends[i].t + 600, l.sampledAt < r, let seen = l.fiveHour?.resetsAt else { return nil }
        if abs(seen - r) > Alerts.windowTolerance {
            s.sends[i].checked = false
            s.mismatches += 1
            if s.mismatches >= 2, s.autoPaused == nil {
                s.autoPaused = "a later session showed another 5-hour window twice, so the pings no longer seem to start one"
                return s.autoPaused
            }
        } else {
            s.sends[i].checked = true
            s.mismatches = 0
        }
        return nil
    }

    /// For delivery scheduled / both: did the last scheduled slot start a window? (`matched`, `other`, `not seen`.)
    public static func scheduledCheck(cloud: [Double], sample l: ProfileLimits?, now: Double) -> String? {
        guard let c = cloud.filter({ $0 <= now && now - $0 < 86400 }).max() else { return nil }
        guard let l, let r = l.fiveHour?.resetsAt, l.sampledAt >= c else { return "scheduled \(clock(c, now: now)): not seen yet (no usage sample since)" }
        let start = r - window
        if abs(start - c) <= 600 { return "scheduled \(clock(c, now: now)): matched (window began \(clock(start, now: now)))" }
        if l.sampledAt < c + window { return "scheduled \(clock(c, now: now)): window began \(clock(start, now: now)), not at the scheduled time" }
        return "scheduled \(clock(c, now: now)): not seen yet (no usage sample inside that window)"
    }

    public static func clock(_ t: Double, now: Double) -> String { ProfileLimits.clock(t, now: now) }

    // MARK: - Activity (smart mode's signal)

    /// A prompt arrived: touch `activity`; an interactive one 3 h or more after the previous prompt is a start
    /// (`warmup-starts.jsonl`, 90 days). Only while warm-up is on; no prompt text, folder or session id.
    /// `profile`: the session's; an API-key profile's prompts are not activity.
    public static func recordPrompt(env: HopperEnvironment, interactive: Bool, profile: String? = nil, now: Double = Date().timeIntervalSince1970) {
        let c = HopperConfig.load(env.paths)
        guard c.warmupOn, !(profile.flatMap(c.profile(named:))?.isGateway ?? false) else { return }
        let prev = lastPrompt(env.paths)
        FileIO.touch(env.paths.warmupActivity)
        guard interactive, prev.map({ now - $0 >= quietGap }) ?? true else { return }
        let kept = starts(env.paths).filter { now - $0 < keepDays * 86400 } + [now]
        try? FileIO.write(kept.map { "{\"t\":\(Int($0))}\n" }.joined(), to: env.paths.warmupStarts)
    }

    public static func lastPrompt(_ paths: StatePaths) -> Double? {
        ((try? FileManager.default.attributesOfItem(atPath: paths.warmupActivity.path))?[.modificationDate] as? Date)?.timeIntervalSince1970
    }

    public static func starts(_ paths: StatePaths) -> [Double] {
        (FileIO.readString(paths.warmupStarts) ?? "").split(separator: "\n").compactMap { (FileIO.jsonObject(Data($0.utf8))?["t"] as? NSNumber)?.doubleValue }
    }

    /// `warmup forget`: the learned start times and the activity marker.
    public static func forget(_ paths: StatePaths) {
        FileIO.remove(paths.warmupStarts)
        FileIO.remove(paths.warmupActivity)
        var s = WarmupState.load(paths)
        s.since = nil
        s.save(paths)
    }

    // MARK: - Reading the state dir

    /// Everything `decide` needs for every profile, from the state dir.
    public struct Context {
        public var config: HopperConfig
        public var state: WarmupState
        public var limits: [String: ProfileLimits]
        public var learned: [Int: Learned]
        public var lastPrompt: Double?
        var busyProfiles: Set<String>
        var anyBusy: Bool
        public var now: Double
        var slack: Double
        var cal: Calendar

        public static func load(_ env: HopperEnvironment, now: Double, cal: Calendar = .current) -> Context {
            let config = HopperConfig.load(env.paths)
            let state = WarmupState.load(env.paths)
            let live = Sessions.live(env.paths)
            let claude = Set(config.profiles.filter { !$0.isGateway }.map(\.name))
            let busy = Set(live.filter(\.busy).map(\.record.profile))
            return Context(config: config, state: state, limits: LimitStore.all(config, env.paths),
                           learned: learn(starts: Warmup.starts(env.paths), since: state.since, now: now, cal: cal), lastPrompt: Warmup.lastPrompt(env.paths),
                           busyProfiles: busy, anyBusy: !busy.intersection(claude).isEmpty, now: now, slack: env.resetSlack, cal: cal)
        }

        public func facts(_ p: Profile) -> Facts {
            let e = config.warmup(for: p)
            var f = Facts(now: now)
            var ps = state.profiles[p.name] ?? WarmupState.Profile()
            // A preview's would-be window means nothing once preview is off.
            if !e.dryRun { ps.previewUntil = nil }
            f.paused = p.isPaused(now: now)
            // An expired weekly window has reset: 0%. nil only when the profile never had a weekly sample.
            f.weekly = limits[p.name]?.sevenDay.map { $0.isLive(now: now) ? $0.usedPercentage : 0 }
            f.park = config.hard(p.name)
            f.window = windowState(limits[p.name], state: ps, now: now, slack: slack)
            f.busyHere = busyProfiles.contains(p.name)
            f.active = anyBusy || lastPrompt.map { now - $0 < activeFor } ?? false
            f.state = ps
            (f.local, f.cloud) = slots(e, learned: learned, now: now, cal: cal)
            f.vacation = vacation(ps, lastPrompt: lastPrompt, cal: cal)
            return f
        }

        public func verdict(_ p: Profile) -> Verdict { decide(config.warmup(for: p), facts(p), gateway: p.isGateway) }
    }

    // MARK: - The tick

    public struct Row: Codable, Equatable, Sendable {
        public var profile: String
        public var enabled: Bool
        public var delivery: String
        /// send | wait | skip
        public var verdict: String
        public var why: String
        public var until: Double?
        public var scheduled: String?
        /// The cloud job `warmup cloud create` made, and its HH:MM (shown even while warm-up is off).
        public var cloudJob: String?
        public var cloudTime: String?
    }

    public static func row(_ ctx: Context, _ p: Profile) -> Row {
        let e = ctx.config.warmup(for: p), f = ctx.facts(p)
        let v = decide(e, f, gateway: p.isGateway)
        let sched = e.enabled && e.cloud ? scheduledCheck(cloud: f.cloud, sample: ctx.limits[p.name], now: ctx.now) : nil
        var r: Row
        switch v {
        case .send(let t, let why): r = Row(profile: p.name, enabled: e.enabled, delivery: e.delivery, verdict: "send", why: "\(t): \(why)", scheduled: sched)
        case .wait(let u, let why): r = Row(profile: p.name, enabled: e.enabled, delivery: e.delivery, verdict: "wait", why: why, until: u, scheduled: sched)
        case .skip(let why): r = Row(profile: p.name, enabled: e.enabled, delivery: e.delivery, verdict: "skip", why: why, scheduled: sched)
        }
        r.cloudJob = p.warmup?.cloudJobId
        r.cloudTime = r.cloudJob != nil ? e.scheduledTime.map(hhmm) : nil
        return r
    }

    /// The earliest send some profile waits for within `awakeAhead`, for profiles with keep-awake on. nil = none.
    public static func awakeUntil(_ ctx: Context) -> Double? {
        ctx.config.profiles.compactMap { p -> Double? in
            guard ctx.config.warmup(for: p).keepAwake, case .wait(let u, _) = ctx.verdict(p), u - ctx.now <= awakeAhead else { return nil }
            return u
        }.min()
    }

    /// Automatic usage refresh gate: a warm-up profile whose window is not open is not probed while a new window
    /// would still be open at the next planned slot (the probe would take that slot).
    public static func gateProbes(_ ps: [Profile], env: HopperEnvironment, now: Double = Date().timeIntervalSince1970, cal: Calendar = .current) -> [Profile] {
        let config = HopperConfig.load(env.paths)
        guard config.warmupOn else { return ps }
        let ctx = Context.load(env, now: now, cal: cal)
        return ps.filter { p in
            let e = config.warmup(for: p)
            guard e.enabled else { return true }
            let f = ctx.facts(p)
            if case .open = f.window { return true }
            return !(nextPlanned(f, e, after: now).map { $0 < now + window } ?? false)
        }
    }

    public struct TickResult: Sendable {
        public var lines: [String] = []
        /// Keep the Mac awake until then (a send is due within 30 minutes).
        public var awakeUntil: Double?
    }

    /// One pass: sends what is due, one profile at a time. `force`: `warmup now <profile>` (refused while its window
    /// is open, the profile is paused or auto-paused, its weekly window is at the park threshold, it is off for a
    /// while (not logged in, no 5-hour window) or it runs on extra usage). Under a file lock; a pass already running elsewhere makes this one a no-op.
    public static func tick(env: HopperEnvironment, stop: Terminator, now: Double = Date().timeIntervalSince1970, force: String? = nil,
                            source: String = "engine", cal: Calendar = .current) -> TickResult {
        let env = Gateway.markingCallerToken(env)
        var out = TickResult()
        guard let fd = lock(env.paths) else { out.lines = ["another warm-up pass is running"]; return out }
        defer { close(fd) }
        var ctx = Context.load(env, now: now, cal: cal)
        guard ctx.config.warmupOn || force != nil else { return out }
        // Sends go one by one (up to a minute each): each is verified against its own start time.
        let real0 = Date().timeIntervalSince1970
        if ctx.state.since == nil { ctx.state.since = now }
        for p in ctx.config.profiles where !p.isGateway {
            if stop.requested { break }
            var ps = ctx.state.profiles[p.name] ?? WarmupState.Profile()
            if let why = selfCheck(&ps, sample: ctx.limits[p.name]) {
                EventLog.append(HopperEvent(type: "warmup", to: p.name, trigger: "self-check", source: source, detail: "auto-paused: \(why)"), env.paths)
                Alerts.warmup(p.name, title: "Warm-up paused on \(ctx.config.display(p.name))", body: "Warm-up paused itself: \(why). Turn it back on with: sessionhopper warmup on \(p.name)", env: env, now: now)
            }
            ctx.state.profiles[p.name] = ps
            let trigger: String, why: String
            if let force {
                guard force == p.name else { continue }
                if case .open(let u) = ctx.facts(p).window { out.lines.append("\(p.name): refused, its window is open until \(clock(u, now: now))"); continue }
                let off = ps.disabledUntil.flatMap { $0 > now ? "\(ps.disabledWhy ?? "off for now") until \(clock($0, now: now))" : nil }
                if let why = accountBlock(ctx.facts(p)) ?? off ?? (Policy.load(ctx.config, env.paths, now: now).onExtra(p) ? "it runs on extra usage" : nil) {
                    out.lines.append("\(p.name): refused, \(why)"); continue
                }
                if ps.sends(within: 86400, now: now) >= hardCap { out.lines.append("\(p.name): refused, \(hardCap) sends in the last 24 h"); continue }
                (trigger, why) = ("manual", "asked for")
            } else {
                guard case .send(let t, let w) = ctx.verdict(p) else { continue }
                (trigger, why) = (t, w)
            }
            let line = send(p, trigger: trigger, why: why, ctx: &ctx, env: env, stop: stop,
                            now: now + max(0, Date().timeIntervalSince1970 - real0), source: source)
            out.lines.append("\(p.name): \(line)")
            ctx.state.save(env.paths)
        }
        ctx.state.save(env.paths)
        // The window just sent shows as open on the next read.
        out.awakeUntil = awakeUntil(Context.load(env, now: now, cal: cal))
        return out
    }

    static func lock(_ paths: StatePaths) -> Int32? {
        try? FileManager.default.createDirectory(at: paths.root, withIntermediateDirectories: true)
        let fd = open(paths.root.appendingPathComponent(".warmup.lock").path, O_RDWR | O_CREAT, 0o600)
        guard fd >= 0 else { return nil }
        if flock(fd, LOCK_EX | LOCK_NB) != 0 { close(fd); return nil }
        return fd
    }

    /// Sends (or previews) one ping, verifies it from the reply and records the result.
    static func send(_ p: Profile, trigger: String, why: String, ctx: inout Context, env: HopperEnvironment, stop: Terminator,
                     now: Double, source: String) -> String {
        let e = ctx.config.warmup(for: p)
        var ps = ctx.state.profiles[p.name] ?? WarmupState.Profile()
        var rec = WarmupState.Send(t: now, trigger: trigger, result: "failed")
        let detail: String
        if e.dryRun {
            rec.result = "preview"
            ps.previewUntil = floor(now / 600) * 600 + window
            detail = "preview: would send (\(why))"
        } else {
            let a = UsageRefresh.probe(p, env: env, stop: stop)
            (rec, detail) = verify(a, rec: rec, now: now)
            switch rec.result {
            case "started", "open": ps.failures = 0; ps.backoffUntil = nil
            case "login": ps.disabledUntil = now + 6 * 3600; ps.disabledWhy = "not logged in"
            case "no-window": ps.disabledUntil = now + 86400; ps.disabledWhy = "no 5-hour window on this account"
            case "rejected": ps.backoffUntil = now + 3600
            case "overage":
                ps.autoPaused = "a ping ran on extra usage"
                Alerts.warmup(p.name, title: "Warm-up paused on \(ctx.config.display(p.name))", body: "Warm-up paused itself: \(ps.autoPaused!). Turn it back on with: sessionhopper warmup on \(p.name)", env: env, now: now)
            default:
                ps.failures += 1
                ps.backoffUntil = now + [300.0, 900, 3600][min(ps.failures, 3) - 1]
            }
        }
        ps.sends = Array((ps.sends + [rec]).suffix(40))
        ctx.state.profiles[p.name] = ps
        EventLog.append(HopperEvent(type: "warmup", to: p.name, trigger: trigger, source: source, detail: detail), env.paths)
        if rec.result == "started" {
            Alerts.warmup(p.name, title: "Warm-up: \(ctx.config.display(p.name))", body: "\(ctx.config.display(p.name)): \(detail).", env: env, now: now)
        }
        return detail
    }

    /// A send "started the window" only when the event was allowed, the run succeeded and the reply's 5-hour reset
    /// lies between now + 4 h 30 m and now + 5 h + 60 s. A nearer reset: already open (started elsewhere).
    /// A reply on extra usage is never a start: `send` auto-pauses the profile.
    public static func verify(_ a: OneShot.Attempt, rec: WarmupState.Send, now: Double) -> (WarmupState.Send, String) {
        var rec = rec
        if a.overage {
            rec.result = "overage"
            rec.resetsAt = a.limits?.fiveHour?.resetsAt
            return (rec, "not a start: the reply shows extra usage in use")
        }
        if a.rejected != nil || a.status == "rejected" {
            rec.result = "rejected"
            return (rec, "refused: the account is at a limit (\(a.rejected?.type ?? "rejected"))")
        }
        guard let l = a.limits else {
            let login = OneShot.classify(a, now: now) == .login
            rec.result = login ? "login" : "failed"
            return (rec, login ? "not logged in" : "no usage in the reply (exit \(a.exit))")
        }
        guard let r = l.fiveHour?.resetsAt else { rec.result = "no-window"; return (rec, "no 5-hour window in the reply") }
        rec.resetsAt = r
        guard !a.isError, a.resultLine != nil else { rec.result = "failed"; return (rec, "the run failed (exit \(a.exit))") }
        if r >= now + window - 1800, r <= now + window + 60 {
            rec.result = "started"
            return (rec, "started the window until \(clock(r, now: now))")
        }
        rec.result = "open"
        return (rec, "already open until \(clock(r, now: now))")
    }
}

extension Warmup {
    static let weekdayNames = ["sun", "mon", "tue", "wed", "thu", "fri", "sat"]

    /// "sun,mon,fri" or "1,2" → [1, 2, 6]; "all" → nil (every day). Throws on anything else.
    public static func parseDays(_ s: String) throws -> [Int]? {
        if s == "all" { return nil }
        return try s.split(separator: ",").map { part in
            let t = part.trimmingCharacters(in: .whitespaces).lowercased()
            if let n = Int(t), (1...7).contains(n) { return n }
            guard let i = weekdayNames.firstIndex(where: { t.hasPrefix($0) }) else { throw HopperError("days: sun,mon,… or all (not \(part))") }
            return i + 1
        }
    }

    public static func dayList(_ days: Set<Int>?) -> String {
        guard let days, days.count < 7 else { return "every day" }
        return days.sorted().map { weekdayNames[$0 - 1].capitalized }.joined(separator: ",")
    }

    /// "on · smart, 2 h before your usual start · also when a window resets while you work · delivery local".
    public static func summary(_ e: WarmupEffective) -> String {
        var parts = [e.enabled ? "on" : "off"]
        let lead = e.lead % 60 == 0 ? "\(e.lead / 60) h" : "\(e.lead) min"
        if e.local {
            parts.append(e.mode == "fixed" ? "fixed, \(e.time.map(hhmm) ?? "no time set") \(dayList(e.days))"
                         : "smart, \(lead) before your usual start" + (e.time.map { " (\(hhmm($0)) while learning)" } ?? ""))
        }
        if e.delivery != "local" {
            parts.append("scheduled job \(e.scheduledTime.map(hhmm) ?? "time not set") \(dayList(e.scheduledDays))" + (e.delivery == "both" ? " and local" : ""))
        }
        parts.append("delivery \(e.delivery)")
        if e.follows { parts.append("also when a window resets while you work") }
        if e.dryRun { parts.append("preview only") }
        parts.append("max \(e.maxPerDay)/day")
        return parts.joined(separator: " · ")
    }

    /// "Sun 08:50 (5 of 6, 08:31-09:20)", "Wed learning (2 so far, using 07:00)", "Sat off".
    public static func describe(_ learned: [Int: Learned], fallback: Int?) -> [String] {
        (1...7).map { w in
            let d = weekdayNames[w - 1].capitalized
            switch learned[w] ?? .learning(have: 0) {
            case .learned(let m, let k, let n, let lo, let hi): return "\(d) \(hhmm(m)) (\(k) of \(n), \(hhmm(lo))-\(hhmm(hi)))"
            case .learning(let have): return "\(d) learning (\(have) so far\(fallback.map { ", using \(hhmm($0))" } ?? ", no send"))"
            case .off: return "\(d) off"
            }
        }
    }
}
