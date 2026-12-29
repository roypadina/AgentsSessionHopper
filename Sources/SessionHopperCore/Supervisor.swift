import Foundation

public struct LaunchOptions: Sendable {
    /// `-P`: these profiles first, the rest stay as fallbacks.
    public var prefer: [String] = []
    /// `--only`: nothing outside `prefer`.
    public var only = false
    /// `--resume <id>` (adopt) or `--session-id <id>` (new, `sessionIsNew`).
    public var sessionID: String?
    public var sessionIsNew = false
    /// `-c`: the newest resumable session in this directory.
    public var continueLast = false
    /// `--hold <profile>`: start there whatever its usage or pause and hold the session on it (no park, no
    /// automatic move), so past the plan limit Claude Code may bill extra usage.
    public var hold: String?
    /// Everything else goes to `claude` untouched.
    public var claudeArgs: [String] = []
    public init() {}
}

/// Runs the unmodified `claude` for one conversation and moves it to another profile when asked.
///
/// The child stays in our process group, so it keeps the terminal. We ignore SIGINT/SIGQUIT (Ctrl-C
/// belongs to Claude Code) and forward SIGTERM/SIGHUP. A move: SIGTERM the child at a turn end, then
/// `claude --resume <id>` under the next profile's config dir. Moving needs every profile to share one
/// `projects/` directory (`profiles add` links it; `doctor` checks it).
public final class Supervisor {
    enum Outcome { case exited(Int32), handoff(PendingMove) }

    private let env: HopperEnvironment
    private let opts: LaunchOptions
    private let say: (String) -> Void
    private let child = ChildBox()
    private var signalSources: [DispatchSourceSignal] = []
    /// The profile the user explicitly moved this session to: no threshold suggestion or auto-move away from it
    /// for 10 minutes (a limit or login stop or a pause still acts), so a deliberate choice is not undone a second later.
    private var userTarget: String?
    private var userTargetAt = Date.distantPast
    /// The user's own move is kept from engine moves (suggest, auto, go back up, hard) for this long, unless a limit/login stop or a pause there ends it.
    private func userProtected(_ p: Profile, _ policy: Policy) -> Bool {
        userTarget == p.name && !policy.paused(p.name)
            && Self.within(userTargetAt.timeIntervalSince1970, knob("SESSIONHOPPER_USER_TARGET_GRACE", 600))
    }
    /// Profiles that refused this session with a limit or login stop the usage sample may not show, until when.
    private var blocked: [String: Double] = [:]
    /// Where the conversation is saved: with the profile it ran on last, before the first start with the first profile.
    private var projects: URL?
    private var store: URL { projects ?? Profiles.projectsDir(HopperConfig.load(env.paths), home: env.home) }
    /// The conversation the session is in now: `/clear`, `/resume` and a fork go on with another one in the same process.
    private func conversation(_ f: SessionFiles, _ launched: String) -> String { FileIO.readString(f.current) ?? launched }
    /// The one it was last seen in, for `apart`.
    private var seen: String?
    /// Why the conversation cannot go on under `p` (its history is elsewhere). nil: it can.
    private func apart(_ p: Profile) -> String? {
        guard let projects, let seen else { return nil }
        return Control.notShared(projects, p, home: env.home, conversation: seen)
    }
    /// `at` is less than `seconds` ago. A time still to come (the clock was set back) is an old one: nothing may wait for as
    /// long as the clock went back.
    private static func within(_ at: Double, _ seconds: Double) -> Bool { (-1..<seconds).contains(FileIO.now() - at) }
    /// `order` without the profiles blocked for this session and those that cannot see its conversation; `current` is never dropped.
    private func open(_ order: [Profile], current: String?, _ config: HopperConfig, on: String? = nil) -> [Profile] {
        Self.open(order.filter { $0.name == current || apart($0) == nil }, current: current, on: on, blocked: blocked, now: FileIO.now(), gatewayUse: config.gatewayUse,
                         launchOrder: (try? config.order(prefer: opts.prefer, only: opts.only)) ?? config.profiles)
    }
    /// With `gateway manual`, API-key profiles go too while the launch's own order (before any blocked or logged-out
    /// profile is dropped) holds a Claude profile (`Policy.manualFiltered`).
    /// `on`: the profile the session ran on, which the user chose, so it stays even when it is a gateway.
    static func open(_ order: [Profile], current: String?, on: String? = nil, blocked: [String: Double], now: Double,
                     gatewayUse: String, launchOrder: [Profile]) -> [Profile] {
        let free = order.filter { $0.name == current || (blocked[$0.name] ?? 0) <= now }
        return Policy.manualFiltered(free, asked: launchOrder, gatewayUse: gatewayUse, keep: current ?? on)
    }
    /// The profile this launch already logged as running on extra usage.
    private var extraNoted: String?
    /// Status-line samples are re-read this often.
    private let evalInterval: TimeInterval

    /// Live update: the state the previous binary handed over before it exec'd this one (`LiveUpdate`).
    private let adopted: AdoptState?

    public init(env: HopperEnvironment, options: LaunchOptions, say: @escaping (String) -> Void, adopt: AdoptState? = nil) {
        self.env = Gateway.markingCallerToken(env)
        self.opts = options
        self.adopted = adopt
        self.say = { say(Transcripts.printable($0)) }
        self.evalInterval = max(env.pollInterval * 4, 0.5)
    }

