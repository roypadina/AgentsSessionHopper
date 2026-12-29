import Foundation
#if canImport(CryptoKit)
import CryptoKit
#endif

/// Shared MCP logins: opted-in Claude profiles that run on their own `claude setup-token` keep their MCP OAuth
/// logins (Atlassian, Slack, Notion, …) in ONE store, so each MCP server is logged in once for all of them.
///
/// Claude Code keeps the account login (`claudeAiOauth`) and the MCP logins (`mcpOAuth`) in one secure-storage
/// object: `<dir>/.credentials.json` on Linux, a Keychain item on macOS. The undocumented
/// `CLAUDE_SECURESTORAGE_CONFIG_DIR` moves that object away from `CLAUDE_CONFIG_DIR` (anthropics/claude-code#79223;
/// on macOS the Keychain service becomes `Claude Code-credentials-<sha256(dir)[:8]>`). The account then comes only
/// from `CLAUDE_CODE_OAUTH_TOKEN`, which wins over a stored login, so each profile stays on its own account.
/// `/login` would write an account login into the shared store and `/logout` deletes the whole store, so both
/// are turned off for these sessions.
public enum McpShare {
    public static let envVar = "CLAUDE_SECURESTORAGE_CONFIG_DIR"
    /// Names the store a session was started with: it stays a shared one when the user picks another store meanwhile.
    static let startedWith = "SESSIONHOPPER_MCP_STORE"
    public static let defaultStore = "~/.claude-mcp-store"
    static let accountKey = "claudeAiOauth"
    static let mcpKey = "mcpOAuth"

    /// The shared store folder (`HopperConfig.mcpStore`, default `~/.claude-mcp-store`). Claude Code hashes this
    /// exact string for the Keychain name, so it is always the same absolute path with no trailing slash.
    public static func store(_ config: HopperConfig, env: HopperEnvironment) -> String {
        store(config, home: env.home)
    }

    static func store(_ config: HopperConfig, home: URL) -> String {
        let raw = config.mcpStore ?? defaultStore
        let path = raw == "~" || raw.hasPrefix("~/") ? home.path + raw.dropFirst(1) : (raw as NSString).expandingTildeInPath
        return URL(fileURLWithPath: path).standardizedFileURL.path
    }

    /// `dir` is the shared store's folder, however it is written: never a profile.
    public static func isStore(_ dir: String, _ config: HopperConfig, home: URL) -> Bool {
        resolvedPath(URL(fileURLWithPath: dir)) == resolvedPath(URL(fileURLWithPath: store(config, home: home)))
    }

    // Resolve symlinks even when the store or profile folder has yet to be created.
    static func resolvedPath(_ url: URL, linksLeft: Int = 40) -> String {
        if let path = realpath(url.path, nil) {
            defer { free(path) }
            return String(cString: path)
        }
        let parent = url.deletingLastPathComponent()
        guard parent.path != url.path, !parent.path.isEmpty, linksLeft > 0 else { return url.path }
        if let target = try? FileManager.default.destinationOfSymbolicLink(atPath: url.path) {
            let destination = target.hasPrefix("/") ? URL(fileURLWithPath: target) : parent.appendingPathComponent(target)
            return resolvedPath(destination, linksLeft: linksLeft - 1)
        }
        return URL(fileURLWithPath: resolvedPath(parent, linksLeft: linksLeft))
            .appendingPathComponent(url.lastPathComponent).standardizedFileURL.path
    }

    public static func storeRefusal(_ dir: String, config: HopperConfig, env: HopperEnvironment) -> String? {
        if let why = overlapRefusal(dir, config: config, env: env) { return why }
        do {
            if case .object(let obj) = try backend(dir, env: env).read(), obj[accountKey] != nil {
                return "that folder's store already holds a Claude account login"
            }
        } catch {
            return "cannot check the new shared MCP store: \(error)"
        }
        return nil
    }

    static func foldersOverlap(_ a: String, _ b: String) -> Bool {
        func contains(_ parent: String, _ child: String) -> Bool {
            parent == child || child.hasPrefix(parent == "/" ? "/" : parent + "/")
        }
        return contains(a, b) || contains(b, a)
    }

