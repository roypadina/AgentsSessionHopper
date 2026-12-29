import XCTest
@testable import SessionHopperCore

final class GatewayTests: XCTestCase {
    func gateway(_ name: String = "or", keyFile: String? = nil, models: [String: String]? = nil, resets: String? = nil) -> Profile {
        Profile(name: name, dir: "/p/base", exportConfigDir: false, kind: Gateway.openRouter, keyFile: keyFile, models: models, resets: resets)
    }

    func testOldConfigLoadsAndGatewayFieldsRoundTrip() throws {
        let old = #"{"profiles":[{"name":"a","dir":"/p/a","exportConfigDir":true}]}"#
        let c = try JSONDecoder().decode(HopperConfig.self, from: Data(old.utf8))
        XCTAssertFalse(c.profiles[0].isGateway)
        XCTAssertNil(c.profiles[0].kind)
        var n = c
        n.profiles.append(gateway(models: ["opus": "anthropic/claude-opus-5"], resets: "weekly"))
        let back = try JSONDecoder().decode(HopperConfig.self, from: JSONEncoder().encode(n))
        XCTAssertEqual(back, n)
        XCTAssertTrue(back.profiles[1].isGateway)
    }

    func testEnvironmentPointsClaudeAtTheGateway() {
        let e = Gateway.environment(gateway(models: ["opus": "anthropic/claude-opus-5", "haiku": "anthropic/claude-haiku-5"]), key: "sk-or-x")
        XCTAssertEqual(e["ANTHROPIC_BASE_URL"], "https://openrouter.ai/api")
        XCTAssertEqual(e["ANTHROPIC_AUTH_TOKEN"], "sk-or-x")
        XCTAssertEqual(e["ANTHROPIC_API_KEY"], "")
        XCTAssertEqual(e["ENABLE_TOOL_SEARCH"], "true")
        XCTAssertEqual(e["CLAUDE_CODE_ENABLE_GATEWAY_MODEL_DISCOVERY"], "1")
        XCTAssertEqual(e["ANTHROPIC_DEFAULT_OPUS_MODEL"], "anthropic/claude-opus-5")
        XCTAssertEqual(e["ANTHROPIC_DEFAULT_HAIKU_MODEL"], "anthropic/claude-haiku-5")
        XCTAssertNil(e["ANTHROPIC_DEFAULT_SONNET_MODEL"])
    }

    func testAnthropicKeyGoesStraightToTheAnthropicAPI() {
        let p = Profile(name: "api", dir: "/p/base", exportConfigDir: false, kind: Gateway.anthropic)
        XCTAssertTrue(p.isGateway)
        let e = Gateway.environment(p, key: "sk-ant-api03-x")
        XCTAssertEqual(e["ANTHROPIC_BASE_URL"], "https://api.anthropic.com")
        XCTAssertEqual(e["ANTHROPIC_API_KEY"], "sk-ant-api03-x")
        XCTAssertEqual(e["ANTHROPIC_AUTH_TOKEN"], "", "a caller's bearer token would outrank the key")
        XCTAssertNil(e["CLAUDE_CODE_ENABLE_GATEWAY_MODEL_DISCOVERY"])
        XCTAssertEqual(Gateway.kindName(p), "Anthropic API")
    }

    func testCustomGatewayUsesItsURL() {
        let p = Profile(name: "llm", dir: "/p/base", exportConfigDir: false, kind: Gateway.custom,
                        models: ["opus": "gpt-5"], baseURL: "http://localhost:4000")
        XCTAssertTrue(p.isGateway)
        let e = Gateway.environment(p, key: "sk-litellm")
        XCTAssertEqual(e["ANTHROPIC_BASE_URL"], "http://localhost:4000")
        XCTAssertEqual(e["ANTHROPIC_AUTH_TOKEN"], "sk-litellm")
        XCTAssertEqual(e["ANTHROPIC_DEFAULT_OPUS_MODEL"], "gpt-5")
        XCTAssertEqual(Gateway.kindName(p), "gateway localhost")
        XCTAssertTrue(Gateway.validURL("https://llm.example.com/anthropic"))
        XCTAssertFalse(Gateway.validURL("localhost:4000"))
        XCTAssertFalse(Gateway.validURL("ftp://x"))
    }

