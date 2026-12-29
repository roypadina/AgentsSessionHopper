import Foundation

public enum Profiles {
    /// `~/.claude` and `~/.claude-*` / `~/.claudeN` directories that look like Claude Code profiles.
    /// Read-only: lists directory names, opens nothing inside them.
    public static func discover(home: URL) -> [Profile] {
        let fm = FileManager.default
        let names = (try? fm.contentsOfDirectory(atPath: home.path)) ?? []
        return names.filter { $0 == ".claude" || $0.hasPrefix(".claude-") || ($0.hasPrefix(".claude") && $0.dropFirst(7).allSatisfy(\.isNumber)) }
            .sorted { ($0 == ".claude" ? "" : $0) < ($1 == ".claude" ? "" : $1) }
            .compactMap { entry -> Profile? in
                let name = name(forDir: entry)
                guard !name.hasPrefix(".") else { return nil }
                let dir = home.appendingPathComponent(entry)
                var isDir: ObjCBool = false
                guard fm.fileExists(atPath: dir.path, isDirectory: &isDir), isDir.boolValue else { return nil }
                // A profile has at least one of these (what Claude Code writes into CLAUDE_CONFIG_DIR);
                // plain `.claude-something` tool folders don't. Backup/scratch copies of a profile do, so skip them by name.
                let markers = ["settings.json", "projects", ".claude.json"]
                let lower = entry.lowercased()
                guard entry == ".claude" || !["backup", "swap", "bak", "tmp"].contains(where: lower.contains),
                      entry == ".claude" || markers.contains(where: { fm.fileExists(atPath: dir.appendingPathComponent($0).path) }) else { return nil }
                return Profile(name: name, dir: dir.path, exportConfigDir: entry != ".claude")
            }
    }

    /// `.claude` → default, `.claude-work` → work, `.claude3` → claude3.
    public static func name(forDir entry: String) -> String {
        if entry == ".claude" { return "default" }
        if entry.hasPrefix(".claude-") { return String(entry.dropFirst(8)) }
        return String(entry.dropFirst())
    }

    /// The login email Claude Code keeps in `.claude.json` (`oauthAccount.emailAddress`); not a credential.
    /// Claude Code reads `<CLAUDE_CONFIG_DIR>/.claude.json`, or `~/.claude.json` when the variable is unset.
    /// nil: gateway profile, no file, or no such field.
    public static func email(of profile: Profile, home: URL) -> String? {
        if profile.isGateway { return nil }
        let file = URL(fileURLWithPath: profile.dir).appendingPathComponent(".claude.json")
        let files = profile.exportConfigDir ? [file] : [home.appendingPathComponent(".claude.json"), file]
        for f in files {
            if let e = (FileIO.jsonObject(FileIO.read(f))?["oauthAccount"] as? [String: Any])?["emailAddress"] as? String, !e.isEmpty { return e }
        }
        return nil
    }

    /// Remove a profile from the list, leaving its folder and stored credentials in place.
    public static func remove(_ name: String, paths: StatePaths) throws {
        var config = HopperConfig.load(paths)
        guard let profile = config.profile(named: name) else { throw HopperError("no profile named '\(name)'") }
        config.profiles.removeAll { $0.name == name }
        try config.save(paths)
        Gateway.recordRemoval(profile, paths: paths)
    }

    static func hasRunningSession(on profiles: Set<String>, paths: StatePaths) -> Bool {
        guard !profiles.isEmpty, FileIO.kind(paths.sessionsDir) != .missing else { return false }
        let names = Set(profiles.map(ProfileFile.fold))
        // A child can survive the supervisor. An unreadable registry cannot establish that it is safe to undo.
        guard let files = try? FileIO.fm.contentsOfDirectory(at: paths.sessionsDir, includingPropertiesForKeys: nil) else { return true }
        return files.contains { file in
            guard file.pathExtension == "json" else { return false }
            guard FileIO.kind(file) == .file, let record = FileIO.decode(SessionRecord.self, from: file) else {
                return FileIO.kind(file) != .missing
            }
            guard names.contains(ProfileFile.fold(record.profile)) else { return false }
            return FileIO.isAlive(record.pid) || FileIO.isAlive(record.child)
        }
    }