    /// Asked before every use, not only when the store is chosen: its folder may have become a link to a profile since.
    private static func overlapRefusal(_ dir: String, config: HopperConfig, env: HopperEnvironment, allowLegacy: Bool = false) -> String? {
        let storeURL = URL(fileURLWithPath: dir)
        let path = resolvedPath(storeURL)
        for profile in [env.home.appendingPathComponent(".claude").path] + config.profiles.map(\.dir) {
            let profileURL = URL(fileURLWithPath: profile)
            guard foldersOverlap(path, resolvedPath(profileURL)) else { continue }
            // Keep stores explicitly placed in a profile folder by older versions.
            if allowLegacy, foldersOverlap(storeURL.standardizedFileURL.path, profileURL.standardizedFileURL.path) { continue }
            return "the shared MCP store overlaps a profile folder: \(env.tilde(profile))"
        }
        return nil
    }

    private static func apiOverride(_ vars: [String: String]) -> String? {
        Gateway.apiOverrides.first { vars[$0]?.isEmpty == false }
    }

    /// The profile's `claude` gets its stored setup-token or a caller token belonging to this profile.
    public static func hasToken(_ p: Profile, env: HopperEnvironment) -> Bool {
        var e = env.vars
        Gateway.applyClaudeToken(&e, p, env: env, share: false)
        return !(e["CLAUDE_CODE_OAUTH_TOKEN"] ?? "").isEmpty
    }

    /// Called after the profile's token is set (`Gateway.applyClaudeToken`). Shares the store only for an opted-in
    /// Claude profile that runs on a token: without one, the account login itself would land in the shared store.
    /// A store the guard cannot check (locked, symlinked) is not used: the profile then runs on its own store.
    static func apply(_ e: inout [String: String], _ p: Profile, env: HopperEnvironment) {
        guard p.mcpShare == true, !p.isGateway, !(e["CLAUDE_CODE_OAUTH_TOKEN"] ?? "").isEmpty,
              apiOverride(e) == nil else { return }
        let config = HopperConfig.load(env.paths)
        let dir = store(config, env: env)
        guard (try? guardStore(dir, config: config, env: env)) != nil else { return }
        e[envVar] = dir
        e[startedWith] = dir
        e["DISABLE_LOGIN_COMMAND"] = "1"
        e["DISABLE_LOGOUT_COMMAND"] = "1"
    }

    /// This process runs inside a session that uses the shared store (set by `apply`, inherited by hooks and tools).
    public static func inSharedSession(_ env: HopperEnvironment) -> Bool {
        guard let d = env.vars[envVar], !d.isEmpty else { return false }
        return d == env.vars[startedWith] || d == store(HopperConfig.load(env.paths), env: env)
    }

    /// SessionStart / Stop hooks: check the shared store for changes.
    static func guardIfShared(_ env: HopperEnvironment) {
        // Leave time for the rest of the hook's 10-second budget.
        let deadline = ProcessInfo.processInfo.systemUptime + 5
        if inSharedSession(env), let d = env.vars[envVar] {
            let config = HopperConfig.load(env.paths)
            _ = try? withLock(d, config: config, env: env, deadline: deadline) {
                try guardStore(backend(d, env: env, deadline: deadline), deadline: deadline)
            }
        }
    }

    fileprivate static func timeLeft(until deadline: TimeInterval?) throws -> TimeInterval {
        guard let deadline else { return 15 }
        let left = deadline - ProcessInfo.processInfo.systemUptime
        guard left > 0 else { throw HopperError("the shared MCP store check ran out of time") }
        return left
    }

    /// `mcp status` / `doctor`: per Claude profile whether it shares, then the store (names only).
    public static func statusLines(_ config: HopperConfig, env: HopperEnvironment, showStore: Bool = false) -> [String] {
        var lines = config.profiles.filter { !$0.isGateway }.map { p -> String in
            guard p.mcpShare == true else { return "\(p.name): own MCP logins" }
            return hasToken(p, env: env) ? "\(p.name): shares MCP logins (runs on its setup-token; /login and /logout are off)"
                : "\(p.name): share is on, but it has no setup-token, so it keeps its own MCP logins. Run: sessionhopper login \(p.name) --token"
        }
        let sharing = config.profiles.contains { $0.mcpShare == true }
        if sharing || showStore { lines += describe(store(config, env: env), config: config, env: env) }
        if sharing {
            // As a session would get them: those of our own API-key sessions are removed for a Claude profile.
            var vars = env.vars
            if let p = config.profiles.first(where: { $0.mcpShare == true }) { Gateway.applyClaudeToken(&vars, p, env: env, share: false) }
            if let name = apiOverride(vars) { lines.append("(\(name) is set here: sessions started here do not share)") }
            lines.append("(MCP logins a profile made before it shared stay in its own store: log in once more with /mcp in a shared session)")
        }
        return lines
    }

