import XCTest
@testable import SessionHopperCore

final class McpShareCLITests: XCTestCase {
    private let saved = #"{"mcpOAuth":{"example|abc":{"accessToken":"fake-sign-in"}}}"#
    private let store = "home/.claude-mcp-store"
    private let fileBackend = ["SESSIONHOPPER_MCP_BACKEND": "file"]

    func testStopRecordsTurnBeforeWaitingForALockedMcpStore() throws {
        try XCTSkipIf(ProcessInfo.processInfo.environment["ASH_TEST_BIN"] != nil, "uses the Swift store lock")
        let h = try Harness()
        defer { h.cleanup() }
        let creds = #"{"claudeAiOauth":{"accessToken":"fake-account"}}"#
        try h.write(creds, store + "/.credentials.json")
        try h.write(saved, store + "/mcp-backup.json")
        let dir = h.t.appendingPathComponent(store).path
        let lock = open(dir + "/.guard.lock", O_RDWR | O_CREAT | O_CLOEXEC, 0o600)
        XCTAssertGreaterThanOrEqual(lock, 0)
        guard lock >= 0 else { return }
        defer { close(lock) }
        XCTAssertEqual(flock(lock, LOCK_EX | LOCK_NB), 0)

        let sid = "00000000-0000-0000-0000-000000000009"
        let files = h.env.paths.session(sid)
        FileIO.touch(files.busy)
        XCTAssertTrue(FileIO.exists(files.busy))
        let start = ProcessInfo.processInfo.systemUptime
        let hook = try h.start(["hook"], extraEnv: fileBackend.merging([
            McpShare.envVar: dir, McpShare.startedWith: dir, "SESSIONHOPPER_SESSION_ID": sid
        ]) { _, new in new }, stdin: #"{"hook_event_name":"Stop","session_id":"\#(sid)"}"#)
        while FileIO.exists(files.busy), hook.process.isRunning,
              ProcessInfo.processInfo.systemUptime - start < 2 {
            Thread.sleep(forTimeInterval: 0.02)
        }
        XCTAssertFalse(FileIO.exists(files.busy), "the supervisor should see the end of the turn while the store is locked")
        XCTAssertEqual(h.wait(hook).code, 0)
        XCTAssertLessThan(ProcessInfo.processInfo.systemUptime - start, 7, "the store check must leave time in the hook's 10-second budget")
        XCTAssertEqual(h.read(store + "/.credentials.json"), creds)
        XCTAssertEqual(h.read(store + "/mcp-backup.json"), saved)

        XCTAssertEqual(flock(lock, LOCK_UN), 0)
        XCTAssertEqual(try h.run(["hook"], extraEnv: fileBackend.merging([McpShare.envVar: dir, McpShare.startedWith: dir]) { _, new in new },
                                 stdin: #"{"hook_event_name":"Stop","session_id":"\#(sid)"}"#).code, 0)
        XCTAssertEqual(FileIO.jsonObject(Data(try XCTUnwrap(h.read(store + "/.credentials.json")).utf8))?.count, 0)
        XCTAssertEqual(h.read(store + "/mcp-backup.json"), saved)
    }

    func testRestoreAndClear() throws {
        let h = try Harness()
        defer { h.cleanup() }
        try h.write(saved, store + "/mcp-backup.json")
        try h.write(#"{"claudeAiOauth":{"accessToken":"fake-account"},"other":true}"#, store + "/.credentials.json")
        try h.write("keep", store + "/unrelated")
        let status = try h.run(["mcp", "status"], extraEnv: fileBackend)
        XCTAssertTrue(status.stdout.contains("mcp restore"))
        XCTAssertTrue(status.stdout.contains("mcp clear"))
        let restored = try h.run(["mcp", "restore"], extraEnv: fileBackend)
        XCTAssertEqual(restored.code, 0, restored.stderr)
        XCTAssertTrue(restored.stdout.contains("example"))
        XCTAssertFalse(restored.stdout.contains("fake-sign-in"))
        let restoredStore = try XCTUnwrap(h.read(store + "/.credentials.json"))
        XCTAssertEqual(FileIO.jsonObject(Data(restoredStore.utf8))?.keys.sorted(), ["mcpOAuth", "other"])

        let occupied = try h.run(["mcp", "restore"], extraEnv: fileBackend)
        XCTAssertNotEqual(occupied.code, 0)
        XCTAssertTrue(occupied.stderr.contains("already has MCP logins"))

        let cleared = try h.run(["mcp", "clear"], extraEnv: fileBackend)
        XCTAssertEqual(cleared.code, 0, cleared.stderr)
        XCTAssertTrue(cleared.stdout.contains("restart"))
        XCTAssertNil(h.read(store + "/.credentials.json"))
        XCTAssertNil(h.read(store + "/mcp-backup.json"))
        XCTAssertEqual(h.read(store + "/unrelated"), "keep")

        let missing = try h.run(["mcp", "restore"], extraEnv: fileBackend)
        XCTAssertNotEqual(missing.code, 0)
        XCTAssertTrue(missing.stderr.contains("no MCP logins in the backup"))
    }

    func testRestoreRefusesInvalidStoreAndEmptyBackup() throws {
        let h = try Harness()
        defer { h.cleanup() }
        try h.write(saved, store + "/mcp-backup.json")
        try h.write("", store + "/.credentials.json")
        let invalid = try h.run(["mcp", "restore"], extraEnv: fileBackend)
        XCTAssertNotEqual(invalid.code, 0)
        XCTAssertTrue(invalid.stderr.contains("not valid JSON"))
        XCTAssertEqual(h.read(store + "/.credentials.json"), "")

        try h.write("{}", store + "/.credentials.json")
        try h.write(#"{"mcpOAuth":{}}"#, store + "/mcp-backup.json")
        let empty = try h.run(["mcp", "restore"], extraEnv: fileBackend)
        XCTAssertNotEqual(empty.code, 0)
        XCTAssertTrue(empty.stderr.contains("no MCP logins in the backup"))
    }

    func testSwitchGuardsOldStoreAndStartsNewStoreEmpty() throws {
        let h = try Harness()
        defer { h.cleanup() }
        try h.config {
            $0.profiles[0].mcpShare = true
            $0.profiles[0].keyFile = h.t.appendingPathComponent("missing-key").path
        }
        try h.write(saved, store + "/.credentials.json")
        let newStore = h.home.appendingPathComponent("other-store")
        let switched = try h.run(["mcp", "store", newStore.path], extraEnv: fileBackend)
        XCTAssertEqual(switched.code, 0, switched.stderr)
        XCTAssertNotNil(h.read(store + "/mcp-backup.json"))
        XCTAssertTrue(switched.stdout.contains("no MCP logins"))
        XCTAssertNil(h.read("home/other-store/.credentials.json"))
        XCTAssertNil(h.read("home/other-store/mcp-backup.json"))
    }

    func testStoreRefusesProfileFoldersAndOverlaps() throws {
        let h = try Harness()
        defer { h.cleanup() }
        let alias = h.t.appendingPathComponent("alias")
        try FileManager.default.createSymbolicLink(at: alias, withDestinationURL: h.workDir)
        try h.write(#"{"claudeAiOauth":{"accessToken":"fake-account"}}"#, "home/removed/.credentials.json")
        let futureProfile = h.t.appendingPathComponent("future-profile")
        try FileManager.default.createSymbolicLink(atPath: futureProfile.path, withDestinationPath: "future-target")
        try h.config { $0.profiles.append(Profile(name: "future", dir: futureProfile.path, exportConfigDir: true)) }
        for dir in [h.defaultDir, h.workDir, h.home, h.workDir.appendingPathComponent("nested"),
                    alias.appendingPathComponent("missing"), h.home.appendingPathComponent("removed"),
                    h.t.appendingPathComponent("future-target")] {
            let refused = try h.run(["mcp", "store", dir.path], extraEnv: fileBackend)
            XCTAssertNotEqual(refused.code, 0, dir.path)
            XCTAssertTrue(refused.stderr.contains("profile") || refused.stderr.contains("account login"), refused.stderr)
        }
        XCTAssertNil(HopperConfig.load(h.env.paths).mcpStore)
    }

    func testAProfileFolderChosenByAnOlderVersionStaysTheStore() throws {
        let h = try Harness()
        defer { h.cleanup() }
        try h.config { $0.mcpStore = h.workDir.path }
        let unchanged = try h.run(["mcp", "store", h.workDir.path], extraEnv: fileBackend)
        XCTAssertEqual(unchanged.code, 0, unchanged.stderr)
        XCTAssertFalse(unchanged.stdout.contains("not used"))
        XCTAssertEqual(try h.run(["mcp", "clear"], extraEnv: fileBackend).code, 0)
    }

    func testStoreLinkedToDefaultProfileIsNeverUsed() throws {
        let h = try Harness()
        defer { h.cleanup() }
        let alias = h.t.appendingPathComponent("store-alias")
        try FileManager.default.createSymbolicLink(at: alias, withDestinationURL: h.defaultDir)
        try h.config { $0.mcpStore = alias.path }
        try h.write(saved, "home/.claude/mcp-backup.json")
        for command in ["restore", "clear"] {
            let r = try h.run(["mcp", command], extraEnv: fileBackend)
            XCTAssertNotEqual(r.code, 0)
            XCTAssertTrue(r.stderr.contains("overlaps a profile folder"), r.stderr)
        }
        let status = try h.run(["mcp", "status"], extraEnv: fileBackend)
        XCTAssertTrue(status.stdout.contains("not used, each profile keeps its own MCP logins:"))
        XCTAssertNil(h.read("home/.claude/.guard.lock"))
        XCTAssertNil(h.read("home/.claude/.credentials.json"))
        XCTAssertEqual(h.read("home/.claude/mcp-backup.json"), saved)
    }

    func testOpenSessionStillGuardsItsStoreAfterChangingStores() throws {
        let h = try Harness()
        defer { h.cleanup() }
        let oldStore = McpShare.store(HopperConfig.load(h.env.paths), env: h.env)
        let newStore = h.t.appendingPathComponent("new-store").path
        let switched = try h.run(["mcp", "store", newStore], extraEnv: fileBackend)
        XCTAssertEqual(switched.code, 0, switched.stderr)
        let shared = fileBackend.merging([McpShare.envVar: oldStore, "SESSIONHOPPER_MCP_STORE": oldStore]) { _, new in new }
        let logout = try h.run(["shim", "auth", "logout"], extraEnv: shared)
        XCTAssertTrue(logout.stderr.contains("blocked"), logout.stderr)
        XCTAssertNil(h.read("auths"))
        try h.write(saved, store + "/.credentials.json")
        _ = try h.run(["hook"], extraEnv: shared, stdin: #"{"hook_event_name":"SessionStart","session_id":"aaaaaaaa-0000-0000-0000-000000000009"}"#)
        XCTAssertNotNil(h.read(store + "/mcp-backup.json"))
        XCTAssertFalse(FileManager.default.fileExists(atPath: newStore))
    }

    func testOpenSessionLeavesItsOldStoreAloneOnceItIsAProfile() throws {
        let h = try Harness()
        defer { h.cleanup() }
        let old = h.home.appendingPathComponent("old-store").path
        try h.config { $0.profiles.append(Profile(name: "new", dir: old, exportConfigDir: true)) }
        let login = #"{"claudeAiOauth":{"accessToken":"fake-account"}}"#
        try h.write(login, "home/old-store/.credentials.json")
        let shared = fileBackend.merging([McpShare.envVar: old, "SESSIONHOPPER_MCP_STORE": old]) { _, new in new }
        _ = try h.run(["hook"], extraEnv: shared, stdin: #"{"hook_event_name":"Stop","session_id":"aaaaaaaa-0000-0000-0000-000000000009"}"#)
        XCTAssertEqual(h.read("home/old-store/.credentials.json"), login)
    }

    func testDamagedConfigStopsClear() throws {
        let h = try Harness()
        defer { h.cleanup() }
        try h.write(saved, store + "/.credentials.json")
        try "{ not json".write(to: h.env.paths.config, atomically: true, encoding: .utf8)
        let r = try h.run(["mcp", "clear"], extraEnv: fileBackend)
        XCTAssertNotEqual(r.code, 0)
        XCTAssertNotNil(h.read(store + "/.credentials.json"), "which store is meant is not known")
    }

    func testImportSkipsTheStore() throws {
        let h = try Harness()
        defer { h.cleanup() }
        try h.write("{}", store + "/settings.json")
        let r = try h.run(["profiles", "import"], extraEnv: fileBackend)
        XCTAssertEqual(r.code, 0, r.stderr)
        XCTAssertFalse(HopperConfig.load(h.env.paths).profiles.contains { $0.name == "mcp-store" }, r.stdout)
    }

    func testTokenLoginChecksOnlyTheNewToken() throws {
        let h = try Harness()
        defer { h.cleanup() }
        let token = SetupToken.prefix + String(repeating: "x", count: 100)
        let key = h.t.appendingPathComponent("profile-token")
        try h.config {
            $0.profiles = [Profile(name: "work", dir: h.workDir.path, exportConfigDir: true, keyFile: key.path, mcpShare: true)]
        }
        try h.write("""
            #!/bin/sh
            case "$1" in setup-token|auth) exit 0;; esac
            [ "$CLAUDE_CODE_OAUTH_TOKEN" = "\(token)" ] || exit 1
            [ -z "${ANTHROPIC_API_KEY+x}${ANTHROPIC_AUTH_TOKEN+x}${ANTHROPIC_BASE_URL+x}${CLAUDE_SECURESTORAGE_CONFIG_DIR+x}" ] || exit 1
            echo '{"type":"rate_limit_event","rate_limit_info":{"status":"allowed","unifiedWindows":{"five_hour":{"utilization":0.5,"resetsAt":4102444800}}}}'
            """, "claude", executable: true)
        let contaminated = ["ANTHROPIC_API_KEY": "fake-key", "ANTHROPIC_AUTH_TOKEN": "fake-auth", "ANTHROPIC_BASE_URL": "https://example.invalid"]
        let result = try h.run(["login", "work", "--token"], extraEnv: fileBackend.merging(contaminated) { _, new in new },
                               stdin: token + "\n\n")
        XCTAssertEqual(result.code, 0, result.stderr)
        XCTAssertTrue(result.stdout.contains("runs on its token"))
    }

    #if os(Linux)
    func testAddingGatewayDropsOldSetupTokenButKeepsApiKey() throws {
        let h = try Harness()
        defer { h.cleanup() }
        let keyDir = h.home.appendingPathComponent(".config/agents-session-hopper")
        let oldToken = keyDir.appendingPathComponent("token.key")
        let existingKey = keyDir.appendingPathComponent("api.key")
        try Gateway.writePrivate(Data((SetupToken.prefix + "fake-old-token").utf8), to: oldToken)
        try Gateway.writePrivate(Data("fake-api-key".utf8), to: existingKey)
        let fromToken = try h.run(["profiles", "add", "token", "--openrouter"], extraEnv: fileBackend)
        XCTAssertEqual(fromToken.code, 0, fromToken.stderr)
        XCTAssertTrue(fromToken.stdout.contains("Removed the setup-token"))
        XCTAssertFalse(FileIO.exists(oldToken))
        let fromKey = try h.run(["profiles", "add", "api", "--openrouter"], extraEnv: fileBackend)
        XCTAssertEqual(fromKey.code, 0, fromKey.stderr)
        XCTAssertFalse(fromKey.stdout.contains("Store its key"))
        XCTAssertTrue(FileIO.exists(existingKey))
    }
    #endif

}
