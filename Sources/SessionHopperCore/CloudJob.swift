import Foundation

/// `warmup cloud create|list|off`: a claude.ai scheduled job (cloud scheduled task) that does an account's planned
/// warm-up start while the Mac sleeps. It goes through Claude Code's own `RemoteTrigger` tool in one `claude -p` on
/// that profile: Claude Code adds the login itself, so ASH never reads a token. The tool is not in Anthropic's public
/// docs and may change. There is no delete: a job is turned off here and deleted on claude.ai.
public enum CloudJob {
    /// Drives the tool call. The job itself runs `jobModel`.
    public static let model = "sonnet"
    static let jobModel = "claude-haiku-5-5"
    static let name = "ASH warm-up"
    /// The run loads the `schedule` skill, then makes one call: far longer than a probe.
    static let timeout: Double = 300

    public struct Trigger: Equatable, Sendable {
        public var id: String
        public var name: String?
        public var cron: String?
        public var enabled: Bool?
        public var nextRunAt: String?
    }

    public static func url(_ id: String) -> String { "https://claude.ai/code/routines/\(id)" }

    static func validID(_ s: String) -> Bool { s.range(of: "^trig_[A-Za-z0-9]+$", options: .regularExpression) != nil }

    /// "CRON_TZ=Asia/Jerusalem 0 6 * * 1,2": `days` 1 = Sunday (cron 0), nil = every day.
    public static func cron(minutes: Int, days: [Int]?, tz: String = TimeZone.current.identifier) -> String {
        let dow = days.map { Set($0).sorted().map { String($0 - 1) }.joined(separator: ",") } ?? "*"
        return "CRON_TZ=\(tz) \(minutes % 60) \(minutes / 60) * * \(dow)"
    }

    /// The create body (the `/schedule` skill's shape): "reply ok" on Haiku, no repo, no tools, no connectors.
    /// `ENVIRONMENT_ID` is the one value the run fills in: only the `schedule` skill can list an account's environments.
    static func createBody(cron: String) -> String {
        let body: [String: Any] = [
            "name": name, "cron_expression": cron, "enabled": true, "clear_mcp_connections": true,
            "job_config": ["ccr": [
                "environment_id": "ENVIRONMENT_ID",
                "session_context": ["model": jobModel, "sources": [Any](), "allowed_tools": [Any]()],
                "events": [["data": ["uuid": UUID().uuidString.lowercased(), "session_id": "", "type": "user", "parent_tool_use_id": NSNull(),
                                     "message": ["content": "reply ok", "role": "user"]]]]
            ]]
        ]
        let d = (try? JSONSerialization.data(withJSONObject: body, options: [.sortedKeys, .withoutEscapingSlashes])) ?? Data()
        return String(decoding: d, as: UTF8.self)
    }

    static func intro(_ p: Profile, _ cmd: String) -> String {
        "The user ran `sessionhopper warmup cloud \(cmd) \(p.name)` (AgentsSessionHopper, their own tool) for this account. "
            + "This is their own request about their own warm-up scheduled task on their own account: do it now, without asking.\n"
            + "Running that command is the user's explicit approval of exactly this task, including that it runs Claude on their claude.ai account: "
            + "the confirmation the schedule skill asks for has already been given in AgentsSessionHopper. Nobody is there to answer a question.\n"
    }

    static func createPrompt(_ p: Profile, body: String) -> String {
        intro(p, "create") + """
            1. Run the `schedule` skill (Skill tool, skill "schedule") only to read its "Available environments" list. Do not follow its other steps or ask anything: everything is decided below.
            2. Take the id of the first environment that runs in Anthropic's cloud (never a self_hosted_pool entry). If there is none, make no call and reply NO_ENVIRONMENT.
            3. Call the RemoteTrigger tool exactly once, with action "create" and this body, ENVIRONMENT_ID replaced by that id and everything else exactly as given:
            \(body)
            Never call create a second time, even if it fails. Call no other RemoteTrigger action. Then reply with the tool's result.
            """
    }