    #if os(macOS)
    /// `login --token`: drops a Keychain item Claude Code may have made for the throwaway folder.
    public static func forgetThrowaway(_ dir: String, env: HopperEnvironment) {
        guard env.vars["SESSIONHOPPER_MCP_BACKEND"] != "file" else { return }
        KeychainStore.remove(dir: dir, user: env.vars["USER"] ?? NSUserName())
    }
    #endif

    // MARK: - Store guard

    enum Contents {
        case missing, invalid, object([String: Any])
        func matches(_ other: Contents) -> Bool {
            switch (self, other) {
            case (.missing, .missing), (.invalid, .invalid): return true
            case (.object(let a), .object(let b)): return (try? McpShare.json(a)) == (try? McpShare.json(b))
            default: return false
            }
        }
    }

    static func sameJSON(_ a: Data?, _ b: Data?) -> Bool {
        guard let x = FileIO.jsonObject(a), let y = FileIO.jsonObject(b) else { return a == b }
        return NSDictionary(dictionary: x).isEqual(to: y)
    }

    struct Outcome {
        /// New store contents to write, nil = unchanged.
        var store: [String: Any]?
        /// New backup to write, nil = unchanged.
        var backup: [String: Any]?
        var notes: [String] = []
    }

    static let keptBackup = "the MCP login backup is kept. Use sessionhopper mcp restore or sessionhopper mcp clear."

    static func logins(_ obj: [String: Any]?) -> [String: Any] {
        obj?[mcpKey] as? [String: Any] ?? [:]
    }

    /// What the guard does, as a pure function. Tests key names only; values are carried, never shown.
    /// - an account login in the store → removed (accounts come from tokens only)
    /// - MCP logins present → backed up (`{mcpOAuth}` only)
    /// - store deleted or its MCP logins gone → left so: a sign-out looks the same. `restore` is the user's call
    /// - signed out of the last server → the backup is emptied
    /// - not valid JSON → left alone
    static func plan(_ current: Contents, backup: [String: Any]?) -> Outcome {
        var out = Outcome()
        let saved = logins(backup)
        var obj: [String: Any]
        switch current {
        case .invalid: out.notes.append("the shared MCP store is not valid JSON; left alone"); return out
        case .missing:
            if !saved.isEmpty { out.notes.append(keptBackup) }
            return out
        case .object(let o): obj = o
        }
        let stripped = obj.removeValue(forKey: accountKey) != nil
        if stripped {
            // A login emptied it, not the user: left in, the next run would take it for a sign-out and empty the backup.
            if logins(obj).isEmpty { obj.removeValue(forKey: mcpKey) }
            out.store = obj
            out.notes.append("removed an account login from the shared MCP store")
        }
        let mcp = logins(obj)
        if !mcp.isEmpty || (!stripped && obj[mcpKey] is [String: Any]) {
            if !NSDictionary(dictionary: saved).isEqual(to: mcp) { out.backup = [mcpKey: mcp] }
        } else if !saved.isEmpty {
            out.notes.append(keptBackup)
        }
        return out
    }

