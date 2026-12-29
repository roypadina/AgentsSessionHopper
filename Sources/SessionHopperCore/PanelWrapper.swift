import Foundation

/// The Claude Code VS Code extension's `claudeCode.claudeProcessWrapper`: set it to `sessionhopper` and the
/// extension runs `sessionhopper <its bundled claude> <flags>` for every panel conversation (and `auth status`).
///
/// A panel conversation becomes a supervised session like one in the terminal: it starts on the profile the
/// policy picks, shows in `status` and the app with live usage (`rate_limit_event`), and moves to another profile
/// the same way (usage limit, "move without asking" at a turn end, a better priority freeing up, or a confirmed
/// `switch`). A move restarts `claude --resume <id>` on the new profile behind the extension's back: the wrapper
/// replays the extension's own startup requests, swallows their answers, and for a turn that failed on a limit
/// sends the same message again, so the panel just carries on.
public enum PanelWrapper {
    /// `<absolute path to an executable named claude> ...`: how the extension calls a wrapper.
    public static func isWrapperCall(_ args: [String]) -> Bool {
        guard let first = args.first, first.hasPrefix("/"), (first as NSString).lastPathComponent == "claude" else { return false }
        return FileManager.default.isExecutableFile(atPath: first)
    }

    /// The environment and args for `claude` on profile `p`.
    public static func launch(_ p: Profile, args: [String], env: HopperEnvironment) -> (args: [String], env: [String: String]) {
        var e = Profiles.environment(for: p, base: env.vars)
        if p.isGateway, let key = try? Gateway.key(p, env: env) { e.merge(Gateway.environment(p, key: key)) { _, new in new } }
        Gateway.applyClaudeToken(&e, p, env: env)
        e["SESSIONHOPPER_PROFILE"] = p.name
        return (p.isGateway ? Gateway.modelArgs(args, p) : args, e)
    }

    /// Profiles a panel session may use: gateways only with their key, and never under `gateway manual` (the panel has
    /// no `-P`, so nothing asks for one; `Policy.manualFiltered`).
    static func usable(_ config: HopperConfig, env: HopperEnvironment, excluding: Set<String> = []) -> [Profile] {
        // The panel runs the account's default model: a profile where that one is spent waits for its reset.
        let now = FileIO.now()
        let list = config.profiles.filter { !excluding.contains($0.name) && ($0.isGateway ? Claude.isLoggedIn($0, env: env) == true : !LoginStore.signedOut($0.name, env.paths))
            && !ModelLimits.isFull($0.name, model: ModelLimits.defaultModel, env.paths, now: now) }
        return Policy.manualFiltered(list, asked: config.profiles, gatewayUse: config.gatewayUse)
    }

    /// The profile for this start: by policy (keeping the session's last profile among equals); with every profile
    /// full, the first Claude profile that is not on weekly hold (claude then shows its own usage-limit message in the
    /// panel). The panel cannot wait for a reset: with every Claude profile held, the first one.
    public static func pick(_ config: HopperConfig, env: HopperEnvironment, session: String?, now: Double) -> Profile? {
        // Once per start, never in `usable` (an idle panel calls that every few seconds).
        Claude.recheckUnknown(config.profiles, env: env)
        // The pick's own check too: a first profile on an env token is never marked (`Claude.isLoggedIn`).
        var dead: Set<String> = []
        while let p = pick(usable(config, env: env, excluding: dead), policy: Policy.load(config, env.paths, now: now),
                           current: EventLog.lastServed(session: session, env.paths)) {
            if p.isGateway || Claude.isLoggedIn(p, env: env) != false { return p }
            dead.insert(p.name)
        }
        return nil
    }

    static func pick(_ list: [Profile], policy: Policy, current: String?) -> Profile? {
        policy.pick(list, current: current) ?? list.first { !$0.isGateway && policy.weeklyHold($0.name) == nil } ?? list.first { !$0.isGateway }
    }

