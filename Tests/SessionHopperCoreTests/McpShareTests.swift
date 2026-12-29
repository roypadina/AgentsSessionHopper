import XCTest
@testable import SessionHopperCore

final class McpShareTests: XCTestCase {
    let mcp: [String: Any] = ["mcpOAuth": ["context7|abc": ["accessToken": "a"], "atlassian|def": ["accessToken": "b"]]]

    func keys(_ o: [String: Any]?) -> [String] { (o ?? [:]).keys.sorted() }

    // MARK: plan

    func testAccountLoginIsStrippedAndMcpBackedUp() {
        let out = McpShare.plan(.object(mcp.merging(["claudeAiOauth": ["accessToken": "x"]]) { a, _ in a }), backup: nil)
        XCTAssertEqual(keys(out.store), ["mcpOAuth"])
        XCTAssertEqual(McpShare.servers(out.backup ?? [:]), ["atlassian", "context7"])
        XCTAssertEqual(keys(out.backup), ["mcpOAuth"], "the backup holds the MCP part only")
    }

    func testUnchangedStoreWritesNothing() {
        let out = McpShare.plan(.object(mcp), backup: mcp)
        XCTAssertNil(out.store)
        XCTAssertNil(out.backup, "an identical backup is not rewritten")
    }

    func testKeepsBackupAfterLogoutDeletedTheStore() {
        let out = McpShare.plan(.missing, backup: mcp)
        XCTAssertNil(out.store)
        XCTAssertTrue(out.notes.joined().contains("mcp restore"))
        XCTAssertTrue(out.notes.joined().contains("mcp clear"))
        XCTAssertNil(out.backup)
    }

    func testKeepsBackupAfterLoginWipedTheMcpLogins() {
        let out = McpShare.plan(.object(["claudeAiOauth": ["accessToken": "x"], "mcpOAuth": [String: Any]()]), backup: mcp)
        XCTAssertEqual(keys(out.store), [])
        XCTAssertNotNil(out.store)
        XCTAssertNil(out.backup)
        XCTAssertNil(McpShare.plan(.object(out.store ?? [:]), backup: mcp).backup)
    }

    func testLoggingOutOfTheLastMcpServerIsNotUndone() {
        let out = McpShare.plan(.object(["mcpOAuth": [String: Any]()]), backup: mcp)
        XCTAssertNil(out.store, "not restored")
        XCTAssertEqual(McpShare.servers(out.backup ?? ["x": 1]), [], "the backup is emptied")
    }

    func testAnotherProfilesTokenIsNotInherited() throws {
        let box = Sandbox()
        var c = HopperConfig()
        let missingKey = box.root.appendingPathComponent("missing-key").path
        c.profiles = [Profile(name: "first", dir: "/p/first", exportConfigDir: false, keyFile: missingKey), Profile(name: "second", dir: "/p/second", exportConfigDir: true, keyFile: missingKey)]
        let env = fileEnv(box, ["CLAUDE_CODE_OAUTH_TOKEN": "sk-ant-oat01-second", Gateway.tokenOwner: "second"])
        try c.save(env.paths)
        var e = env.vars
        Gateway.applyClaudeToken(&e, c.profiles[0], env: env)
        XCTAssertNil(e["CLAUDE_CODE_OAUTH_TOKEN"], "started from inside second's session: first must not run on second's account")
        var plain = env.vars
        plain[Gateway.tokenOwner] = nil
        Gateway.applyClaudeToken(&plain, c.profiles[0], env: env)
        XCTAssertEqual(plain["CLAUDE_CODE_OAUTH_TOKEN"], "sk-ant-oat01-second", "a caller's own token still goes to the first profile")
        XCTAssertEqual(plain[Gateway.tokenOwner], "first")
        var owner = env.vars
        Gateway.applyClaudeToken(&owner, c.profiles[1], env: env)
        XCTAssertEqual(owner["CLAUDE_CODE_OAUTH_TOKEN"], env.vars["CLAUDE_CODE_OAUTH_TOKEN"])
        XCTAssertEqual(owner[Gateway.tokenOwner], "second")
        owner["CLAUDE_CODE_OAUTH_TOKEN"] = nil
        Gateway.applyClaudeToken(&owner, c.profiles[1], env: env)
        XCTAssertNil(owner[Gateway.tokenOwner])
    }

