import AppKit
import PadinaDesignSystem
import SessionHopperCore
import SwiftUI

/// Reads the engine's state directory every couple of seconds and writes through the same files the CLI uses.
@MainActor
final class AppModel: ObservableObject {
    @Published private(set) var snapshot: HopperSnapshot
    @Published private(set) var configReadProblem: String?
    @Published private var actionError: String?
    var lastError: String? {
        get { configReadProblem ?? actionError }
        set { actionError = newValue }
    }
    #if DEBUG
    /// Debug hook only (DebugHook.swift): sample suggestion cards in the menu-bar window, in memory, never saved.
    @Published var debugGroups: [SuggestionGroup] = []
    #endif
    let env: HopperEnvironment
    lazy var popupNotices = PopupNotices(root: env.paths.root)
    private var timer: Timer?
    private var staleTimer: Timer?
    @Published private(set) var refreshing = false
    /// Profile → last automatic refresh attempt, so one that never reports (logged out, offline) is not retried every 10 min.
    private var tried: [String: Double] = [:]

    init(env: HopperEnvironment, autoRefresh: Bool = true) {
        self.env = env
        var problem: String?
        let config = HopperConfig.load(env.paths, problem: &problem)
        snapshot = HopperSnapshot.load(env.paths, home: env.home, events: 200, config: config)
        configReadProblem = problem
        for event in snapshot.events where event.trigger == "cloud" || event.trigger == "cloud-interrupted" {
            if let name = event.to { cloudErrors[name] = event.trigger == "cloud-interrupted" ? event.detail : nil }
        }
        guard autoRefresh else { return }
        timer = Timer.scheduledTimer(withTimeInterval: 2, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated { self?.refresh() }
        }
        // Warm-up first: the stale refresh is gated so it cannot take a planned slot, and it waits while a tick runs.
        tickWarmup()
        refreshUsage(onlyStale: true)
        staleTimer = Timer.scheduledTimer(withTimeInterval: 600, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated { self?.refreshUsage(onlyStale: true) }
        }
        warmupTimer = Timer.scheduledTimer(withTimeInterval: 60, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated { self?.tickWarmup() }
        }
        refreshSpend()
        spendTimer = Timer.scheduledTimer(withTimeInterval: Spend.pollInterval, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated { self?.refreshSpend() }
        }
    }

    // MARK: Quit, including Sparkle and log-out

    private var closing = false
    private var quitReply: (() -> Void)?
    private var stopTimer: Timer?
    private var quitTimer: Timer?
    private var quitDeadlineReached = false
    private var skillInstall: Task<Void, Never>?
    private var cloudOperations: [String: (stop: Terminator, action: String)] = [:]

    /// Cap the wait at the shortest child timeout (30 s for plugin list; install steps get 120 s, cloud jobs 300 s).
    /// Reserve the last 5 s to drain Claude's cloud response and save any confirmed result.
    func requestTermination(wait: TimeInterval = 25, drain: TimeInterval = 5,
                            reply: @escaping () -> Void) -> NSApplication.TerminateReply {
        if quitReply != nil { return .terminateLater }
        closing = true
        guard !cloudOperations.isEmpty || skillInstall != nil || profileFileWriting else { return .terminateNow }
        quitReply = reply
        let stopTimer = Timer(timeInterval: wait, repeats: false) { [weak self] _ in
            MainActor.assumeIsolated {
                guard let self else { return }
                self.skillInstall?.cancel()
                for operation in self.cloudOperations.values { operation.stop.cancelChild() }
            }
        }
        let quitTimer = Timer(timeInterval: wait + drain, repeats: false) { [weak self] _ in
            MainActor.assumeIsolated {
                guard let self else { return }
                for (name, operation) in self.cloudOperations {
                    self.recordCloudInterruption(name, action: operation.action)
                }
                if self.skillInstall != nil {
                    EventLog.append(HopperEvent(type: "setup", source: "menu",
                                                detail: "Skill installation interrupted at quit. Open Setup to check which profiles have it."),
                                    self.env.paths)
                }
                self.quitDeadlineReached = true
                self.finishTerminationIfIdle()
            }
        }
        self.stopTimer = stopTimer
        self.quitTimer = quitTimer
        for timer in [stopTimer, quitTimer] {
            for mode in Self.quitRunLoopModes { RunLoop.main.add(timer, forMode: mode) }
        }
        return .terminateLater
    }

