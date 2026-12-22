import Foundation

/// What the supervisor should do about the profile a session runs on.
public enum Decision: Equatable, Sendable {
    case none
    /// Ask the user (default): another profile has room.
    case suggest(to: String, percent: Double)
    /// Opt-in "move without asking": queue the move for the next turn end.
    case autoMove(to: String, percent: Double)
    /// Past the hard threshold with nowhere to move (or moving not allowed): end at the next turn end.
    case park(percent: Double)
}

/// Where a session can run: a profile's plan, or past its park threshold the account's paid extra usage
/// (Claude profiles that allow it, `Policy.allowsExtra`). Both sit on one priority scale with API-key profiles.
public struct Slot: Equatable, Sendable {
    public var profile: Profile
    public var extra: Bool
    public init(_ profile: Profile, extra: Bool) { self.profile = profile; self.extra = extra }
    public var name: String { profile.name }
}

/// Pure threshold logic. Usage is only what Claude Code's own status line reported; a profile with
/// no sample, or whose windows all reset since, is "unknown" and counts as having room.
public struct Policy: Sendable {
    public var config: HopperConfig
    public var limits: [String: ProfileLimits]
    public var now: Double
    /// Profiles whose extra usage ran out, until when (`ExtraStore`).
    public var extraSpent: [String: Double]
    /// Claude profiles that are not logged in (`LoginStore`): never picked, whatever their usage.
    public var signedOut: Set<String>

    public init(config: HopperConfig, limits: [String: ProfileLimits], now: Double, extraSpent: [String: Double] = [:], signedOut: Set<String> = []) {
        self.config = config
        self.limits = limits
        self.now = now
        self.extraSpent = extraSpent
        self.signedOut = signedOut
    }

    /// Everything the engine knows right now, from the state dir.
    public static func load(_ config: HopperConfig, _ paths: StatePaths, now: Double) -> Policy {
        Policy(config: config, limits: LimitStore.all(config, paths), now: now, extraSpent: ExtraStore.all(config, paths, now: now),
               signedOut: LoginStore.all(config, paths))
    }

    /// A paused profile counts as full (100%): nothing lands there and its sessions move off at turn end.
    public func percent(_ profile: String) -> Double? {
        paused(profile) ? 100 : limits[profile]?.percent(now: now)
    }

    public func paused(_ profile: String) -> Bool { config.profile(named: profile)?.isPaused(now: now) ?? false }

    /// The profile's weekly window is at or above its weekly block threshold and has not reset: the profile is held,
    /// never picked until `resetsAt` (nil = reset time unknown). nil = not held (off, below, no sample, or reset since).
    public func weeklyHold(_ profile: String) -> (percent: Double, threshold: Double, resetsAt: Double?)? {
        guard let t = config.weeklyBlock(profile), let w = limits[profile]?.sevenDay, w.isLive(now: now), w.usedPercentage >= t else { return nil }
        return (w.usedPercentage, t, w.resetsAt)
    }

    /// "Held: weekly 92% ≥ 90% · resets Tue 01:06" while the profile is held, else nil.
    public func holdNote(_ profile: String) -> String? {
        weeklyHold(profile).map { h in
            "Held: weekly \(Int(h.percent.rounded()))% ≥ \(Int(h.threshold.rounded()))%" + (h.resetsAt.map { " · resets \(ProfileLimits.clock($0, now: now))" } ?? "")
        }
    }

    func hasRoom(_ profile: String, under limit: Double) -> Bool { (percent(profile) ?? 0) < limit }

    /// First profile in `order` under `limit` (a profile's own threshold: `config.suggest` or `config.hard`).
    public func first(in order: [Profile], under limit: (String) -> Double, excluding: String? = nil) -> Profile? {
        order.first { $0.name != excluding && hasRoom($0.name, under: limit($0.name)) }
    }

    /// Lower is preferred. Unset: Claude profiles 1, gateway (pay-per-use) profiles 10, or 1 with `gateway order`.
    public func priority(_ p: Profile) -> Int { p.priority ?? (p.isGateway && config.gatewayUse != "order" ? 10 : 1) }

    /// Default priority of a profile's extra usage: after every plan, before API keys.
    public static let defaultExtraPriority = 5
    public func extraPriority(_ p: Profile) -> Int { p.extraPriority ?? Self.defaultExtraPriority }

    /// May a session keep running on this profile's paid extra usage past its park threshold? Per profile; a profile
    /// that never chose follows the global "park before paid usage" switch.
    public func allowsExtra(_ p: Profile) -> Bool { !p.isGateway && (p.extraUsage ?? !config.parkBeforePaid) }

