import Foundation

/// `sessionhopper run -- <claude args>`: one non-interactive `claude -p` run for callers such as a bot or a
/// systemd service. Picks the profile, runs the unmodified `claude`, and when the run fails on a limit
/// retries the same turn on the next profile.
///
/// Usage comes from Claude Code's own output: with `--output-format stream-json` every run prints a
/// `rate_limit_event` with the 5-hour and 7-day utilization and reset times. We read no token; `claude` makes the request.
public enum OneShot {
    public enum Format: String, Sendable { case text, json, streamJSON = "stream-json" }

    /// Exit code when no profile can take the run (EX_TEMPFAIL).
    public static let allFullExit: Int32 = 75

    /// The caller's args with `--output-format stream-json --verbose` (and `-p`) in place of their own
    /// format, which `run` renders back.
    public static func prepare(_ args: [String]) -> (args: [String], format: Format) {
        var out: [String] = []
        var format = Format.text
        var i = 0
        while i < args.count {
            if args[i] == "--output-format", i + 1 < args.count {
                format = Format(rawValue: args[i + 1]) ?? .text
                i += 2
                continue
            }
            if args[i].hasPrefix("--output-format=") {
                format = Format(rawValue: String(args[i].dropFirst(16))) ?? .text
            } else {
                out.append(args[i])
            }
            i += 1
        }
        if !out.contains("-p"), !out.contains("--print") { out.insert("-p", at: 0) }
        out += ["--output-format", "stream-json"]
        if !out.contains("--verbose") { out.append("--verbose") }
        return (out, format)
    }

    /// The conversation id the caller named with `--session-id` or `--resume`.
    public static func sessionID(_ args: [String]) -> String? {
        for flag in ["--session-id", "--resume", "-r"] {
            if let i = args.firstIndex(of: flag), i + 1 < args.count { return args[i + 1] }
            if let v = args.first(where: { $0.hasPrefix(flag + "=") }) { return String(v.dropFirst(flag.count + 1)) }
        }
        return nil
    }

    /// On a retry, `--session-id X` becomes `--resume X` once the failed attempt wrote X's transcript
    /// (Claude Code refuses a `--session-id` that already exists).
    public static func retryArgs(_ args: [String], projects: URL) -> [String] {
        var out = args
        if let i = args.firstIndex(where: { $0.hasPrefix("--session-id=") }) {
            out[i...i] = ["--session-id", String(args[i].dropFirst("--session-id=".count))]
        }
        guard let i = out.firstIndex(of: "--session-id"), i + 1 < out.count,
              Transcripts.find(out[i + 1], projects: projects) != nil else { return args }
        out[i] = "--resume"
        return out
    }

    /// What one attempt printed.
    public struct Attempt: Sendable {
        public var limits: ProfileLimits?
        /// `rate_limit_event` with status "rejected": which window, and when it resets.
        public var rejected: (type: String, resetsAt: Double?)?
        /// `rate_limit_info.status` of the last `rate_limit_event` (allowed, allowed_warning, rejected).
        public var status: String?
        /// The reply ran on extra usage: `isUsingOverage`, or `overageStatus` allowed while the plan's status is not.
        public var overage = false
        public var resultLine: String?
        public var resultText: String?
        public var isError = false
        public var stderr = ""
        public var exit: Int32 = 0
        /// RemoteTrigger tool calls in this run (`warmup cloud`): the action asked for and the HTTP reply, when one came.
        public var remote: [RemoteCall] = []
        public init() {}

        public struct RemoteCall: Sendable {
            public var id: String
            public var action: String
            /// `input.trigger_id` (get/update): which job the call touched.
            public var triggerID: String?
            public var status: Int?
            public var body: String?
        }

