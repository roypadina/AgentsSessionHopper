import XCTest
@testable import SessionHopperCore

final class McpShareCLITests: XCTestCase {
    private let saved = #"{"mcpOAuth":{"example|abc":{"accessToken":"fake-sign-in"}}}"#
    private let store = "home/.claude-mcp-store"
    private let fileBackend = ["SESSIONHOPPER_MCP_BACKEND": "file"]

    func testRestoreAndClear() throws {
        let h = try Harness()
        defer { h.cleanup() }
        try h.write(saved, store + "/mcp-backup.json")
        try h.write("keep", store + "/unrelated")
        let status = try h.run(["mcp", "status"], extraEnv: fileBackend)
        XCTAssertTrue(status.stdout.contains("mcp restore"))
        XCTAssertTrue(status.stdout.contains("mcp clear"))
        let restored = try h.run(["mcp", "restore"], extraEnv: fileBackend)
        XCTAssertEqual(restored.code, 0, restored.stderr)
        XCTAssertTrue(restored.stdout.contains("example"))
        XCTAssertFalse(restored.stdout.contains("fake-sign-in"))
        XCTAssertNotNil(h.read(store + "/.credentials.json"))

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

        try h.config { $0.mcpStore = h.workDir.path }
        let unchanged = try h.run(["mcp", "store", h.workDir.path], extraEnv: fileBackend)
        XCTAssertEqual(unchanged.code, 0, unchanged.stderr)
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