    // AppKit runs its modal event loop after .terminateLater. Deliver work completion there too.
    private nonisolated static let quitRunLoopModes: [RunLoop.Mode] = [.common, .modalPanel]

    private func finishTerminationIfIdle() {
        // A profile file transaction has no child to stop. Let it finish saving or rolling back.
        if !profileFileWriting, quitDeadlineReached || (cloudOperations.isEmpty && skillInstall == nil) {
            finishTermination()
        }
    }

    private func finishTermination() {
        guard let reply = quitReply else { return }
        quitReply = nil
        stopTimer?.invalidate()
        quitTimer?.invalidate()
        reply()
    }

    private func recordCloudInterruption(_ name: String, action: String, error: String? = nil) {
        let detail = "Cloud job \(action) did not finish cleanly before quit. Check claude.ai/code/routines before trying again."
            + (error.map { " \($0)" } ?? "")
        EventLog.append(HopperEvent(type: "warmup", to: name, trigger: "cloud-interrupted", source: "menu", detail: detail),
                        env.paths)
    }

    // MARK: API-key spend (opt-in)

    static let showSpendKey = "showApiKeySpend"
    /// Profile name → amount + period ("$1.23", "last 30 days"); kept only after a passing failure.
    @Published private(set) var spend: [String: Spend.Line] = [:]
    /// The same in USD (Anthropic: 30 days, OpenRouter: this month), for the tip card's "spend just went up" check.
    private(set) var spendUSD: [String: Double] = [:]
    /// Why the last check left some profile without a number; shown in Settings.
    @Published private(set) var spendErrors: [String] = []
    @Published private(set) var spendCheckedAt: Date?
    private var spendTimer: Timer?
    private var spendRunning = false
    /// Start of the last check (the poll and the 60 s floor count from it, so a slow check doesn't skip a tick).
    private var spendStartedAt: Date?
    /// A forced check asked for while one runs (Admin key saved or removed): run again when it ends.
    private var spendAgain = false

    private var showSpend: Bool { UserDefaults.standard.bool(forKey: Self.showSpendKey) }

    /// Reads spend when the user turned it on; `force` (Refresh, Settings) still waits 60 s between checks.
    /// `rerun`: a check already running runs again after it (an Admin key saved or removed); Refresh is dropped.
    func refreshSpend(force: Bool = false, rerun: Bool = false) {
        guard !closing else { return }
        guard showSpend else { spend = [:]; spendUSD = [:]; spendErrors = []; spendCheckedAt = nil; spendStartedAt = nil; return }
        let profiles = config.profiles.filter { $0.kind == Gateway.anthropic || $0.kind == Gateway.openRouter }
        if profiles.isEmpty { return }
        if spendRunning { spendAgain = spendAgain || rerun; return }
        if let last = spendStartedAt, Date().timeIntervalSince(last) < (force ? 60 : Spend.pollInterval - 30) { return }
        spendRunning = true
        spendStartedAt = Date()
        let env = env
        Task {
            let r = await SpendFetch.run(profiles, env: env)
            spendRunning = false
            guard showSpend else { refreshSpend(); return }  // turned off meanwhile: clear, don't show
            spend = r.texts.merging(spend.filter { r.keep.contains($0.key) }) { new, _ in new }
            spendUSD = r.usd.merging(spendUSD.filter { r.keep.contains($0.key) }) { new, _ in new }
            spendErrors = r.errors
            spendCheckedAt = Date()
            if spendAgain { spendAgain = false; spendStartedAt = nil; refreshSpend(force: true) }
        }
    }

    func setAdminKey(_ key: String?) {
        do {
            if let key { try Spend.storeAdminKey(key) } else { Spend.deleteAdminKey() }
            spendStartedAt = nil
            refreshSpend(force: true, rerun: true)
        } catch { lastError = "\(error)" }
    }