    public func run() -> Int32 {
        var config = HopperConfig.load(env.paths)
        guard !config.profiles.isEmpty else {
            if let adopted { return LiveUpdate.waitOnly(adopted.child) }   // never orphan the running claude
            if let why = HopperConfig.problem(env.paths) { say(why); return 1 }
            say("no profiles yet. Run: sessionhopper profiles import   (or: sessionhopper profiles add <name>)")
            return 1
        }
        // Profiles that share the base's plugins get its on/off list before claude reads it.
        if adopted == nil { PluginShare.sync(config).forEach(say) }
        let fm = FileManager.default
        var projects = Profiles.projectsDir(config, home: env.home)
        let cwd = fm.currentDirectoryPath

        var sessionID = opts.sessionID ?? UUID().uuidString.lowercased()
        var firstRun = opts.sessionID == nil || opts.sessionIsNew
        if opts.continueLast && opts.sessionID == nil {
            let live = Transcripts.liveIDs(config: config, paths: env.paths)
            guard let newest = Transcripts.list(cwd: cwd, projects: projects, live: live, limit: 1).first else {
                say("no resumable session recorded in \(env.tilde(cwd))")
                return 1
            }
            sessionID = newest.id
            firstRun = false
        }
        // `--resume "<name>"`: the name `/resume` shows, as Claude Code itself accepts.
        if UUID(uuidString: sessionID) == nil, !firstRun,
           let id = Transcripts.resolve(name: sessionID, cwd: cwd, projects: projects, live: Transcripts.liveIDs(config: config, paths: env.paths)) {
            sessionID = id
        }
        guard UUID(uuidString: sessionID) != nil else {
            say("'\(sessionID)' is not a session id. List them with: sessionhopper sessions")
            return 1
        }
        // First the lock, then the look: of two that start at the same moment one gets it. A plain `claude` has none, only its
        // entry in the list. An adopted session lost its lock in the exec and takes it again.
        let owner = Owner.of(sessionID, env.paths)
        defer { owner?.release() }
        if adopted == nil, owner == nil || (!firstRun && Transcripts.liveIDs(config: config, paths: env.paths).contains(sessionID)) {
            say(Owner.taken(sessionID))
            return 1
        }
        if !firstRun {
            projects = config.profiles.map { Profiles.projects($0, home: env.home) }.first { Transcripts.find(sessionID, projects: $0) != nil } ?? projects
        }
        self.projects = projects
        if !firstRun, adopted == nil {
            // A session belongs to the directory it was recorded in; relative paths in it point there.
            // Already in its launch folder (the transcript's folder is named after it): stay, whatever the shell `cd`-ed to later.
            if let dir = Transcripts.resumeFolder(sessionID, projects: projects, from: cwd) {
                say("that session belongs to \(env.tilde(dir)), continuing there")
                fm.changeCurrentDirectoryPath(dir)
            }
        }

        let (claudeArgs, callerSettings) = LaunchPlan.extractSettings(opts.claudeArgs)
        installSignalHandlers()
        let files = env.paths.session(sessionID)
        defer { files.all.forEach(FileIO.remove) }
        liveStamp = LiveUpdate.enabled(env.vars) ? LiveUpdate.stamp(env.selfPath) : nil
        liveRunning = liveStamp
        // An adopted session keeps every file: the running child's hooks wrote them and still use them.
        if adopted == nil {
        FileIO.remove(files.hold)
        FileIO.remove(files.current)
        // A dead supervisor's leftovers (C-05); later launches keep what was queued while a move was in flight.
        FileIO.remove(files.pending)
        FileIO.remove(files.ctl)
        FileIO.remove(files.guard)   // a dead supervisor's state must not arm a session that is only being reopened
        if let h = opts.hold {
            guard config.profile(named: h) != nil else {
                say("no profile named \(h) (sessionhopper profiles)")
                return 1
            }
            try? FileIO.write(h, to: files.hold)
            say("held on \(h): no park, no automatic move. Past 100% Claude Code bills extra usage if the account allows it (sessionhopper hold off to undo)")
        }
        }

        // Idle guard: interactive sessions only. The waiter needs a Claude Code that knows `asyncRewake`; without it the guard relaunches.
        // A terminal on stdin, and no print or stream mode: a script or SDK run would get check turns nobody reads.
        // `SESSIONHOPPER_ASSUME_TTY` (0|1) is a test knob: the test harness runs with stdin on /dev/null.
        let tty = env.vars["SESSIONHOPPER_ASSUME_TTY"].map { $0 == "1" } ?? (isatty(STDIN_FILENO) == 1)
        let interactive = tty && !claudeArgs.contains { $0 == "-p" || $0 == "--print" || $0 == "--input-format" || $0.hasPrefix("--input-format=") }
        var waiterOK: Bool? = adopted?.waiterOK
        var request: PendingMove? = adopted?.request
        var current: Profile? = adopted.flatMap { config.profile(named: $0.current) }
        var previous: Profile? = adopted?.previous.flatMap { config.profile(named: $0) }   // where the session ran before the current launch
        var launches = adopted?.launches ?? 0
        /// Profiles whose login failed the pre-check of this move; probed again on the next move.
        var loggedOut: Set<String> = []
        /// What the end of a watched launch means: the exit code to return, or nil to go round again (a move or a fallback).
        func finish(_ outcome: Outcome, profile: Profile, resumeID: String) -> Int32? {
            switch outcome {
        case .exited(let code):
            child.set(0)
            let resumeID = conversation(files, resumeID)
            // A relaunch that failed before Claude Code came up (no SessionStart): move on once, not the end of the session (PD-4).
            // Exit 1-127 only (128+n = killed by a signal, 0 = the user quit); never for the fallback itself.
            if !child.terminating, launches > 1, (1...127).contains(code), !FileIO.exists(files.started),
               request?.trigger != "fallback", let back = previous, back.name != profile.name || request?.trigger == "guard" {
                // The guard's same-profile relaunch gets one plain retry on the same profile; the profile did nothing wrong.
                let sameProfile = request?.trigger == "guard"
                say("\(profile.name): Claude Code exited at once (exit \(code)); " + (sameProfile ? "trying once more" : "trying another account"))
                EventLog.append(HopperEvent(type: "relaunch_failed", session: resumeID, cwd: fm.currentDirectoryPath, from: back.name,
                                            to: profile.name, trigger: request?.trigger, source: "engine", detail: "exit \(code)"), env.paths)
                if !sameProfile { blocked[profile.name] = FileIO.now() + knob("SESSIONHOPPER_LIMIT_COOLDOWN", 3600) }   // no engine pick of it meanwhile
                request = PendingMove(to: sameProfile ? profile.name : PendingMove.anywhere, trigger: "fallback", source: "engine")
                return nil
            }
            if !child.terminating {
                let finished = Transcripts.turnFinished(Transcripts.find(resumeID, projects: store))
                printSummary(resumeID, status: (finished ? "ended, last turn finished" : "ended mid-turn, the last reply was cut off")
                             + (code == 0 ? "" : " (exit \(code))") + " · on \(profile.name)"
                             + (launches > 1 ? " · moved \(launches - 1)× this run" : ""))
            }
            return code
            case .handoff(let move):
                child.set(0)
                request = move
                return nil
            }
        }
        // Live update: the old binary exec'd this one and its child runs on. Watch it before anything is launched.
        if let a = adopted {
            guard let profile = current else { return LiveUpdate.waitOnly(a.child) }   // its profile left the config
            blocked = a.blocked
            userTarget = a.userTarget
            userTargetAt = Date(timeIntervalSince1970: a.userTargetAt)
            extraNoted = a.extraNoted
            child.set(a.child)
            let started = FileIO.decode(SessionRecord.self, from: files.record)?.started ?? FileIO.isoNow()
            try? FileIO.encode(SessionRecord(session: sessionID, resume: a.resumeID, pid: getpid(), child: a.child, profile: profile.name,
                                             cwd: fm.currentDirectoryPath, started: started), to: files.record)
            EventLog.append(HopperEvent(type: "live_update", session: a.resumeID, cwd: fm.currentDirectoryPath, from: profile.name, to: profile.name,
                                        trigger: "live_update", source: "engine", detail: "now \(HopperInfo.version)"), env.paths)
            say("updated to \(HopperInfo.version) without restarting the session")
            liveBase = a
            self.projects = Profiles.projects(profile, home: env.home)
            seen = a.resumeID
            let order = (try? config.order(prefer: opts.prefer, only: opts.only)) ?? config.profiles
            if let code = finish(watch(a.child, profile: profile, order: order, files: files, sessionID: a.resumeID, relaunch: a.launches > 1, guarded: a.guarded,
                                       canRestart: a.request?.trigger != "restart"),
                                 profile: profile, resumeID: a.resumeID) { return code }
        }
        // A profile the user named (`--hold`, `-P`, `--only`) that is not logged in ends the launch here, saying why, instead
        // of a Claude Code that waits on its login screen. With several named, the logged-in ones still go first.
        if adopted == nil {
            let dead = Claude.allNamedLoggedOut(opts.hold.map { [$0] } ?? opts.prefer, config, env: env)
            if !dead.isEmpty {
                dead.forEach { say(Claude.notLoggedIn($0, env: env)) }
                return 1
            }
        }
        var toldApart: Set<String> = []
        while true {
            if child.terminating { return 128 + SIGTERM }
            config = HopperConfig.load(env.paths)
            if let why = HopperConfig.problem(env.paths) { say("\(why) This session goes on with the settings it had.") }
            let resumeID = conversation(files, sessionID)
            seen = resumeID
            let order = ((try? config.order(prefer: opts.prefer, only: opts.only)) ?? config.profiles).filter { p in
                guard let why = apart(p) else { return !loggedOut.contains(p.name) }
                if toldApart.insert(p.name).inserted { say(why + ", skipping it") }
                return false
            }
            Claude.recheckSignedOut(order, env: env)
            let policy = Policy.load(config, env.paths, now: FileIO.now())

            if request?.to == PendingMove.park {
                if let code = park(sessionID: resumeID, from: current, request: &request, policy: policy, order: order, files: files) { return code }
                continue
            }
            var target: Profile?
            if let r = request, r.to != PendingMove.anywhere, config.profile(named: r.to).flatMap(apart) == nil {
                target = config.profile(named: r.to)
            }
            // Held by --hold: that profile, ignoring its usage and pause.
            if target == nil, let h = opts.hold, held(files), !loggedOut.contains(h), config.profile(named: h).flatMap(apart) == nil {
                target = config.profile(named: h)
                if current?.name == h { say("held on \(h), staying (sessionhopper hold off lets it move)") }
            }
            // Paid usage the user accepts is an extra-usage slot in `pick` (`Policy.allowsExtra`), so nothing falls back here.
            target = target ?? policy.pick(open(order, current: nil, config), excluding: current?.name)
            guard let profile = target else {
                if let code = park(sessionID: resumeID, from: current, request: &request, policy: policy, order: order, files: files) { return code }
                continue
            }
            if request.map({ $0.to != PendingMove.anywhere }) == true, current?.name != profile.name, let note = policy.holdNote(profile.name) {
                say("warning: \(profile.name) is held (\(note)); going there anyway because you asked for it")
            }
            // A start or a move lands only where Claude Code's own `claude auth status` says the login works (as `doctor` checks):
            // a profile with no login has no usage sample either, and "usage unknown" must not read as room.
            if profile.isGateway || current?.name != profile.name, Claude.isLoggedIn(profile, env: env) == false {
                say(Claude.notLoggedIn(profile, env: env) + ", skipping it")
                loggedOut.insert(profile.name)
                request = PendingMove(to: PendingMove.anywhere, trigger: request?.trigger ?? "auto", source: request?.source ?? "engine")
                continue
            }

            let pct = policy.percent(profile.name).map { "\(Int($0.rounded()))%" } ?? "usage unknown"
            if let from = current, from.name != profile.name {
                say("moving to \(profile.name) (\(pct)), resuming the same conversation")
                logAlerting(HopperEvent(type: "switch", session: resumeID, cwd: fm.currentDirectoryPath, from: from.name,
                                            to: profile.name, trigger: request?.trigger, source: request?.source,
                                            detail: loggedOut.isEmpty ? nil : "skipped \(loggedOut.sorted().joined(separator: ", ")): not logged in",
                                            profiles: EventLog.samples(config, env.paths, now: FileIO.now())))
            } else if current == nil {
                let skipped = request == nil ? policy.skipped(order, before: profile) : []
                say("starting on \(profile.name) (\(pct)\(policy.onExtra(profile) ? ", extra usage" : ""))" + (skipped.isEmpty ? "" : ", skipped " + skipped.joined(separator: ", ")))
            }

            // Moved or parked before its first prompt: Claude Code saved no conversation to resume, so start it
            // again under the same id (`--resume` would fail with "No conversation found").
            let projects = store
            if launches > 0, Transcripts.find(resumeID, projects: projects) == nil { firstRun = true }
            // Every resume runs in the launch folder, never where this process drifted (an older version's resume).
            if !firstRun, let dir = Transcripts.resumeFolder(resumeID, projects: projects, from: fm.currentDirectoryPath, matchOnly: true) {
                say("back to the session's launch folder \(env.tilde(dir))")
                fm.changeCurrentDirectoryPath(dir)
            }
            var args: [String]
            var prompt: String?
            let guarded = interactive && config.idleGuard
            if guarded, waiterOK == nil {
                // Once per run. The probe variable keeps a test double from counting this as a launch.
                let v = Shell.run(Claude.locate(env) ?? env.claudeBin, ["--version"], timeout: 5, env: env.vars.merging(["SESSIONHOPPER_PROBE": "version"]) { $1 }).stdout
                // An unreadable version stays nil: tried again at the next launch, and this one gets no waiter (checks by relaunch).
                waiterOK = Doctor.atLeast(v.trimmingCharacters(in: .whitespacesAndNewlines), IdleGuard.minClaude)
                if waiterOK != true { say("idle guard: " + (waiterOK == false ? "Claude Code is older than \(IdleGuard.minClaude)" : "could not read the Claude Code version") + ", so it checks by restarting the session instead of a background hook") }
            }
            let settings = LaunchPlan.settingsJSON(
                selfPath: env.selfPath,
                userStatusLine: StatusLineBridge.effectiveUserStatusLine(cwd: fm.currentDirectoryPath, profile: profile, paths: env.paths),
                caller: callerSettings, guardWaiter: guarded && waiterOK == true)
            if firstRun {
                args = ["--session-id", resumeID, "--settings", settings] + (launches == 0 ? claudeArgs : LaunchPlan.relaunchArgs(claudeArgs))
            } else {
                args = ["--resume", resumeID, "--settings", settings]
                args += launches == 0 ? claudeArgs : LaunchPlan.relaunchArgs(claudeArgs)
                let cutOff = FileIO.readString(files.killed)
                // The last turn died on an API error (a limit stop) and the user moved on: pick the work back up.
                let died = FileIO.exists(files.interrupted) || ["limit_stop", "login_stop"].contains(request?.trigger ?? "")
                // The transcript shows a turn that never got its reply, even if the hooks' turn state missed it.
                let last = Transcripts.lastTurn(Transcripts.find(resumeID, projects: projects))
                let unfinished = !last.finished
                // The agent was told to wind down for this move (not a park), and the user did not stop that turn himself.
                let woundDown = FileIO.readString(files.warned) == "agent" && !last.interrupted
                let crons = (FileIO.readString(files.crons) ?? "").split(separator: "\n").map(String.init)
                // Any move or park: a self-paced /loop and wakeups die with the old process (Claude Code restores the rest).
                let schedulesOnly = !crons.isEmpty
                if launches > 0, cutOff != nil || died || unfinished || woundDown || schedulesOnly {
                    let jobs = (cutOff ?? "").split(separator: "\n").dropFirst().map(String.init)
                    prompt = LaunchPlan.continuePrompt(jobs: jobs, crons: crons, limitStop: died, loginFailed: request?.trigger == "login_stop", from: current?.name ?? "",
                                                          to: profile.name, template: config.continuePrompt,
                                                          jobsStale: cutOff?.hasPrefix("interrupted stale") == true,
                                                          windDown: woundDown && cutOff == nil && !died && !unfinished,
                                                          schedulesOnly: schedulesOnly && cutOff == nil && !died && !unfinished && !woundDown)
                }
                // The previous relaunch owed a prompt and no turn took it: it is still owed.
                if launches > 0, let owed = FileIO.readString(files.owed), !owed.isEmpty { prompt = owed }
            }
            // The guard's own relaunch asks the question the wake would have asked, unless another prompt is due.
            if request?.trigger == "guard", prompt == nil {
                prompt = IdleGuard.text(check: max(1, GuardStore.read(files).nudges), idleMinutes: guardThreshold(config) / 60)
            }
            if let prompt { args.append(prompt) }
            // New token before the wipe: from here on a late hook of the killed launch is ignored (HookHandler).
            let token = UUID().uuidString
            if (try? FileIO.write(token, to: files.launch)) == nil { FileIO.remove(files.launch) }   // no file = check skipped
            // pending/ctl were taken when the move fired: any here was queued while it was in flight, the next launch runs it.
            files.turnFiles.filter { $0 != files.pending && $0 != files.ctl }.forEach(FileIO.remove)
            if let prompt { try? FileIO.write(prompt, to: files.owed) } else { FileIO.remove(files.owed) }

            let userCommand = StatusLineBridge.effectiveUserStatusLine(cwd: fm.currentDirectoryPath, profile: profile, paths: env.paths)?["command"] as? String
            var childEnv = LaunchPlan.childEnvironment(base: env.vars, profile: profile, sessionID: sessionID, env: env, userStatusCommand: userCommand)
            childEnv["SESSIONHOPPER_LAUNCH"] = token
            if guarded { childEnv[IdleGuard.scopeVar] = "1" }
            if child.terminating { return 128 + SIGTERM }   // SIGTERM/SIGHUP came while no child ran (a move's pre-check)
            let started = FileIO.isoNow(fractionalSeconds: true)
            let pid: pid_t
            do {
                pid = try Spawn.run(env.claudeBin, args: args, env: childEnv)
            } catch {
                say("\(error)")
                return 127
            }
            child.set(pid)
            self.projects = Profiles.projects(profile, home: env.home)
            loggedOut = []
            // A guard relaunch or a second start is not a move: the user's own earlier choice stays protected.
            if !["guard", "restart"].contains(request?.trigger) {
                userTarget = request.flatMap { ["now", "confirm"].contains($0.trigger) && $0.to == profile.name ? profile.name : nil }
                userTargetAt = Date()
            }
            if let t = userTarget { blocked[t] = nil }
            firstRun = false
            launches += 1
            if request?.trigger != "restart" { previous = current }   // a second start that fails still falls back to where the move came from
            current = profile
            extraNoted = nil
            try? FileIO.encode(SessionRecord(session: sessionID, resume: resumeID, pid: getpid(), child: pid, profile: profile.name,
                                             cwd: fm.currentDirectoryPath, started: started), to: files.record)

            liveBase = AdoptState(sessionID: sessionID, resumeID: resumeID, child: pid, current: profile.name, previous: previous?.name,
                                  launches: launches, request: request, waiterOK: waiterOK, guarded: guarded, blocked: [:], userTarget: nil,
                                  userTargetAt: 0, extraNoted: nil, prefer: opts.prefer, only: opts.only, hold: opts.hold, claudeArgs: opts.claudeArgs)
            if let code = finish(watch(pid, profile: profile, order: order, files: files, sessionID: resumeID, relaunch: launches > 1, guarded: guarded,
                                       canRestart: request?.trigger != "restart"),
                                 profile: profile, resumeID: resumeID) { return code }
        }
    }