        /// Feeds one stdout line.
        public mutating func read(line: String, now: Double) {
            guard let obj = FileIO.jsonObject(Data(line.utf8)) else { return }
            switch obj["type"] as? String {
            case "rate_limit_event":
                guard let info = obj["rate_limit_info"] as? [String: Any] else { return }
                if let l = OneShot.limits(info, now: now) { limits = l }
                status = info["status"] as? String
                if info["isUsingOverage"] as? Bool == true
                    || ((info["overageStatus"] as? String)?.hasPrefix("allowed") == true && status?.hasPrefix("allowed") != true) { overage = true }
                if info["status"] as? String == "rejected" {
                    rejected = (info["rateLimitType"] as? String ?? "five_hour", (info["resetsAt"] as? NSNumber)?.doubleValue)
                }
            case "assistant":
                for c in (obj["message"] as? [String: Any])?["content"] as? [[String: Any]] ?? []
                where c["type"] as? String == "tool_use" && c["name"] as? String == "RemoteTrigger" {
                    let input = c["input"] as? [String: Any]
                    remote.append(RemoteCall(id: c["id"] as? String ?? "", action: input?["action"] as? String ?? "", triggerID: input?["trigger_id"] as? String))
                }
            case "user":
                // The tool's reply text is "HTTP <status>\n<json body>".
                for c in (obj["message"] as? [String: Any])?["content"] as? [[String: Any]] ?? [] where c["type"] as? String == "tool_result" {
                    guard let i = remote.firstIndex(where: { $0.id == c["tool_use_id"] as? String }), let text = c["content"] as? String
                            ?? (c["content"] as? [[String: Any]])?.compactMap({ $0["text"] as? String }).joined() else { continue }
                    let head = text.prefix { $0 != "\n" }
                    remote[i].status = head.hasPrefix("HTTP ") ? Int(head.dropFirst(5)) : nil
                    // create/update append a summary line after the JSON: keep the body up to its last "}" or "]".
                    let rest = text.count > head.count ? String(text.dropFirst(head.count + 1)) : nil
                    remote[i].body = rest.map { r in r.lastIndex { $0 == "}" || $0 == "]" }.map { String(r[...$0]) } ?? r }
                }
            case "result":
                resultLine = line
                resultText = obj["result"] as? String
                isError = obj["is_error"] as? Bool ?? (obj["subtype"] as? String != "success")
            default: break
            }
        }
    }

    /// `rate_limit_info.unifiedWindows` (utilization is a fraction) → the same numbers the status line gives.
    public static func limits(_ info: [String: Any], now: Double) -> ProfileLimits? {
        guard let w = info["unifiedWindows"] as? [String: Any] else { return nil }
        func window(_ key: String) -> LimitWindow? {
            guard let o = w[key] as? [String: Any], let u = (o["utilization"] as? NSNumber)?.doubleValue else { return nil }
            return LimitWindow(usedPercentage: u * 100, resetsAt: (o["resetsAt"] as? NSNumber)?.doubleValue)
        }
        let five = window("five_hour"), week = window("seven_day")
        guard five != nil || week != nil else { return nil }
        return ProfileLimits(fiveHour: five, sevenDay: week, sampledAt: now)
    }

    public enum Failure: Equatable, Sendable {
        case none
        /// Out of quota until then (nil: unknown).
        case limit(until: Double?, weekly: Bool)
        /// Pay-per-use key out of credit (HTTP 402).
        case credits
        /// The login or key does not work.
        case login
        /// Failed for another reason: not retried.
        case other
    }

    static let limitPhrases = ["usage limit", "session limit", "weekly limit", "rate limit", "limit reached", "hit your limit"]
    static let creditPhrases = ["402", "requires more credits", "insufficient credits", "credit balance is too low", "insufficient_quota"]
    static let loginPhrases = ["not logged in", "please run /login", "oauth access token is invalid", "failed to authenticate", "authentication_error",
                               "invalid bearer token", "invalid api key", "401"]

    public static func classify(_ a: Attempt, now: Double) -> Failure {
        if let r = a.rejected { return .limit(until: r.resetsAt, weekly: r.type.contains("seven")) }
        guard a.isError || a.exit != 0 || a.resultLine == nil else { return .none }
        let blob = ((a.resultText ?? "") + "\n" + a.stderr).lowercased()
        if creditPhrases.contains(where: blob.contains) { return .credits }
        if limitPhrases.contains(where: blob.contains) {
            return .limit(until: resetEpoch(blob, now: now), weekly: blob.contains("weekly") || blob.contains("7-day"))
        }
        if loginPhrases.contains(where: blob.contains) { return .login }
        return .other
    }