    /// Fresh usage from Claude itself (`UsageRefresh`): every Claude profile, or only those with no sample in 6 h.
    func refreshUsage(onlyStale: Bool = false) {
        guard !closing else { return }
        if !onlyStale { refreshSpend(force: true) }
        guard !refreshing, !warming else { return }
        let config = config, env = env
        let now = Date().timeIntervalSince1970
        let profiles = onlyStale ? Warmup.gateProbes(UsageRefresh.due(config, limits: snapshot.limits, tried: tried, now: now), env: env, now: now)
            : config.profiles
        guard !profiles.isEmpty else { return }
        for p in profiles { tried[p.name] = now }
        refreshing = true
        Task.detached {
            UsageRefresh.run(profiles, env: env, stop: Terminator(handleSignals: false))
            await MainActor.run { self.refreshing = false; self.refresh() }
        }
    }

    // MARK: Warm-up (opt-in)

    private var warmupTimer: Timer?
    /// Held while a warm-up send is due within 30 minutes, so idle sleep does not skip it (a closed lid still sleeps).
    private var awake: NSObjectProtocol?

    /// A warm-up pass runs. Its own flag, so the Refresh button does not flicker every minute; the two never overlap.
    private var warming = false

    /// One warm-up pass (`Warmup.tick`), off the main thread. Never at the same time as the usage refresh; a busy
    /// minute is simply skipped.
    func tickWarmup() {
        guard !closing else { return }
        guard config.warmupOn else { setAwake(nil); return }
        guard !refreshing, !warming else { return }
        warming = true
        let env = env
        Task.detached {
            let r = Warmup.tick(env: env, stop: Terminator(handleSignals: false))
            await MainActor.run { self.warming = false; self.setAwake(r.awakeUntil); self.refresh() }
        }
    }

    /// Profiles with a `warmup cloud` run going (a minute or more), and the last error per profile.
    @Published private(set) var cloudBusy: Set<String> = []
    @Published var cloudErrors: [String: String] = [:]

    /// Creates (`time` set) or turns off (`time` nil) a profile's claude.ai scheduled job, off the main thread.
    func cloudJob(_ name: String, time: Int?) {
        guard !closing, configReadProblem == nil, let p = config.profile(named: name), !cloudBusy.contains(name) else { return }
        let stop = Terminator(handleSignals: false)
        let action = time == nil ? "turn-off (\(p.warmup?.cloudJobId ?? "no stored ID"))" : "creation"
        cloudOperations[name] = (stop, action)
        cloudBusy.insert(name)
        cloudErrors[name] = nil
        let env = env
        Task.detached {
            var err: String?
            do {
                if let time {
                    _ = try CloudJob.create(p, time: time, days: nil, delivery: "both", replace: false, env: env, stop: stop, source: "menu")
                } else {
                    try CloudJob.off(p, env: env, stop: stop, source: "menu")
                }
            } catch { err = "\(error)" }
            let error = err
            RunLoop.main.perform(inModes: Self.quitRunLoopModes) {
                MainActor.assumeIsolated {
                    if self.quitReply != nil, let error { self.recordCloudInterruption(name, action: action, error: error) }
                    self.cloudOperations[name] = nil
                    self.cloudBusy.remove(name)
                    self.cloudErrors[name] = error
                    self.finishTerminationIfIdle()
                    if !self.closing { self.refresh() }
                }
            }
        }
    }

    private func setAwake(_ until: Double?) {
        if until != nil, awake == nil {
            awake = ProcessInfo.processInfo.beginActivity(options: .idleSystemSleepDisabled, reason: "Warm-up send due soon")
        } else if until == nil, let a = awake {
            ProcessInfo.processInfo.endActivity(a)
            awake = nil
        }
    }

    /// Set by the app (not in tests); told about every new snapshot.
    var notifier: Notifier?

    func refresh() {
        var problem: String?
        let config = HopperConfig.load(env.paths, problem: &problem)
        if configReadProblem != problem { configReadProblem = problem }
        let s = HopperSnapshot.load(env.paths, home: env.home, events: 200, config: config)
        if s != snapshot { snapshot = s }
        notifier?.update(s)
    }

    var config: HopperConfig { snapshot.config }

    // MARK: Actions (same file protocol as the CLI)