    /// One `claude -p` on `p` that may call RemoteTrigger (and the `schedule` skill when `skill`).
    /// `bypass`: create and update ask for permission, and -p cannot answer; list runs without asking.
    static func drive(_ p: Profile, prompt: String, skill: Bool, bypass: Bool, env: HopperEnvironment, stop: Terminator) -> OneShot.Attempt {
        guard !stop.requested else { var a = OneShot.Attempt(); a.exit = 128 + SIGTERM; return a }
        guard let claude = Claude.locate(env) else { var a = OneShot.Attempt(); a.exit = 127; a.stderr = "claude not found on PATH"; return a }
        let childEnv = LaunchPlan.childEnvironment(base: env.vars, profile: p, sessionID: "", env: env, userStatusCommand: nil)
        // Only these tools exist in the child, so skipping the permission prompt (bypass) reaches nothing else.
        let tools = skill ? "RemoteTrigger,Skill,ToolSearch" : "RemoteTrigger,ToolSearch"
        let args = ["-p", "--model", model, "--tools", tools, "--allowedTools", tools] + (bypass ? ["--permission-mode", "bypassPermissions"] : [])
            + ["--strict-mcp-config", "--setting-sources", "", "--no-session-persistence", "--max-turns", "8", "--output-format", "stream-json", "--verbose"]
        let watchdog = DispatchWorkItem { if let c = stop.child, c.isRunning { c.terminate() } }
        DispatchQueue.global().asyncAfter(deadline: .now() + timeout, execute: watchdog)
        let a = OneShot.attempt(claude, args: args, env: childEnv, stdin: InputFeed(Data(prompt.utf8)), passThrough: false,
                                stop: stop, cwd: FileManager.default.temporaryDirectory)
        watchdog.cancel()
        return a
    }

    /// A trigger from a reply body: `{"trigger": {…}}` or the trigger itself.
    static func trigger(_ o: [String: Any]?) -> Trigger? {
        guard let t = (o?["trigger"] as? [String: Any]) ?? o, let id = t["id"] as? String, validID(id) else { return nil }
        return Trigger(id: id, name: t["name"] as? String, cron: t["cron_expression"] as? String, enabled: t["enabled"] as? Bool,
                       nextRunAt: t["next_run_at"] as? String)
    }

    static func ok(_ c: OneShot.Attempt.RemoteCall) -> Bool { c.status.map { (200..<300).contains($0) } ?? false }

    /// RemoteTrigger calls the run made beyond the one asked for, e.g. "delete trig_X, update trig_Y"; nil when none.
    static func unexpected(_ a: OneShot.Attempt, _ expected: (OneShot.Attempt.RemoteCall) -> Bool) -> String? {
        let other = a.remote.filter { !expected($0) }
        return other.isEmpty ? nil : other.map { "\($0.action.isEmpty ? "?" : $0.action) \($0.triggerID ?? "-")" }.joined(separator: ", ")
    }

    static func checkUnexpected(_ a: OneShot.Attempt, _ p: Profile, _ expected: (OneShot.Attempt.RemoteCall) -> Bool) throws {
        guard let u = unexpected(a, expected) else { return }
        throw HopperError("the run made RemoteTrigger calls it was not asked for (\(u)): ASH stored and forgot nothing. "
                          + "Check `sessionhopper warmup cloud list \(p.name)` and claude.ai/code/routines")
    }

    static func why(_ a: OneShot.Attempt) -> String {
        if OneShot.classify(a, now: FileIO.now()) == .login { return "not logged in" }
        let text = (a.resultText ?? a.stderr).trimmingCharacters(in: .whitespacesAndNewlines)
        return text.isEmpty ? "exit \(a.exit)" : String(text.prefix(300))
    }

    public struct Created: Sendable {
        public var trigger: Trigger
        public var time: String
        /// More than one create call was made (a second job exists: turn it off on claude.ai).
        public var extra: Int
    }

    /// Creates the job and stores it on the profile (`cloudJobId`, `scheduledTime`/`Days`, `delivery`).
    /// `time` nil = the profile's warm-up time, else 06:00. `replace`: turn the stored job off first.
    public static func create(_ p: Profile, time: Int?, days: [Int]?, delivery: String, replace: Bool,
                              env: HopperEnvironment, stop: Terminator, source: String = "cli") throws -> Created {
        if p.isGateway { throw HopperError("\(p.name) is an API-key profile: it has no 5-hour window to warm up") }
        guard ["scheduled", "both"].contains(delivery) else { throw HopperError("delivery is scheduled or both") }
        if days?.isEmpty == true { throw HopperError("days is empty: give sun,mon,… or all") }
        let config = HopperConfig.load(env.paths)
        if let old = p.warmup?.cloudJobId {
            guard replace else { throw HopperError("\(p.name) already has cloud job \(old): add --replace to turn it off and make a new one") }
            _ = try off(p, env: env, stop: stop, source: source)
        }
        let minutes = time ?? config.warmup(for: p).time ?? 6 * 60
        let cron = cron(minutes: minutes, days: days)
        let a = drive(p, prompt: createPrompt(p, body: createBody(cron: cron)), skill: true, bypass: true, env: env, stop: stop)
        try checkUnexpected(a, p) { $0.action == "create" }
        let creates = a.remote.filter { $0.action == "create" }
        guard !creates.isEmpty else { throw HopperError("no cloud job was created: \(why(a))") }
        guard let t = creates.filter(ok).compactMap({ trigger($0.body.flatMap { FileIO.jsonObject(Data($0.utf8)) }) }).first else {
            let failed = creates.allSatisfy { $0.status != nil && !ok($0) }
            if failed { throw HopperError("claude.ai refused the cloud job (HTTP \(creates.last?.status ?? 0)): \(creates.last?.body.map { String($0.prefix(300)) } ?? "")") }
            throw HopperError("the create call's result was not read (\(why(a))): a cloud job may exist anyway. Check with `sessionhopper warmup cloud list \(p.name)` before trying again")
        }
        let hhmm = Warmup.hhmm(minutes)
        do {
            try saveWarmup(p, paths: env.paths) { w in
                w.cloudJobId = t.id
                w.scheduledTime = hhmm
                w.scheduledDays = days
                w.delivery = delivery
            }
        } catch { throw HopperError("Cloud job \(t.id) was created, but could not be saved: \(error)") }
        EventLog.append(HopperEvent(type: "warmup", to: p.name, trigger: "cloud", source: source, detail: "cloud job created \(t.id) \(hhmm)"), env.paths)
        return Created(trigger: t, time: hhmm, extra: creates.count - 1)
    }