    /// Reset time in Claude Code's limit text: "limit reached|<epoch>", or "resets Nov 3, 8pm (UTC)" /
    /// "resets 3:30am (UTC)". Only UTC times are read; anything else gives nil.
    public static func resetEpoch(_ text: String, now: Double) -> Double? {
        let t = text.lowercased()
        if let r = t.range(of: #"limit reached\|(\d{9,13})"#, options: .regularExpression) {
            let digits = t[r].split(separator: "|").last.flatMap { Double($0) } ?? 0
            return digits > 1e11 ? digits / 1000 : digits
        }
        guard let r = t.range(of: #"resets (?:([a-z]{3}) (\d{1,2}), )?(\d{1,2})(?::(\d{2}))?\s*([ap]m) \(utc\)"#, options: .regularExpression) else { return nil }
        let words = t[r].dropFirst("resets ".count).replacingOccurrences(of: ",", with: "").replacingOccurrences(of: "(utc)", with: "")
            .split(separator: " ").map(String.init)
        let months = ["jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"]
        var cal = Calendar(identifier: .gregorian)
        cal.timeZone = TimeZone(identifier: "UTC")!
        let today = cal.dateComponents([.year, .month, .day], from: Date(timeIntervalSince1970: now))
        var c = DateComponents(timeZone: cal.timeZone, year: today.year, month: today.month, day: today.day)
        var clock = words.last ?? ""
        if words.count >= 3, let m = months.firstIndex(of: words[0]), let d = Int(words[1]) {
            c.month = m + 1
            c.day = d
            clock = words[2...].joined()
        }
        let pm = clock.hasSuffix("pm")
        let hm = clock.dropLast(2).split(separator: ":")
        guard let h = hm.first.flatMap({ Int($0) }) else { return nil }
        c.hour = h % 12 + (pm ? 12 : 0)
        c.minute = hm.count > 1 ? Int(hm[1]) ?? 0 : 0
        guard var at = cal.date(from: c)?.timeIntervalSince1970 else { return nil }
        if words.count >= 3, months.contains(words[0]) {
            if at < now - 86_400 { at = cal.date(byAdding: .year, value: 1, to: Date(timeIntervalSince1970: at))?.timeIntervalSince1970 ?? at }
        } else if at <= now {
            at += 86_400
        }
        return at
    }

    /// Records what a failed attempt says about its profile, so the next pick passes it over until the reset.
    /// `model`: the run's `--model`; a limit that covers only that model marks only it (`ModelLimits`), not the profile.
    static func markFull(_ p: Profile, _ f: Failure, attempt: Attempt, paths: StatePaths, now: Double, model: String? = nil) {
        if case .limit(let until, _) = f, let r = attempt.rejected, !ModelLimits.accountWide.contains(r.type) {
            ModelLimits.markFull(p.name, keys: [r.type, model ?? ModelLimits.defaultModel], until: until ?? now + 3600, paths, now: now)
            return
        }
        switch f {
        case .credits:
            Gateway.markFull(p, until: Gateway.nextReset(p, now: now), paths: paths, now: now)
        case .limit(let until, let weekly):
            // shortcut: no reset in the output → assume one hour, as the next run's sample corrects it.
            let full = LimitWindow(usedPercentage: 100, resetsAt: until ?? now + 3600)
            try? LimitStore.update(p.name, paths) { stored in
                var l = attempt.limits ?? stored ?? ProfileLimits(fiveHour: nil, sevenDay: nil, sampledAt: now)
                if p.isGateway { l.spendLimit = full } else if weekly { l.sevenDay = full } else { l.fiveHour = full }
                l.sampledAt = now
                return l
            }
        default: break
        }
    }

    /// Runs the turn. `stdin` streams the caller's input to each attempt, from its start.
    public static func run(env: HopperEnvironment, prefer: [String], only: Bool, args callerArgs: [String], stdin: InputFeed,
                           say: (String) -> Void) -> Int32 {
        let env = Gateway.markingCallerToken(env)
        let config = HopperConfig.load(env.paths)
        guard !config.profiles.isEmpty else { say("no profiles yet. Run: sessionhopper profiles import"); return 1 }
        guard let claude = Claude.locate(env) else { say("claude not found on PATH"); return 127 }
        var order: [Profile]
        do { order = try config.order(prefer: prefer, only: only) } catch { say("\(error)"); return 2 }
        let asked = order
        // A model spent on a profile (its own weekly limit) skips that profile for runs on that model.
        let model = modelArg(callerArgs) ?? ModelLimits.defaultModel
        do {
            let now = FileIO.now()
            let spent = Set(order.filter { ModelLimits.isFull($0.name, model: model, env.paths, now: now) }.map(\.name))
            if !spent.isEmpty { say("\(model) is spent on \(spent.sorted().joined(separator: ", ")) until its reset; skipping"); order.removeAll { spent.contains($0.name) } }
        }
        let projects = Profiles.projectsDir(config, home: env.home)
        var (args, format) = prepare(callerArgs)
        let session = sessionID(callerArgs)
        let stop = Terminator()
        var skipped: Set<String> = []
        let current = EventLog.lastServed(session: session, env.paths)
        var last: Attempt?
        var lastProfile: Profile?
        Claude.recheckSignedOut(order, env: env)

        while !stop.requested {
            let now = FileIO.now()
            let policy = Policy.load(config, env.paths, now: now)
            // Under `gateway manual` a skipped (limit, login) Claude profile must not leave only the API key to pick.
            guard let p = policy.pick(Policy.manualFiltered(order.filter { !skipped.contains($0.name) }, asked: asked, gatewayUse: config.gatewayUse),
                                      current: current) else { break }
            // A Claude profile with no login has no usage sample, and "usage unknown" must not read as room.
            if p.isGateway ? Claude.isLoggedIn(p, env: env) != true : Claude.isLoggedIn(p, env: env) == false {
                say(Claude.notLoggedIn(p, env: env) + ", skipping it")
                skipped.insert(p.name)
                continue
            }
            if let from = lastProfile {
                say("\(from.name) cannot take this run, retrying on \(p.name)")
                args = retryArgs(args, projects: projects)
            }
            let childEnv = LaunchPlan.childEnvironment(base: env.vars, profile: p, sessionID: "", env: env, userStatusCommand: nil)
            var a = attempt(claude, args: p.isGateway ? Gateway.modelArgs(args, p) : args, env: childEnv, stdin: stdin,
                            passThrough: format == .streamJSON, stop: stop)
            if let l = a.limits, !p.isGateway { try? LimitStore.write(l, profile: p.name, env.paths); Alerts.usage(p.name, env: env) }
            let failure = classify(a, now: FileIO.now())
            switch failure {
            case .none, .other:
                let served = HopperEvent(type: "run", session: session, cwd: FileManager.default.currentDirectoryPath, from: lastProfile?.name,
                                            to: p.name, trigger: failure == .none ? "ok" : "error", source: "run",
                                            detail: failure == .none ? nil : (a.resultText ?? a.stderr).prefix(200).description)
                EventLog.append(served, env.paths)
                Alerts.event(served, env: env)
                if !p.isGateway { Warmup.recordPrompt(env: env, interactive: false) }
                // Served past the plan on extra usage the profile allows: the `paid` alert (it stays quiet until the plan resets).
                if failure == .none, Policy.load(config, env.paths, now: FileIO.now()).onExtra(p) {
                    Alerts.event(HopperEvent(type: "extra", session: session, cwd: FileManager.default.currentDirectoryPath,
                                             from: p.name, to: p.name, trigger: "extra", source: "run"), env: env)
                }
                emit(a, format)
                return a.exit
            case .limit, .credits, .login:
                // An account-wide stop past the plan on extra usage the profile allows: that extra usage is used up.
                if case .limit(let until, _) = failure, a.rejected.map({ ModelLimits.accountWide.contains($0.type) }) ?? true,
                   Policy.load(config, env.paths, now: FileIO.now()).extraRoom(p) {
                    ExtraStore.markSpent(p.name, until: until ?? FileIO.now() + 3600, env.paths)
                }
                markFull(p, failure, attempt: a, paths: env.paths, now: FileIO.now(), model: model)
                let why = failure == .login ? "login" : failure == .credits ? "credits" : "limit"
                EventLog.append(HopperEvent(type: "limit", session: session, cwd: FileManager.default.currentDirectoryPath, from: p.name,
                                            trigger: why, source: "run", detail: (a.resultText ?? a.stderr).prefix(200).description,
                                            profiles: EventLog.samples(config, env.paths, now: FileIO.now())), env.paths)
                skipped.insert(p.name)
                a.stderr = ""
                last = a
                lastProfile = p
            }
        }
        if stop.requested { return 128 + SIGTERM }
        let policy = Policy.load(config, env.paths, now: FileIO.now())
        let next = policy.nextRoom(order).map { " First reset: \($0.profile.name), \(ProfileLimits.resetAt($0.at))." } ?? ""
        say("no profile can take this run." + next)
        for p in order { say("  \(p.name.padding(toLength: 10, withPad: " ", startingAt: 0)) \(policy.signedOut.contains(p.name) ? "not logged in (sessionhopper login \(p.name))" : skipped.contains(p.name) && LimitStore.read(p.name, env.paths) == nil ? "unusable" : ProfileLimits.label(policy.limits[p.name], now: policy.now))") }
        if let last { emit(last, format) }
        return allFullExit
    }

    /// The value of `--model` / `--model=` in `args`.
    static func modelArg(_ args: [String]) -> String? {
        for (i, a) in args.enumerated() {
            if a == "--model", i + 1 < args.count { return args[i + 1] }
            if a.hasPrefix("--model=") { return String(a.dropFirst(8)) }
        }
        return nil
    }

    /// The caller's format: text = the result text, json = the result object. stream-json went out live.
    static func emit(_ a: Attempt, _ format: Format) {
        switch format {
        case .text: if let t = a.resultText { FileHandle.standardOutput.write(Data((t + "\n").utf8)) }
        case .json: if let l = a.resultLine { FileHandle.standardOutput.write(Data((l + "\n").utf8)) }
        case .streamJSON: break
        }
    }

    /// One `claude` run: stdin in, stdout parsed line by line, stderr shown and kept for classification.
    static func attempt(_ claude: String, args: [String], env: [String: String], stdin: InputFeed, passThrough: Bool, stop: Terminator,
                        cwd: URL? = nil) -> Attempt {
        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: claude)
        proc.arguments = args
        if let cwd { proc.currentDirectoryURL = cwd }
        #if os(Linux)
        // A caller that SIGKILLs us (a timeout) cannot have it forwarded: the kernel ends claude with us instead,
        // so no orphaned turn keeps the conversation busy. setpriv is util-linux, on every common distribution.
        if FileManager.default.isExecutableFile(atPath: "/usr/bin/setpriv") {
            proc.executableURL = URL(fileURLWithPath: "/usr/bin/setpriv")
            proc.arguments = ["--pdeathsig", "TERM", "--", claude] + args
        }
        #endif
        proc.environment = env
        let inPipe = Pipe(), outPipe = Pipe(), errPipe = Pipe()
        proc.standardInput = inPipe
        proc.standardOutput = outPipe
        proc.standardError = errPipe
        var a = Attempt()
        do { try proc.run() } catch {
            a.exit = 127
            a.stderr = "cannot run \(claude): \(error)"
            return a
        }
        stop.child = proc
        let group = DispatchGroup()
        let errBox = LockedData()
        let turn = stdin.turn
        group.enter()
        Thread.detachNewThread { stdin.copy(to: inPipe.fileHandleForWriting, turn: turn); group.leave() }
        DispatchQueue.global().async(group: group) {
            while case let d = errPipe.fileHandleForReading.availableData, !d.isEmpty {
                FileHandle.standardError.write(d)
                errBox.append(d, cap: 64 * 1024)
            }
        }
        var pending = Data()
        /// One read of claude's output; false at its end.
        func pump() -> Bool {
            let d = outPipe.fileHandleForReading.availableData
            guard !d.isEmpty else { return false }
            if passThrough { FileHandle.standardOutput.write(d) }
            pending.append(d)
            while let nl = pending.firstIndex(of: 0x0A) {
                let line = String(decoding: pending[pending.startIndex..<nl], as: UTF8.self)
                pending.removeSubrange(pending.startIndex...nl)
                a.read(line: line, now: FileIO.now())
                // A stream-json claude waits for more input after a failed turn: end its input so it exits and the retry starts.
                if a.resultLine == line {
                    switch classify(a, now: FileIO.now()) { case .limit, .credits, .login: stdin.cut(); default: break }
                }
            }
            return true
        }
        // A pool per read (`pooled`): each read's buffer is autoreleased, and without one a run kept its whole stream.
        while pooled(pump) {}
        if !pending.isEmpty { a.read(line: String(decoding: pending, as: UTF8.self), now: FileIO.now()) }
        proc.waitUntilExit()
        stdin.cut()
        group.wait()
        stop.child = nil
        a.exit = proc.terminationReason == .uncaughtSignal ? 128 + proc.terminationStatus : proc.terminationStatus
        a.stderr = String(decoding: errBox.data, as: UTF8.self)
        return a
    }
}