    // MARK: - Watching one launch

    /// What one pass of the watch loop decided: leave it, look again at once, or sleep a poll interval first.
    private enum Tick { case out(Outcome), again, sleep }

    // Not private: the memory soak test runs this loop itself.
    func watch(_ pid: pid_t, profile: Profile, order: [Profile], files: SessionFiles, sessionID: String, relaunch: Bool, guarded: Bool,
               canRestart: Bool = false) -> Outcome {
        let launchedAt = Date()
        var guardRun = GuardRun()
        var reported: Set<String> = []
        let startDog = knob("SESSIONHOPPER_START_WATCHDOG", 45), turnDog = knob("SESSIONHOPPER_TURN_WATCHDOG", 90)
        var lastEval = Date.distantPast
        var limitHit = false
        var jobsSince: TimeInterval?   // uptime of the first tick the pending move was held by jobs alone
        let jobWait = knob("SESSIONHOPPER_JOB_WAIT", 600), settle = knob("SESSIONHOPPER_STOP_SETTLE", 3)
        let busyStale = knob("SESSIONHOPPER_BUSY_STALE", 20)
        let projects = store
        var transcript: URL?
        var staleChecked: Double?
        func tick() -> Tick {
            if let code = Spawn.reap(pid, block: false) { return .out(.exited(code)) }
            if !child.terminating {
                let conv = conversation(files, sessionID)
                if conv != seen { seen = conv; transcript = nil }
                // Reported; one that never started is also started a second time, once. Nothing is printed while the child owns the terminal.
                if relaunch {
                    let age = Date().timeIntervalSince(launchedAt)
                    let why = !FileIO.exists(files.started) && age >= startDog ? "no_session_start"
                        : FileIO.exists(files.owed) && age >= turnDog ? "no_turn" : nil
                    if let why, !reported.contains(why) {
                        reported.insert(why)
                        try? FileIO.write("\(Int(FileIO.now())) \(why)", to: files.stalled)
                        EventLog.append(HopperEvent(type: "stalled", session: sessionID, cwd: FileManager.default.currentDirectoryPath,
                                                    from: profile.name, to: profile.name, trigger: why, source: "engine", detail: why), env.paths)
                        // It waits on a start-up screen for a key nobody presses. Claude Code shows its one-time notices (like the
                        // "Claude in Chrome" one) once per profile, so a second start gets past them. Not when a turn was written
                        // since the launch: then it works and only the hooks are silent.
                        if why == "no_session_start", canRestart, !FileIO.exists(files.pending), !FileIO.exists(files.ctl),
                           Transcripts.lastTurn(Transcripts.find(conv, projects: projects)).at ?? 0 < launchedAt.timeIntervalSince1970 {
                            end(pid, files: files, sessionID: sessionID)
                            say("Claude Code did not start within \(Int(startDog)) s, starting it once more")
                            return .out(.handoff(PendingMove(to: profile.name, trigger: "restart", source: "engine")))
                        }
                    } else if why == nil, FileIO.exists(files.stalled) { FileIO.remove(files.stalled) }   // came up after all
                }
                // Esc fires no Stop, so busy can outlive its turn: a deciding record newer than the flag means that turn is over.
                if let b = FileIO.modified(files.busy) {
                    transcript = transcript ?? Transcripts.find(conv, projects: projects)
                    if let url = transcript, let m = FileIO.modified(url), m != staleChecked, m > b, FileIO.now() - m >= busyStale {
                        staleChecked = m
                        let last = Transcripts.lastTurn(url)
                        if last.finished, let at = last.at, at > b, FileIO.modified(files.busy) == b { FileIO.remove(files.busy) }
                    }
                }
                if let now = Self.asked(files.ctl, files) {
                    let wanted = now.to != profile.name && stillWanted(now, profile: profile, order: order, files: files)
                    let queued = FileIO.decode(PendingMove.self, from: files.pending)
                    guard Self.take(files.ctl, files, decided: now) != nil else { return .sleep }
                    if wanted {
                        if let queued { _ = Self.take(files.pending, files, decided: queued) }
                        end(pid, files: files, sessionID: sessionID)
                        return .out(.handoff(now))
                    }
                    if now.to != profile.name { logQueue("cancelled", now, from: profile.name, sessionID, detail: "recheck") }
                }
                // A turn that died on an API error (StopFailure) is over even if the transcript has no reply.
                // A wake the waiter just took is a turn about to start (its UserPromptSubmit follows in a few seconds): not a moment to move.
                let wokeFresh = FileIO.modified(files.woke).map { Self.within($0, knob("SESSIONHOPPER_GUARD_TAKE_WAIT", 30)) } ?? false
                if let p = Self.asked(files.pending, files), !FileIO.exists(files.busy), !wokeFresh,
                   // A limit or login stop is handled first (below). Not with a park queued: that one waits for the reset by itself.
                   p.to == PendingMove.park || ![files.limited, files.loginFailed].contains(where: FileIO.exists), FileIO.exists(files.interrupted) || turnFinished(conv) {
                    let jobs = FileIO.hasContent(files.jobs)
                    // An empty list just written by SubagentStop: the main agent's turn on the result may be about to start.
                    let settling = !jobs && (FileIO.modified(files.jobs).map { Self.within($0, settle) } ?? false)
                    let up = ProcessInfo.processInfo.systemUptime
                    if jobs { jobsSince = jobsSince ?? up } else { jobsSince = nil }
                    // A limit or login stop can never end its turn normally again, so it does not wait for jobs; others wait at most jobWait.
                    let waitedEnough = ["limit_stop", "login_stop"].contains(p.trigger) || (jobsSince.map { up - $0 >= jobWait } ?? false)
                    if p.to == profile.name {
                        FileIO.remove(files.pending)
                        FileIO.remove(files.warned)
                        logQueue("cancelled", p, from: profile.name, sessionID, detail: "stale")
                    } else if !settling, !jobs || waitedEnough, !relaunch || FileIO.exists(files.started) || Date().timeIntervalSince(launchedAt) >= startDog {
                        // (a kept move waits for the new launch's SessionStart: ending it before it ran loses it)
                        let holds = stillWanted(p, profile: profile, order: order, files: files)
                        // A cancel or new switch can land since the read: only take (or drop) the move that was decided on.
                        // Taken: a switch or cancel from here on is for the next launch.
                        guard Self.take(files.pending, files, decided: p) != nil else { return .sleep }
                        guard holds else {
                            FileIO.remove(files.warned)
                            logQueue("cancelled", p, from: profile.name, sessionID, detail: "recheck")
                            return .again
                        }
                        end(pid, files: files, sessionID: sessionID)
                        return .out(.handoff(p))
                    }
                } else if !FileIO.exists(files.pending) { jobsSince = nil }
                if FileIO.exists(files.limited) || FileIO.exists(files.loginFailed) {
                    limitHit = true
                    onLimit(profile: profile, order: order, files: files, sessionID: sessionID)
                    return .again
                }
                if abs(Date().timeIntervalSince(lastEval)) >= evalInterval {
                    lastEval = Date()
                    evaluate(profile: profile, order: order, files: files, sessionID: sessionID, limitHit: limitHit)
                    checkMemory(profile: profile, sessionID: sessionID)
                    // Only between moves: nothing queued, taken or limit-stopped that the new image would have to pick up mid-way.
                    if !limitHit, ![files.pending, files.ctl, files.waiting, files.limited, files.loginFailed].contains(where: FileIO.exists) {
                        liveUpdate(profile: profile, files: files)
                    }
                    if let out = guardTick(&guardRun, pid: pid, profile: profile, files: files, sessionID: sessionID, projects: projects, limitHit: limitHit, guarded: guarded) { return .out(out) }
                }
            }
            return .sleep
        }
        while true {
            // A pool per pass (`pooled`): this loop runs for the life of the process, on a thread nothing else drains.
            switch pooled(tick) {
            case .out(let outcome): return outcome
            case .again: continue
            case .sleep: Thread.sleep(forTimeInterval: env.pollInterval)
            }
        }
    }

