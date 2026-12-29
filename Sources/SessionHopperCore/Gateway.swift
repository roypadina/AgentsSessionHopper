import Foundation

/// API-key profiles: the same unmodified `claude`, billed to the user's own key: OpenRouter, the Anthropic API
/// itself, or any Anthropic-compatible gateway (LiteLLM in front of OpenAI, …), through Claude Code's documented variables
/// (https://code.claude.com/docs/en/llm-gateway). Billed per use, so the policy reaches for one only when
/// no subscription profile has room. The key is the user's gateway key, never a Claude login.
public enum Gateway {
    public static let openRouter = "openrouter"
    public static let openRouterURL = "https://openrouter.ai/api"
    /// A Claude Console API key, sent as `X-Api-Key` straight to the Anthropic API.
    public static let anthropic = "anthropic"
    public static let anthropicURL = "https://api.anthropic.com"
    /// Any other Anthropic-compatible endpoint (`baseURL` required), bearer token. Claude Code speaks only the
    /// Anthropic Messages format, so an OpenAI key needs a translating gateway (LiteLLM) or OpenRouter.
    public static let custom = "gateway"
    public static let kinds = [openRouter, anthropic, custom]

    /// For lists and messages: "OpenRouter", "Anthropic API", "gateway llm.example.com".
    public static func kindName(_ p: Profile) -> String {
        switch p.kind {
        case anthropic: return "Anthropic API"
        case custom: return "gateway " + (p.baseURL.flatMap { URL(string: $0)?.host } ?? p.baseURL ?? "?")
        default: return "OpenRouter"
        }
    }

    /// An http(s) URL with a host, for `--gateway`.
    public static func validURL(_ s: String) -> Bool {
        guard let u = URL(string: s), let scheme = u.scheme?.lowercased(), u.host?.isEmpty == false else { return false }
        return scheme == "https" || scheme == "http"
    }
    /// macOS Keychain service; the account is the profile name.
    public static let keychainService = "agents-session-hopper"
    /// Where 1.34.0 and older kept the shared MCP backup in that service. Never a profile's key.
    static let legacyMcpBackupAccount = ".mcp-backup"

    /// Default key file where there is no Keychain: `${XDG_CONFIG_HOME:-~/.config}/agents-session-hopper/<profile>.key`.
    public static func defaultKeyFile(_ p: Profile, env: HopperEnvironment) -> URL {
        let base = env.vars["XDG_CONFIG_HOME"].flatMap { $0.isEmpty ? nil : URL(fileURLWithPath: $0) }
            ?? env.home.appendingPathComponent(".config")
        return base.appendingPathComponent("agents-session-hopper/\(p.name).key")
    }

    /// Where the key comes from, for messages: never the key itself.
    public static func keySource(_ p: Profile, env: HopperEnvironment) -> String {
        if let f = p.keyFile { return env.tilde(expand(f)) }
        #if os(macOS)
        return "Keychain (service \(keychainService), account \(p.name))"
        #else
        if let dir = credentialsDir(env) { return "systemd credential \(dir)/\(p.name)" }
        return env.tilde(defaultKeyFile(p, env: env).path)
        #endif
    }

    /// The API key: `keyFile` when set; else the macOS Keychain; else on Linux the systemd credential
    /// `$CREDENTIALS_DIRECTORY/<profile>` (`LoadCredential=`), else the default key file.
    /// Files must be owned by this user and closed to group and others.
    public static func key(_ p: Profile, env: HopperEnvironment) throws -> String {
        guard p.name != legacyMcpBackupAccount else { throw HopperError("that profile name is reserved") }
        if let f = p.keyFile { return try checkedKey(readKeyFile(expand(f))) }
        #if os(macOS)
        return try checkedKey(keychainKey(p))
        #else
        if let dir = credentialsDir(env), FileManager.default.fileExists(atPath: "\(dir)/\(p.name)") {
            return try checkedKey(readKeyFile("\(dir)/\(p.name)"))
        }
        return try checkedKey(readKeyFile(defaultKeyFile(p, env: env).path))
        #endif
    }

    #if os(macOS)
    private static func keychainKey(_ p: Profile) throws -> String {
        let r = Shell.run("/usr/bin/security", ["find-generic-password", "-s", keychainService, "-a", p.name, "-w"], timeout: 10)
        let k = r.stdout.trimmingCharacters(in: .whitespacesAndNewlines)
        guard r.status == 0, !k.isEmpty else { throw HopperError("\(p.name): no key in the Keychain. Add it: sessionhopper profiles key \(p.name) < keyfile") }
        return k
    }
    #endif