    public static func isValidName(_ name: String) -> Bool {
        !name.isEmpty && name.count <= 32 && name.allSatisfy { $0.isLetter || $0.isNumber || $0 == "-" || $0 == "_" }
    }

    /// The transcript store every profile must share for a session to move between them.
    public static func projectsDir(_ config: HopperConfig, home: URL) -> URL {
        let base = config.profiles.first?.dir ?? home.appendingPathComponent(".claude").path
        return URL(fileURLWithPath: base).appendingPathComponent("projects").resolvingSymlinksInPath()
    }

    /// Where Claude Code saves the conversations of `profile`.
    static func projects(_ profile: Profile, home: URL) -> URL {
        effectiveDirectory(profile, home: home).appendingPathComponent("projects").resolvingSymlinksInPath()
    }

    static func effectiveDirectory(_ profile: Profile, home: URL) -> URL {
        profile.exportConfigDir ? URL(fileURLWithPath: profile.dir) : home.appendingPathComponent(".claude")
    }

    /// Items shared with the base profile when "share my setup" is on. `settings.json` is copied instead:
    /// Claude Code rewrites it by temp file + rename, which would replace a symlink.
    /// `tasks` (`todos` before Claude Code moved task lists there) and `file-history` carry a session's task list
    /// and /rewind checkpoints across a move.
    /// `sessions` is Claude Code's live-session registry: one list lets sessions on every account find each other
    /// (`@name`, `/peers`, SendMessage). Undocumented Claude Code behaviour; `doctor` shows whether it is on.
    public static let sharedSetup = ["CLAUDE.md", "agents", "commands", "skills", "todos", "tasks", "file-history", "sessions"]

    /// Creates a new profile directory next to `base`. Never overwrites anything that exists.
    /// `projects/` is always linked to the base's (required for hand-off). Returns what it did.
    public static func create(name: String, dir: URL, base: Profile?, home: URL, shareSetup: Bool, paths: StatePaths? = nil) throws -> [String] {
        let fm = FileManager.default
        guard isValidName(name) else { throw HopperError("profile names use letters, digits, - and _ (max 32)") }
        guard !McpShare.isStore(dir.path, paths.map(HopperConfig.load) ?? HopperConfig(), home: home) else {
            throw HopperError("the shared MCP store cannot be used as a profile folder")
        }
        var did: [String] = []
        try fm.createDirectory(at: dir, withIntermediateDirectories: true)
        let baseDir = URL(fileURLWithPath: base?.dir ?? home.appendingPathComponent(".claude").path)
        guard baseDir.standardizedFileURL != dir.standardizedFileURL else { return ["\(dir.path) is the base profile; nothing to link"] }

        let projects = baseDir.appendingPathComponent("projects")
        try fm.createDirectory(at: projects, withIntermediateDirectories: true)
        did.append(link(dir.appendingPathComponent("projects"), to: projects.resolvingSymlinksInPath(), base: base?.name ?? "default"))
        if shareSetup {
            for item in sharedSetup where fm.fileExists(atPath: baseDir.appendingPathComponent(item).path) {
                did.append(link(dir.appendingPathComponent(item), to: baseDir.appendingPathComponent(item).resolvingSymlinksInPath(), base: base?.name ?? "default"))
            }
            let settings = dir.appendingPathComponent("settings.json")
            let baseSettings = baseDir.appendingPathComponent("settings.json")
            if fm.fileExists(atPath: baseSettings.path), !fm.fileExists(atPath: settings.path) {
                // Our hooks in it name the base profile: they would report the new one's usage as the base's.
                if let base, let own = HookInstaller.settingsWithoutOurs(base, paths: paths) { try FileIO.write(own, to: settings) } else {
                    try fm.copyItem(at: baseSettings, to: settings)
                }
                did.append("copied settings.json")
            }
        }
        return did
    }

    private static func link(_ at: URL, to target: URL, base: String) -> String {
        let fm = FileManager.default
        if let dest = try? fm.destinationOfSymbolicLink(atPath: at.path) {
            return URL(fileURLWithPath: dest).resolvingSymlinksInPath().path == target.path ? "\(at.lastPathComponent): already linked" : "\(at.lastPathComponent): links elsewhere, left alone"
        }
        if fm.fileExists(atPath: at.path) { return "\(at.lastPathComponent): exists, left alone" }
        do {
            let finished = try Setup.finishShare(at, into: target, base: base)
            try fm.createSymbolicLink(at: at, withDestinationURL: target)
            return finished ?? "linked \(at.lastPathComponent)"
        } catch {
            return "\(at.lastPathComponent): could not link (\(error.localizedDescription))"
        }
    }