    // MARK: - Requests

    /// The request in `url`. A broken one is removed: it would hold back the automatic moves for good.
    static func asked(_ url: URL, _ f: SessionFiles) -> PendingMove? {
        let move = FileIO.decode(PendingMove.self, from: url)
        if move == nil, FileIO.exists(url) { _ = take(url, f, decided: PendingMove(to: "", trigger: "", source: "")) }
        return move
    }

    /// Takes a request out of `url`. Of several processes only one can, so a cancel or a new switch in this very moment is
    /// never lost. `decided`: only this one; another one goes back, unless a newer one is there already. `aside`: where it goes
    /// meanwhile; two processes must not use the same place.
    static func take(_ url: URL, _ f: SessionFiles, decided: PendingMove? = nil, aside: URL? = nil) -> PendingMove? {
        let taken = aside ?? f.taken
        guard rename(url.path, taken.path) == 0 else { return nil }
        defer { FileIO.remove(taken) }
        let move = FileIO.decode(PendingMove.self, from: taken)
        if let decided, move != decided {
            if move != nil { link(taken.path, url.path) }   // fails when a newer one is there
            return nil
        }
        return move
    }

    // MARK: - Live update

    /// The binary this process runs, as it was at start (nil: live update is off).
    private var liveStamp: LiveUpdate.Stamp?
    /// The binary this image was started from: an attribute-only change to it is not an update.
    private var liveRunning: LiveUpdate.Stamp?
    private var liveCheckedAt = Date.distantPast
    /// What the running launch looks like, kept by `run()` for the hand-over.
    private var liveBase: AdoptState?