    private static func checkedKey(_ key: String) throws -> String {
        guard FileIO.jsonObject(Data(key.utf8)) == nil else { throw HopperError("a JSON object cannot be used as a profile key") }
        return key
    }

    public enum StoredKey: String, Codable, Sendable { case absent, present, unknown }

    /// File import checks for a name-bound secret without asking the store for its value.
    public static func storedKey(_ name: String, env: HopperEnvironment) -> StoredKey {
        #if os(macOS)
        return storedKey(name) { Shell.run("/usr/bin/security", $0, timeout: 10).status }
        #else
        let key = defaultKeyFile(Profile(name: name, dir: "", exportConfigDir: false), env: env)
        let files = [key] + (credentialsDir(env).map { [URL(fileURLWithPath: $0).appendingPathComponent(name)] } ?? [])
        let kinds = files.map(FileIO.kind)
        if kinds.contains(.other) { return .unknown }
        return kinds.allSatisfy { $0 == .missing } ? .absent : .present
        #endif
    }

    #if os(macOS)
    static func storedKey(_ name: String, find: ([String]) -> Int32) -> StoredKey {
        let status = find(["find-generic-password", "-s", keychainService, "-a", name])
        if status == 0 { return .present }
        return status == 44 ? .absent : .unknown  // errSecItemNotFound (-25300), as an exit status
    }
    #endif

    /// Only an orphaned default credential may be removed here.
    public static func removeStoredProfileKey(_ name: String, env: HopperEnvironment) throws {
        let profile = Profile(name: name, dir: "", exportConfigDir: false)
        let file: URL?
        #if os(macOS)
        file = nil
        #else
        file = defaultKeyFile(profile, env: env)
        #endif
        try requireOrphanedKey(name, defaultFile: file, paths: env.paths)
        guard usesUserHome(env) else { throw HopperError("Use your own home folder to remove a stored key or token.") }
        #if !os(macOS)
        if let dir = credentialsDir(env), FileIO.kind(URL(fileURLWithPath: dir).appendingPathComponent(name)) != .missing {
            throw HopperError("Remove this name's credential from the service settings first.")
        }
        #endif
        let removed = file.map { unlink($0.path) == 0 } ?? deleteStoredKey(profile, env: env)
        guard removed else { throw HopperError("The stored key could not be removed.") }
    }

    static func requireOrphanedKey(_ name: String, defaultFile: URL?, paths: StatePaths) throws {
        guard ProfileFile.validName(name) else { throw HopperError("Enter a valid profile name.") }
        let profiles = try ProfileImport.snapshot(paths).config.profiles
        guard !profiles.contains(where: { ProfileFile.fold($0.name) == ProfileFile.fold(name) }) else {
            throw HopperError("'\(name)' is still in the profile list. Remove it from the list first.")
        }
        if let defaultFile {
            let target = URL(fileURLWithPath: McpShare.resolvedPath(defaultFile))
            let identity = FileIO.identity(target)
            for p in profiles {
                guard let key = p.keyFile else { continue }
                let path = McpShare.resolvedPath(URL(fileURLWithPath: expand(key)))
                if path == target.path || (identity != nil && identity == FileIO.identity(URL(fileURLWithPath: path))) {
                    throw HopperError("'\(p.name)' uses this key file. Change that profile's key file first.")
                }
            }
        }
        if Profiles.hasRunningSession(on: [name], paths: paths) {
            throw HopperError("A session may still be running on '\(name)'. End it before removing the stored key or token.")
        }
        guard try ProfileImport.snapshot(paths).config.profiles == profiles else {
            throw HopperError("The profile list changed. Check it before removing the stored key or token.")
        }
    }

    private static func usesUserHome(_ env: HopperEnvironment) -> Bool {
        guard let real = getpwuid(getuid()).map({ String(cString: $0.pointee.pw_dir) }) else { return false }
        return env.home.standardizedFileURL.path == URL(fileURLWithPath: real).standardizedFileURL.path
    }