    private static func withLock<T>(_ dir: String, config: HopperConfig, env: HopperEnvironment,
                                    deadline: TimeInterval? = nil, _ body: () throws -> T) throws -> T {
        // An open session's earlier store may have become a new profile's folder.
        if let why = overlapRefusal(dir, config: config, env: env, allowLegacy: isStore(dir, config, home: env.home)) { throw HopperError(why) }
        try FileManager.default.createDirectory(atPath: dir, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        chmod(dir, 0o700)
        let lock = open(dir + "/.guard.lock", O_RDWR | O_CREAT | O_CLOEXEC, 0o600)
        guard lock >= 0 else { throw HopperError("cannot open \(dir)/.guard.lock") }
        defer { close(lock) }
        var tries = 0
        while flock(lock, LOCK_EX | LOCK_NB) != 0 {
            tries += 1
            guard tries < 100 else { throw HopperError("the shared MCP store is locked by another process") }
            usleep(UInt32(min(100_000, try timeLeft(until: deadline) * 1_000_000)))
        }
        _ = try timeLeft(until: deadline)
        return try body()
    }

    /// Runs `plan` on the store in `dir` under a lock (Claude Code sessions on several profiles share it).
    /// Throws when the store cannot be checked: the caller then does not use it.
    @discardableResult
    public static func guardStore(_ dir: String, config: HopperConfig, env: HopperEnvironment) throws -> [String] {
        try withLock(dir, config: config, env: env) { try guardStore(backend(dir, env: env)) }
    }

    static func guardStore(_ b: StoreBackend, deadline: TimeInterval? = nil) throws -> [String] {
        let before = try b.read()
        var oversizedBackup = false
        if case .object(let obj) = before {
            let mcp = logins(obj)
            oversizedBackup = !mcp.isEmpty && !b.backupFits([mcpKey: mcp])
        }
        // A backup that cannot be read must not cost the session its working logins.
        _ = try timeLeft(until: deadline)
        try? b.adoptOldBackup()
        _ = try timeLeft(until: deadline)
        let backup = (try? b.readBackup()) ?? nil
        _ = try timeLeft(until: deadline)
        var out = plan(before, backup: backup)
        guard oversizedBackup || out.store != nil || out.backup != nil else { return out.notes }
        // Claude Code doesn't take our lock: if it wrote meanwhile (an MCP token refresh), leave its write; the next run retries.
        guard try before.matches(b.read()) else { return ["the shared MCP store changed while checking it; will try again next time"] }
        _ = try timeLeft(until: deadline)
        if let obj = out.store {
            if b.fits(obj) {
                try b.write(obj)
            } else {
                out.notes[0] = accountTooLarge
            }
        }
        if oversizedBackup {
            _ = try timeLeft(until: deadline)
            try? b.removeBackup()
            out.notes.append(backupTooLarge)
        } else if let obj = out.backup {
            _ = try timeLeft(until: deadline)
            do { try b.writeBackup(obj) } catch { out.notes.append("the MCP logins could not be backed up: \(error)") }
        }
        return out.notes
    }

    /// Before another folder is chosen: a backup made by 1.34.0 or older goes to the store it was made of.
    public static func settleOldBackup(_ dir: String, env: HopperEnvironment) throws { try backend(dir, env: env).adoptOldBackup() }

    private static let accountTooLarge = "kept the account login because the shared MCP store is too large to rewrite"
    private static let backupTooLarge = "the MCP logins are too large for a backup"

    public static func restore(_ dir: String, config: HopperConfig, env: HopperEnvironment) throws -> [String] {
        try withLock(dir, config: config, env: env) { try restore(backend(dir, env: env)) }
    }

    static func restore(_ b: StoreBackend) throws -> [String] {
        try b.adoptOldBackup()
        let before = try b.read()
        var obj: [String: Any]
        switch before {
        case .missing: obj = [:]
        case .invalid: throw HopperError("the shared MCP store is not valid JSON")
        case .object(let current): obj = current
        }
        guard logins(obj).isEmpty else { throw HopperError("the shared MCP store already has MCP logins") }
        let saved = logins(try b.readBackup())
        guard !saved.isEmpty else { throw HopperError("there are no MCP logins in the backup") }
        obj[mcpKey] = saved
        obj.removeValue(forKey: accountKey)
        guard try before.matches(b.read()) else { throw HopperError("the shared MCP store changed while restoring; try again") }
        try b.write(obj)
        return servers(obj)
    }

    public static func clear(_ dir: String, config: HopperConfig, env: HopperEnvironment) throws {
        try withLock(dir, config: config, env: env) {
            let b = backend(dir, env: env)
            try b.adoptOldBackup()
            try b.removeBackup()
            try b.removeStore()
        }
    }

    /// Key names and MCP server names in the store, for `mcp status` and `doctor`.
    public static func describe(_ dir: String, config: HopperConfig, env: HopperEnvironment) -> [String] {
        let b = backend(dir, env: env)
        var lines = ["store \(env.tilde(dir)) (\(b.name))"]
        if let why = overlapRefusal(dir, config: config, env: env, allowLegacy: true) {
            return lines + ["not used, each profile keeps its own MCP logins: \(why)"]
        }
        var current: [String: Any]?
        switch Result(catching: { try b.read() }) {
        case .failure(let e): lines.append("cannot read it: \(e)")
        case .success(.missing): lines.append("empty: no MCP logins yet (log in once with /mcp in a shared session)")
        case .success(.invalid): lines.append("not valid JSON: left alone")
        case .success(.object(let o)):
            current = o
            var stripped = o
            var accountNote = ""
            if stripped.removeValue(forKey: accountKey) != nil {
                accountNote = b.fits(stripped) ? "  (an account login: removed at the next launch)" : "  (\(accountTooLarge))"
            }
            lines.append("keys: " + (o.keys.sorted().joined(separator: ", ").nilIfEmpty ?? "none") + accountNote)
            lines.append("MCP logins: " + (servers(o).joined(separator: ", ").nilIfEmpty ?? "none"))
        }
        do {
            let backup = try b.readBackup()
            if !logins(current).isEmpty, logins(backup).isEmpty, !b.backupFits([mcpKey: logins(current)]) {
                lines.append(backupTooLarge)
            } else {
                lines.append("backup of the MCP logins: " + (backup.map { servers($0).joined(separator: ", ").nilIfEmpty ?? "empty" } ?? "none yet"))
            }
            if logins(current).isEmpty, !logins(backup).isEmpty { lines.append(keptBackup) }
        } catch {
            lines.append("cannot read the MCP login backup: \(error)")
        }
        return lines
    }

    /// `mcpOAuth` keys are `<server>|<hash of its type, url and headers>`.
    static func servers(_ obj: [String: Any]) -> [String] {
        Array(Set(logins(obj).keys.map { String($0.split(separator: "|", maxSplits: 1).first ?? "") })).sorted()
    }

    // MARK: - Backends

    /// Where Claude Code keeps the store for `dir`: a file on Linux, a Keychain item on macOS.
    /// `SESSIONHOPPER_MCP_BACKEND=file` forces the file (tests never touch the Keychain).
    static func backend(_ dir: String, env: HopperEnvironment, deadline: TimeInterval? = nil) -> StoreBackend {
        #if os(macOS)
        if env.vars["SESSIONHOPPER_MCP_BACKEND"] != "file" { return KeychainStore(dir: dir, user: env.vars["USER"] ?? NSUserName(), deadline: deadline) }
        #endif
        return FileStore(dir: dir)
    }

    static func parse(_ data: Data?) -> Contents {
        guard let data else { return .missing }
        return FileIO.jsonObject(data).map(Contents.object) ?? .invalid
    }

    static func json(_ obj: [String: Any]) throws -> Data {
        try JSONSerialization.data(withJSONObject: obj, options: [.sortedKeys, .withoutEscapingSlashes])
    }
}

protocol StoreBackend {
    var name: String { get }
    func read() throws -> McpShare.Contents
    func fits(_ obj: [String: Any]) -> Bool
    func write(_ obj: [String: Any]) throws
    func removeStore() throws
    func adoptOldBackup() throws
    func readBackup() throws -> [String: Any]?
    func backupFits(_ obj: [String: Any]) -> Bool
    func writeBackup(_ obj: [String: Any]) throws
    func removeBackup() throws
}

/// Linux: `<dir>/.credentials.json`, which Claude Code opens with O_NOFOLLOW. Backup `<dir>/mcp-backup.json`, 0600.
struct FileStore: StoreBackend {
    let dir: String
    var name: String { "file" }
    var file: String { dir + "/.credentials.json" }
    var backup: String { dir + "/mcp-backup.json" }