    /// Once a minute: the binary on disk was replaced (an update) → exec it in place. The pid, the terminal and the
    /// running `claude` stay; the new image adopts the child from the state file (`LiveUpdate`). Never returns when it works.
    private func liveUpdate(profile: Profile, files: SessionFiles) {
        guard let start = liveStamp, var state = liveBase,
              Date().timeIntervalSince(liveCheckedAt) >= knob("SESSIONHOPPER_LIVE_UPDATE_CHECK", 60) else { return }
        liveCheckedAt = Date()
        guard let now = LiveUpdate.stamp(env.selfPath), now != start else { return }
        liveStamp = now   // one try per new binary: a refusal is not retried every minute (only after it changes again)
        if let running = liveRunning, now.sameFile(running) { return }
        let exe = URL(fileURLWithPath: env.selfPath).resolvingSymlinksInPath().path
        state.blocked = blocked
        state.userTarget = userTarget
        state.userTargetAt = userTargetAt.timeIntervalSince1970
        state.extraNoted = extraNoted
        guard (try? state.write(to: files.adopt)) != nil else { return }
        guard pooled({ LiveUpdate.canAdopt(exe, file: files.adopt, env: env.vars) }) else {   // pooled: the probe's pipe is closed before the exec
            FileIO.remove(files.adopt)
            EventLog.append(HopperEvent(type: "live_update", session: state.resumeID, cwd: FileManager.default.currentDirectoryPath, from: profile.name,
                                        trigger: "refused", source: "engine", detail: "the new binary cannot take over; restart the session to update"), env.paths)
            return
        }
        // shortcut: SIGTERM/SIGHUP stay ignored across the exec, so one sent in that instant is lost; the terminal's own
        // hangup still reaches claude directly. Blocking them would need every thread's mask, upgrade if it ever matters.
        let argv: [String] = [env.selfPath, "__adopt", files.adopt.path, String(state.child)]
        var cargs = argv.map { strdup($0) } + [nil]
        // The next version must not mark the caller's token anew: the order may have changed since the start.
        if let owner = env.vars[Gateway.tokenOwner] { setenv(Gateway.tokenOwner, owner, 1) }
        execv(exe, &cargs)
        let err = String(cString: strerror(errno))
        cargs.forEach { free($0) }
        FileIO.remove(files.adopt)
        EventLog.append(HopperEvent(type: "live_update", session: state.resumeID, cwd: FileManager.default.currentDirectoryPath, from: profile.name,
                                    trigger: "failed", source: "engine", detail: "exec failed: \(err)"), env.paths)
    }

    // MARK: - Own memory

    private var memoryCheckedAt = Date.distantPast
    private var memoryNoted = false

    /// Once a minute, this process's own footprint: one that keeps growing has a leak (issue #79), which nothing else
    /// would show until the Mac runs out of memory. Past the limit it says so once: an event and a "High memory use" alert.
    private func checkMemory(profile: Profile, sessionID: String) {
        guard !memoryNoted, Date().timeIntervalSince(memoryCheckedAt) >= knob("SESSIONHOPPER_MEMORY_CHECK", 60) else { return }
        memoryCheckedAt = Date()
        guard let bytes = Footprint.bytes(), Double(bytes) >= knob("SESSIONHOPPER_MEMORY_LIMIT_MB", Footprint.limitMB) * 1_048_576 else { return }
        memoryNoted = true
        logAlerting(HopperEvent(type: "memory", session: sessionID, cwd: FileManager.default.currentDirectoryPath, from: profile.name,
                                trigger: "memory", source: "engine", detail: Footprint.text(bytes)))
    }

    // MARK: - Idle guard (rules in Guard.swift)

    private struct GuardRun {
        var clock = IdleGuard.Clock()
        var sig: [Double?] = []
        var transcript: URL?
        /// The conversation `transcript` belongs to: `/clear` and a fork start a new one in the same process.
        var conv: String?
        var wake = IdleGuard.Stamp()
        var woke = IdleGuard.Stamp()
        /// The candidate prompt was last looked up at this transcript mtime; parse again only when either changes.
        var parsedAt: Double?
        var parsedCand: GuardState.Candidate?
        var origin: Transcripts.PromptOrigin?
    }

    /// Seconds of silence before a check, without the per-session jitter. `SESSIONHOPPER_GUARD_IDLE` (seconds) is a test knob.
    private func guardThreshold(_ config: HopperConfig) -> Double {
        env.vars["SESSIONHOPPER_GUARD_IDLE"].flatMap(Double.init) ?? max(HopperConfig.minGuardIdleMinutes, config.guardIdleMinutes) * 60
    }

    private func waiterAlive(_ f: SessionFiles) -> Bool {
        guard let parts = FileIO.readString(f.waiter)?.split(separator: " "), parts.count == 2, let pid = Int32(parts[0]) else { return false }
        return FileIO.isAlive(pid) && String(parts[1]) == FileIO.readString(f.launch)
    }

    /// One look at the idle guard per evaluation. Returns a hand-off when the fallback relaunch is due.
    private func guardTick(_ g: inout GuardRun, pid: pid_t, profile: Profile, files f: SessionFiles, sessionID: String, projects: URL,
                           limitHit: Bool, guarded: Bool) -> Outcome? {
        let now = FileIO.now()
        let config = HopperConfig.load(env.paths)
        let active = guarded && config.idleGuard
        // An untaken wake goes when a turn or a move is about to start, or the guard went off (a claimed one is Claude Code's now).
        if FileIO.exists(f.wake), !active || FileIO.exists(f.busy) || FileIO.exists(f.pending) || FileIO.exists(f.ctl) { FileIO.remove(f.wake) }
        guard active else { return nil }
        let conv = FileIO.readString(f.current) ?? sessionID
        if g.transcript == nil || g.conv != conv {
            g.conv = conv
            g.transcript = Transcripts.find(conv, projects: projects)
            g.parsedAt = nil
        }
        let mt = g.transcript.flatMap(FileIO.modified)
        let sig = [mt] + [f.busy, f.jobs, f.crons, f.guard, f.owed, f.pending].map(FileIO.modified)
        let up = ProcessInfo.processInfo.systemUptime
        let idle = g.clock.idle(uptime: up, wall: now, changed: sig != g.sig)
        g.sig = sig
        let base = guardThreshold(config)
        let threshold = base + IdleGuard.jitter(session: sessionID, max: knob("SESSIONHOPPER_GUARD_JITTER", IdleGuard.jitterMax(idle: base)))

        var st = GuardStore.read(f)
        // Which prompt is a new request? Only the transcript knows: cron and /loop fires look typed to the hook.
        // No prompt id = a Claude Code too old to say, treated as a request. A record not found is not a request (dropped after a while).
        if let c = st.candidate {
            if mt != g.parsedAt || c != g.parsedCand {
                g.parsedAt = mt
                g.parsedCand = c
                g.origin = c.promptId.flatMap { Transcripts.promptOrigin(g.transcript, promptId: $0) }
            }
            let arm = c.promptId == nil || g.origin == .human || g.origin == .peer
            if arm || g.origin != nil || now - c.time >= threshold {
                st = GuardStore.update(f, env.paths) {
                    guard $0.candidate == c else { return }
                    $0.candidate = nil
                    // A `guard done|wait` after the prompt wins over it.
                    if arm, c.time > $0.since { $0.state = .armed; $0.nudges = 0; $0.relaunched = false; $0.note = nil; $0.since = now }
                }
            }
        }
        if st.off { FileIO.remove(f.wake) }
        guard st.state == .armed, !st.off,
              !FileIO.exists(f.busy), !FileIO.hasContent(f.jobs), !FileIO.hasContent(f.crons) else { return nil }
        // Ages on the uptime clock: a closed lid must not make a fresh wake look untaken.
        let takeWait = knob("SESSIONHOPPER_GUARD_TAKE_WAIT", 30)
        let wakeAge = g.wake.age(present: FileIO.exists(f.wake), uptime: up)
        let wokeAge = g.woke.age(present: FileIO.exists(f.woke), uptime: up)
        // Cheap checks first: Policy and the transcript only when something is due (a wake still waiting for its waiter is not).
        if let a = wakeAge, a < takeWait { return nil }
        if let a = wokeAge, a < threshold { return nil }
        guard wakeAge != nil || wokeAge != nil || idle >= threshold else { return nil }

        let policy = Policy.load(config, env.paths, now: now)
        let last = Transcripts.lastTurn(g.transcript)
        let spacing = knob("SESSIONHOPPER_GUARD_SPACING", 30)
        var fx = IdleGuard.Facts()
        // A turn that died on an API error (StopFailure) is over even though its transcript has no reply: stuck work, worth a check.
        fx.busy = !last.finished && !FileIO.exists(f.interrupted)
        fx.userStopped = last.interrupted
        fx.moveMachinery = limitHit || [f.pending, f.ctl, f.waiting, f.limited, f.loginFailed].contains(where: FileIO.exists)
            || (FileIO.decode(Suggestion.self, from: f.suggest).map { !$0.dismissed } ?? false)
        fx.held = held(f) || policy.paused(profile.name)
        fx.costBlocked = profile.isGateway || policy.onExtra(profile) || (policy.percent(profile.name) ?? 0) >= config.suggest(profile.name)
        fx.idle = idle
        fx.threshold = threshold
        fx.nudges = st.nudges
        fx.maxNudges = Int(knob("SESSIONHOPPER_GUARD_NUDGES", Double(IdleGuard.maxNudges)))
        fx.woke = wokeAge != nil
        fx.wokeAge = wokeAge
        fx.wakeAge = wakeAge
        fx.takeWait = takeWait
        fx.waiterAlive = waiterAlive(f)
        fx.canRelaunch = g.transcript != nil && FileIO.exists(f.started) && !st.relaunched
        fx.spacingOK = FileIO.modified(env.paths.guardLast).map { now - $0 >= spacing } ?? true

        func log(_ type: String, _ detail: String?) {
            let e = HopperEvent(type: type, session: sessionID, cwd: FileManager.default.currentDirectoryPath, from: profile.name, trigger: "guard", source: "engine", detail: detail)
            if type == "guard_giveup" { logAlerting(e) } else { EventLog.append(e, env.paths) }
        }
        switch IdleGuard.decide(fx) {
        case .wait:
            return nil
        case .giveUp:
            GuardStore.update(f, env.paths) { $0.state = .gaveup; $0.since = now }
            log("guard_giveup", wokeAge != nil ? "a check was held by Claude Code and never delivered" : "\(st.nudges) checks, no answer")
            return nil
        case .dropWake:
            FileIO.remove(f.wake)
            g.clock.reset(uptime: up)
            return nil
        case .wake:
            guard GuardStore.claimSpacing(env.paths, spacing: spacing, now: now) else { return nil }
            try? FileIO.write(IdleGuard.text(check: st.nudges + 1, idleMinutes: threshold / 60), to: f.wake)
            GuardStore.update(f, env.paths) { $0.nudges += 1 }
            g.clock.reset(uptime: up)
            log("guard_nudge", "wake")
            return nil
        case .relaunch:
            guard GuardStore.claimSpacing(env.paths, spacing: spacing, now: now) else { return nil }
            // A wake nobody took was already counted as this check.
            let counted = wakeAge != nil
            FileIO.remove(f.wake)
            GuardStore.update(f, env.paths) { if !counted { $0.nudges += 1 }; $0.relaunched = true }
            log("guard_nudge", "relaunch")
            end(pid, files: f, sessionID: sessionID)
            return .handoff(PendingMove(to: profile.name, trigger: "guard", source: "engine"))
        }
    }