    public static func run(env: HopperEnvironment, args: [String], say: @escaping (String) -> Void) -> Int32 {
        let env = Gateway.markingCallerToken(env)
        let claude = args[0]
        let rest = Array(args.dropFirst())
        let config = HopperConfig.load(env.paths)
        let session = OneShot.sessionID(rest)
        guard let p = pick(config, env: env, session: session, now: FileIO.now()) else { return exec(claude, rest, env.vars) }
        // Non-conversation calls (`auth status --json`, MCP helpers): run on the chosen profile, untouched.
        guard rest.contains("--input-format"), rest.contains("stream-json") else {
            let (a, e) = launch(p, args: rest, env: env)
            return exec(claude, a, e)
        }
        return PanelSession(claude: claude, args: rest, profile: p, session: session, env: env, say: say).run()
    }

    static func exec(_ claude: String, _ args: [String], _ env: [String: String]) -> Int32 {
        let argv: [UnsafeMutablePointer<CChar>?] = ([claude] + args).map { strdup($0) } + [nil]
        let envp: [UnsafeMutablePointer<CChar>?] = env.map { strdup("\($0.key)=\($0.value)") } + [nil]
        execve(claude, argv, envp)
        return 127
    }

    /// `--resume <id>` in place of the caller's `--resume` / `--session-id` / `--continue` / `--fork-session`.
    public static func resumeArgs(_ args: [String], session: String) -> [String] {
        var out: [String] = []
        var i = 0
        while i < args.count {
            let a = args[i]
            // `--resume-session-at` names the message to go back to: said again after a move it would cut off all that came since.
            if ["--resume", "-r", "--session-id", "--resume-session-at"].contains(a) { i += 2; continue }
            if a.hasPrefix("--resume=") || a.hasPrefix("--session-id=") || a.hasPrefix("--resume-session-at=") || ["--continue", "-c", "--fork-session"].contains(a) { i += 1; continue }
            out.append(a)
            i += 1
        }
        return out + ["--resume", session]
    }
}

/// One panel conversation: the `claude` behind it, swapped for another profile when the session moves.
final class PanelSession: @unchecked Sendable {
    private let claude: String
    private let args: [String]
    private let env: HopperEnvironment
    private let say: (String) -> Void
    /// Profiles a move found not logged in; under `moveLock`. Kept for this panel session (a first profile is never
    /// marked, so `usable` would offer it again every idle check).
    private var refused: Set<String> = []
    private var profile: Profile
    private var session: String?
    private let lock = NSLock()
    private var child: Process?
    private var childIn: FileHandle?
    /// What the extension sent at startup (`initialize`, later `set_*` requests): replayed to a new `claude`.
    private var setup: [(id: String, line: String)] = []
    /// With `--replay-user-messages` claude repeats each message when it takes it up. Until then it waits here: a move must not lose it.
    private var unread: [Message] = []
    private struct Message { let uuid: String?, body: Data?, line: String }
    private let echoes: Bool
    /// The message of the running turn, for sending it again.
    private var asked: String?
    /// Claude Code skips a message whose name (`uuid`) the conversation has already. One that failed is in there too, so it is
    /// sent again under a new name; the panel only ever sees its own.
    private var renamed: [(name: String, own: String)] = []
    /// Answers to replayed requests, and the echo/init of a replayed start, are not the extension's business.
    private var swallowIDs: Set<String> = []
    private var swallowInit = false
    private var swallowEcho = false
    private var stdinClosed = false
    /// A turn is running (a user message was sent, or claude started one by itself; its result has not come).
    private var busy = false
    /// claude is at work: it said so itself, and a result will come. `busy` begins earlier, when a message is sent.
    private var working = false
    /// Uptime of the end of a turn after which messages still waited. claude picks a waiting message up at once; when it is
    /// silent for `pickUpGrace` nothing runs, and a move may take the message along.
    private var pickUpSince: TimeInterval?
    private static let pickUpGrace: TimeInterval = 5
    /// False with `--no-session-persistence`: any number of such runs may use one name at the same time.
    private let saves: Bool
    /// nil as long as claude has not named the conversation, when another process has it, and when it is not saved: then it is run, but not moved.
    private var owner: Owner?
    private var finished = false
    /// One move decision at a time (turn ends on the reader, idle checks on their own thread).
    private let moveLock = NSLock()
    private let stop = Terminator()