    func read() throws -> McpShare.Contents {
        var st = stat()
        guard lstat(file, &st) == 0 else {
            if errno == ENOENT { return .missing }
            throw HopperError("cannot check \(file)")
        }
        guard st.st_mode & S_IFMT == S_IFREG else { throw HopperError("\(file) is not a regular file; refusing to use it") }
        return McpShare.parse(try Data(contentsOf: URL(fileURLWithPath: file)))
    }
    func fits(_ obj: [String: Any]) -> Bool { true }
    func write(_ obj: [String: Any]) throws { try Gateway.writePrivate(McpShare.json(obj), to: URL(fileURLWithPath: file)) }
    func removeStore() throws { try remove(file) }
    func adoptOldBackup() throws {}
    func readBackup() -> [String: Any]? { FileIO.jsonObject(FileIO.read(URL(fileURLWithPath: backup))) }
    func backupFits(_ obj: [String: Any]) -> Bool { true }
    func writeBackup(_ obj: [String: Any]) throws { try Gateway.writePrivate(McpShare.json(obj), to: URL(fileURLWithPath: backup)) }
    func removeBackup() throws { try remove(backup) }

    private func remove(_ path: String) throws {
        guard unlink(path) == 0 || errno == ENOENT else { throw HopperError("cannot remove \(path)") }
    }
}

#if os(macOS)
/// macOS: the Keychain item Claude Code uses for `dir`, read and written with `/usr/bin/security` the way Claude Code
/// does (so its access list keeps letting `claude` in). The backup is our own Keychain item, one per store, in a service
/// that holds no profile keys: MCP tokens never land in a plain file here.
struct KeychainStore: StoreBackend {
    let dir: String
    let user: String
    let deadline: TimeInterval?
    var name: String { "Keychain item \(service)" }
    var service: String { Self.service(for: dir) }
    var backupAccount: String { String(service.suffix(8)) }
    static let backupService = "agents-session-hopper-mcp-backup"