    private func logQueue(_ type: String, _ m: PendingMove, from: String, _ sessionID: String, detail: String? = nil) {
        EventLog.append(HopperEvent(type: type, session: sessionID, cwd: FileManager.default.currentDirectoryPath, from: from, to: m.to,
                                    trigger: m.trigger, source: m.source, detail: detail), env.paths)
    }

    private func knob(_ name: String, _ def: TimeInterval) -> TimeInterval { env.vars[name].flatMap(TimeInterval.init) ?? def }

    private func idle(_ f: SessionFiles) -> Bool { !FileIO.exists(f.busy) && !FileIO.hasContent(f.jobs) }

    /// The transcript agrees the turn is over: the busy flag alone once let a move cut a reply off.
    private func turnFinished(_ id: String) -> Bool {
        Transcripts.turnFinished(Transcripts.find(id, projects: store))
    }

    /// A finished turn that was not an Esc: only that shows the profile works again.
    private func turnServed(_ id: String) -> Bool {
        let last = Transcripts.lastTurn(Transcripts.find(id, projects: store))
        return last.finished && !last.interrupted
    }

    private func held(_ f: SessionFiles) -> Bool { FileIO.exists(env.paths.holdAll) || FileIO.exists(f.hold) }

    /// The engine queued this move by itself, maybe long ago, and `evaluate` asks nothing while a move waits: its reason must
    /// still hold when it is about to run (the target may have filled up, the user may hold the session). The user's own moves
    /// and limit stops always run.
    private func stillWanted(_ p: PendingMove, profile: Profile, order: [Profile], files f: SessionFiles) -> Bool {
        if p.source == "engine", ["auto", "paused", "park", "hard"].contains(p.trigger), held(f) { return false }
        guard p.source == "engine", ["auto", "paused"].contains(p.trigger), ![PendingMove.anywhere, PendingMove.park].contains(p.to) else { return true }
        let config = HopperConfig.load(env.paths)
        let policy = Policy.load(config, env.paths, now: FileIO.now())
        guard !userProtected(profile, policy),
              case .autoMove(let to, _) = policy.evaluate(current: profile, order: open(order, current: profile.name, config), held: held(f)) else { return false }
        return to == p.to
    }

    private func evaluate(profile: Profile, order: [Profile], files f: SessionFiles, sessionID: String, limitHit: Bool) {
        let config = HopperConfig.load(env.paths)
        let policy = Policy.load(config, env.paths, now: FileIO.now())
        let pendingExists = FileIO.exists(f.pending)
        let decision = policy.evaluate(current: profile, order: open(order, current: profile.name, config), held: held(f))
        // A turn that completed here shows the profile works again.
        if blocked[profile.name] != nil, !FileIO.exists(f.busy), !FileIO.exists(f.interrupted), turnServed(conversation(f, sessionID)) { blocked[profile.name] = nil }
        // Past the plan limit on extra usage this profile allows: say so once per launch, whatever is asked next.
        if policy.onExtra(profile), extraNoted != profile.name {
            extraNoted = profile.name
            logAlerting(HopperEvent(type: "extra", session: sessionID, cwd: FileManager.default.currentDirectoryPath,
                                    from: profile.name, to: profile.name, trigger: "extra", source: "engine",
                                    profiles: EventLog.samples(config, env.paths, now: policy.now)))
        }
        var isAutoMove = false
        if case .autoMove = decision { isAutoMove = true }
        if policy.isUrgent(decision, current: profile), !FileIO.exists(f.ctl), !(userProtected(profile, policy) && isAutoMove) {
            switch decision {
            case .autoMove(let to, _):
                try? FileIO.encode(PendingMove(to: to, trigger: "hard", source: "engine"), to: f.ctl)
                return
            case .park where !limitHit:
                try? FileIO.encode(PendingMove(to: PendingMove.park, trigger: "park", source: "engine"), to: f.ctl)
                return
            default: break
            }
        }
        switch decision {
        case .none:
            // What was asked no longer holds (the target filled up, usage dropped): take the question back.
            if !pendingExists, case .remove = Suggestion.plan(old: FileIO.decode(Suggestion.self, from: f.suggest), new: nil) {
                FileIO.remove(f.suggest)
                FileIO.remove(f.suggestShown)
            }
        case .suggest(let to, let pct):
            // A pause outranks the user's earlier move onto this profile.
            let paused = policy.paused(profile.name)
            guard !pendingExists, !userProtected(profile, policy) else { return }
            let better = !paused && policy.isBetter(to, than: profile, order: order)
            let new = Suggestion(from: profile.name, to: to, percent: pct, reason: paused ? "paused" : better ? Suggestion.better : "threshold",
                                 detail: better ? policy.slotKind(profile) : nil)
            guard case .write = Suggestion.plan(old: FileIO.decode(Suggestion.self, from: f.suggest), new: new) else { return }
            FileIO.remove(f.suggestShown)
            try? FileIO.encode(new, to: f.suggest)
            EventLog.append(HopperEvent(type: "suggest", session: sessionID, cwd: FileManager.default.currentDirectoryPath,
                                        from: profile.name, to: to, trigger: "threshold", source: "engine",
                                        profiles: EventLog.samples(config, env.paths, now: policy.now)), env.paths)
        case .autoMove(let to, _):
            guard !pendingExists, !userProtected(profile, policy) else { return }
            try? FileIO.encode(PendingMove(to: to, trigger: policy.paused(profile.name) ? "paused" : "auto", source: "engine"), to: f.pending)
            logQueue("queued", PendingMove(to: to, trigger: policy.paused(profile.name) ? "paused" : "auto", source: "engine"), from: profile.name, sessionID)
            FileIO.remove(f.suggest)
        case .park:
            // Not after a limit stop: nothing is billed while Claude Code is stopped, so ask instead.
            guard !pendingExists, !limitHit else { return }
            try? FileIO.encode(PendingMove(to: PendingMove.park, trigger: policy.paused(profile.name) ? "paused" : "park", source: "engine"), to: f.pending)
            logQueue("queued", PendingMove(to: PendingMove.park, trigger: policy.paused(profile.name) ? "paused" : "park", source: "engine"), from: profile.name, sessionID)
        }
    }