/// SIGTERM / SIGINT / SIGHUP (systemd stop, Ctrl-C) end the running `claude` and stop retrying.
public final class Terminator: @unchecked Sendable {
    private let lock = NSLock()
    private var _child: Process?
    private var requestedSignal: Int32?
    private var sources: [DispatchSourceSignal] = []

    /// `handleSignals: false` (the app): no process-wide signal handling, only `child` for a timeout.
    public init(handleSignals: Bool = true) {
        guard handleSignals else { return }
        for sig in [SIGTERM, SIGINT, SIGHUP] {
            signal(sig, SIG_IGN)
            let s = DispatchSource.makeSignalSource(signal: sig, queue: .global())
            s.setEventHandler { [weak self] in self?.fire(sig) }
            s.resume()
            sources.append(s)
        }
    }

    var child: Process? {
        get { lock.lock(); defer { lock.unlock() }; return _child }
        set {
            lock.lock()
            _child = newValue
            let sig = requestedSignal
            lock.unlock()
            if let sig, let c = newValue, c.isRunning { kill(c.processIdentifier, sig) }
        }
    }

    var requested: Bool { lock.lock(); defer { lock.unlock() }; return requestedSignal != nil }

    /// Stop a headless child before app exit so its output can be drained and any confirmed result saved.
    public func cancelChild() { fire(SIGKILL) }