    /// Stores `key` where `key(_:env:)` reads it. The key never goes on a command line.
    @discardableResult
    public static func storeKey(_ key: String, for p: Profile, env: HopperEnvironment) throws -> String {
        guard p.name != legacyMcpBackupAccount else { throw HopperError("that profile name is reserved") }
        let k = key.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !k.isEmpty, k.count <= 512, k.allSatisfy({ $0.isASCII && ($0.isLetter || $0.isNumber || "-_.:/".contains($0)) }) else {
            throw HopperError("that does not look like an API key or token (letters, digits, - _ . only)")
        }
        #if os(macOS)
        if p.keyFile == nil {
            // `security -i` reads the command from stdin, so the key is not visible in `ps`.
            let r = Shell.run("/usr/bin/security", ["-i"], stdin: Data("add-generic-password -U -s \(keychainService) -a \(p.name) -w \(k)\n".utf8), timeout: 15)
            guard r.status == 0 else { throw HopperError("could not write the Keychain item (security exit \(r.status))") }
            return keySource(p, env: env)
        }
        #endif
        let url = URL(fileURLWithPath: p.keyFile.map(expand) ?? defaultKeyFile(p, env: env).path)
        try writePrivate(Data((k + "\n").utf8), to: url)
        return env.tilde(url.path)
    }

    /// A Claude profile that is new in the list must not get the key or token of an earlier profile of that name: a stored token
    /// wins over its sign-in. A new API-key profile must not get a setup-token; an API key stays. Called where the user adds it,
    /// not for an import, whose folder is most likely that same profile. Returns a sentence for the user, nil when there was none.
    public static func forgetOldKey(_ p: Profile, env: HopperEnvironment) -> String? {
        guard p.keyFile == nil, p.name != legacyMcpBackupAccount else { return nil }
        #if os(macOS)
        // The Keychain is the real user's, whatever home a test plays: nothing is deleted from it then.
        guard usesUserHome(env) else { return nil }
        if p.isGateway {
            guard (try? keychainKey(p))?.hasPrefix(SetupToken.prefix) == true else { return nil }
        } else {
            guard Shell.run("/usr/bin/security", ["find-generic-password", "-s", keychainService, "-a", p.name], timeout: 10).status == 0 else { return nil }
        }
        #else
        let path = defaultKeyFile(p, env: env)
        guard FileIO.exists(path) else { return nil }
        if p.isGateway {
            guard (try? readKeyFile(path.path))?.hasPrefix(SetupToken.prefix) == true else { return nil }
        }
        #endif
        guard deleteStoredKey(p, env: env) else { return nil }
        let kind = p.isGateway ? "setup-token" : "key or token"
        return "Removed the \(kind) that was still stored for \(p.name), from an earlier profile of that name."
    }

    /// Removes what `storeKey` stored for `p` (Keychain item or key file). Missing is fine.
    public static func deleteKey(_ p: Profile, env: HopperEnvironment) {
        _ = deleteStoredKey(p, env: env)
    }

    private static func deleteStoredKey(_ p: Profile, env: HopperEnvironment) -> Bool {
        guard p.name != legacyMcpBackupAccount else { return false }
        #if os(macOS)
        if p.keyFile == nil {
            return Shell.run("/usr/bin/security", ["delete-generic-password", "-s", keychainService, "-a", p.name], timeout: 15).status == 0
        }
        #endif
        return (try? FileManager.default.removeItem(atPath: p.keyFile.map(expand) ?? defaultKeyFile(p, env: env).path)) != nil
    }

    /// With one of these set, Claude Code does not run on the account's token.
    public static let apiOverrides = ["ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_BASE_URL"]

    /// Variables that send this `claude` to the gateway. Set even when the caller's environment has them.
    public static func environment(_ p: Profile, key: String) -> [String: String] {
        // In interactive mode Claude Code asks once whether to use ANTHROPIC_API_KEY; the answer is remembered.
        var e = p.kind == anthropic ? [
            "ANTHROPIC_BASE_URL": anthropicURL,
            "ANTHROPIC_API_KEY": key,
            "ANTHROPIC_AUTH_TOKEN": ""
        ] : [
            "ANTHROPIC_BASE_URL": p.baseURL ?? openRouterURL,
            "ANTHROPIC_AUTH_TOKEN": key,
            "ANTHROPIC_API_KEY": "",
            "CLAUDE_CODE_ENABLE_GATEWAY_MODEL_DISCOVERY": "1",
            // Claude Code before 2.1.304 turns MCP tool search off behind a gateway: every tool schema
            // then loads up front and long sessions compact over and over.
            "ENABLE_TOOL_SEARCH": "true"
        ]
        for (alias, model) in p.models ?? [:] { e["ANTHROPIC_DEFAULT_\(alias.uppercased())_MODEL"] = model }
        return e
    }