    func confirmMove(_ s: LiveSession, to: String? = nil) {
        act { _ = try Control.requestMove(session: s.record.session, to: to ?? s.suggestion?.to, now: false, source: "menu", env: env) }
        warnIfHeld(to ?? s.suggestion?.to)
    }

    /// Every live session not already on `to` moves there at its turn end (like Move on each one). Held sessions too:
    /// the user asked for it by name.
    func moveAll(to: String) {
        UsageData.count("moveAll")
        act {
            for s in snapshot.sessions where s.record.profile != to {
                _ = try Control.requestMove(session: s.record.session, to: to, now: false, source: "menu", env: env)
            }
        }
        warnIfHeld(to)
    }

    /// Every live session on `from` moves to `to` at its turn end.
    func moveAll(from: String, to: String) {
        UsageData.count("moveAll")
        act {
            for s in snapshot.sessions(on: from) {
                _ = try Control.requestMove(session: s.record.session, to: to, now: false, source: "menu", env: env)
            }
        }
        warnIfHeld(to)
    }

    /// A move the user chose by name goes ahead on an account held at its weekly limit; say so (a failed move keeps its error).
    private func warnIfHeld(_ to: String?) {
        guard lastError == nil, let to, let note = Policy(config: config, limits: snapshot.limits, now: snapshot.now).holdNote(to) else { return }
        lastError = "\(config.display(to)): \(note). The move goes ahead because you asked for it."
    }

    /// `spec`: as `Profile.pauseEnd` (`30m`, `forever`, `5h-reset`, …); nil = in use again.
    func pause(_ name: String, _ spec: String?) {
        let until = spec.flatMap { Profile.pauseEnd($0, limits: snapshot.limits[name], now: Date().timeIntervalSince1970) }
        if spec != nil, until == nil { lastError = "\(config.display(name)): no reset time known yet; refresh its usage first"; return }
        if spec != nil { UsageData.count("pause") }
        update { c in if let i = c.profiles.firstIndex(where: { $0.name == name }) { c.profiles[i].pausedUntil = until } }
    }

    func cancelMove(_ s: LiveSession) { act { _ = try Control.cancelMove(session: s.record.session, env: env) } }

    func notNow(_ s: LiveSession) { Control.dismiss(session: s.record.session, env: env); refresh() }

    // One answer for every session of a card (`SuggestionGroup`).
    func confirmMove(_ g: SuggestionGroup) {
        let notice = popupNotices.answer(g, .move, config: config)
        act(onFailure: { notice?.moveFailed(of: g.sessions.count) }) {
            for s in g.sessions {
                _ = try Control.requestMove(session: s.record.session, to: g.suggestion.to, now: false, source: "menu", env: env)
            }
        }
    }

    func notNow(_ g: SuggestionGroup) {
        popupNotices.answer(g, .notNow, config: config)
        dismissGroup(g)
    }

    private func dismissGroup(_ g: SuggestionGroup) {
        for s in g.sessions { Control.dismiss(session: s.record.session, env: env) }
        refresh()
    }

    func hold(_ g: SuggestionGroup) {
        popupNotices.answer(g, .hold, config: config)
        act { for s in g.sessions { try Control.setHold(session: s.record.session, on: true, env: env) } }
        dismissGroup(g)
    }

    func hold(_ s: LiveSession, on: Bool = true) { act { try Control.setHold(session: s.record.session, on: on, env: env) } }

    func setHoldAll(_ on: Bool) { act { try Control.setHold(session: nil, on: on, env: env) } }
    var holdAll: Bool { FileManager.default.fileExists(atPath: env.paths.holdAll.path) }

    func update(_ change: (inout HopperConfig) -> Void) {
        // The file, not what was read up to 2 s ago: a cloud job or the CLI may have saved since.
        var c = HopperConfig.load(env.paths)
        change(&c)
        act { try c.save(env.paths) }
    }

    func moveProfile(_ name: String, by delta: Int) {
        update { c in
            guard let i = c.profiles.firstIndex(where: { $0.name == name }) else { return }
            let j = min(max(i + delta, 0), c.profiles.count - 1)
            c.profiles.swapAt(i, j)
        }
    }