    func testARemovalIsRecordedWhileAnotherOneHoldsTheLock() throws {
        let box = Sandbox(), paths = box.env().paths
        try FileManager.default.createDirectory(at: paths.root, withIntermediateDirectories: true)
        let lock = open(paths.removedProfiles.path + ".lock", O_CREAT | O_RDWR, 0o600)
        XCTAssertEqual(flock(lock, LOCK_EX), 0)
        DispatchQueue.global().asyncAfter(deadline: .now() + 0.2) { close(lock) }
        Gateway.recordRemoval(Profile(name: "gone", dir: "/x", exportConfigDir: true), paths: paths)
        XCTAssertTrue(FileIO.readString(paths.removedProfiles)?.contains("gone") == true)
    }

    func testMissingOrBrokenRemovalHistoryLeavesCredentialsAlone() throws {
        let box = Sandbox()
        let id = "00000000-0000-0000-0000-000000000008"
        let p = Profile(name: "work", dir: box.home.path, exportConfigDir: false,
                        keyFile: box.root.appendingPathComponent("missing-key").path)
        let vars = [
            "SESSIONHOPPER_SESSION_ID": id, "SESSIONHOPPER_PROFILE": p.name,
            Gateway.tokenOwner: p.name, "CLAUDE_CODE_OAUTH_TOKEN": "fake-oauth",
            "ANTHROPIC_AUTH_TOKEN": "fake-api-token", "ANTHROPIC_BASE_URL": "https://example.invalid"
        ]
        let env = box.env(vars)
        try FileIO.encode(SessionRecord(session: id, resume: id, pid: getpid(), child: getpid(), profile: p.name,
                                        cwd: box.root.path, started: "2025-01-01T00:00:00.000Z"), to: env.paths.session(id).record)
        var e = vars
        Gateway.applyClaudeToken(&e, p, env: env, share: false)
        XCTAssertEqual(e, vars)
        try FileIO.write("[{ broken", to: env.paths.removedProfiles)
        Gateway.applyClaudeToken(&e, p, env: env, share: false)
        XCTAssertEqual(e, vars)
    }

    func testModelAliasIsRewritten() {
        let p = gateway(models: ["opus": "anthropic/claude-opus-5"])
        XCTAssertEqual(Gateway.modelArgs(["-p", "--model", "opus"], p), ["-p", "--model", "anthropic/claude-opus-5"])
        XCTAssertEqual(Gateway.modelArgs(["--model=opus"], p), ["--model=anthropic/claude-opus-5"])
        XCTAssertEqual(Gateway.modelArgs(["--model", "sonnet"], p), ["--model", "sonnet"])
    }

    func testKeyFileMustBePrivate() throws {
        let box = Sandbox()
        let env = box.env()
        let p = gateway(keyFile: box.root.appendingPathComponent("k/or.key").path)
        XCTAssertThrowsError(try Gateway.key(p, env: env))
        XCTAssertEqual(try Gateway.storeKey("sk-or-v1-abc\n", for: p, env: env), env.tilde(p.keyFile!))
        XCTAssertEqual(try Gateway.key(p, env: env), "sk-or-v1-abc")
        let mode = try FileManager.default.attributesOfItem(atPath: p.keyFile!)[.posixPermissions] as? Int
        XCTAssertEqual(mode, 0o600)
        chmod(p.keyFile!, 0o644)
        XCTAssertThrowsError(try Gateway.key(p, env: env))
        XCTAssertThrowsError(try Gateway.storeKey("not a key; rm -rf", for: p, env: env))
    }

    #if !os(macOS)
    func testLinuxReadsSystemdCredentialThenDefaultFile() throws {
        let box = Sandbox()
        let p = gateway()
        let env = box.env(["XDG_CONFIG_HOME": box.root.appendingPathComponent("cfg").path])
        try Gateway.storeKey("from-file", for: p, env: env)
        XCTAssertEqual(try Gateway.key(p, env: env), "from-file")
        let creds = box.root.appendingPathComponent("creds")
        try Gateway.writePrivate(Data("from-systemd\n".utf8), to: creds.appendingPathComponent("or"))
        let env2 = box.env(["XDG_CONFIG_HOME": box.root.appendingPathComponent("cfg").path, "CREDENTIALS_DIRECTORY": creds.path])
        XCTAssertEqual(try Gateway.key(p, env: env2), "from-systemd")
    }
    #endif