    /// `--model opus` → `--model <gateway name>` when the profile maps that alias.
    public static func modelArgs(_ args: [String], _ p: Profile) -> [String] {
        guard let map = p.models, !map.isEmpty else { return args }
        var out = args
        for i in out.indices {
            if out[i] == "--model", i + 1 < out.count, let m = map[out[i + 1]] { out[i + 1] = m }
            else if out[i].hasPrefix("--model="), let m = map[String(out[i].dropFirst(8))] { out[i] = "--model=\(m)" }
        }
        return out
    }

    /// When a spent key has credit again: the next daily / weekly (Monday) / monthly boundary, 00:00 UTC.
    /// If the guess is early, the next run fails fast on the same error and marks it again.
    public static func nextReset(_ p: Profile, now: Double) -> Double {
        var cal = Calendar(identifier: .gregorian)
        cal.timeZone = TimeZone(identifier: "UTC")!
        let date = Date(timeIntervalSince1970: now)
        let parts: DateComponents
        switch p.resets ?? "daily" {
        case "weekly": parts = DateComponents(hour: 0, minute: 0, weekday: 2)
        case "monthly": parts = DateComponents(day: 1, hour: 0, minute: 0)
        default: parts = DateComponents(hour: 0, minute: 0)
        }
        return cal.nextDate(after: date, matching: parts, matchingPolicy: .nextTime)?.timeIntervalSince1970 ?? now + 86_400
    }

    /// A spent gateway key: full (the `spend` window at 100%) until `until`.
    public static func markFull(_ p: Profile, until: Double, paths: StatePaths, now: Double) {
        try? LimitStore.write(ProfileLimits(fiveHour: nil, sevenDay: nil, spendLimit: LimitWindow(usedPercentage: 100, resetsAt: until),
                                            sampledAt: now), profile: p.name, paths)
    }

    private struct Removal: Codable {
        let name: String
        let time: Double
        let gatewayVariables: [String]
    }

    static let unrecordedRemoval = "The removal could not be noted for sessions that are still open: end them, or a run started inside one can still use this profile's sign-in."

    static func withRemovalLock<T>(_ paths: StatePaths, _ work: () throws -> T) throws -> T {
        let problem = HopperError("The profile removal records could not be locked. Check the settings folder and try again.")
        let lock = open(paths.removedProfiles.path + ".lock", O_CREAT | O_RDWR | O_CLOEXEC | O_NOFOLLOW, 0o600)
        guard lock >= 0 else { throw problem }
        defer { close(lock) }
        var info = stat()
        guard fstat(lock, &info) == 0, info.st_mode & S_IFMT == S_IFREG,
              flock(lock, LOCK_EX) == 0 else { throw problem }
        return try work()
    }

    static func recordRemoval(_ profile: Profile, paths: StatePaths) {
        _ = try? withRemovalLock(paths) { recordRemovals([profile], paths: paths) }
    }

    /// The caller holds the ledger lock while making the config change and adding its removal records.
    static func recordRemovals(_ profiles: [Profile], paths: StatePaths) -> Bool {
        let time = FileIO.now()
        let removals = profiles.map { profile in
            let variables = profile.isGateway ? environment(profile, key: "").keys.sorted() : []
            return Removal(name: profile.name, time: time, gatewayVariables: variables)
        }
        let records = FileIO.decode([Removal].self, from: paths.removedProfiles) ?? []
        let latest = (records + removals).sorted { $0.time < $1.time }.suffix(20)
        do {
            try writePrivate(JSONEncoder().encode(Array(latest)), to: paths.removedProfiles)
            return true
        } catch { return false }
    }

    private static func removalForSession(_ e: [String: String], paths: StatePaths) -> Removal? {
        guard let name = e["SESSIONHOPPER_PROFILE"], let id = e["SESSIONHOPPER_SESSION_ID"], UUID(uuidString: id) != nil,
              let records = FileIO.decode([Removal].self, from: paths.removedProfiles) else { return nil }
        let files = paths.session(id)
        if let launch = e["SESSIONHOPPER_LAUNCH"], let current = FileIO.readString(files.launch), launch != current { return nil }
        guard let session = FileIO.decode(SessionRecord.self, from: files.record), session.profile == name,
              session.session == id, session.child > 0 else { return nil }

        let formatter = ISO8601DateFormatter()
        formatter.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        if let start = formatter.date(from: session.started)?.timeIntervalSince1970 {
            return records.first { $0.name == name && $0.time >= start }
        }
        // Older records can only identify a launch to the second. A removal in that same second is ambiguous.
        formatter.formatOptions = [.withInternetDateTime]
        guard let start = formatter.date(from: session.started)?.timeIntervalSince1970,
              let removal = records.first(where: { $0.name == name && $0.time >= start }),
              removal.time >= start + 1 else { return nil }
        return removal
    }