    init(claude: String, args: [String], profile: Profile, session: String?, env: HopperEnvironment, say: @escaping (String) -> Void) {
        self.claude = claude
        self.args = args
        self.profile = profile
        // claude makes a copy of the one that is named there, and says later which.
        self.session = args.contains("--fork-session") ? nil : session
        self.env = env
        self.say = say
        echoes = args.contains("--replay-user-messages")
        saves = !LaunchPlan.savesNothing(args)
    }

    private var files: SessionFiles? { lock.sync { heldFiles } }
    /// `files`, under `lock`.
    private var heldFiles: SessionFiles? { owner == nil ? nil : session.map { env.paths.session($0) } }
    private static func state(_ f: SessionFiles) -> [URL] { [f.record, f.busy, f.pending, f.ctl, f.suggest, f.suggestShown] }
    /// The profile now in use (the idle watcher may change it).
    private var current: Profile { lock.sync { profile } }

    func run() -> Int32 {
        if let session, saves {
            // A panel that is opened again waits for the one before: ended in the middle of a turn, that one takes a few seconds.
            let end = ProcessInfo.processInfo.systemUptime + 6
            while true {
                owner = Owner.of(session, env.paths)
                if owner != nil { break }
                guard ProcessInfo.processInfo.systemUptime < end else { say(Owner.taken(session)); return 1 }
                Thread.sleep(forTimeInterval: 0.1)
            }
            // What was asked of an earlier process on this conversation is over with it.
            let f = env.paths.session(session)
            [f.pending, f.ctl].forEach(FileIO.remove)
        }
        defer { owner?.release() }
        guard spawn(args) else { return 127 }
        if session != nil { publish() }
        log(type: "run", from: nil, to: profile.name, trigger: session == nil ? "start" : "resume")
        Thread.detachNewThread { [self] in pumpStdin() }
        Thread.detachNewThread { [self] in watchIdle() }
        defer { if let f = files { Self.state(f).forEach(FileIO.remove) } }
        while true {
            guard let out = lock.sync({ child?.standardOutput as? Pipe }) else { break }
            var held: [String] = []   // output of a turn that is failing on a limit
            var pending = Data()
            var swapped = false
            /// One read of claude's output; false at its end.
            func pump() -> Bool {
                let d = out.fileHandleForReading.availableData
                guard !d.isEmpty else { return false }
                pending.append(d)
                while !swapped, let nl = pending.firstIndex(of: 0x0A) {
                    let line = String(decoding: pending[pending.startIndex..<nl], as: UTF8.self)
                    pending.removeSubrange(pending.startIndex...nl)
                    swapped = handle(line, held: &held)
                }
                return true
            }
            // A pool per read (`pooled`): a panel lives for days, and each read's buffer is autoreleased.
            while !swapped, pooled(pump) {}
            if swapped { continue }
            // Ended because an idle move replaced it: read the new one.
            if lock.sync({ child?.standardOutput as? Pipe }) !== out { continue }
            if !pending.isEmpty { emit(String(decoding: pending, as: UTF8.self)) }
            held.forEach(emit)
            break
        }
        lock.sync { finished = true }
        let p = lock.sync { child }
        p?.waitUntilExit()
        stop.child = nil
        guard let p else { return 1 }
        return p.terminationReason == .uncaughtSignal ? 128 + p.terminationStatus : p.terminationStatus
    }

    // MARK: claude -> extension