    /// The profile's extra usage can take a session now: allowed, not paused, its plan is spent (park threshold
    /// reached) and its extra usage did not run out.
    public func extraRoom(_ p: Profile) -> Bool {
        allowsExtra(p) && !paused(p.name) && !hasRoom(p.name, under: config.hard(p.name)) && (extraSpent[p.name] ?? 0) <= now
    }

    /// A session on `p` is billed as extra usage now: the plan itself is spent (100%). Between the park threshold and
    /// 100% the session still runs on the plan; `extraRoom` only says where it would go from there.
    public func onExtra(_ p: Profile) -> Bool { extraRoom(p) && (percent(p.name) ?? 0) >= 100 }

    public func priority(_ s: Slot) -> Int { s.extra ? extraPriority(s.profile) : priority(s.profile) }

    func room(_ s: Slot, under limit: (String) -> Double) -> Bool { s.extra ? extraRoom(s.profile) : hasRoom(s.name, under: limit(s.name)) }

    /// What the policy may choose by itself: with `gateway manual`, gateways only when `order` holds nothing else.
    /// Profiles held at their weekly limit (`weeklyHold`) or not logged in (`signedOut`) are never chosen, so every pick,
    /// suggestion and go-back-up skips them.
    func automatic(_ order: [Profile]) -> [Profile] {
        let free = order.filter { weeklyHold($0.name) == nil && !signedOut.contains($0.name) }
        // The manual test looks at the whole order: with every Claude profile held, a gateway is still not chosen.
        guard config.gatewayUse == "manual", order.contains(where: { !$0.isGateway }) else { return free }
        return free.filter { !$0.isGateway }
    }

    /// With `gateway manual`, gateways leave `order` while `asked` (the order the user asked for, before any profile was
    /// dropped for a limit stop, a spent model or a failed login) holds a Claude profile: `automatic` reads an order of
    /// gateways only as "asked for", so dropping every Claude profile must never open an API-key profile by itself.
    /// `keep`: the profile the session already runs on, which the user chose.
    public static func manualFiltered(_ order: [Profile], asked: [Profile], gatewayUse: String, keep: String? = nil) -> [Profile] {
        guard gatewayUse == "manual", asked.contains(where: { !$0.isGateway }) else { return order }
        return order.filter { !$0.isGateway || $0.name == keep }
    }

    /// Every slot of `order`: each profile's plan, then the extra usage of those that allow it.
    public func slots(_ order: [Profile]) -> [Slot] {
        let auto = automatic(order)
        return auto.map { Slot($0, extra: false) } + auto.filter(allowsExtra).map { Slot($0, extra: true) }
    }

    /// Priority levels, best first; `order` kept inside each (plans before extra usage).
    func levels(_ order: [Profile]) -> [[Slot]] {
        Dictionary(grouping: slots(order), by: priority).sorted { $0.key < $1.key }.map(\.value)
    }

    /// Where to (re)start. The best priority level with room wins. Inside a level, `current` (the profile already in
    /// use) stays until it reaches the hard threshold, so profiles of equal priority never trade places early;
    /// otherwise order beats headroom, and a profile under the suggest threshold wins over one between the thresholds.
    public func pick(_ order: [Profile], excluding: String? = nil, current: String? = nil) -> Profile? {
        pickSlot(order, excluding: excluding, current: current)?.profile
    }

    /// `pick`, also telling whether it is the profile's extra usage.
    public func pickSlot(_ order: [Profile], excluding: String? = nil, current: String? = nil) -> Slot? {
        for level in levels(order) {
            if let cur = current, cur != excluding, let s = level.first(where: { $0.name == cur && room($0, under: config.hard) }) { return s }
            let others = level.filter { $0.name != excluding }
            if let s = others.first(where: { room($0, under: config.suggest) }) ?? others.first(where: { room($0, under: config.hard) }) { return s }
        }
        return nil
    }

    /// The order slots are used in, best first (for display): `(slot, priority)`.
    public func useOrder(_ order: [Profile]) -> [(slot: Slot, priority: Int)] {
        levels(order).joined().map { ($0, priority($0)) }
    }

    /// `to` sits at a better priority than where the session runs now: pay per use → a plan, a fallback account → a main one,
    /// extra usage → a plan. That is a "go back up" suggestion (reason `Suggestion.better`), not a usage warning.
    public func isBetter(_ to: String, than current: Profile, order: [Profile]) -> Bool {
        let here = Slot(current, extra: extraRoom(current))
        guard let best = levels(order).joined().filter({ $0.name == to }).map(priority).min() else { return false }
        return best < priority(here)
    }