    /// Drag-to-reorder in Settings; the list order is the fallback order (same as `profiles order`).
    func moveProfiles(from source: IndexSet, to destination: Int) {
        update { $0.profiles.move(fromOffsets: source, toOffset: destination) }
    }

    // MARK: Profiles and logins

    /// Logged-in state per profile from `claude auth status` (nil = not checked or claude not found).
    @Published private(set) var loggedIn: [String: Bool] = [:]
    @Published private(set) var checkingLogins = false
    @Published private(set) var profileFileWriting = false

    func applyProfileFile(_ plan: ProfileImport.Plan) async throws -> ProfileImport.Result {
        let result = try await writeProfileFile { try ProfileImport.apply(plan, env: $0) }
        for profile in result.added { loggedIn[profile.name] = nil }
        return result
    }

    func undoProfileFile(_ plan: ProfileImport.Undo) async throws -> String? {
        let warning = try await writeProfileFile { try ProfileImport.undo(plan, env: $0) }
        loggedIn = loggedIn.filter { config.profile(named: $0.key) != nil }
        return warning
    }

    func writeProfileFile<T: Sendable>(_ write: @escaping @Sendable (HopperEnvironment) throws -> T) async throws -> T {
        guard !closing else { throw HopperError("The app is quitting. Open it again to change profiles.") }
        guard !profileFileWriting else { throw HopperError("A profile file change is already in progress.") }
        profileFileWriting = true
        let env = env
        return try await withCheckedThrowingContinuation { continuation in
            Task.detached {
                let result = Result { try write(env) }
                RunLoop.main.perform(inModes: Self.quitRunLoopModes) {
                    MainActor.assumeIsolated {
                        self.refresh()
                        self.profileFileWriting = false
                        self.finishTerminationIfIdle()
                        continuation.resume(with: result)
                    }
                }
            }
        }
    }

    func checkProfileFileLogins(_ result: ProfileImport.Result) async -> ProfileImport.Result {
        let env = env
        let checked = await Task.detached { ProfileImport.checkLogins(result, env: env) }.value
        for (profile, login) in zip(checked.added, checked.logins) where config.profile(named: profile.name) == profile {
            loggedIn[login.name] = login.state == .notChecked ? nil : login.state == .signedIn
        }
        return checked
    }

    /// Profiles on disk that are not in the list yet.
    var discovered: [Profile] {
        let known = Set(config.profiles.map(\.dir))
        return Profiles.discover(home: env.home).filter { !known.contains($0.dir) && !McpShare.isStore($0.dir, config, home: env.home) }
    }

    func importDiscovered() { update { $0.profiles += discovered } }

    /// Creates the folder (history linked to the first profile) and adds it. Login is a separate, user-run step.
    @discardableResult
    func addProfile(name: String, shareSetup: Bool) -> Profile? {
        let name = name.trimmingCharacters(in: .whitespaces)
        guard config.profile(named: name) == nil else { lastError = "profile '\(name)' exists"; return nil }
        let dir = env.home.appendingPathComponent(".claude-\(name)")
        do {
            if let why = HopperConfig.problem(env.paths) { throw HopperError(why) }
            _ = try Profiles.create(name: name, dir: dir, base: config.profiles.first, home: env.home, shareSetup: shareSetup, paths: env.paths)
        } catch {
            lastError = "\(error)"
            return nil
        }
        let p = Profile(name: name, dir: dir.path, exportConfigDir: true)
        let note = Gateway.forgetOldKey(p, env: env)
        update { $0.profiles.append(p) }
        if lastError == nil { lastError = note }
        return p
    }