    /// Environment for running the unmodified `claude` under `profile`.
    public static func environment(for profile: Profile, base: [String: String]) -> [String: String] {
        var env = base
        env["CLAUDE_CONFIG_DIR"] = profile.exportConfigDir ? profile.dir : nil
        // Recent Claude Code (seen from 2.1.339) stops a resumed conversation started on another `/login` account at a
        // "This session belongs to another account" dialog; moving across accounts is our whole job.
        env["CLAUDE_CODE_DISABLE_ACCOUNT_DIALOG"] = "1"
        // Inherited from a session on the shared MCP store: each profile's logins live in its own folder, and only
        // an opted-in token profile gets the store back (`McpShare.apply`). `claude auth login` must never write there.
        env[McpShare.startedWith] = nil
        if env.removeValue(forKey: McpShare.envVar) != nil {
            env["DISABLE_LOGIN_COMMAND"] = nil
            env["DISABLE_LOGOUT_COMMAND"] = nil
        }
        return env
    }

    /// What the user runs to log a profile in. Login always happens in Anthropic's own flow.
    public static func loginCommand(for profile: Profile, tilde: (String) -> String) -> String {
        profile.exportConfigDir ? "CLAUDE_CONFIG_DIR=\(tilde(profile.dir)) claude auth login" : "claude auth login"
    }
}

/// Finding and asking the user's own `claude`. Apps started from the Dock get a minimal PATH, so the
/// usual install locations are tried too.
public enum Claude {
    public static func locate(_ env: HopperEnvironment) -> String? {
        let extra = ["\(env.home.path)/.local/bin", "\(env.home.path)/.claude/local", "/opt/homebrew/bin", "/usr/local/bin"]
        let path = ([env.vars["PATH"] ?? ""] + extra).joined(separator: ":")
        return Shell.which(env.claudeBin, path: path)
    }

    /// `claude auth status` exits 0 when logged in (https://code.claude.com/docs/en/cli-reference).
    /// Claude Code checks its own login; we only read the exit code. nil = claude not found or too slow to tell.
    public static func isLoggedIn(_ profile: Profile, env: HopperEnvironment) -> Bool? {
        // A gateway profile needs no Claude login, only its API key.
        if profile.isGateway { return (try? Gateway.key(profile, env: env)) != nil }
        guard let claude = locate(env) else { return nil }
        let authVars = authEnvironment(profile, env: env)
        let r = Shell.run(claude, ["auth", "status"], timeout: 15, env: authVars)
        // 1 = "not logged in"; anything else (our timeout 124, a claude that would not start, a signal) tells nothing.
        guard r.status == 0 || r.status == 1 else { return nil }
        // A profile that runs on the caller's `CLAUDE_CODE_OAUTH_TOKEN` reads differently in callers without it (the
        // menu-bar app, the panel): its "not logged in" stays this caller's answer, never the shared mark.
        if r.status == 0 || (try? Gateway.key(profile, env: env)) != nil ||
            (!Gateway.ownsEnvToken(profile, env: env) && authVars[Gateway.tokenOwner] != profile.name) {
            LoginStore.record(profile.name, loggedIn: r.status == 0, env.paths)
        }
        return r.status == 0
    }

    /// A file import checks the folder's own login. The caller's tokens and billing overrides can mask it.
    static func importedLogin(_ profile: Profile, env: HopperEnvironment) -> Bool? {
        guard let claude = locate(env) else { return nil }
        var vars = Profiles.environment(for: profile, base: env.vars)
        for key in Gateway.apiOverrides + ["CLAUDE_CODE_OAUTH_TOKEN", Gateway.tokenOwner, McpShare.envVar,
                                           "CLAUDE_CODE_USE_BEDROCK", "CLAUDE_CODE_USE_VERTEX", "CLAUDE_CODE_USE_FOUNDRY"] {
            vars[key] = nil
        }
        vars["HOME"] = env.home.path
        vars["DISABLE_UPDATES"] = "1"
        let status = Shell.run(claude, ["auth", "status"], timeout: 15, env: vars).status
        return status == 0 ? true : status == 1 ? false : nil
    }