    /// One line from `claude`. Returns true when the session moved to a new `claude` (stop reading the old one).
    private func handle(_ raw: String, held: inout [String]) -> Bool {
        let line = lock.sync { renamed }.reduce(raw) { $0.replacingOccurrences(of: $1.name, with: $1.own) }
        let obj = FileIO.jsonObject(Data(line.utf8))
        let type = obj?["type"] as? String
        if type == "control_response", let r = obj?["response"] as? [String: Any], let id = r["request_id"] as? String,
           lock.sync({ swallowIDs.remove(id) != nil }) { return false }
        let initial = type == "system" && obj?["subtype"] as? String == "init"
        let message = type == "user" && Self.isMessage(obj)
        lock.sync {
            // Each of these belongs to a turn, also to one claude started by itself. A subagent in the background goes on without one.
            let state = type == "command_lifecycle" ? obj?["state"] as? String : nil
            let works = initial || ((type == "assistant" || type == "stream_event") && !(obj?["parent_tool_use_id"] is String)) || state == "started"
            if works { working = true }
            if works || message { turnRuns() } else if pickUpSince != nil { pickUpSince = ProcessInfo.processInfo.systemUptime }
            if let state, ["completed", "cancelled", "discarded", "refused"].contains(state) { over(obj?["command_uuid"] as? String) }
        }
        if initial {
            if let s = obj?["session_id"] as? String, lock.sync({ s == session ? false : { goOn(with: s); return true }() }) { publish() }
            if lock.sync({ let s = swallowInit; swallowInit = false; return s }) { return false }
        }
        if message {
            if lock.sync({ () -> Bool in
                if swallowEcho { swallowEcho = false; return true }
                takenUp(line, obj)
                return false
            }) { return false }
            // Also behind the news of a limit: the panel gets it now, since the one of the next profile is swallowed.
            emit(line)
            return false
        }

        if type == "rate_limit_event", let info = obj?["rate_limit_info"] as? [String: Any] {
            let p = current
            if !p.isGateway, let l = OneShot.limits(info, now: FileIO.now()) { try? LimitStore.write(l, profile: p.name, env.paths); Alerts.usage(p.name, env: env) }
            if info["status"] as? String == "rejected" { held.append(line); return false }
        }
        if !held.isEmpty, type != "result" { held.append(line); return false }
        guard type == "result" else { emit(line); return false }

        // A turn ended (busy stays set until the limit decision, so the idle watcher cannot move in between).
        var a = OneShot.Attempt()
        held.forEach { a.read(line: $0, now: FileIO.now()) }
        a.read(line: line, now: FileIO.now())
        let failure = OneShot.classify(a, now: FileIO.now())
        let p = current
        var why: String?
        func moveOn(replayTurn: Bool) -> Bool {
            guard let why, saves else { return false }
            return moveLock.sync {
                // A profile the move finds not logged in is skipped: try the next one.
                while let next = nextProfile(excluding: refused.union([p.name])) {
                    if move(to: next, trigger: why, replayTurn: replayTurn) { return true }
                    if !refused.contains(next.name) { return false }
                }
                return false
            }
        }
        if failure != .none, failure != .other {
            OneShot.markFull(p, failure, attempt: a, paths: env.paths, now: FileIO.now())
            why = failure == .login ? "login" : failure == .credits ? "credits" : "limit"
            if lock.sync({ asked != nil || !unread.isEmpty }), moveOn(replayTurn: true) {
                held = []
                return true
            }
        }
        // Before the panel sees the result: what it sends next belongs to a new turn.
        let noMessage = lock.sync { () -> Bool in
            let none = asked == nil && unread.isEmpty
            // Several messages can be answered in one turn. An older Claude Code names the last one only.
            let done = (obj?["user_message_uuids"] as? [Any] ?? []).compactMap { $0 as? String } + [obj?["user_message_uuid"] as? String].compactMap { $0 }
            unread.removeAll { $0.uuid.map(done.contains) ?? false }
            asked = nil
            working = false
            if unread.isEmpty { turnIsOver() } else { pickUpSince = ProcessInfo.processInfo.systemUptime }
            return none
        }
        held.forEach(emit)
        held = []
        emit(line)
        if let why {
            // A turn claude started by itself: there is no message to send again.
            if noMessage, moveOn(replayTurn: false) { return true }
            say("\(p.name) cannot go on (\(why)) and " + (saves ? "no profile has room" : "this run is not saved, so it cannot move"))
        }
        return moveLock.sync { turnEnd() }
    }

    // MARK: turns and messages (all under `lock`)

    /// What the user wrote; results of tools are of type `user` too.
    private static func isMessage(_ obj: [String: Any]?) -> Bool {
        !(obj?["parent_tool_use_id"] is String)
            && ((obj?["message"] as? [String: Any])?["content"] as? [[String: Any]])?.contains { $0["type"] as? String == "tool_result" } != true
    }