    /// Claude profiles on a server. Claude Code ranks `CLAUDE_CODE_OAUTH_TOKEN` above the login in a profile's
    /// own folder (https://code.claude.com/docs/en/authentication), so a token in the caller's environment would
    /// run every profile on one account. A profile's own stored token (`profiles key`, a `claude setup-token`)
    /// wins; else the caller's token stays with its marked profile, or the first Claude profile if unmarked.
    /// Never passed to a gateway profile.
    /// `share`: then point an opted-in token profile at the shared MCP login store (`McpShare.apply`).
    public static func applyClaudeToken(_ e: inout [String: String], _ p: Profile, env: HopperEnvironment, share: Bool = true) {
        if p.isGateway { e["CLAUDE_CODE_OAUTH_TOKEN"] = nil; e[tokenOwner] = nil; return }
        // Started inside one of our API-key sessions: its key would win over this profile's account.
        let removal = removalForSession(e, paths: env.paths)
        if let removal {
            for name in removal.gatewayVariables { e[name] = nil }
        } else if let name = e["SESSIONHOPPER_PROFILE"],
           let inherited = HopperConfig.load(env.paths).profile(named: name), inherited.isGateway {
            for key in environment(inherited, key: "").keys { e[key] = nil }
        }
        if let t = try? key(p, env: env) {
            e["CLAUDE_CODE_OAUTH_TOKEN"] = t
            e[tokenOwner] = p.name
        } else {
            let owns = e[tokenOwner].map { $0 == p.name } ?? ownsEnvToken(p, env: env)
            if !owns || (removal != nil && e[tokenOwner] == removal?.name) { e["CLAUDE_CODE_OAUTH_TOKEN"] = nil }
            e[tokenOwner] = e["CLAUDE_CODE_OAUTH_TOKEN"]?.isEmpty == false ? p.name : nil
        }
        if share { McpShare.apply(&e, p, env: env) }
    }

    /// Names the profile the token belongs to, even after a reorder.
    public static let tokenOwner = "SESSIONHOPPER_TOKEN_PROFILE"

    /// An unmarked `CLAUDE_CODE_OAUTH_TOKEN` belongs to the first Claude (non-gateway) profile.
    public static func ownsEnvToken(_ p: Profile, env: HopperEnvironment) -> Bool {
        HopperConfig.load(env.paths).profiles.first { !$0.isGateway }?.name == p.name
    }

    /// Capture ownership for processes that may start another child after the user reorders profiles.
    static func markingCallerToken(_ env: HopperEnvironment) -> HopperEnvironment {
        var env = env
        if env.vars["CLAUDE_CODE_OAUTH_TOKEN"]?.isEmpty != false {
            env.vars[tokenOwner] = nil
        } else if env.vars[tokenOwner] == nil {
            env.vars[tokenOwner] = HopperConfig.load(env.paths).profiles.first { !$0.isGateway }?.name
        }
        return env
    }

    static func credentialsDir(_ env: HopperEnvironment) -> String? {
        env.vars["CREDENTIALS_DIRECTORY"].flatMap { $0.isEmpty ? nil : $0 }
    }

    static func expand(_ path: String) -> String { (path as NSString).expandingTildeInPath }

    static func readKeyFile(_ path: String) throws -> String {
        var st = stat()
        guard stat(path, &st) == 0 else { throw HopperError("no key file at \(path)") }
        guard st.st_uid == getuid(), st.st_mode & 0o077 == 0 else {
            throw HopperError("\(path) must be owned by you and private (chmod 600 \(path))")
        }
        let k = (FileIO.readString(URL(fileURLWithPath: path)) ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        guard !k.isEmpty else { throw HopperError("\(path) is empty") }
        return k
    }

    /// Created 0600 in a 0700 folder, then renamed into place: never readable by others, not even briefly.
    public static func writePrivate(_ data: Data, to url: URL) throws {
        let fm = FileManager.default
        try fm.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        let tmp = url.path + ".tmp-\(getpid())"
        let fd = open(tmp, O_WRONLY | O_CREAT | O_TRUNC, 0o600)
        guard fd >= 0 else { throw HopperError("cannot write \(tmp)") }
        let n = data.withUnsafeBytes { Foundation.write(fd, $0.baseAddress, $0.count) }
        close(fd)
        guard n == data.count, rename(tmp, url.path) == 0 else { unlink(tmp); throw HopperError("cannot write \(url.path)") }
    }
}