    private func fire(_ sig: Int32) {
        lock.lock()
        requestedSignal = sig
        let c = _child
        lock.unlock()
        if let c, c.isRunning { kill(c.processIdentifier, sig) }
    }
}

/// The caller's stdin for `run`: passed to each `claude` as it arrives, and kept, so a retry on the next profile
/// gets the same input. Never read to the end first: a stream-json caller keeps stdin open after its message.
public final class InputFeed: @unchecked Sendable {
    private let cond = NSCondition()
    private var seen = Data()
    private var ended = false
    /// Bumped by `cut()`: ends the copy to the current `claude`.
    private var cuts = 0

    /// Input that is complete already.
    public init(_ data: Data) {
        seen = data
        ended = true
    }

    /// Reads `source` on its own thread until it ends.
    public init(reading source: FileHandle) {
        Thread.detachNewThread { [self] in
            while case let d = source.availableData, !d.isEmpty { cond.sync { seen.append(d); cond.broadcast() } }
            cond.sync { ended = true; cond.broadcast() }
        }
    }

    /// Taken before a `claude` starts; `copy` for it stops at the next `cut()`.
    var turn: Int { cond.sync { cuts } }

    /// Writes all input so far to `h`, then the rest as it arrives; closes `h` at the end of the input or at `cut()`.
    /// Call it on a thread of its own (on Linux it blocks SIGPIPE for that thread).
    func copy(to h: FileHandle, turn: Int) {
        // Input can arrive after claude has ended: that write must fail, not end this process. Not a process-wide
        // SIG_IGN, which Linux children (claude, its tools) would inherit. Linux sends it to the writing thread.
        #if os(Linux)
        var pipeSignal = sigset_t()
        sigemptyset(&pipeSignal)
        sigaddset(&pipeSignal, SIGPIPE)
        pthread_sigmask(SIG_BLOCK, &pipeSignal, nil)
        #else
        _ = fcntl(h.fileDescriptor, F_SETNOSIGPIPE, 1)
        #endif
        var sent = 0
        while true {
            let (chunk, done): (Data, Bool) = cond.sync {
                while sent == seen.count, !ended, cuts == turn { cond.wait() }
                return cuts == turn ? (seen.subdata(in: sent..<seen.count), ended) : (Data(), true)
            }
            sent += chunk.count
            if !chunk.isEmpty, (try? h.write(contentsOf: chunk)) == nil { break }
            if done { break }
        }
        try? h.close()
    }

    /// Closes the current `claude`'s stdin; later input is kept for the next one.
    func cut() { cond.sync { cuts += 1; cond.broadcast() } }
}

final class LockedData: @unchecked Sendable {
    private let lock = NSLock()
    private var buf = Data()
    func append(_ d: Data, cap: Int) { lock.lock(); if buf.count < cap { buf.append(d.prefix(cap - buf.count)) }; lock.unlock() }
    var data: Data { lock.lock(); defer { lock.unlock() }; return buf }
}