    private static func body(_ obj: [String: Any]?) -> Data? {
        (obj?["message"] as? [String: Any]).flatMap { try? JSONSerialization.data(withJSONObject: $0, options: .sortedKeys) }
    }

    private func turnRuns() {
        pickUpSince = nil
        if !busy, let f = heldFiles { FileIO.touch(f.busy) }
        busy = true
    }

    private func turnIsOver() {
        busy = false
        pickUpSince = nil
        if let f = heldFiles { FileIO.remove(f.busy) }
    }

    /// claude took a message up. It is known by its name, else by its text; an older extension names none, and then it is the first that waits.
    private func takenUp(_ line: String, _ echo: [String: Any]?) {
        let uuid = echo?["uuid"] as? String, body = Self.body(echo)
        let at = unread.firstIndex { uuid != nil && $0.uuid == uuid } ?? unread.firstIndex { body != nil && $0.body == body }
            ?? (unread.first.map { $0.uuid == nil } == true ? 0 : nil)
        // Not one of ours: another session wrote to this one.
        asked = at.map { unread.remove(at: $0).line } ?? line
    }

    /// claude is through with a message. It says so also of one it never repeats, as when a hook refuses it.
    private func over(_ uuid: String?) {
        unread.removeAll { uuid != nil && $0.uuid == uuid }
        guard echoes, !working, unread.isEmpty else { return }
        asked = nil   // no turn began for it, so no result will come
        turnIsOver()
    }

    /// claude names the conversation it is on: a new one, a copy, or another one than before. What waits in the files of the one
    /// before goes along; its record is ours to remove.
    private func goOn(with id: String) {
        let before = heldFiles, last = owner
        session = id
        owner = saves ? Owner.of(id, env.paths) : nil
        if let old = before {
            if let f = heldFiles {
                for (from, to) in [(old.pending, f.pending), (old.ctl, f.ctl), (old.hold, f.hold), (old.suggest, f.suggest)] { rename(from.path, to.path) }
            }
            Self.state(old).forEach(FileIO.remove)
        }
        last?.release()
        if busy, let f = heldFiles { FileIO.touch(f.busy) }
    }

    private func send(_ line: String) { try? childIn?.write(contentsOf: Data((line + "\n").utf8)) }

    /// `line` under a new name.
    private func anew(_ line: String) -> String {
        guard let own = FileIO.jsonObject(Data(line.utf8))?["uuid"] as? String, !own.isEmpty else { return line }
        let name = UUID().uuidString.lowercased()
        renamed.append((name, own))
        return line.replacingOccurrences(of: own, with: name)
    }

    /// Like the terminal supervisor: an idle session acts on a confirmed move, or a policy move, without waiting
    /// for another turn.
    private func watchIdle() {
        while true {
            Thread.sleep(forTimeInterval: 2)
            let (done, idle) = lock.sync { () -> (Bool, Bool) in
                if let since = pickUpSince, ProcessInfo.processInfo.systemUptime - since >= Self.pickUpGrace { turnIsOver() }
                return (finished || stdinClosed, !busy && session != nil)
            }
            if done { return }
            if idle, moveLock.try() {
                pooled { _ = turnEnd() }   // a pool per look: this thread lives as long as the panel
                moveLock.unlock()
            }
        }
    }