    /// An API-key profile (OpenRouter, Anthropic API or another gateway) in the first Claude profile's folder
    /// (history shared); the key goes to the Keychain.
    @discardableResult
    func addGateway(name: String, kind: String = Gateway.openRouter, baseURL: String? = nil, key: String, models: [String: String], resets: String) -> Bool {
        let name = name.trimmingCharacters(in: .whitespaces)
        guard Profiles.isValidName(name) else { lastError = "profile names use letters, digits, - and _"; return false }
        guard config.profile(named: name) == nil else { lastError = "profile '\(name)' exists"; return false }
        guard let base = config.profiles.first(where: { !$0.isGateway }) else { lastError = "add a Claude profile first"; return false }
        let url = baseURL?.trimmingCharacters(in: .whitespaces)
        if kind == Gateway.custom, !(url.map(Gateway.validURL) ?? false) { lastError = "enter the gateway's http(s) URL"; return false }
        let p = Profile(name: name, dir: base.dir, exportConfigDir: base.exportConfigDir, kind: kind,
                        models: models.isEmpty ? nil : models, baseURL: kind == Gateway.custom ? url : nil, resets: resets == "daily" ? nil : resets)
        do { try Gateway.storeKey(key, for: p, env: env) } catch { lastError = "\(error)"; return false }
        lastError = nil
        update { $0.profiles.append(p) }
        guard lastError == nil else { return false }
        checkLogins()
        return true
    }

    /// Off the list only: the folder, its login and any stored key stay.
    func removeProfile(_ name: String) { act { try Profiles.remove(name, paths: env.paths) } }

    /// nil = the default for its kind (Claude 1, API keys 10).
    func setPriority(_ name: String, _ value: Int?) {
        update { c in
            guard let i = c.profiles.firstIndex(where: { $0.name == name }) else { return }
            c.profiles[i].priority = value
        }
    }

    /// Empty = clear. Display only; the profile's name is untouched. false = clashes with another profile.
    @discardableResult func setLabel(_ name: String, _ text: String) -> Bool {
        let t = text.trimmingCharacters(in: .whitespacesAndNewlines)
        if config.labelClashes(t, for: name) { return false }
        update { c in
            guard let i = c.profiles.firstIndex(where: { $0.name == name }) else { return }
            c.profiles[i].label = t.isEmpty ? nil : t
        }
        return true
    }

    func priority(_ p: Profile) -> Int { Policy(config: config, limits: [:], now: 0).priority(p) }

    func checkLogins() {
        guard !checkingLogins else { return }
        checkingLogins = true
        let env = env, profiles = config.profiles
        Task.detached {
            var out: [String: Bool] = [:]
            for p in profiles { if let v = Claude.isLoggedIn(p, env: env) { out[p.name] = v } }
            await MainActor.run {
                self.loggedIn = out
                self.checkingLogins = false
            }
        }
    }

    func loginCommand(_ p: Profile) -> String { Profiles.loginCommand(for: p, tilde: env.tilde) }

    func copyLoginCommand(_ p: Profile) {
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(loginCommand(p), forType: .string)
    }

    /// Opens Terminal on a script that runs Claude Code's own `claude auth login` for this profile.
    func openLoginInTerminal(_ p: Profile) {
        act { NSWorkspace.shared.open(try Claude.loginScript(p, env: env)) }
    }

    func revealLog() { NSWorkspace.shared.activateFileViewerSelecting([env.paths.events]) }

    // MARK: Setup (each step shows what it does; nothing runs until clicked)

    /// What the last setup step did, shown under it.
    @Published var setupLog: [String] = []
    @Published private(set) var pluginState: [String: Bool] = [:]
    @Published private(set) var doctor: [Doctor.Check] = []
    @Published private(set) var busy = false

    var cliPath: String { URL(fileURLWithPath: env.selfPath).resolvingSymlinksInPath().path }
    var shellKind: Setup.ShellKind { Setup.shellKind(env.vars) }
    var shellFile: String { tilde(Setup.rcFile(shellKind, home: env.home, vars: env.vars).path) }
    var aliasLine: String { Setup.aliasLine(shellKind, cli: cliPath) }
    var shellInstalled: Bool { Setup.shellInstalled(shellKind, home: env.home, vars: env.vars) }
    var shimLinked: Bool { (try? FileManager.default.destinationOfSymbolicLink(atPath: Setup.shimLink(home: env.home).path)) == cliPath }

    func share(_ p: Profile, dryRun: Bool) {
        guard let base = config.profiles.first else { return }
        do { setupLog = (dryRun ? ["\(p.displayName), would do:"] : ["\(p.displayName):"]) + (try Setup.share(p, base: base, dryRun: dryRun)) }
        catch { setupLog = ["\(error)"] }
    }