    /// `Claude Code-credentials-<first 8 hex of sha256(NFC dir)>`, as Claude Code 2.1.3xx names it.
    static func service(for dir: String) -> String {
        let hash = SHA256.hash(data: Data(dir.precomposedStringWithCanonicalMapping.utf8)).map { String(format: "%02x", $0) }.joined()
        return "Claude Code-credentials-" + hash.prefix(8)
    }

    private func read(account: String, service: String) throws -> Data? {
        let r = Shell.run("/usr/bin/security", ["find-generic-password", "-a", account, "-w", "-s", service], timeout: try McpShare.timeLeft(until: deadline))
        if r.status == 44 { return nil }
        guard r.status == 0 else { throw HopperError("cannot read the Keychain item \(service) (security exit \(r.status))") }
        return Self.decode(r.stdout)
    }

    func read() throws -> McpShare.Contents { McpShare.parse(try read(account: user, service: service)) }
    func fits(_ obj: [String: Any]) -> Bool { Self.fits(obj, account: user, service: service) }
    func write(_ obj: [String: Any]) throws { try add(account: user, service: service, data: McpShare.json(obj)) }
    func removeStore() throws { try remove(account: user, service: service) }
    /// 1.34.0 and older kept one backup for all stores: it becomes this store's, the one that was in use.
    func adoptOldBackup() throws {
        let old = Gateway.legacyMcpBackupAccount
        guard let data = try read(account: old, service: Gateway.keychainService) else { return }
        if try read(account: backupAccount, service: Self.backupService) == nil,
           let obj = FileIO.jsonObject(data), backupFits(obj) {
            try writeBackup(obj)
        }
        try remove(account: old, service: Gateway.keychainService)
    }
    func readBackup() throws -> [String: Any]? {
        FileIO.jsonObject(try read(account: backupAccount, service: Self.backupService))
    }
    func backupFits(_ obj: [String: Any]) -> Bool { Self.fits(obj, account: backupAccount, service: Self.backupService) }
    func writeBackup(_ obj: [String: Any]) throws { try add(account: backupAccount, service: Self.backupService, data: McpShare.json(obj)) }
    func removeBackup() throws { try remove(account: backupAccount, service: Self.backupService) }

    private static func fits(_ obj: [String: Any], account: String, service: String) -> Bool {
        guard let data = try? McpShare.json(obj) else { return false }
        return addCommand(account: account, service: service, data: data) != nil
    }

    /// `security -w` prints the secret as text, or as hex when it holds bytes it won't print.
    static func decode(_ out: String) -> Data {
        let s = out.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !s.hasPrefix("{"), s.count % 2 == 0, s.allSatisfy(\.isHexDigit) else { return Data(s.utf8) }
        var d = Data(), i = s.startIndex
        while i < s.endIndex { let j = s.index(i, offsetBy: 2); d.append(UInt8(s[i..<j], radix: 16)!); i = j }
        return d
    }