    func testFailedAuthOnTheMarkedProfileIsNotRecorded() throws {
        let box = Sandbox()
        let token = "fake-caller-token"
        var env = fileEnv(box, ["CLAUDE_CODE_OAUTH_TOKEN": token, Gateway.tokenOwner: "second"])
        box.write("#!/bin/sh\n[ \"$CLAUDE_CODE_OAUTH_TOKEN\" = \"\(token)\" ] && exit 1\nexit 0\n", "claude")
        env.claudeBin = box.root.appendingPathComponent("claude").path
        try FileManager.default.setAttributes([.posixPermissions: 0o700], ofItemAtPath: env.claudeBin)
        let missingKey = box.root.appendingPathComponent("missing-key").path
        let first = Profile(name: "first", dir: "/p/first", exportConfigDir: false, keyFile: missingKey)
        let second = Profile(name: "second", dir: "/p/second", exportConfigDir: true, keyFile: missingKey)
        try HopperConfig().with { $0.profiles = [first, second] }.save(env.paths)
        XCTAssertEqual(Claude.isLoggedIn(second, env: env), false)
        XCTAssertFalse(LoginStore.signedOut(second.name, env.paths))
    }

    func testInvalidJsonAndEmptyStoreAreLeftAlone() {
        XCTAssertNil(McpShare.plan(.invalid, backup: mcp).store)
        let empty = McpShare.plan(.missing, backup: nil)
        XCTAssertNil(empty.store)
        XCTAssertNil(empty.backup)
    }

    // MARK: guard on a real folder (file backend)

    func fileEnv(_ box: Sandbox, _ vars: [String: String] = [:]) -> HopperEnvironment {
        box.env(vars.merging(["SESSIONHOPPER_MCP_BACKEND": "file"]) { a, _ in a })
    }

    func testGuardStripsAndBacksUpWithoutRestoringOnDisk() throws {
        let box = Sandbox()
        let env = fileEnv(box)
        let dir = box.root.appendingPathComponent("store").path
        let creds = URL(fileURLWithPath: dir + "/.credentials.json")
        try FileManager.default.createDirectory(atPath: dir, withIntermediateDirectories: true)
        try JSONSerialization.data(withJSONObject: mcp.merging(["claudeAiOauth": ["accessToken": "x"]]) { a, _ in a }).write(to: creds)

        XCTAssertEqual(try McpShare.guardStore(dir, config: HopperConfig(), env: env), ["removed an account login from the shared MCP store"])
        XCTAssertEqual(keys(FileIO.jsonObject(FileIO.read(creds))), ["mcpOAuth"])
        let backup = URL(fileURLWithPath: dir + "/mcp-backup.json")
        XCTAssertEqual(McpShare.servers(FileIO.jsonObject(FileIO.read(backup)) ?? [:]), ["atlassian", "context7"])
        XCTAssertEqual(try FileManager.default.attributesOfItem(atPath: backup.path)[.posixPermissions] as? Int, 0o600)
        XCTAssertEqual(try FileManager.default.attributesOfItem(atPath: dir)[.posixPermissions] as? Int, 0o700)

        try FileManager.default.removeItem(at: creds) // `/logout`
        XCTAssertTrue(try McpShare.guardStore(dir, config: HopperConfig(), env: env).joined().contains("mcp restore"))
        XCTAssertFalse(FileManager.default.fileExists(atPath: creds.path))
        XCTAssertEqual(McpShare.servers(FileIO.jsonObject(FileIO.read(backup)) ?? [:]), ["atlassian", "context7"])

        try Data("{not json".utf8).write(to: creds)
        XCTAssertEqual(try McpShare.guardStore(dir, config: HopperConfig(), env: env), ["the shared MCP store is not valid JSON; left alone"])
        XCTAssertEqual(String(decoding: FileIO.read(creds)!, as: UTF8.self), "{not json")
    }

    func testGuardThrowsWhenStoreFileCannotBeRead() throws {
        let box = Sandbox()
        let dir = box.root.appendingPathComponent("store")
        try FileManager.default.createDirectory(at: dir.appendingPathComponent(".credentials.json"), withIntermediateDirectories: true)
        XCTAssertThrowsError(try McpShare.guardStore(dir.path, config: HopperConfig(), env: fileEnv(box)))
    }