    /// At a turn end: a confirmed move, else the policy (auto-move, a better priority freeing up, suggestions).
    private func turnEnd() -> Bool {
        guard let f = files, !lock.sync({ busy }) else { return false }
        let config = HopperConfig.load(env.paths)
        let cur = current
        let now = Supervisor.asked(f.ctl, f), queued = Supervisor.asked(f.pending, f)
        if let req = now ?? queued {
            let url = now == nil ? f.pending : f.ctl
            let to = req.to == PendingMove.anywhere ? nextProfile(excluding: [cur.name]) : config.profile(named: req.to)
            // Taken first: a cancel from here on is told that it is too late.
            guard Supervisor.take(url, f, decided: req) != nil, let to, to.name != cur.name else { return false }
            guard move(to: to, trigger: req.trigger, replayTurn: false) else {
                // A message that arrived meanwhile defers it to the next turn end or idle check. Not logged in: dropped, not retried.
                if !refused.contains(to.name), !FileIO.exists(url) { try? FileIO.encode(req, to: url) }
                return false
            }
            if now != nil, let queued { _ = Supervisor.take(f.pending, f, decided: queued) }   // replaced by "move now"
            return true
        }
        let held = FileIO.exists(f.hold) || FileIO.exists(env.paths.holdAll)
        let order = PanelWrapper.usable(config, env: env, excluding: refused)
        let policy = Policy.load(config, env.paths, now: FileIO.now())
        switch policy.evaluate(current: cur, order: order, held: held) {
        case .autoMove(let to, _):
            if let p = config.profile(named: to) { return move(to: p, trigger: "auto", replayTurn: false) }
        case .suggest(let to, let pct):
            let old = FileIO.decode(Suggestion.self, from: f.suggest)
            // A dismissed suggestion without a target (a cancelled "next with room" move) covers every target.
            if old?.dismissed != true || (old?.to != nil && old?.to != to) {
                let better = !policy.paused(cur.name) && policy.isBetter(to, than: cur, order: order)
                try? FileIO.encode(Suggestion(from: cur.name, to: to, percent: pct, reason: policy.paused(cur.name) ? "paused" : better ? Suggestion.better : "threshold",
                                              detail: better ? policy.slotKind(cur) : nil), to: f.suggest)
            }
        case .park, .none: break
        }
        return false
    }

    private func nextProfile(excluding: Set<String>) -> Profile? {
        let config = HopperConfig.load(env.paths)
        let policy = Policy.load(config, env.paths, now: FileIO.now())
        return policy.pick(PanelWrapper.usable(config, env: env, excluding: excluding.union(refused)))
    }

    // MARK: moving

    /// Ends this `claude` and resumes the conversation on `to`, replaying the extension's startup requests.
    /// False when it cannot move now: no session id yet, or (outside a re-run) a message is being handled, which
    /// would be lost with the old `claude`.
    // shortcut: waits for the old claude to exit without draining its stdout; fine unless it prints >64 KB after SIGTERM.
    @discardableResult
    private func move(to: Profile, trigger: String, replayTurn: Bool) -> Bool {
        // Never end this claude for a profile that is not logged in; checked before `lock` (the check can take seconds).
        if !to.isGateway, to.name != current.name, Claude.isLoggedIn(to, env: env) == false {
            refused.insert(to.name)
            say(Claude.notLoggedIn(to, env: env) + ", not moving there")
            return false
        }
        if let s = lock.sync({ session }), let why = Control.notShared(Profiles.projects(current, home: env.home), to, home: env.home, conversation: s) {
            refused.insert(to.name)
            say(why)
            return false
        }
        lock.lock()
        guard let s = session, owner != nil, replayTurn || !busy else { lock.unlock(); return false }
        let from = profile
        if let old = child, old.isRunning {
            try? childIn?.close()
            kill(old.processIdentifier, SIGTERM)
            old.waitUntilExit()
        }
        profile = to
        let ok = spawnLocked(PanelWrapper.resumeArgs(args, session: s))
        if ok {
            // claude announces each turn with system/init; only a re-run turn already had its own.
            swallowInit = replayTurn
            // One it had not taken up yet was not repeated to the panel either: that echo passes.
            swallowEcho = replayTurn && echoes && asked != nil
            for (id, line) in setup {
                swallowIDs.insert(id)
                send(line)
            }
            working = false
            if replayTurn, let asked { send(anew(asked)) }
            // The old one had not taken these up: they end with it. After a limit it may have begun with one, and failed again.
            for m in unread { send(replayTurn ? anew(m.line) : m.line) }
            if !unread.isEmpty { turnRuns() }
            if stdinClosed { try? childIn?.close() }
        }
        lock.unlock()
        if let f = files { FileIO.remove(f.suggest); if replayTurn { FileIO.touch(f.busy) } }
        publish()
        log(type: "switch", from: from.name, to: to.name, trigger: trigger)
        say("moved this conversation from \(from.name) to \(to.name) (\(trigger))")
        return ok
    }

