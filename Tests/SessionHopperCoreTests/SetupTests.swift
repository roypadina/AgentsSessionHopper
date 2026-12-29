import XCTest
@testable import SessionHopperCore

final class InstallerTests: XCTestCase {
    let sb = Sandbox()
    let original = #"{"model":"opus","hooks":{"StopFailure":[{"hooks":[{"type":"command","command":"my-alert"}]}],"Stop":[{"hooks":[{"type":"command","command":"x"}]}]},"statusLine":{"type":"command","command":"~/.claude/sl.sh","padding":1}}"#

    func testStaleClaudeBinOverrideFallsBack() {
        XCTAssertEqual(HopperEnvironment.claudeOverride([:]).bin, "claude")
        XCTAssertEqual(HopperEnvironment.claudeOverride(["SESSIONHOPPER_CLAUDE_BIN": "/bin/sh"]).bin, "/bin/sh")
        XCTAssertNil(HopperEnvironment.claudeOverride(["SESSIONHOPPER_CLAUDE_BIN": "/bin/sh"]).stale)
        let gone = HopperEnvironment.claudeOverride(["SESSIONHOPPER_CLAUDE_BIN": "/nonexistent/claude"])
        XCTAssertEqual(gone.bin, "claude")
        XCTAssertEqual(gone.stale, "/nonexistent/claude")
        XCTAssertEqual(HopperEnvironment.claudeOverride(["SESSIONHOPPER_CLAUDE_BIN": "my-claude"]).bin, "my-claude", "bare names are looked up later")
    }

    func testStaleCarrierIsTheOldestAncestorWithTheValue() {
        let v = "SESSIONHOPPER_CLAUDE_BIN=/gone/claude"
        let chain = [Doctor.Proc(pid: 30, name: "bash", environ: [v]), Doctor.Proc(pid: 20, name: "gxserver", environ: ["A=1", v]),
                     Doctor.Proc(pid: 10, name: "systemd", environ: [])]
        XCTAssertEqual(Doctor.staleCarrier("/gone/claude", chain: chain)?.name, "gxserver")
        XCTAssertNil(Doctor.staleCarrier("/gone/claude", chain: [Doctor.Proc(pid: 5, name: "zsh", environ: [])]), "set by hand in this shell")
        XCTAssertNil(Doctor.staleCarrier("/gone/claude", chain: []), "macOS: env check only")
    }