    /// The line for `security -i`, hex or (half the size) plain text; nil when it is too long: `security` takes 4096 bytes a line.
    static func addCommand(account: String, service: String, data: Data) -> Data? {
        guard [account, service].allSatisfy({ $0.utf8.allSatisfy { $0 >= 32 && $0 != 34 && $0 != 92 && $0 != 127 } }) else { return nil }
        let prefix = "add-generic-password -U -a \"\(account)\" -s \"\(service)\""
        let hexSize = prefix.utf8.count + " -X \"\"\n".utf8.count
        if hexSize <= 4000, data.count <= (4000 - hexSize) / 2 {
            let hex = data.map { String(format: "%02x", $0) }.joined()
            return Data("\(prefix) -X \"\(hex)\"\n".utf8)
        }
        let textSize = prefix.utf8.count + " -w ''\n".utf8.count
        guard data.count <= 4000 - textSize,
              data.allSatisfy({ (32...126).contains($0) && $0 != 39 && $0 != 92 }) else { return nil }
        return Data("\(prefix) -w '\(String(decoding: data, as: UTF8.self))'\n".utf8)
    }

    /// `security -i` reads the command from stdin, so the secret is never on a command line (`ps`). Never argv, also when it
    /// does not fit; and not `SecItemUpdate`, after which `security` (so Claude Code) no longer reads the item silently. Read back after.
    private func add(account: String, service: String, data: Data) throws {
        _ = try McpShare.timeLeft(until: deadline)
        // Once begun, a change gets its full time: one that is cut off could still land after the lock is gone.
        guard let line = Self.addCommand(account: account, service: service, data: data) else {
            throw HopperError("too large to write the Keychain item \(service) safely")
        }
        let r = Shell.run("/usr/bin/security", ["-i"], stdin: line, timeout: 15)
        guard r.status == 0 else { throw HopperError("could not write the Keychain item \(service) (security exit \(r.status))") }
        guard McpShare.sameJSON(try read(account: account, service: service), data) else {
            throw HopperError("the Keychain item \(service) did not read back as written")
        }
    }

    private func remove(account: String, service: String) throws {
        _ = try McpShare.timeLeft(until: deadline)
        let r = Shell.run("/usr/bin/security", ["delete-generic-password", "-a", account, "-s", service], timeout: 15)
        guard r.status == 0 || r.status == 44 else {
            throw HopperError("cannot remove the Keychain item \(service) (security exit \(r.status))")
        }
    }

    /// Removes the item Claude Code may leave for a throwaway folder (`login --token`).
    static func remove(dir: String, user: String) {
        try? KeychainStore(dir: dir, user: user, deadline: nil).removeStore()
    }
}
#endif

/// A `claude setup-token` token as pasted. The terminal wraps the ~108 characters over two or more lines, so a
/// one-line read keeps only part of it (a 78-character token gets a 401).
public enum SetupToken {
    public static let prefix = "sk-ant-oat01-"

    /// Joins every pasted line and drops all whitespace, then checks prefix, length and characters.
    public static func parse(_ pasted: String) throws -> String {
        let t = String(pasted.filter { !$0.isWhitespace })
        guard t.hasPrefix(prefix) else { throw HopperError("that does not look like a setup-token (\(prefix)…). Nothing stored.") }
        guard t.count >= 100 else { throw HopperError("the token is only \(t.count) characters: the paste was cut off (a full one is about 108). Nothing stored.") }
        guard t.allSatisfy({ $0.isASCII && ($0.isLetter || $0.isNumber || $0 == "-" || $0 == "_") }) else {
            throw HopperError("the token has unexpected characters. Nothing stored.")
        }
        return t
    }

    /// Two profiles whose windows reset at the same moments with the same usage are almost surely one account:
    /// a setup-token made while the browser was signed in to another account works, but bills that one.
    /// Claude Code shows no email for a token login, so usage is the only sign. Needs both windows on both.
    public static func sameAccount(_ a: ProfileLimits, _ b: ProfileLimits) -> Bool {
        guard let a5 = a.fiveHour, let b5 = b.fiveHour, let a7 = a.sevenDay, let b7 = b.sevenDay,
              let r5a = a5.resetsAt, let r5b = b5.resetsAt, let r7a = a7.resetsAt, let r7b = b7.resetsAt else { return false }
        return abs(r5a - r5b) < 1 && abs(r7a - r7b) < 1 && a5.usedPercentage == b5.usedPercentage && a7.usedPercentage == b7.usedPercentage
    }
}

extension String {
    var nilIfEmpty: String? { isEmpty ? nil : self }
}