    /// What the current slot is, in words, for a "better" suggestion.
    public func slotKind(_ current: Profile) -> String { current.isGateway ? "pay per use" : onExtra(current) ? "extra usage" : "fallback" }

    /// `held`: the user pinned this session to its profile; it is never parked or moved automatically.
    public func evaluate(current: Profile, order: [Profile], held: Bool) -> Decision {
        // Pinned to an API key that is paused to keep other sessions off it: the user's choice twice over, and no plan
        // limit to warn about. Not paused: a held session still hears that a plan has room again (it pays per use).
        if held, current.isGateway, paused(current.name) { return .none }
        // Paused by the user: move off like a full profile, asked or automatic per "move without asking"; park only
        // when nothing else has room. A held session stays.
        if !held, paused(current.name) {
            if let to = pick(order, excluding: current.name) { return config.autoMove ? .autoMove(to: to.name, percent: 100) : .suggest(to: to.name, percent: 100) }
            return config.parkBeforePaid ? .park(percent: 100) : .none
        }
        // Running on extra usage counts at the extra usage's priority.
        let here = Slot(current, extra: extraRoom(current))
        // A slot of better priority has room again: go back up (pay-per-use to Claude, a fallback account to the
        // main ones, extra usage to a plan or to better-placed extra usage).
        if let up = levels(order).joined().first(where: { $0.name != current.name && priority($0) < priority(here) && room($0, under: config.suggest) }) {
            let pct = percent(current.name) ?? 0
            return config.autoMove && !held ? .autoMove(to: up.name, percent: pct) : .suggest(to: up.name, percent: pct)
        }
        // Near the limit: another profile of the same priority. Lower levels only past the hard threshold (`pick`).
        let peers = automatic(order).filter { priority($0) == priority(current) }
        let roomy = first(in: peers, under: config.suggest, excluding: current.name)
        guard let pct = percent(current.name) else { return .none }
        if !held, pct >= config.hard(current.name) {
            // Its own extra usage is the best place left: stay, nothing to ask.
            let best = pickSlot(order, current: current.name)
            if here.extra, best?.name == current.name { return .none }
            if config.autoMove, let to = pick(order, excluding: current.name) {
                return .autoMove(to: to.name, percent: pct)
            }
            if !allowsExtra(current), config.parkBeforePaid || current.extraUsage == false { return .park(percent: pct) }
            // Not moving by itself: ask about the best place, extra usage elsewhere included.
            if roomy == nil, let to = best, to.name != current.name, !(here.extra && priority(to) >= priority(here)) {
                return .suggest(to: to.name, percent: pct)
            }
        }
        guard pct >= config.suggest(current.name), let to = roomy else { return .none }
        return config.autoMove && !held ? .autoMove(to: to.name, percent: pct) : .suggest(to: to.name, percent: pct)
    }

    /// `moveNowAtHard`: an automatic move or park past the hard threshold happens at once, not at the turn end.
    public func isUrgent(_ d: Decision, current: Profile) -> Bool {
        // A pause waits for the turn end, like a confirmed move.
        guard config.moveNowAtHard, !paused(current.name), let pct = percent(current.name), pct >= config.hard(current.name) else { return false }
        switch d {
        case .autoMove, .park: return true
        default: return false
        }
    }

    /// Profiles ahead of `chosen` in `order` that were passed over, with their usage ("work 5h 98% · resets 14:00").
    public func skipped(_ order: [Profile], before chosen: Profile) -> [String] {
        order.prefix { $0.name != chosen.name }.map { p in "\(p.name) \(signedOut.contains(p.name) ? "not logged in" : ProfileLimits.label(limits[p.name], now: now))" }
    }

    /// Every profile is full: the one whose windows reset first, and when. nil = none has a known reset.
    public func nextRoom(_ order: [Profile]) -> (profile: Profile, at: Double)? {
        order.compactMap { p -> (Profile, Double)? in
            // No reset frees a profile that is not logged in.
            if signedOut.contains(p.name) { return nil }
            let free = limits[p.name]?.freeAt(under: config.hard(p.name), now: now) ?? (paused(p.name) ? now : nil)
            guard var free else { return nil }
            // A held profile is not picked before its weekly window resets.
            if let h = weeklyHold(p.name) { guard let r = h.resetsAt else { return nil }; free = max(free, r) }
            // shortcut: "forever" has no end to wait for.
            if let until = config.profile(named: p.name)?.pausedUntil, until > now { return until >= Profile.pausedForever ? nil : (p, max(free, until)) }
            return (p, free)
        }
            .min { $0.1 < $1.1 }
    }
}