    /// Checks `profiles` again (Claude ones), refreshing their `LoginStore` marks.
    public static func recheck(_ profiles: [Profile], env: HopperEnvironment) {
        for p in profiles where !p.isGateway { _ = isLoggedIn(p, env: env) }
    }

    /// The profiles marked "not logged in" get one more check before a pick: a login made outside sessionhopper counts at once.
    public static func recheckSignedOut(_ profiles: [Profile], env: HopperEnvironment) {
        recheck(profiles.filter { LoginStore.signedOut($0.name, env.paths) }, env: env)
    }

    /// `recheckSignedOut` plus the profiles with no usage sample yet (a profile that never logged in has none).
    public static func recheckUnknown(_ profiles: [Profile], env: HopperEnvironment) {
        recheck(profiles.filter { LoginStore.signedOut($0.name, env.paths) || LimitStore.read($0.name, env.paths) == nil }, env: env)
    }

    /// The profiles the user named (`-P`, `--hold`) when every one of them is not logged in, else none: then the launch
    /// stops and says why (`notLoggedIn`) instead of starting a Claude Code that only shows its login screen.
    public static func allNamedLoggedOut(_ names: [String], _ config: HopperConfig, env: HopperEnvironment) -> [Profile] {
        // API-key profiles keep their own key check (a missing key skips to the next profile).
        let named = names.compactMap { config.profile(named: $0) }.filter { !$0.isGateway }
        let dead = named.filter { isLoggedIn($0, env: env) == false }
        return dead.count == named.count ? dead : []
    }

    /// Why `profile` cannot take a session: "work: not logged in (sessionhopper login work)", or its missing API key.
    public static func notLoggedIn(_ profile: Profile, env: HopperEnvironment) -> String {
        profile.isGateway ? "\(profile.name): no API key (\(Gateway.keySource(profile, env: env)))"
            : "\(profile.name): not logged in (sessionhopper login \(profile.name))"
    }

    /// What `claude` sees for `profile`'s login: its folder plus the token rules of `Gateway.applyClaudeToken`.
    public static func authEnvironment(_ profile: Profile, env: HopperEnvironment) -> [String: String] {
        var e = Profiles.environment(for: profile, base: env.vars)
        Gateway.applyClaudeToken(&e, profile, env: env)
        return e
    }

    /// Runs an interactive `claude` command (`auth login`, `setup-token`) in this terminal and waits for it. It stays in
    /// our process group, which owns the terminal: Foundation's `Process` gives the child its own group, and Claude Code's
    /// full-screen UI is then stopped (SIGTTOU) before it draws anything. Returns its exit code.
    public static func runInTerminal(_ exe: String, _ args: [String], env: [String: String]) -> Int32 {
        guard let pid = try? Spawn.run(exe, args: args, env: env) else { return 127 }
        // Ctrl-C belongs to claude; we only wait for it.
        let old = signal(SIGINT, SIG_IGN)
        defer { signal(SIGINT, old) }
        var st: Int32 = 0
        while waitpid(pid, &st, 0) < 0, errno == EINTR {}
        return st & 0x7f == 0 ? (st >> 8) & 0xff : 128 + (st & 0x7f)
    }

    /// A double-clickable script that runs the unmodified `claude auth login` for `profile` in Terminal.
    public static func loginScript(_ profile: Profile, env: HopperEnvironment) throws -> URL {
        let url = env.paths.root.appendingPathComponent("login-\(profile.name).command")
        let claude = locate(env) ?? "claude"
        let exportLine = profile.exportConfigDir ? "export CLAUDE_CONFIG_DIR=\(FileIO.shellQuote(profile.dir))\n" : "unset CLAUDE_CONFIG_DIR\n"
        try FileIO.write("#!/bin/sh\n# Log in profile \(profile.name) with Claude Code's own login.\n\(exportLine)exec \(FileIO.shellQuote(claude)) auth login\n", to: url)
        try FileManager.default.setAttributes([.posixPermissions: 0o700], ofItemAtPath: url.path)
        return url
    }
}