    func testNextResetIsTheNextUTCBoundary() {
        let now = 1_793_700_000.0 // Tue 2026-11-03 10:00 UTC
        XCTAssertEqual(Gateway.nextReset(gateway(), now: now), 1_793_750_400) // Wed 00:00 UTC
        XCTAssertEqual(Gateway.nextReset(gateway(resets: "weekly"), now: now), 1_794_182_400) // Mon 11-09
        XCTAssertEqual(Gateway.nextReset(gateway(resets: "monthly"), now: now), 1_796_083_200) // 12-01
    }

    func testGatewayUseRule() {
        let a = profile("a"), or = gateway()
        var c = HopperConfig()
        c.profiles = [or, a]
        let full = ["a": limits(99)]
        XCTAssertEqual(Policy(config: c, limits: [:], now: 0).pick(c.profiles)?.name, "a", "last (default): subscriptions first")
        c.gatewayUse = "order"
        XCTAssertEqual(Policy(config: c, limits: [:], now: 0).pick(c.profiles)?.name, "or", "order: the list decides")
        XCTAssertEqual(Policy(config: c, limits: [:], now: 0).evaluate(current: or, order: c.profiles, held: false), .none, "order: no way back offered")
        c.gatewayUse = "manual"
        XCTAssertNil(Policy(config: c, limits: full, now: 0).pick(c.profiles), "manual: never picked automatically")
        XCTAssertEqual(Policy(config: c, limits: full, now: 0).pick([or])?.name, "or", "manual: --only it still works")
        c.gatewayUse = "sometimes"
        XCTAssertThrowsError(try c.save(StatePaths(root: Sandbox().state)))
    }

    func testWeeklyHoldNeverOpensAManualGateway() {
        // manual: the only Claude profile is on weekly hold (92% ≥ 90%). The API-key profile is still not picked.
        let a = profile("a"), or = gateway()
        var c = HopperConfig()
        c.profiles = [a, or]
        c.gatewayUse = "manual"
        c.weeklyBlockThreshold = 90
        let held = ["a": limits(10, week: 92, resets: 5000)]
        XCTAssertNotNil(Policy(config: c, limits: held, now: 1000).weeklyHold("a"))
        XCTAssertNil(Policy(config: c, limits: held, now: 1000).pick(c.profiles), "manual: a held account does not open the API key")
        XCTAssertEqual(Policy(config: c, limits: held, now: 1000).pick([or])?.name, "or", "manual: --only it still works")
        // Past the park threshold on the held account: nothing names the API key, with "move without asking" on or off.
        let spent = ["a": limits(99, week: 92, resets: 5000)]
        for auto in [false, true] {
            c.autoMove = auto
            switch Policy(config: c, limits: spent, now: 1000).evaluate(current: a, order: c.profiles, held: false) {
            case .suggest(let to, _), .autoMove(let to, _): XCTFail("move without asking \(auto): names \(to)")
            case .none, .park: break
            }
        }
        // last (the default): a held account counts as full, so the API key is next.
        c.gatewayUse = "last"
        XCTAssertEqual(Policy(config: c, limits: held, now: 1000).pick(c.profiles)?.name, "or")
    }

    func testLimitStopNeverQueuesAManualGateway() {
        // manual + move without asking: the only Claude profile just hit a limit stop, so this session blocks it.
        // Before 1.31.1 the blocked filter left [or], which `Policy.automatic` read as "asked for": a move to the API key.
        let a = profile("a"), b = profile("b"), or = gateway()
        var c = HopperConfig()
        c.profiles = [a, or]
        c.gatewayUse = "manual"
        c.autoMove = true
        let policy = Policy(config: c, limits: [:], now: 1000)
        XCTAssertEqual(policy.pick([or], excluding: "a")?.name, "or", "the hole: an order of gateways only counts as asked for")
        func open(_ order: [Profile], blocked: [String: Double], launch: [Profile], on: String? = nil) -> [Profile] {
            Supervisor.open(order, current: nil, on: on, blocked: blocked, now: 1000, gatewayUse: c.gatewayUse, launchOrder: launch)
        }
        XCTAssertNil(policy.pick(open(c.profiles, blocked: ["a": 5000], launch: c.profiles), excluding: "a"), "limit stop: no move to the API key")
        // Every Claude profile blocked or logged out (dropped from the order before `open`): still none.
        c.profiles = [a, b, or]
        XCTAssertNil(policy.pick(open([b, or], blocked: ["b": 5000], launch: c.profiles), excluding: "a"))
        XCTAssertEqual(policy.pick(open(c.profiles, blocked: ["a": 5000], launch: c.profiles), excluding: "a")?.name, "b", "another Claude profile still takes it")
        // Asked for: `-P or --only`, or the session already runs on it (the park wait).
        XCTAssertEqual(policy.pick(open([or], blocked: ["a": 5000], launch: [or]))?.name, "or")
        XCTAssertEqual(open([or], blocked: [:], launch: c.profiles, on: "or").map(\.name), ["or"])
        // last (the default): the API key is the next stop, as before.
        c.gatewayUse = "last"
        XCTAssertEqual(Supervisor.open(c.profiles, current: nil, blocked: ["a": 5000, "b": 5000], now: 1000, gatewayUse: c.gatewayUse, launchOrder: c.profiles).map(\.name), ["or"])
    }