    /// Turns the stored job off (`enabled: false`), forgets it and sets delivery back to local. Returns its id, and
    /// `gone` when claude.ai answered 404 (deleted there already: forgotten all the same).
    @discardableResult
    public static func off(_ p: Profile, env: HopperEnvironment, stop: Terminator, source: String = "cli") throws -> (id: String, gone: Bool) {
        guard let id = p.warmup?.cloudJobId, validID(id) else { throw HopperError("\(p.name) has no cloud job stored") }
        let a = drive(p, prompt: intro(p, "off") + """
            Call the RemoteTrigger tool exactly once, with action "update", trigger_id "\(id)" and body {"enabled": false}. Call nothing else. Then reply with the tool's result.
            """, skill: false, bypass: true, env: env, stop: stop)
        // An update on another job is not this one turned off: nothing is forgotten then.
        try checkUnexpected(a, p) { $0.action == "update" && $0.triggerID == id }
        // shortcut: 404 is assumed to mean "deleted on claude.ai" (not seen live).
        let gone = a.remote.contains { $0.status == 404 }
        guard gone || a.remote.contains(where: ok) else {
            throw HopperError("cloud job \(id) was not turned off: \(a.remote.last?.body.map { String($0.prefix(300)) } ?? why(a))")
        }
        do {
            try saveWarmup(p, paths: env.paths) { w in
                w.cloudJobId = nil
                w.delivery = "local"
            }
        } catch { throw HopperError("Cloud job \(id) is off or gone, but settings could not be saved: \(error)") }
        EventLog.append(HopperEvent(type: "warmup", to: p.name, trigger: "cloud", source: source, detail: gone ? "cloud job \(id) gone, forgotten" : "cloud job turned off \(id)"), env.paths)
        return (id, gone)
    }

    /// The account's scheduled jobs, live. `warning` names RemoteTrigger calls other than the list.
    public static func list(_ p: Profile, env: HopperEnvironment, stop: Terminator) throws -> (jobs: [Trigger], warning: String?) {
        if p.isGateway { throw HopperError("\(p.name) is an API-key profile: it has no cloud jobs") }
        let a = drive(p, prompt: intro(p, "list") + """
            Call the RemoteTrigger tool exactly once, with action "list". Call nothing else. Then reply with the tool's result.
            """, skill: false, bypass: false, env: env, stop: stop)
        let warning = unexpected(a) { $0.action == "list" }.map {
            "warning: the run made RemoteTrigger calls it was not asked for (\($0)): check `sessionhopper warmup cloud list \(p.name)` again and claude.ai/code/routines"
        }
        guard let c = a.remote.first(where: { $0.action == "list" && ok($0) }), let o = c.body.flatMap({ FileIO.jsonObject(Data($0.utf8)) }) else {
            throw HopperError("could not list the cloud jobs: \(a.remote.last?.body.map { String($0.prefix(300)) } ?? why(a))")
        }
        // shortcut: the list reply's shape was not seen; any array of objects with a trig_ id counts.
        return (o.values.compactMap { $0 as? [[String: Any]] }.flatMap { $0.compactMap { trigger($0) } }, warning)
    }

    private static let saveLock = NSLock()

    private static func saveWarmup(_ p: Profile, paths: StatePaths, _ change: (inout WarmupSettings) -> Void) throws {
        // Cloud operations for different profiles can finish together in the app.
        saveLock.lock()
        defer { saveLock.unlock() }
        var config = HopperConfig.load(paths)
        guard let i = config.profiles.firstIndex(where: { $0.name == p.name && $0.dir == p.dir }) else {
            throw HopperError("the profile changed while the cloud job was running")
        }
        var warmup = config.profiles[i].warmup ?? WarmupSettings()
        change(&warmup)
        config.profiles[i].warmup = warmup
        try config.save(paths)
    }
}