    func testProfileCannotBeCreatedInDefaultOrConfiguredStore() throws {
        let box = Sandbox()
        let defaultDir = box.home.appendingPathComponent(".claude-mcp-store")
        XCTAssertThrowsError(try Profiles.create(name: "mcp-store", dir: defaultDir, base: nil, home: box.home, shareSetup: false))
        XCTAssertFalse(FileIO.exists(defaultDir))

        let custom = box.home.appendingPathComponent(".claude-custom")
        let paths = box.env().paths
        try HopperConfig().with { $0.mcpStore = "~/.claude-custom" }.save(paths)
        XCTAssertThrowsError(try Profiles.create(name: "custom", dir: custom, base: nil, home: box.home, shareSetup: false, paths: paths))
        XCTAssertFalse(FileIO.exists(custom))
    }

    func testDiscoverSkipsDotNames() {
        let box = Sandbox()
        _ = box.profileDir(".claude-.hidden")
        XCTAssertFalse(Profiles.discover(home: box.home).contains { $0.name == ".hidden" })
    }

    func testReservedNameAndJsonObjectCannotBeKeys() throws {
        let box = Sandbox()
        let file = box.root.appendingPathComponent("key")
        let env = fileEnv(box)
        try Gateway.writePrivate(Data("fake-key".utf8), to: file)
        let reserved = Profile(name: ".mcp-backup", dir: box.home.path, exportConfigDir: true, keyFile: file.path)
        XCTAssertThrowsError(try Gateway.key(reserved, env: env))
        XCTAssertThrowsError(try Gateway.storeKey("other-key", for: reserved, env: env))
        XCTAssertEqual(try String(contentsOf: file, encoding: .utf8), "fake-key")

        let profile = Profile(name: "valid", dir: box.home.path, exportConfigDir: true, keyFile: file.path)
        try Gateway.writePrivate(Data(#"{"secret":"fake-sign-in"}"#.utf8), to: file)
        XCTAssertThrowsError(try Gateway.key(profile, env: env)) {
            XCTAssertFalse(String(describing: $0).contains("fake-sign-in"))
        }
    }

    func testClaudeProfileShedsGatewayVariablesOnlyInGatewaySession() throws {
        let box = Sandbox()
        let env = fileEnv(box)
        let claude = Profile(name: "claude", dir: box.home.path, exportConfigDir: true, keyFile: box.root.appendingPathComponent("missing-key").path)
        let gateway = Profile(name: "api", dir: box.home.path, exportConfigDir: true, kind: Gateway.openRouter, models: ["opus": "fake-model"])
        try HopperConfig().with { $0.profiles = [claude, gateway] }.save(env.paths)
        let vars = Gateway.environment(gateway, key: "fake-key")
        var nested = vars
        nested["SESSIONHOPPER_PROFILE"] = gateway.name
        Gateway.applyClaudeToken(&nested, claude, env: env)
        for key in vars.keys { XCTAssertNil(nested[key], key) }

        var plain = vars
        Gateway.applyClaudeToken(&plain, claude, env: env)
        XCTAssertEqual(plain, vars)
    }

    func testGuardSkipsBothWritesIfStoreChanged() throws {
        let account = ["claudeAiOauth": ["accessToken": "fake-account"]]
        for original in [mcp, mcp.merging(account) { a, _ in a }] {
            let backend = TestMcpStore(reads: [.object(original), .object([:])])
            let notes = try McpShare.guardStore(backend)
            XCTAssertTrue(notes.joined().contains("changed"))
            XCTAssertTrue(backend.changes.isEmpty)
        }
    }

    func testGuardLeavesStoreAndBackupAloneWhenTheLastReadExceedsTheDeadline() {
        let obj = mcp.merging(["claudeAiOauth": ["accessToken": "fake-account"]]) { current, _ in current }
        let store = TestMcpStore(reads: [.object(obj), .object(obj)])
        store.canFit = false
        store.delayLastRead = 0.15
        XCTAssertThrowsError(try McpShare.guardStore(store, deadline: ProcessInfo.processInfo.systemUptime + 0.05))
        XCTAssertEqual(store.changes, [])
    }

    func testABackupThatCannotBeWrittenDoesNotCostTheSession() throws {
        let backend = TestMcpStore(reads: [.object(mcp), .object(mcp)])
        backend.failBackup = true
        XCTAssertTrue(try McpShare.guardStore(backend).joined().contains("could not be backed up"))
    }

    func testRestoreRefusesWhenMissingStoreBecomesInvalid() throws {
        let backend = TestMcpStore(reads: [.missing, .invalid])
        backend.backup = mcp
        XCTAssertThrowsError(try McpShare.restore(backend)) { XCTAssertTrue(String(describing: $0).contains("changed")) }
        XCTAssertTrue(backend.changes.isEmpty)
    }

    func testGuardKeepsUnwritableStoreAndDropsOversizeBackup() throws {
        let store = mcp.merging(["claudeAiOauth": [:], "other": "leave in place"]) { a, _ in a }
        let backend = TestMcpStore(reads: [.object(store), .object(store)])
        backend.backup = mcp
        backend.canFit = false
        let notes = try McpShare.guardStore(backend).joined(separator: "\n")
        XCTAssertTrue(notes.contains("account login"))
        XCTAssertTrue(notes.contains("too large"))
        XCTAssertEqual(backend.changes, ["remove backup"])
    }

    #if os(macOS)
    func testKeychainCommandUsesHexThenSafeTextWithinTheByteLimit() throws {
        func json(_ n: Int, tail: String = "") -> Data {
            Data(("{\"s\":\"" + String(repeating: "a", count: n) + tail + "\"}").utf8)
        }
        func command(_ data: Data) -> Data? {
            KeychainStore.addCommand(account: "a", service: "s", data: data)
        }
        let hexOverhead = "add-generic-password -U -a \"a\" -s \"s\" -X \"\"\n".utf8.count
        let textOverhead = "add-generic-password -U -a \"a\" -s \"s\" -w ''\n".utf8.count
        let hexLimit = (4000 - hexOverhead) / 2 - json(0).count
        let textLimit = 4000 - textOverhead - json(0).count
        XCTAssertTrue(String(decoding: try XCTUnwrap(command(json(hexLimit))), as: UTF8.self).contains(" -X "))
        XCTAssertTrue(String(decoding: try XCTUnwrap(command(json(hexLimit + 1))), as: UTF8.self).contains(" -w '"))
        let text = try XCTUnwrap(command(json(textLimit)))
        XCTAssertEqual(text.count, 4000)
        XCTAssertEqual(text.last, 10)
        XCTAssertNil(command(json(textLimit + 1)))
        for tail in ["'", #"\\"#, "é"] {
            XCTAssertNotNil(command(json(0, tail: tail)), tail)
            XCTAssertNil(command(json(hexLimit + 1, tail: tail)), tail)
        }
    }
    #endif

    func testGuardRefusesASymlinkedStore() throws {
        let box = Sandbox()
        let dir = box.root.appendingPathComponent("store").path
        try FileManager.default.createDirectory(atPath: dir, withIntermediateDirectories: true)
        box.write("{}", "elsewhere.json")
        try FileManager.default.createSymbolicLink(atPath: dir + "/.credentials.json", withDestinationPath: box.root.appendingPathComponent("elsewhere.json").path)
        XCTAssertThrowsError(try McpShare.guardStore(dir, config: HopperConfig(), env: fileEnv(box)))
    }

    func testGuardRefusesAStoreLinkedIntoAProfileBeforeCreatingIt() throws {
        let box = Sandbox()
        let profile = box.profileDir(".claude-work")
        let alias = box.root.appendingPathComponent("alias")
        try FileManager.default.createSymbolicLink(at: alias, withDestinationURL: profile)
        let dir = alias.appendingPathComponent("nested").path
        let env = fileEnv(box)
        let config = HopperConfig().with {
            $0.profiles = [Profile(name: "work", dir: profile.path, exportConfigDir: true, keyFile: box.root.appendingPathComponent("missing-key").path)]
        }
        XCTAssertThrowsError(try McpShare.guardStore(dir, config: config, env: env))
        XCTAssertFalse(FileIO.exists(profile.appendingPathComponent("nested")))
    }

    func testHookGuardIsANoOpOutsideTheStore() {
        let box = Sandbox()
        let store = box.root.appendingPathComponent("store").path
        try? HopperConfig().with { $0.mcpStore = store }.save(box.env().paths)
        McpShare.guardIfShared(fileEnv(box))
        McpShare.guardIfShared(fileEnv(box, [McpShare.envVar: box.root.appendingPathComponent("other").path]))
        XCTAssertFalse(FileManager.default.fileExists(atPath: store))
        XCTAssertFalse(FileManager.default.fileExists(atPath: box.root.appendingPathComponent("other").path))
        McpShare.guardIfShared(fileEnv(box, [McpShare.envVar: store]))
        XCTAssertTrue(FileManager.default.fileExists(atPath: store + "/.guard.lock"))
    }

    // MARK: launch environment

    func testOnlyOptedInTokenProfilesGetTheStore() throws {
        let box = Sandbox()
        let store = box.root.appendingPathComponent("store").path
        let tokenFile = box.root.appendingPathComponent("keys/t").path
        try Gateway.writePrivate(Data("sk-ant-oat01-test".utf8), to: URL(fileURLWithPath: tokenFile))
        var c = HopperConfig()
        c.mcpStore = store
        c.profiles = [
            Profile(name: "first", dir: "/p/first", exportConfigDir: false, keyFile: box.root.appendingPathComponent("missing-key").path),
            Profile(name: "shared", dir: "/p/shared", exportConfigDir: true, keyFile: tokenFile, mcpShare: true),
            Profile(name: "notoken", dir: "/p/notoken", exportConfigDir: true, keyFile: box.root.appendingPathComponent("missing-key").path, mcpShare: true),
            Profile(name: "own", dir: "/p/own", exportConfigDir: true, keyFile: tokenFile)
        ]
        // Started from inside a shared session: the inherited store must not leak into other profiles.
        let startedWith = "SESSIONHOPPER_MCP_STORE"
        let env = fileEnv(box, [McpShare.envVar: store, startedWith: store, "DISABLE_LOGIN_COMMAND": "1", "DISABLE_LOGOUT_COMMAND": "1"])
        try c.save(env.paths)
        func child(_ i: Int) -> [String: String] {
            LaunchPlan.childEnvironment(base: env.vars, profile: c.profiles[i], sessionID: "s", env: env, userStatusCommand: nil)
        }
        let shared = child(1)
        XCTAssertEqual(shared[McpShare.envVar], store)
        XCTAssertEqual(shared[startedWith], store)
        XCTAssertEqual(shared["DISABLE_LOGIN_COMMAND"], "1")
        XCTAssertEqual(shared["DISABLE_LOGOUT_COMMAND"], "1")
        XCTAssertEqual(shared["CLAUDE_CODE_OAUTH_TOKEN"], "sk-ant-oat01-test")
        for i in [0, 2, 3] {
            let e = child(i)
            XCTAssertNil(e[McpShare.envVar], c.profiles[i].name)
            XCTAssertNil(e[startedWith], c.profiles[i].name)
            XCTAssertNil(e["DISABLE_LOGOUT_COMMAND"], c.profiles[i].name)
        }
        XCTAssertTrue(McpShare.hasToken(c.profiles[1], env: env))
        XCTAssertFalse(McpShare.hasToken(c.profiles[2], env: env))
        XCTAssertTrue(McpShare.inSharedSession(env))
    }

    func testApiOverridesTurnOffSharing() throws {
        let box = Sandbox()
        let key = box.root.appendingPathComponent("token")
        try Gateway.writePrivate(Data("fake-setup-token".utf8), to: key)
        let p = Profile(name: "shared", dir: "/p/shared", exportConfigDir: true, keyFile: key.path, mcpShare: true)
        let gateway = Profile(name: "api", dir: "/p/api", exportConfigDir: true, kind: Gateway.openRouter, keyFile: key.path)
        let config = HopperConfig().with { $0.profiles = [p, gateway] }
        try config.save(box.env().paths)
        for name in ["ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_BASE_URL"] {
            let env = fileEnv(box, [name: "fake-override"])
            var e = env.vars
            Gateway.applyClaudeToken(&e, p, env: env)
            XCTAssertNil(e[McpShare.envVar], name)
            XCTAssertEqual(McpShare.statusLines(config, env: env).filter { $0.contains("sessions started here do not share") },
                           ["(\(name) is set here: sessions started here do not share)"])
        }
        var empty = ["ANTHROPIC_AUTH_TOKEN": ""]
        Gateway.applyClaudeToken(&empty, p, env: fileEnv(box))
        XCTAssertNotNil(empty[McpShare.envVar])
        var inherited = Gateway.environment(gateway, key: "fake-key")
        inherited["SESSIONHOPPER_PROFILE"] = gateway.name
        Gateway.applyClaudeToken(&inherited, p, env: fileEnv(box))
        XCTAssertNotNil(inherited[McpShare.envVar], "the API-key profile's overrides were removed")
        var inside = Gateway.environment(gateway, key: "fake-key")
        inside["SESSIONHOPPER_PROFILE"] = gateway.name
        XCTAssertFalse(McpShare.statusLines(config, env: fileEnv(box, inside)).contains { $0.contains("do not share") })
    }

    func testConfigWithoutTheNewKeysStillLoads() throws {
        let old = #"{"profiles":[{"name":"a","dir":"/p/a","exportConfigDir":true}]}"#
        let c = try JSONDecoder().decode(HopperConfig.self, from: Data(old.utf8))
        XCTAssertNil(c.mcpStore)
        XCTAssertNil(c.profiles[0].mcpShare)
        let box = Sandbox()
        XCTAssertEqual(McpShare.store(c, env: box.env()), box.home.path + "/.claude-mcp-store")
    }

    // MARK: tokens

    func testWrappedSetupTokenIsJoined() throws {
        let full = SetupToken.prefix + String(repeating: "Ab3_-", count: 19)
        let wrapped = String(full.prefix(78)) + "\n  " + String(full.dropFirst(78)) + "\n"
        XCTAssertEqual(try SetupToken.parse(wrapped), full)
        XCTAssertThrowsError(try SetupToken.parse(String(full.prefix(78))), "a cut-off paste")
        XCTAssertThrowsError(try SetupToken.parse("sk-ant-api03-" + String(repeating: "a", count: 100)), "an API key")
        XCTAssertThrowsError(try SetupToken.parse(full + "é"))
    }

    func testSameAccountNeedsMatchingResetsAndUsage() {
        func l(_ p5: Double, _ r5: Double, _ p7: Double, _ r7: Double) -> ProfileLimits {
            ProfileLimits(fiveHour: LimitWindow(usedPercentage: p5, resetsAt: r5), sevenDay: LimitWindow(usedPercentage: p7, resetsAt: r7), sampledAt: 0)
        }
        XCTAssertTrue(SetupToken.sameAccount(l(12, 1000, 40, 9000), l(12, 1000, 40, 9000)))
        XCTAssertFalse(SetupToken.sameAccount(l(12, 1000, 40, 9000), l(12, 1000, 40, 9600)))
        XCTAssertFalse(SetupToken.sameAccount(l(12, 1000, 40, 9000), l(13, 1000, 40, 9000)))
        XCTAssertFalse(SetupToken.sameAccount(l(12, 1000, 40, 9000), limits(12)))
    }

    // MARK: resume by id prefix

    func testUniqueIdPrefixResolves() {
        let box = Sandbox()
        let projects = box.root.appendingPathComponent("projects")
        box.write("", "projects/-a/3f2a9c10-0000-4000-8000-000000000001.jsonl")
        box.write("", "projects/-b/3f2b0000-0000-4000-8000-000000000002.jsonl")
        XCTAssertEqual(Transcripts.idPrefix("3f2a", projects: projects), "3f2a9c10-0000-4000-8000-000000000001")
        XCTAssertNil(Transcripts.idPrefix("3f2", projects: projects), "too short")
        XCTAssertNil(Transcripts.idPrefix("3f2a9", projects: projects.appendingPathComponent("none")))
        box.write("", "projects/-b/3f2a0000-0000-4000-8000-000000000003.jsonl")
        XCTAssertNil(Transcripts.idPrefix("3f2a", projects: projects), "ambiguous")
    }
}

private final class TestMcpStore: StoreBackend {
    let name = "test"
    var reads: [McpShare.Contents]
    var backup: [String: Any]?
    var changes: [String] = []
    var canFit = true
    var failBackup = false
    var delayLastRead: TimeInterval = 0

    init(reads: [McpShare.Contents]) { self.reads = reads }
    func read() throws -> McpShare.Contents {
        if reads.count == 1, delayLastRead > 0 { Thread.sleep(forTimeInterval: delayLastRead) }
        return reads.removeFirst()
    }
    func fits(_ obj: [String: Any]) -> Bool { canFit }
    func backupFits(_ obj: [String: Any]) -> Bool { canFit }
    func write(_ obj: [String: Any]) throws { changes.append("write store") }
    func readBackup() -> [String: Any]? { backup }
    func writeBackup(_ obj: [String: Any]) throws { if failBackup { throw HopperError("no") }; changes.append("write backup") }
    func removeBackup() throws { changes.append("remove backup") }
    func removeStore() throws { changes.append("remove store") }
    func adoptOldBackup() throws {}
}

extension HopperConfig {
    func with(_ f: (inout HopperConfig) -> Void) -> HopperConfig { var c = self; f(&c); return c }
}