    /// StopFailure with `rate_limit`, or a login error (this profile cannot run): the turn already ended.
    /// Move if the user confirmed or opted in, else ask.
    private func onLimit(profile: Profile, order: [Profile], files f: SessionFiles, sessionID: String) {
        let login = !FileIO.exists(f.limited)
        let (kind, stop) = login ? ("login", "login_stop") : ("limit", "limit_stop")
        let detail = FileIO.readString(login ? f.loginFailed : f.limited)
        FileIO.remove(f.limited)
        FileIO.remove(f.loginFailed)
        let config = HopperConfig.load(env.paths)
        var policy = Policy.load(config, env.paths, now: FileIO.now())
        // A limit stop on extra usage the profile allows: the account has none left (or has it off) until its reset.
        // A model's own limit (Claude Code names the model) says nothing about the account's extra usage.
        let modelOnly = ["opus", "sonnet", "haiku", "fable"].contains { (detail ?? "").lowercased().contains($0) }
        if !login, !modelOnly, policy.extraRoom(profile) {
            let (until, untilText) = Alerts.quietUntil(Alerts.blockedUntil(policy.limits[profile.name], threshold: config.hard(profile.name), now: policy.now), now: policy.now)
            ExtraStore.markSpent(profile.name, until: until, env.paths)
            say("\(profile.name): extra usage is spent or off, not using it again \(untilText)")
            policy = Policy.load(config, env.paths, now: policy.now)
        }
        let samples = EventLog.samples(config, env.paths, now: policy.now)
        let cwd = FileManager.default.currentDirectoryPath
        EventLog.append(HopperEvent(type: kind, session: sessionID, cwd: cwd, from: profile.name, trigger: kind,
                                    source: "hook", detail: detail, profiles: samples), env.paths)
        // Blocked until the profile's next known reset, at most LIMIT_COOLDOWN: the sample may not show this limit.
        let resets = [policy.limits[profile.name]?.fiveHour, policy.limits[profile.name]?.sevenDay]
            .compactMap { $0 }.filter { $0.isLive(now: policy.now) }.compactMap(\.resetsAt)
        blocked[profile.name] = min(resets.min() ?? .infinity, policy.now + knob("SESSIONHOPPER_LIMIT_COOLDOWN", 3600))
        if userTarget == profile.name { userTarget = nil }
        // Only the user's own move keeps its target: the engine picks again below, with what this stop just showed.
        if var p = FileIO.decode(PendingMove.self, from: f.pending), p.to != PendingMove.park, p.source != "engine" {
            p.trigger = stop
            try? FileIO.encode(p, to: f.pending)
            logQueue("queued", p, from: profile.name, sessionID, detail: "retagged")
            return
        }
        // Only an engine move is left here (a retag returned above): log its drop so the log has no dangling `queued`.
        if let old = FileIO.decode(PendingMove.self, from: f.pending) { logQueue("cancelled", old, from: profile.name, sessionID, detail: "limit") }
        let to = policy.pick(open(order, current: nil, config), excluding: profile.name)
        if config.autoMove, !held(f), let to {
            try? FileIO.encode(PendingMove(to: to.name, trigger: stop, source: "engine"), to: f.pending)
            logQueue("queued", PendingMove(to: to.name, trigger: stop, source: "engine"), from: profile.name, sessionID)
        } else {
            FileIO.remove(f.pending)
            FileIO.remove(f.suggestShown)
            // Which limit it was (e.g. a model's own limit, fixable with /model): Claude Code's words, when it gave any.
            try? FileIO.encode(Suggestion(from: profile.name, to: to?.name, percent: policy.percent(profile.name), reason: kind,
                                          detail: login || detail == "rate_limit" ? nil : detail), to: f.suggest)
            EventLog.append(HopperEvent(type: "suggest", session: sessionID, cwd: cwd, from: profile.name, to: to?.name,
                                        trigger: kind, source: "engine", profiles: samples), env.paths)
        }
    }

    /// End the child at a clean point (or now). Records what was cut off for the relaunch prompt.
    private func end(_ pid: pid_t, files f: SessionFiles, sessionID: String) {
        // Esc writes no Stop: an interrupt record newer than the busy flag means no turn runs, so nothing is cut.
        let busyAt = FileIO.modified(f.busy)  // read before the clear: `old` below needs the pre-clear time
        if let b = busyAt {
            let last = Transcripts.lastTurn(Transcripts.find(conversation(f, sessionID), projects: store))
            if last.interrupted, let at = last.at, at > b { FileIO.remove(f.busy) }
        }
        if !idle(f) {
            // A list from the last turn end while a newer turn runs may be out of date (no newer Stop/SubagentStop).
            let old = (FileIO.modified(f.jobs) ?? 0) < max(busyAt ?? 0, FileIO.modified(f.interrupted) ?? 0)
            try? FileIO.write((old ? "interrupted stale\n" : "interrupted\n") + (FileIO.readString(f.jobs) ?? ""), to: f.killed)
        }
        kill(pid, SIGTERM)
        let deadline = Date().addingTimeInterval(env.killGrace)
        while Date() < deadline {
            if Spawn.reap(pid, block: false) != nil { return }
            Thread.sleep(forTimeInterval: 0.05)
        }
        kill(pid, SIGKILL)
        _ = Spawn.reap(pid, block: true)
    }

    /// Nowhere to run without paid usage. With `waitForReset` and a known reset, waits for it (Ctrl-C stops the
    /// wait) and returns nil with `request` set to carry on there, or to a move the user confirms meanwhile;
    /// otherwise the exit code.
    /// Logs a move or park and lets `Alerts` decide whether it is news.
    private func logAlerting(_ e: HopperEvent) {
        EventLog.append(e, env.paths)
        Alerts.event(e, env: env)
    }