    func testShimLinkSelfPathIsTheBinaryBehindIt() throws {
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent("ash-shim-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: dir) }
        let shim = dir.appendingPathComponent("sessionhopper-shim").path
        try FileManager.default.createSymbolicLink(atPath: shim, withDestinationPath: "/opt/x/sessionhopper")
        XCTAssertEqual(HopperEnvironment.current(selfPath: shim).selfPath, "/opt/x/sessionhopper")
        let rel = dir.appendingPathComponent("rel-shim").path
        try FileManager.default.createSymbolicLink(atPath: rel, withDestinationPath: "sessionhopper")
        XCTAssertEqual(HopperEnvironment.current(selfPath: rel).selfPath, dir.appendingPathComponent("sessionhopper").path)
        let chained = dir.appendingPathComponent("chained-shim").path
        try FileManager.default.createSymbolicLink(atPath: chained, withDestinationPath: shim)
        XCTAssertEqual(HopperEnvironment.current(selfPath: chained).selfPath, "/opt/x/sessionhopper")
        XCTAssertEqual(HopperEnvironment.current(selfPath: "/opt/homebrew/bin/sessionhopper").selfPath, "/opt/homebrew/bin/sessionhopper")
        XCTAssertTrue(LaunchPlan.settingsJSON(selfPath: HopperEnvironment.current(selfPath: shim).selfPath, userStatusLine: nil)
            .contains("'/opt/x/sessionhopper' hook"))
    }

    func testInstallIsIdempotentAndUninstallRestores() throws {
        let dir = sb.profileDir(".claude-w", settings: original)
        let p = Profile(name: "w", dir: dir.path, exportConfigDir: true)
        let env = sb.env()
        let settings = dir.appendingPathComponent("settings.json")

        try HookInstaller.install(p, env: env)
        let once = try Data(contentsOf: settings)
        try HookInstaller.install(p, env: env)
        XCTAssertEqual(try Data(contentsOf: settings), once, "idempotent")
        XCTAssertTrue(HookInstaller.isInstalled(p))

        let obj = FileIO.jsonObject(once)!
        let sl = obj["statusLine"] as! [String: Any]
        XCTAssertEqual(sl["command"] as? String, "'/opt/x/sessionhopper' statusline --profile w")
        XCTAssertEqual(sl["padding"] as? Int, 1)
        let failures = (obj["hooks"] as! [String: Any])["StopFailure"] as! [[String: Any]]
        XCTAssertEqual(failures.count, 2, "the user's own StopFailure hook stays")
        XCTAssertEqual(json(FileIO.readString(env.paths.savedStatusLine("w")))?["command"] as? String, "~/.claude/sl.sh")

        try HookInstaller.uninstall(p, env: env)
        XCTAssertEqual(FileIO.jsonObject(try Data(contentsOf: settings)) as NSDictionary?, json(original) as NSDictionary?)
        XCTAssertFalse(HookInstaller.isInstalled(p))
        XCTAssertFalse((try FileManager.default.contentsOfDirectory(atPath: env.paths.backupsDir.path)).isEmpty, "a backup per write")
    }

    func testInstallAndUninstallKeepCommandsThatMentionSessionhopper() throws {
        let status = "my-sessionhopper-tools statusline"
        let user = ["type": "command", "command": "echo /some/path/sessionhopper hook"]
        let old = ["type": "command", "command": "'/Old App/bin/sessionhopper' hook --profile w"]
        let settings = try JSONSerialization.data(withJSONObject: [
            "statusLine": ["type": "command", "command": status],
            "hooks": ["StopFailure": [["matcher": "rate_limit", "hooks": [old, user]]]]
        ])
        let dir = sb.profileDir(".claude-w", settings: String(decoding: settings, as: UTF8.self))
        let p = Profile(name: "w", dir: dir.path, exportConfigDir: true)
        let env = sb.env()
        let url = dir.appendingPathComponent("settings.json")

        XCTAssertFalse(HookInstaller.isInstalled(p))
        try HookInstaller.install(p, env: env)
        let installed = try XCTUnwrap(FileIO.jsonObject(FileIO.read(url)))
        let groups = try XCTUnwrap((installed["hooks"] as? [String: Any])?["StopFailure"] as? [[String: Any]])
        XCTAssertEqual(groups.count, 2)
        XCTAssertEqual(groups.first?["hooks"] as? [[String: String]], [user])
        try HookInstaller.uninstall(p, env: env)
        let restored = try XCTUnwrap(FileIO.jsonObject(FileIO.read(url)))
        XCTAssertEqual((restored["statusLine"] as? [String: String])?["command"], status)
        let remaining = (restored["hooks"] as? [String: Any])?["StopFailure"] as? [[String: Any]]
        XCTAssertEqual(remaining?.first?["matcher"] as? String, "rate_limit")
        XCTAssertEqual(remaining?.first?["hooks"] as? [[String: String]], [user])
        XCTAssertEqual(remaining?.count, 1)
    }

    func testRecognizesCommandsFromEarlierInstalls() {
        let installed = HookInstaller.hookCommand("/Old App's/bin/sessionhopper", profile: "work")
        XCTAssertTrue(StatusLineBridge.isOurs(installed, kind: "hook"))
        XCTAssertTrue(StatusLineBridge.isOurs("sessionhopper statusline", kind: "statusline"))
        XCTAssertTrue(StatusLineBridge.isOurs("'/old/bin/sessionhopper-shim' statusline", kind: "statusline"))
        XCTAssertTrue(StatusLineBridge.isOurs("'\(sb.env().selfPath)' hook --guard-wait", kind: "hook"))
        XCTAssertFalse(StatusLineBridge.isOurs("sessionhopper statusline-extra", kind: "statusline"))
        XCTAssertFalse(StatusLineBridge.isOurs("sessionhopper hook --profile work # mine", kind: "hook"))
    }

    func testUninstallKeepsWhatItCannotRead() throws {
        let dir = sb.profileDir(".claude-w", settings: original)
        let p = Profile(name: "w", dir: dir.path, exportConfigDir: true)
        let env = sb.env(), url = dir.appendingPathComponent("settings.json"), saved = env.paths.savedStatusLine("w")
        try HookInstaller.install(p, env: env)
        // A folder in its place cannot be read by anyone; root (CI on Linux) reads a file without any rights.
        let aside = dir.appendingPathComponent("aside.json")
        try FileManager.default.moveItem(at: url, to: aside)
        try FileManager.default.createDirectory(at: url, withIntermediateDirectories: false)
        XCTAssertThrowsError(try HookInstaller.uninstall(p, env: env)) { XCTAssertTrue("\($0)".contains("cannot be read"), "\($0)") }
        try FileManager.default.removeItem(at: url)
        try FileManager.default.moveItem(at: aside, to: url)

        try FileIO.write("{ broken", to: saved)
        try HookInstaller.uninstall(p, env: env)
        XCTAssertEqual(FileIO.readString(saved), "{ broken")
    }

    func testUninstallRestoresStatusLineThroughEitherNameForOneFolder() throws {
        let dir = sb.profileDir(".claude-w", settings: original)
        let first = Profile(name: "first", dir: dir.path, exportConfigDir: true)
        let second = Profile(name: "second", dir: dir.path, exportConfigDir: true)
        let env = sb.env()
        for (installed, removed) in [(second, first), (first, second)] {
            try HookInstaller.install(installed, env: env)
            XCTAssertEqual(StatusLineBridge.effectiveUserStatusLine(cwd: sb.home.path, profile: removed, paths: env.paths)?["command"] as? String,
                           "~/.claude/sl.sh")
            try HookInstaller.uninstall(removed, env: env)
            XCTAssertEqual(FileIO.jsonObject(FileIO.read(dir.appendingPathComponent("settings.json"))) as NSDictionary?,
                           json(original) as NSDictionary?)
            XCTAssertFalse(FileIO.exists(env.paths.savedStatusLine(installed.name)))
        }
    }

    func testInstallingThroughASecondNameCarriesTheSavedStatusLineForward() throws {
        let dir = sb.profileDir(".claude-w", settings: original)
        let first = Profile(name: "first", dir: dir.path, exportConfigDir: true)
        let second = Profile(name: "second", dir: dir.path, exportConfigDir: true)
        let env = sb.env()
        try HookInstaller.install(first, env: env)
        try HookInstaller.install(second, env: env)
        XCTAssertEqual(FileIO.jsonObject(FileIO.read(env.paths.savedStatusLine(second.name)))?["command"] as? String, "~/.claude/sl.sh")
        try HookInstaller.uninstall(second, env: env)
        XCTAssertEqual(FileIO.jsonObject(FileIO.read(dir.appendingPathComponent("settings.json"))) as NSDictionary?,
                       json(original) as NSDictionary?)
    }

    func testInstallWithoutSettingsAndUninstallLeavesEmptyObject() throws {
        let dir = sb.profileDir(".claude-n")
        let p = Profile(name: "n", dir: dir.path, exportConfigDir: true)
        try HookInstaller.install(p, env: sb.env())
        try HookInstaller.uninstall(p, env: sb.env())
        XCTAssertEqual(FileIO.jsonObject(FileIO.read(dir.appendingPathComponent("settings.json")))?.count, 0)
    }

    func testRefusesBrokenSettings() {
        let dir = sb.profileDir(".claude-b", settings: "{ not json")
        XCTAssertThrowsError(try HookInstaller.install(Profile(name: "b", dir: dir.path, exportConfigDir: true), env: sb.env()))
        XCTAssertEqual(try String(contentsOf: dir.appendingPathComponent("settings.json"), encoding: .utf8), "{ not json")
    }
}

final class ProfileTests: XCTestCase {
    let sb = Sandbox()