    func setShell(_ on: Bool) {
        do { setupLog = [on ? try Setup.installShell(shellKind, cli: cliPath, home: env.home, vars: env.vars)
                            : try Setup.removeShell(shellKind, home: env.home, vars: env.vars)] }
        catch { setupLog = ["\(error)"] }
        objectWillChange.send()
    }

    func linkShim() {
        do { setupLog = [try Setup.linkShim(cli: cliPath, home: env.home)] } catch { setupLog = ["\(error)"] }
        objectWillChange.send()
    }

    /// `claude plugin …` per profile takes seconds each: off the main thread.
    func checkPlugins(install: Bool = false) {
        guard !closing, !busy else { return }
        busy = true
        let env = env, profiles = config.profiles
        let task = Task.detached {
            var state: [String: Bool] = [:], log: [String] = []
            for p in profiles {
                if Task.isCancelled { break }
                if install, Setup.pluginInstalled(p, env: env) != true {
                    if Task.isCancelled { break }
                    do { log.append(try Setup.installPlugin(p, env: env)) } catch { log.append("\(error)") }
                }
                if Task.isCancelled { break }
                if let v = Setup.pluginInstalled(p, env: env) { state[p.name] = v }
            }
            let installed = state
            let interrupted = Task.isCancelled
            let messages = interrupted ? log + ["Skill installation interrupted. Open Setup to check which profiles have it."]
                : log.isEmpty ? ["The skill is in every profile."] : log
            RunLoop.main.perform(inModes: Self.quitRunLoopModes) {
                MainActor.assumeIsolated {
                    self.pluginState = installed
                    if install { self.setupLog = messages }
                    if interrupted, self.quitReply != nil {
                        EventLog.append(HopperEvent(type: "setup", source: "menu", detail: messages.joined(separator: " ")), env.paths)
                    }
                    self.busy = false
                    if install { self.skillInstall = nil }
                    self.finishTerminationIfIdle()
                }
            }
        }
        if install { skillInstall = task }
    }

    func runDoctor() {
        guard !busy else { return }
        busy = true
        let env = env
        Task.detached {
            let checks = Doctor.run(env: env)
            await MainActor.run { self.doctor = checks; self.busy = false }
        }
    }

    private func act(onFailure: () -> Void = {}, _ f: () throws -> Void) {
        do {
            try f()
            lastError = nil
        } catch {
            lastError = "\(error)"
            onFailure()
        }
        refresh()
    }

    // MARK: Presentation helpers

    enum Severity { case unknown, ok, near, full, paused }

    func severity(_ profile: String) -> Severity {
        if config.profile(named: profile)?.isPaused(now: snapshot.now) == true { return .paused }
        guard let p = snapshot.percent(profile) else { return .unknown }
        return p >= config.hard(profile) ? .full : p >= config.suggest(profile) ? .near : .ok
    }

    func tilde(_ path: String) -> String { env.tilde(path) }
}

extension AppModel.Severity {
    /// The icon in the profile's circle: shape plus color, so the state never rests on color alone (CLR-4).
    var symbol: String {
        switch self {
        case .unknown: "questionmark"
        case .ok: "checkmark"
        case .near: "exclamationmark"
        case .full: "xmark"
        case .paused: "pause.fill"
        }
    }

    var spoken: String {
        switch self {
        case .unknown: "no usage data yet"
        case .ok: "within its limits"
        case .near: "near its limit"
        case .full: "at its limit"
        case .paused: "paused"
        }
    }

    var role: PDRole {
        switch self {
        case .unknown, .paused: .quiet
        case .ok: .ready
        case .near: .turn
        case .full: .fix
        }
    }
}

func percentText(_ v: Double?) -> String { v.map { "\(Int($0.rounded()))%" } ?? "–" }

/// "2026-10-23T14:02:11+03:00" → "14:02" (today) or "Oct 23 14:02".
func eventTime(_ iso: String) -> String {
    guard let d = ISO8601DateFormatter().date(from: iso) else { return iso }
    let f = DateFormatter()
    f.dateFormat = Calendar.current.isDateInToday(d) ? "HH:mm" : "MMM d HH:mm"
    return f.string(from: d)
}