    private func park(sessionID: String, from: Profile?, request: inout PendingMove?, policy: Policy, order: [Profile], files: SessionFiles) -> Int32? {
        let config = policy.config
        // Moving to another profile needs the user's OK unless they opted in: else wait for this one.
        let candidates = config.autoMove || from == nil ? order : order.filter { $0.name == from?.name }
        // Only the gateways go (`manual`): the profile a limit stop blocked is exactly the one whose reset this waits for.
        let asked = (try? config.order(prefer: opts.prefer, only: opts.only)) ?? config.profiles
        let next = config.waitForReset ? policy.nextRoom(Policy.manualFiltered(candidates, asked: asked, gatewayUse: config.gatewayUse, keep: from?.name)).map { (profile: $0.profile, at: $0.at + env.resetSlack) } : nil
        // Somewhere else could take it (another plan, or extra usage allowed elsewhere) but moving needs the user's OK:
        // ask, one card per profile. A confirmed move ends the wait below.
        if let from, !config.autoMove, let to = policy.pick(open(order, current: nil, config), excluding: from.name) {
            try? FileIO.encode(Suggestion(from: from.name, to: to.name, percent: policy.percent(from.name), reason: "threshold"), to: files.suggest)
        }
        logAlerting(HopperEvent(type: "park", session: sessionID, cwd: FileManager.default.currentDirectoryPath,
                                    from: from?.name, to: next?.profile.name, trigger: request?.trigger ?? "launch", source: request?.source ?? "engine",
                                    detail: next.map { "waiting for a reset, continues on \($0.profile.name) after \(ProfileLimits.resetAt($0.at))" },
                                    profiles: EventLog.samples(config, env.paths, now: policy.now)))
        if let from, request?.trigger == "paused" {
            say("parked: \(from.name) is paused and no other profile has room")
        } else if let from, request?.trigger == "park" {
            say("parked: \(from.name) reached \(Int(config.hard(from.name)))% and " + (from.extraUsage == false ? "its extra usage is not allowed" : "\"park before paid usage\" is on"))
        } else if from != nil {
            say("parked: no other profile has room")
        } else if let first = asked.first(where: { !$0.isGateway }),
                  asked.allSatisfy({ p in p.isGateway || policy.signedOut.contains(p.name) || !order.contains { $0.name == p.name } }) {
            // `asked`: this launch's whole order; a profile missing from `order` failed its login check in this launch.
            say("no profile is logged in, so nothing starts. Log one in: sessionhopper login \(first.name)")
        } else {
            say("no profile with room (all at \(Int(config.hardThreshold))%+ of a window); not starting, so nothing runs into paid usage")
        }
        for p in order {
            say("  \(p.name.padding(toLength: 10, withPad: " ", startingAt: 0)) " + (policy.signedOut.contains(p.name) ? "not logged in (sessionhopper login \(p.name))"
                : ProfileLimits.label(policy.limits[p.name], now: policy.now) + (policy.holdNote(p.name).map { " · \($0)" } ?? "")))
        }
        let names = order.filter { !policy.paused($0.name) && !policy.signedOut.contains($0.name) }.map(\.name)
        // A launch at a terminal: let the person choose instead of only waiting or giving up (when there is a choice).
        let menu = from == nil && LaunchMenu.interactive(env.vars) && (!names.isEmpty || next != nil)
        if menu {
            LaunchMenu.lines(names.map { n in (n, config.profile(named: n)?.isGateway == true ? "pay per use"
                                                 : ProfileLimits.label(policy.limits[n], now: policy.now) + "; may bill extra usage") },
                             waitLine: next.map { "wait for a reset: continues on \($0.profile.name) after \(ProfileLimits.resetAt($0.at)), nothing billed meanwhile" })
                .forEach(say)
        }
        /// The menu's answer as the next request; nil = keep waiting. `quit` = stop.
        func answer(block: Bool) -> (request: PendingMove?, quit: Bool)? {
            guard menu, let line = LaunchMenu.readLine(block: block) else { return nil }
            switch LaunchMenu.parse(line, profiles: names, canWait: next != nil) {
            case .wait?: say("waiting"); return nil
            case .quit?: return (nil, true)
            case .force(let name)?:
                try? FileIO.write(name, to: files.hold)
                say("starting on \(name) and holding it there: no park, no automatic move (sessionhopper hold off to undo)")
                return (PendingMove(to: name, trigger: "now", source: "cli"), false)
            case nil:
                say("type w, a number from 1 to \(names.count), or q")
                return nil
            }
        }
        if let next {
            if menu {
                say("waiting for the reset; type another choice any time")
            } else {
            say("waiting for a reset: continues on \(next.profile.name) after \(ProfileLimits.resetAt(next.at)). Nothing runs meanwhile, so nothing is billed.")
            say("Ctrl-C stops waiting (continue later: sessionhopper --resume \(sessionID)). To move it now instead: sessionhopper switch <profile> --session \(files.id)")
            }
            try? FileIO.encode(SessionRecord(session: files.id, resume: sessionID, pid: getpid(), child: 0, profile: from?.name ?? next.profile.name,
                                             cwd: FileManager.default.currentDirectoryPath, started: FileIO.isoNow()), to: files.record)
            try? FileIO.write(String(next.at), to: files.waiting)
            signal(SIGINT, SIG_DFL) // no Claude Code runs to own Ctrl-C
            defer {
                signal(SIGINT, SIG_IGN)
                FileIO.remove(files.waiting)
            }
            var rechecked = FileIO.now()
            /// One look while parked: true = `request` is set, carry on there; false = stop waiting; nil = sleep and look again.
            func look() -> Bool? {
                // A login made meanwhile counts: the marked profiles are checked again once a minute.
                if FileIO.now() - rechecked >= 60 { rechecked = FileIO.now(); Claude.recheckSignedOut(candidates, env: env) }
                if let move = Self.take(files.ctl, files) ?? Self.take(files.pending, files) {
                    FileIO.remove(files.pending)
                    request = move
                    return true
                }
                if let a = answer(block: false) {
                    if a.quit { return false }
                    request = a.request
                    return true
                }
                let c = HopperConfig.load(env.paths)
                let p = Policy.load(c, env.paths, now: FileIO.now() - env.resetSlack)
                if let room = p.pick(open(candidates, current: nil, c, on: from?.name)) {
                    say("\(room.name) has room again, resuming")
                    request = PendingMove(to: room.name, trigger: "wait", source: "engine")
                    return true
                }
                if p.nextRoom(Policy.manualFiltered(candidates, asked: asked, gatewayUse: c.gatewayUse, keep: from?.name)) == nil { return false }
                return nil
            }
            waiting: while !child.terminating {
                // A pool per look (`pooled`): a parked session waits here for hours.
                if let resume = pooled(look) {
                    if resume { return nil }
                    break waiting
                }
                pooled { checkMemory(profile: from ?? next.profile, sessionID: sessionID) }
                Thread.sleep(forTimeInterval: evalInterval)
            }
            if child.terminating { return 128 + SIGTERM }
        } else if menu {
            signal(SIGINT, SIG_DFL) // no Claude Code runs to own Ctrl-C
            defer { signal(SIGINT, SIG_IGN) }
            while !child.terminating {
                guard let a = pooled({ answer(block: false) }) else { Thread.sleep(forTimeInterval: 0.2); continue }
                if a.quit { break }
                request = a.request
                return nil
            }
            if child.terminating { return 128 + SIGTERM }
        }
        printSummary(sessionID, status: "parked" + (from.map { " · last on \($0.name)" } ?? ""), resume: false)
        say("session kept. Continue later:  sessionhopper --resume \(sessionID)")
        say("or on a chosen profile now:     sessionhopper -P <profile> --resume \(sessionID)")
        if opts.hold == nil, let hint = from?.name ?? order.first?.name {
            say("to force and hold it on \(hint), ignoring limits (may bill extra usage):  sessionhopper --resume \(sessionID) --hold \(hint)")
        }
        return 2
    }

    /// Printed as the session ends, after Claude Code's own resume hint: what the session is, not just its id.
    /// Nothing when there is no transcript (no prompt was sent, so there is nothing to resume).
    private func printSummary(_ id: String, status: String, resume: Bool = true) {
        guard let url = Transcripts.find(id, projects: store) else { return }
        let s = Transcripts.summary(of: url)
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.dateFormat = "yyyy-MM-dd HH:mm"
        var lines = ["session summary"]
        func row(_ key: String, _ value: String?) {
            if let value { lines.append("  " + key.padding(toLength: 10, withPad: " ", startingAt: 0) + value) }
        }
        row("name", s.name)
        row("about", s.about)
        for (i, prompt) in s.recent.enumerated() { row(i == 0 ? "recent" : "", "· " + prompt) }
        row("status", status)
        row("started", s.started.map(f.string))
        row("last used", s.lastActive.map(f.string))
        row("folder", env.tilde(FileManager.default.currentDirectoryPath))
        row("id", id)
        if resume { row("resume", "sessionhopper --resume \(id)") }
        say(lines.joined(separator: "\n"))
    }

    private func installSignalHandlers() {
        // Ctrl-C and Ctrl-\ belong to Claude Code, which gets them from the terminal directly.
        signal(SIGINT, SIG_IGN)
        signal(SIGQUIT, SIG_IGN)
        for sig in [SIGTERM, SIGHUP] {
            signal(sig, SIG_IGN)
            let src = DispatchSource.makeSignalSource(signal: sig, queue: .global())
            let box = child
            src.setEventHandler { box.terminate(sig) }
            src.resume()
            signalSources.append(src)
        }
    }
}

final class ChildBox: @unchecked Sendable {
    private let lock = NSLock()
    private var pid: pid_t = 0
    private var _terminating = false
    private var sig: Int32 = 0

    func set(_ p: pid_t) {
        lock.lock(); pid = p; let s = _terminating ? sig : 0; lock.unlock()
        if p > 0, s != 0 { kill(p, s) }   // a signal that came before this child existed
    }

    var terminating: Bool { lock.lock(); defer { lock.unlock() }; return _terminating }

    func terminate(_ sig: Int32) {
        lock.lock()
        _terminating = true
        self.sig = sig
        let p = pid
        lock.unlock()
        if p > 0 { kill(p, sig) }
    }
}

enum Spawn {
    /// posix_spawnp with default dispositions for the signals we ignore, so the child behaves as if the
    /// shell had started it. Same process group: the child keeps the terminal.
    static func run(_ exe: String, args: [String], env: [String: String]) throws -> pid_t {
        #if os(macOS)
        var attr: posix_spawnattr_t?
        #else
        var attr = posix_spawnattr_t()
        #endif
        posix_spawnattr_init(&attr)
        defer { posix_spawnattr_destroy(&attr) }
        var defaults = sigset_t(), empty = sigset_t()
        sigemptyset(&defaults)
        sigemptyset(&empty)
        for s in [SIGINT, SIGQUIT, SIGTERM, SIGHUP, SIGPIPE] { sigaddset(&defaults, s) }
        posix_spawnattr_setsigdefault(&attr, &defaults)
        posix_spawnattr_setsigmask(&attr, &empty)
        posix_spawnattr_setflags(&attr, Int16(POSIX_SPAWN_SETSIGDEF | POSIX_SPAWN_SETSIGMASK))
        let argv: [UnsafeMutablePointer<CChar>?] = ([exe] + args).map { strdup($0) } + [nil]
        let envp: [UnsafeMutablePointer<CChar>?] = env.map { strdup("\($0.key)=\($0.value)") } + [nil]
        defer {
            argv.forEach { free($0) }
            envp.forEach { free($0) }
        }
        var pid: pid_t = 0
        let rc = posix_spawnp(&pid, exe, nil, &attr, argv, envp)
        guard rc == 0 else { throw HopperError("cannot start \(exe): \(String(cString: strerror(rc)))") }
        return pid
    }

    /// Exit code (128 + signal when killed), or nil while it runs.
    static func reap(_ pid: pid_t, block: Bool) -> Int32? {
        var status: Int32 = 0
        let r = waitpid(pid, &status, block ? 0 : WNOHANG)
        if r == 0 { return nil }
        if r < 0 { return errno == EINTR ? nil : 1 }
        let sig = status & 0x7f
        return sig == 0 ? (status >> 8) & 0xff : 128 + sig
    }
}