    func testDiscovery() {
        sb.profileDir(".claude")
        sb.profileDir(".claude-work")
        sb.profileDir(".claude3")
        try! FileManager.default.createDirectory(at: sb.home.appendingPathComponent(".claude-unrelated-tool"), withIntermediateDirectories: true)
        sb.write("{}", "home/.claude.json")
        for n in [".claude-swap-backup", ".claude-bak", ".claude-tmp", ".claude3.backup"] { sb.profileDir(n, settings: "{}") }
        try! FileManager.default.createDirectory(at: sb.home.appendingPathComponent(".claude-sessions-only/sessions"), withIntermediateDirectories: true)
        let found = Profiles.discover(home: sb.home)
        XCTAssertEqual(found.map(\.name), ["default", "work", "claude3"])
        XCTAssertEqual(found.map(\.exportConfigDir), [false, true, true], "CLAUDE_CONFIG_DIR stays unset for ~/.claude")
    }

    func testCreateLinksHistoryAndNeverOverwrites() throws {
        let base = sb.profileDir(".claude", settings: #"{"a":1}"#)
        sb.write("rules", "home/.claude/CLAUDE.md")
        let baseProfile = Profile(name: "default", dir: base.path, exportConfigDir: false)
        let dir = sb.home.appendingPathComponent(".claude-work")
        _ = try Profiles.create(name: "work", dir: dir, base: baseProfile, home: sb.home, shareSetup: true)
        let fm = FileManager.default
        XCTAssertEqual(URL(fileURLWithPath: try fm.destinationOfSymbolicLink(atPath: dir.appendingPathComponent("projects").path)).resolvingSymlinksInPath(),
                       base.appendingPathComponent("projects").resolvingSymlinksInPath())
        XCTAssertNotNil(try? fm.destinationOfSymbolicLink(atPath: dir.appendingPathComponent("CLAUDE.md").path))
        XCTAssertNil(try? fm.destinationOfSymbolicLink(atPath: dir.appendingPathComponent("settings.json").path), "settings.json is copied")
        XCTAssertEqual(try String(contentsOf: dir.appendingPathComponent("settings.json"), encoding: .utf8), #"{"a":1}"#)

        // A second profile with its own history: left alone.
        let own = sb.profileDir(".claude-own")
        let did = try Profiles.create(name: "own", dir: own, base: baseProfile, home: sb.home, shareSetup: false)
        XCTAssertTrue(did.contains("projects: exists, left alone"))
        XCTAssertThrowsError(try Profiles.create(name: "bad name", dir: own, base: nil, home: sb.home, shareSetup: false))
    }

    func testEnvironmentAndLogin() {
        let def = Profile(name: "default", dir: "/h/.claude", exportConfigDir: false)
        let work = Profile(name: "work", dir: "/h/.claude-work", exportConfigDir: true)
        XCTAssertNil(Profiles.environment(for: def, base: ["CLAUDE_CONFIG_DIR": "/elsewhere"])["CLAUDE_CONFIG_DIR"])
        XCTAssertEqual(Profiles.environment(for: work, base: [:])["CLAUDE_CONFIG_DIR"], "/h/.claude-work")
        XCTAssertEqual(Profiles.environment(for: def, base: [:])["CLAUDE_CODE_DISABLE_ACCOUNT_DIALOG"], "1")
        XCTAssertEqual(Profiles.loginCommand(for: work) { $0.replacingOccurrences(of: "/h", with: "~") }, "CLAUDE_CONFIG_DIR=~/.claude-work claude auth login")
    }
}

final class LaunchPlanTests: XCTestCase {
    func testRelaunchDropsTrailingPrompt() {
        XCTAssertEqual(LaunchPlan.relaunchArgs(["fix the tests"]), [])
        XCTAssertEqual(LaunchPlan.relaunchArgs(["--model", "opus"]), ["--model", "opus"])
        XCTAssertEqual(LaunchPlan.relaunchArgs(["--model", "opus", "fix it"]), ["--model", "opus"])
        XCTAssertEqual(LaunchPlan.relaunchArgs(["--verbose"]), ["--verbose"])
        XCTAssertEqual(LaunchPlan.relaunchArgs([]), [])
    }

    func testSettingsJSON() {
        let s = json(LaunchPlan.settingsJSON(selfPath: "/a b/sessionhopper", userStatusLine: ["command": "x", "refreshInterval": 5]))!
        let hooks = s["hooks"] as! [String: Any]
        XCTAssertEqual(Set(hooks.keys), Set(LaunchPlan.hookEvents))
        let cmd = (((hooks["Stop"] as! [[String: Any]])[0]["hooks"]) as! [[String: Any]])[0]["command"] as? String
        XCTAssertEqual(cmd, "'/a b/sessionhopper' hook")
        let sl = s["statusLine"] as! [String: Any]
        XCTAssertEqual(sl["command"] as? String, "'/a b/sessionhopper' statusline")
        XCTAssertEqual(sl["refreshInterval"] as? Int, 5)
    }

    func testChildEnvironment() {
        let sb = Sandbox()
        let e = LaunchPlan.childEnvironment(base: ["CLAUDECODE": "1", "CLAUDE_CODE_SESSION_ID": "old", "PATH": "/bin"],
                                            profile: profile("w"), sessionID: "sid", env: sb.env(), userStatusCommand: nil)
        XCTAssertNil(e["CLAUDECODE"])
        XCTAssertNil(e["CLAUDE_CODE_SESSION_ID"])
        XCTAssertEqual(e["PATH"], "/bin")
        XCTAssertEqual(e["CLAUDE_CONFIG_DIR"], "/p/w")
        XCTAssertEqual(e["SESSIONHOPPER_SESSION_ID"], "sid")
        XCTAssertEqual(e["SESSIONHOPPER_PROFILE"], "w")
        XCTAssertNil(e["SESSIONHOPPER_USER_STATUSLINE"])
    }

    func testContinuePromptListsJobs() {
        let p = LaunchPlan.continuePrompt(jobs: ["shell b1 - tail -f build.log"], limitStop: false)
        XCTAssertTrue(p.contains("- shell b1 - tail -f build.log"))
        XCTAssertTrue(LaunchPlan.continuePrompt(jobs: [], limitStop: true).contains("usage limit"))
    }
}

final class TranscriptAndLogTests: XCTestCase {
    let sb = Sandbox()

    func testDirName() {
        XCTAssertEqual(Transcripts.dirName(for: "/Users/me/Code/my_app.v2"), "-Users-me-Code-my-app-v2")
    }

    func testListNewestFirstSkippingLiveAndSubagents() throws {
        let projects = sb.root.appendingPathComponent("projects")
        let cwd = "/work/app"
        let dir = "projects/\(Transcripts.dirName(for: cwd))"
        sb.write(#"{"type":"user","cwd":"/work/app","message":{"content":"old task"}}"#, "\(dir)/a.jsonl")
        sb.write(#"{"type":"user","cwd":"/work/app","message":{"content":[{"type":"text","text":"new   task"}]}}"#, "\(dir)/b.jsonl")
        sb.write(#"{"isSidechain":true,"type":"user","message":{"content":"sub"}}"#, "\(dir)/c.jsonl")
        sb.write(#"{"type":"user","message":{"content":"live one"}}"#, "\(dir)/d.jsonl")
        let fm = FileManager.default
        try fm.setAttributes([.modificationDate: Date(timeIntervalSinceNow: -100)], ofItemAtPath: projects.appendingPathComponent(Transcripts.dirName(for: cwd)).appendingPathComponent("a.jsonl").path)
        let list = Transcripts.list(cwd: cwd, projects: projects, live: ["d"], limit: 10)
        XCTAssertEqual(list.map(\.id), ["b", "a"])
        XCTAssertEqual(list.first?.firstPrompt, "new task")
        XCTAssertEqual(Transcripts.find("a", projects: projects).flatMap(Transcripts.cwd), "/work/app")
    }

    func testSummaryNamesTheSession() {
        let lines = [
            #"{"type":"user","cwd":"/work/app","timestamp":"2026-10-14T14:14:29.302Z","message":{"content":"split billing into modules"}}"#,
            #"{"type":"ai-title","aiTitle":"Split the billing service"}"#,
            #"{"type":"user","message":{"content":"second   ask"}}"#,
            #"{"type":"user","message":{"content":"/compact"}}"#,
            #"{"type":"user","isMeta":true,"message":{"content":"meta"}}"#,
            #"{"type":"user","message":{"content":[{"type":"tool_result","content":"out"}]}}"#,
            #"{"type":"user","message":{"content":"[Request interrupted by user]"}}"#,
            #"{"type":"user","message":{"content":[{"type":"text","text":"third ask"}]}}"#,
            #"{"type":"assistant","timestamp":"2026-10-25T08:48:08Z","message":{"content":"done"}}"#,
            #"{"type":"custom-title","customTitle":"billing-split"}"#,
            #"{"type":"cost-state","totalCostUSD":1}"#,
        ]
        sb.write(lines.joined(separator: "\n"), "named.jsonl")
        let named = Transcripts.summary(of: sb.root.appendingPathComponent("named.jsonl"))
        XCTAssertEqual(named.name, "billing-split")
        XCTAssertEqual(named.about, "Split the billing service", "the automatic title describes a renamed session")
        XCTAssertEqual(named.started, ISO8601DateFormatter().date(from: "2026-10-14T14:14:29Z")?.addingTimeInterval(0.302))
        XCTAssertEqual(named.recent, ["split billing into modules", "second ask", "third ask"], "typed prompts only, oldest first")
        XCTAssertEqual(Transcripts.lastPrompts(of: sb.root.appendingPathComponent("named.jsonl"), count: 1), ["third ask"])
        XCTAssertEqual(named.lastActive, ISO8601DateFormatter().date(from: "2026-10-25T08:48:08Z"), "the last timestamped record, not the mtime")

        sb.write(lines[0] + "\n" + lines[1], "auto.jsonl")
        let auto = Transcripts.summary(of: sb.root.appendingPathComponent("auto.jsonl"))
        XCTAssertEqual(auto.name, "Split the billing service")
        XCTAssertEqual(auto.about, "split billing into modules", "without /rename the first prompt describes it")
        XCTAssertEqual(auto.recent, [], "a prompt already shown as about is not repeated")
    }

    func testEventLogRoundTrip() {
        let paths = sb.env().paths
        EventLog.append(HopperEvent(type: "switch", session: "s", from: "a", to: "b", trigger: "confirm", source: "cli"), paths)
        EventLog.append(HopperEvent(type: "park", session: "s", from: "b"), paths)
        let read = EventLog.read(paths)
        XCTAssertEqual(read.map(\.type), ["switch", "park"])
        XCTAssertEqual(read.first?.v, 1)
        XCTAssertEqual(EventLog.read(paths, last: 1).map(\.type), ["park"])
    }
}

final class RetentionTests: XCTestCase {
    func testPruneDropsOldEntries() {
        let sb = Sandbox()
        let paths = sb.env().paths
        EventLog.append(HopperEvent(type: "switch", ts: "2020-01-01T10:00:00+00:00"), paths)
        EventLog.append(HopperEvent(type: "park"), paths)
        EventLog.prune(paths, days: 90)
        XCTAssertEqual(EventLog.read(paths).map(\.type), ["park"])
    }

    func testLoginScriptRunsClaudesOwnLogin() throws {
        let sb = Sandbox()
        let url = try Claude.loginScript(Profile(name: "w", dir: "/h/.claude-w", exportConfigDir: true), env: sb.env())
        let text = try String(contentsOf: url, encoding: .utf8)
        XCTAssertTrue(text.contains("export CLAUDE_CONFIG_DIR='/h/.claude-w'"))
        XCTAssertTrue(text.hasSuffix("auth login\n"))
    }
}

final class ProfileEmailTests: XCTestCase {
    func testEmailFromClaudeJson() throws {
        let sb = Sandbox()
        let dir = sb.profileDir(".claude-e")
        let p = Profile(name: "e", dir: dir.path, exportConfigDir: true)
        XCTAssertNil(Profiles.email(of: p, home: sb.home), "no file")
        try #"{"oauthAccount":{"emailAddress":"a@b.co"}}"#.write(to: dir.appendingPathComponent(".claude.json"), atomically: true, encoding: .utf8)
        XCTAssertEqual(Profiles.email(of: p, home: sb.home), "a@b.co")
        var gw = p
        gw.kind = Gateway.openRouter
        XCTAssertNil(Profiles.email(of: gw, home: sb.home))
    }
}