    func testPanelNeverUsesAManualGateway() throws {
        let sb = Sandbox()
        let key = sb.root.appendingPathComponent("or.key")
        try Gateway.writePrivate(Data("sk-or-test\n".utf8), to: key)
        var c = HopperConfig()
        c.profiles = [profile("a"), gateway(keyFile: key.path)]
        let env = sb.env()
        XCTAssertEqual(PanelWrapper.usable(c, env: env).map(\.name), ["a", "or"], "last: the key makes it usable")
        c.gatewayUse = "manual"
        XCTAssertEqual(PanelWrapper.usable(c, env: env).map(\.name), ["a"])
        // The only Claude profile is spent (its default model) or just hit a limit: before 1.31.1 the panel moved to the API key.
        XCTAssertEqual(PanelWrapper.usable(c, env: env, excluding: ["a"]).map(\.name), [], "limit stop: nextProfile(excluding: current)")
        ModelLimits.markFull("a", keys: [ModelLimits.defaultModel], until: FileIO.now() + 3600, env.paths, now: FileIO.now())
        XCTAssertEqual(PanelWrapper.usable(c, env: env).map(\.name), [])
    }

    func testMockLimitsOverrideReportedUsage() throws {
        let box = Sandbox()
        let paths = StatePaths(root: box.state)
        try LimitStore.write(limits(10), profile: "a", paths)
        let mock = box.root.appendingPathComponent("mock")
        try FileIO.encode(limits(99), to: mock.appendingPathComponent("a.limits.json"))
        setenv("SESSIONHOPPER_MOCK_LIMITS", mock.path, 1)
        defer { unsetenv("SESSIONHOPPER_MOCK_LIMITS") }
        XCTAssertEqual(LimitStore.read("a", paths)?.fiveHour?.usedPercentage, 99)
        XCTAssertEqual(LimitStore.read("b", paths), nil)
        unsetenv("SESSIONHOPPER_MOCK_LIMITS")
        XCTAssertEqual(LimitStore.read("a", paths)?.fiveHour?.usedPercentage, 10)
    }

    func testGatewayIsLastResortAndOffersTheWayBack() {
        let a = profile("a"), b = profile("b"), or = gateway()
        var c = HopperConfig()
        c.profiles = [or, a, b] // even when listed first
        let none = Policy(config: c, limits: [:], now: 0)
        XCTAssertEqual(none.pick(c.profiles)?.name, "a")
        let full = Policy(config: c, limits: ["a": limits(99), "b": limits(98)], now: 0)
        XCTAssertEqual(full.pick(c.profiles)?.name, "or")
        let nearly = Policy(config: c, limits: ["a": limits(99), "b": limits(90)], now: 0)
        XCTAssertEqual(nearly.pick(c.profiles)?.name, "b", "a subscription between the thresholds beats paying")
        let spent = Policy(config: c, limits: ["a": limits(99), "b": limits(98),
                                               "or": ProfileLimits(fiveHour: nil, sevenDay: nil, spendLimit: LimitWindow(usedPercentage: 100, resetsAt: nil), sampledAt: 0)], now: 0)
        XCTAssertNil(spent.pick(c.profiles))
        // On the gateway while a subscription has room again → suggest going back.
        XCTAssertEqual(none.evaluate(current: or, order: c.profiles, held: false), .suggest(to: "a", percent: 0))
        c.autoMove = true
        XCTAssertEqual(Policy(config: c, limits: [:], now: 0).evaluate(current: or, order: c.profiles, held: false), .autoMove(to: "a", percent: 0))
        // Past the hard threshold with auto-move on, the gateway is a move target once subscriptions are full.
        XCTAssertEqual(Policy(config: c, limits: ["a": limits(99), "b": limits(98)], now: 0).evaluate(current: a, order: c.profiles, held: false),
                       .autoMove(to: "or", percent: 99))
    }
}