    @discardableResult
    private func spawn(_ a: [String]) -> Bool { lock.sync { spawnLocked(a) } }

    private func spawnLocked(_ a: [String]) -> Bool {
        let (cargs, cenv) = PanelWrapper.launch(profile, args: a, env: env)
        let p = Process()
        p.executableURL = URL(fileURLWithPath: claude)
        p.arguments = cargs
        p.environment = cenv
        let i = Pipe(), o = Pipe()
        p.standardInput = i
        p.standardOutput = o
        do { try p.run() } catch { say("cannot run \(claude): \(error)"); return false }
        child = p
        childIn = i.fileHandleForWriting
        stop.child = p
        return true
    }

    // MARK: extension -> claude

    private func pumpStdin() {
        var pending = Data()
        /// One read of the extension's input; false at its end.
        func pump() -> Bool {
            let d = FileHandle.standardInput.availableData
            guard !d.isEmpty else { return false }
            pending.append(d)
            while let nl = pending.firstIndex(of: 0x0A) {
                let line = String(decoding: pending[pending.startIndex..<nl], as: UTF8.self)
                pending.removeSubrange(pending.startIndex...nl)
                // Kept and sent in one step: a move in between would send it twice.
                lock.sync { send(remember(line)) }
            }
            return true
        }
        while pooled(pump) {}   // a pool per read, as on the output side
        lock.sync {
            if !pending.isEmpty { try? childIn?.write(contentsOf: pending) }
            stdinClosed = true
            try? childIn?.close()
        }
    }

    /// Keeps what a move has to send again (under `lock`). Returns the line for the claude that runs now.
    private func remember(_ line: String) -> String {
        guard let obj = FileIO.jsonObject(Data(line.utf8)) else { return line }
        switch obj["type"] as? String {
        case "user":
            if echoes { unread.append(Message(uuid: obj["uuid"] as? String, body: Self.body(obj), line: line)) } else { asked = line }
            busy = true
            if let f = heldFiles { FileIO.touch(f.busy) }
        case "control_request":
            guard let id = obj["request_id"] as? String, let request = obj["request"] as? [String: Any], let sub = request["subtype"] as? String else { break }
            if sub == "initialize" || sub.hasPrefix("set_") {
                setup.removeAll { existing in sub != "initialize" && existing.line.contains("\"subtype\":\"\(sub)\"") }
                setup.append((id, line))
            }
            // The user takes a waiting message back, or stops one: claude may know it under its new name.
            if sub == "cancel_async_message", let uuid = request["message_uuid"] as? String { unread.removeAll { $0.uuid == uuid } }
            if sub == "cancel_async_message" || sub == "interrupt" {
                return renamed.reversed().reduce(line) { $0.replacingOccurrences(of: $1.own, with: $1.name) }
            }
        default: break
        }
        return line
    }

    // MARK: state

    private func emit(_ line: String) { FileHandle.standardOutput.write(Data((line + "\n").utf8)) }

    /// The session record `status`, the app, `switch` and `hold` read.
    private func publish() {
        guard let f = files else { return }
        let (s, pid) = (f.id, lock.sync { child?.processIdentifier ?? 0 })
        try? FileIO.encode(SessionRecord(session: s, resume: s, pid: getpid(), child: pid, profile: profile.name,
                                         cwd: FileManager.default.currentDirectoryPath, started: FileIO.isoNow()), to: f.record)
    }

    private func log(type: String, from: String?, to: String?, trigger: String) {
        let e = HopperEvent(type: type, session: session, cwd: FileManager.default.currentDirectoryPath, from: from, to: to,
                            trigger: trigger, source: "vscode",
                            profiles: type == "switch" ? EventLog.samples(HopperConfig.load(env.paths), env.paths, now: FileIO.now()) : nil)
        EventLog.append(e, env.paths)
        Alerts.event(e, env: env)
    }
}

extension NSLocking {
    func sync<T>(_ body: () throws -> T) rethrows -> T { lock(); defer { unlock() }; return try body() }
}
