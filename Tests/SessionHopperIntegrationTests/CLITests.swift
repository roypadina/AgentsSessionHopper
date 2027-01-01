import XCTest
@testable import SessionHopperCore

final class CLITests: XCTestCase {
    var h: Harness!

    override func setUpWithError() throws { h = try Harness() }
    override func tearDown() { h.cleanup() }

    func transcript(_ id: String, cwd: String, prompt: String) throws {
        try h.write(#"{"type":"user","cwd":"\#(cwd)","message":{"content":"\#(prompt)"}}"# + "\n",
                    "home/.claude/projects/\(Transcripts.dirName(for: cwd))/\(id).jsonl")
    }

    func testAlertsStatusAbbreviatesTheTopic() throws {
        for (topic, abbreviated) in [("demo-private-test-topic", "demo…"), ("abcd", "ab…"), ("x", "…")] {
            try h.config {
                $0.alerts.ntfyServer = "https://example.invalid"
                $0.alerts.ntfyTopic = topic
                // Test status without looking for a token in the real Keychain.
                $0.alerts.ntfyTokenServer = "https://other.example.invalid"
            }
            let result = try h.run(["alerts", "status", "--show-private"])
            XCTAssertEqual(result.code, 0, result.stderr)
            XCTAssertEqual(result.stdout.split(separator: "\n").first, "ntfy: https://example.invalid/\(abbreviated)")
            let json = try h.run(["status", "--json", "--show-private"])
            XCTAssertEqual(json.code, 0, json.stderr)
            let alerts = ((try JSONSerialization.jsonObject(with: Data(json.stdout.utf8)) as? [String: Any])?["config"] as? [String: Any])?["alerts"] as? [String: Any]
            XCTAssertEqual(alerts?["ntfyTopic"] as? String, abbreviated)
            XCTAssertEqual(HopperConfig.load(h.env.paths).alerts.ntfyTopic, topic, "the setting stays whole")
        }
    }

    func testReadCommandsLeaveOutEmailsAndTheTopicUnlessAsked() throws {
        let email = "me@work.example.com", start = "demo…"
        try h.write(#"{"oauthAccount":{"emailAddress":"\#(email)"}}"#, "home/.claude-work/.claude.json")
        try h.config {
            $0.alerts.ntfyServer = "https://example.invalid"
            $0.alerts.ntfyTopic = "demo-private-test-topic"
            $0.alerts.ntfyTokenServer = "https://other.example.invalid"   // no look into the real Keychain
        }
        let commands = [["status"], ["status", "--json"], ["profiles"], ["profiles", "list"], ["alerts"], ["alerts", "status"]]
        for c in commands {
            let plain = try h.run(c), shown = try h.run(c + ["--show-private"])
            XCTAssertEqual([plain.code, shown.code], [0, 0], "\(c): \(plain.stderr)\(shown.stderr)")
            for word in ["@", "demo"] { XCTAssertFalse(plain.stdout.contains(word), "\(c): \(plain.stdout)") }
            XCTAssertEqual(shown.stdout.contains(email), c[0] != "alerts", "\(c): \(shown.stdout)")
            XCTAssertEqual(shown.stdout.contains(start), c[0] == "alerts" || c.contains("--json"), "\(c): \(shown.stdout)")
            XCTAssertFalse(shown.stdout.contains("demo-private"), "never the whole topic: \(c)")
        }
        XCTAssertEqual(try h.run(["alerts"]).stdout.split(separator: "\n").first,
                       "ntfy: https://example.invalid, topic not shown (alerts status --show-private)", "still reads as set up")
        // The fields stay readable for scripts: an empty object, and a missing key as with no topic set.
        let json = try h.status()
        XCTAssertEqual(json["emails"] as? [String: String], [:])
        let alerts = (json["config"] as? [String: Any])?["alerts"] as? [String: Any]
        XCTAssertEqual(alerts?["ntfyServer"] as? String, "https://example.invalid")
        XCTAssertNil(alerts?["ntfyTopic"])
        // Changing an alert prints the same list, and a label may be any text.
        XCTAssertFalse(try h.run(["alerts", "set", "work", "switch", "mac", "off"]).stdout.contains("demo"))
        XCTAssertEqual(try h.run(["profiles", "label", "work", "--show-private"]).code, 0)
        XCTAssertEqual(HopperConfig.load(h.env.paths).profile(named: "work")?.label, "--show-private")
    }

    func testImportFoundBothProfiles() {
        let c = HopperConfig.load(h.env.paths)
        XCTAssertEqual(c.profiles.map(\.name), ["default", "work"])
        XCTAssertEqual(c.profiles.map(\.exportConfigDir), [false, true])
    }

    func testResumeAdoptsAndFollowsTheSessionsDirectory() throws {
        let id = "aaaaaaaa-0000-0000-0000-000000000001"
        let elsewhere = h.t.appendingPathComponent("elsewhere")
        try FileManager.default.createDirectory(at: elsewhere, withIntermediateDirectories: true)
        try transcript(id, cwd: elsewhere.path, prompt: "old work")
        try h.scenario("exit 0")
        let r = try h.run(["--resume", id])
        XCTAssertEqual(r.code, 0)
        XCTAssertTrue(h.launches[0].contains("--resume \(id) --settings"))
        XCTAssertFalse(h.launches[0].contains("--session-id"))
        XCTAssertEqual(h.read("cwds")?.trimmingCharacters(in: .newlines), elsewhere.path)
        XCTAssertTrue(r.stderr.contains("continuing there"))
    }

    /// 2026-12-12: a session launched in a project root `cd`-ed into a repo, then `/compact` wrote the transcript's first
    /// record with the repo as `cwd`. Resume (account move, relaunch) must reopen the launch folder, never the repo.
    func testResumeReopensTheLaunchFolderNotALaterShellFolder() throws {
        let id = "aaaaaaaa-0000-0000-0000-000000000003"
        let repo = h.work.appendingPathComponent("repo")
        try FileManager.default.createDirectory(at: repo, withIntermediateDirectories: true)
        try h.write(#"{"type":"system","subtype":"compact_boundary","cwd":"\#(repo.path)"}"# + "\n"
                    + #"{"type":"user","cwd":"\#(repo.path)","message":{"content":"tune search"}}"# + "\n"
                    + #"{"type":"user","cwd":"\#(h.work.path)","message":{"content":"next"}}"# + "\n",
                    "home/.claude/projects/\(Transcripts.dirName(for: h.work.path))/\(id).jsonl")
        try h.scenario("exit 0")
        // Resumed from somewhere else: goes to the launch folder, not the repo. (First: the stub's launch leaves an
        // empty `projects/-w/<id>.jsonl` that `Transcripts.find` may pick over the real one.)
        let elsewhere = h.t.appendingPathComponent("elsewhere")
        try FileManager.default.createDirectory(at: elsewhere, withIntermediateDirectories: true)
        XCTAssertEqual(try h.run(["--resume", id], cwd: elsewhere).code, 0)
        // Relaunched from the launch folder (Ghostex/cmux): stays.
        try h.scenario("exit 0")
        let r = try h.run(["--resume", id])
        XCTAssertEqual(r.code, 0)
        XCTAssertFalse(r.stderr.contains("continuing there"), r.stderr)
        XCTAssertEqual(h.read("cwds")?.split(separator: "\n").map(String.init), [h.work.path, h.work.path])
    }

    /// 1.32.1: a supervisor left in a sub-folder (resumed there by a version before 1.31.1, or live-updated) went on
    /// resuming there at every account move. The move's relaunch now goes back to the launch folder.
    func testAccountMoveFromADriftedFolderResumesInTheLaunchFolder() throws {
        let id = "aaaaaaaa-0000-0000-0000-000000000004"
        let sub = h.work.appendingPathComponent("api")
        try FileManager.default.createDirectory(at: sub, withIntermediateDirectories: true)
        try h.write(#"{"type":"user","cwd":"\#(h.work.path)","message":{"content":"start"}}"# + "\n"
                    + #"{"type":"user","cwd":"\#(sub.path)","message":{"content":"cd api"}}"# + "\n",
                    "home/.claude/projects/\(Transcripts.dirName(for: h.work.path))/\(id).jsonl")
        try h.write("", "no-transcript")   // the stub's empty `projects/-w/<id>.jsonl` must not shadow the real one
        try h.scenario("""
            case "$SN" in
            1) boot startup; mark l1; nap 8; exit 0;;
            2) boot resume; mark l2; nap 1; exit 0;;
            *) exit 0;;
            esac
            """)
        // `--session-id`: no startup move, so the supervisor stays in the sub-folder like a drifted one.
        let run = try h.start(["--session-id", id], cwd: sub)
        guard h.must(h.waitFor("launch 1 up") { h.read("l1") != nil }, "launch 1 never came up") else { return }
        XCTAssertEqual(try h.run(["switch", "work", "--now", "--session", id]).code, 0)
        guard h.waitFor("launch 2 up", { h.read("l2") != nil }) else { return }
        let r = h.wait(run)
        XCTAssertEqual(h.read("cwds")?.split(separator: "\n").map(String.init), [sub.path, h.work.path])
        XCTAssertTrue(r.stderr.contains("back to the session's launch folder"), r.stderr)
    }

    func testContinueAndBareResume() throws {
        try transcript("aaaaaaaa-0000-0000-0000-000000000001", cwd: h.work.path, prompt: "older")
        Thread.sleep(forTimeInterval: 1.1)
        try transcript("aaaaaaaa-0000-0000-0000-000000000002", cwd: h.work.path, prompt: "newer")
        let list = try h.run(["--resume"])
        XCTAssertEqual(list.code, 0)
        XCTAssertTrue(list.stdout.contains("newer") && list.stdout.contains("older"))
        XCTAssertTrue(h.launches.isEmpty, "a bare --resume lists, it does not launch")
        try h.scenario("exit 0")
        try h.run(["-c"])
        XCTAssertTrue(h.launches.first?.contains("--resume aaaaaaaa-0000-0000-0000-000000000002") ?? false)
    }

    func titled(_ id: String, cwd: String, prompt: String, title: String) throws {
        try h.write(#"{"type":"user","cwd":"\#(cwd)","message":{"content":"\#(prompt)"}}"# + "\n"
                    + #"{"type":"ai-title","aiTitle":"auto name"}"# + "\n" + #"{"type":"custom-title","customTitle":"\#(title)"}"# + "\n",
                    "home/.claude/projects/\(Transcripts.dirName(for: cwd))/\(id).jsonl")
    }

    func testSessionsShowTitlesAllAndAllDirs() throws {
        let other = h.t.appendingPathComponent("other")
        try FileManager.default.createDirectory(at: other, withIntermediateDirectories: true)
        try titled("aaaaaaaa-0000-0000-0000-000000000001", cwd: h.work.path, prompt: "here work", title: "Here Name")
        try titled("aaaaaaaa-0000-0000-0000-000000000002", cwd: other.path, prompt: "there work", title: "There Name")
        let here = try h.run(["--sessions", "all"])
        XCTAssertEqual(here.code, 0)
        XCTAssertTrue(here.stdout.contains("Here Name - here work"), here.stdout)
        XCTAssertFalse(here.stdout.contains("There Name"))
        let all = try h.run(["sessions", "--all-dirs"])
        XCTAssertTrue(all.stdout.contains("There Name") && all.stdout.contains("Here Name"), all.stdout)
        XCTAssertTrue(all.stdout.contains("other"), "rows from other folders name the folder")
        XCTAssertTrue(h.launches.isEmpty)
    }

    func testResumeByName() throws {
        let id = "aaaaaaaa-0000-0000-0000-000000000003"
        try titled(id, cwd: h.work.path, prompt: "x", title: "Avendra Integration")
        try h.scenario("exit 0")
        XCTAssertEqual(try h.run(["--resume", "Avendra Integration"]).code, 0)
        XCTAssertTrue(h.launches.first?.contains("--resume \(id) --settings") ?? false)
    }

    func testAccountIsAnAliasForProfile() throws {
        try h.scenario("exit 0")
        try h.run(["--account", "work"])
        XCTAssertTrue(h.launches[0].hasPrefix(h.workDir.path), h.launches[0])
        XCTAssertFalse(h.launches[0].contains("--account"))
    }

    func testCallersSettingsAreMergedIntoOneFlag() throws {
        // cmux (and others) pass their own --settings; Claude Code keeps only one of several.
        try h.scenario("exit 0")
        try h.run(["--settings", #"{"hooks":{"Stop":[{"hooks":[{"type":"command","command":"cmux-stop-hook"}]}]},"model":"x"}"#, "hi"])
        let l = h.launches[0]
        XCTAssertEqual(l.components(separatedBy: "--settings ").count, 2, "exactly one --settings: \(l)")
        XCTAssertTrue(l.contains("cmux-stop-hook"), l)
        XCTAssertTrue(l.contains(#"sessionhopper' hook"#), l)
        XCTAssertTrue(l.contains(#""model":"x""#), l)
        XCTAssertTrue(l.contains(#""statusLine":{"command":"#), l)
    }

    func testRefusesNonIdResume() throws {
        let r = try h.run(["--resume", "my-session-name"])
        XCTAssertEqual(r.code, 1)
        XCTAssertTrue(h.launches.isEmpty)
    }

    func testUsersStatusLineStillShows() throws {
        try #"{"statusLine":{"type":"command","command":"cat > /dev/null; echo user-line","padding":2}}"#
            .write(to: h.defaultDir.appendingPathComponent("settings.json"), atomically: true, encoding: .utf8)
        try h.scenario("usage 33; exit 0")
        try h.run([])
        XCTAssertEqual(h.read("statusline-out"), "user-line\n")
        XCTAssertTrue(h.launches[0].contains(#""padding":2"#))
        XCTAssertEqual(LimitStore.read("default", h.env.paths)?.fiveHour?.usedPercentage, 33)
    }

    func testDoctorStatusLogAndConfig() throws {
        let d = try h.run(["doctor"])
        XCTAssertEqual(d.code, 0, d.stdout)
        XCTAssertTrue(d.stdout.contains("9.9.9 (stub)"))
        XCTAssertTrue(d.stdout.contains("default (~/.claude): logged in"))
        XCTAssertTrue(d.stdout.contains("share one projects/"))

        XCTAssertEqual(try h.run(["config", "auto-move", "on"]).code, 0)
        XCTAssertTrue(HopperConfig.load(h.env.paths).autoMove)
        XCTAssertEqual(try h.run(["config", "move-now", "on"]).code, 0)
        XCTAssertTrue(HopperConfig.load(h.env.paths).moveNowAtHard)
        XCTAssertEqual(try h.run(["config", "suggest", "99"]).code, 1, "suggest must stay below park")

        let s = try h.run(["status", "--json"])
        XCTAssertEqual(try JSONDecoder().decode(HopperSnapshot.self, from: Data(s.stdout.utf8)).emails, [:], "sandbox home has no .claude.json")
        XCTAssertTrue(try h.run(["status"]).stdout.contains("1. default"))
        XCTAssertTrue(try h.run(["log"]).stdout.contains("No hand-offs yet"))
    }

    func testDoctorWarnsAboutAnExportedKeyAndMissingSamples() throws {
        let d = try h.run(["doctor"], extraEnv: ["ANTHROPIC_API_KEY": "sk-test"])
        XCTAssertTrue(d.stdout.contains("warn  ANTHROPIC_API_KEY set in this environment"), d.stdout)
        XCTAssertTrue(d.stdout.contains("warn  default: no usage sample yet"), d.stdout)
        XCTAssertFalse(try h.run(["doctor"]).stdout.contains("ANTHROPIC_API_KEY"))
        // A setup-token in the environment is routed to the first Claude profile, not a reason to warn.
        let t = try h.run(["doctor"], extraEnv: ["CLAUDE_CODE_OAUTH_TOKEN": "tok"])
        XCTAssertFalse(t.stdout.contains("set in this environment: sessions use it"), t.stdout)
        XCTAssertTrue(t.stdout.contains("CLAUDE_CODE_OAUTH_TOKEN is set: it is used for default only"), t.stdout)
    }

    func testDoctorWarnsWhenHistoryIsNotShared() throws {
        try FileManager.default.removeItem(at: h.workDir.appendingPathComponent("projects"))
        try FileManager.default.createDirectory(at: h.workDir.appendingPathComponent("projects"), withIntermediateDirectories: true)
        XCTAssertTrue(try h.run(["doctor"]).stdout.contains("projects/ not shared by: work"))
    }

    func testProfilesAddOrderAndRemove() throws {
        let r = try h.run(["profiles", "add", "spare", "--no-login"])
        XCTAssertEqual(r.code, 0, r.stderr)
        let dir = h.home.appendingPathComponent(".claude-spare")
        XCTAssertNotNil(try? FileManager.default.destinationOfSymbolicLink(atPath: dir.appendingPathComponent("projects").path))
        XCTAssertTrue(h.launches.isEmpty, "--no-login never starts claude")
        try h.run(["profiles", "order", "spare,work"])
        XCTAssertEqual(HopperConfig.load(h.env.paths).profiles.map(\.name), ["spare", "work", "default"])
        try h.run(["profiles", "remove", "spare"])
        XCTAssertEqual(HopperConfig.load(h.env.paths).profiles.map(\.name), ["work", "default"])
        XCTAssertTrue(FileManager.default.fileExists(atPath: dir.path), "remove never deletes the folder")
    }

    func testInstallHooksNeedsAnExplicitProfile() throws {
        XCTAssertEqual(try h.run(["install-hooks"]).code, 1)
        XCTAssertEqual(try h.run(["install-hooks", "--profile", "work"]).code, 0)
        XCTAssertTrue(HookInstaller.isInstalled(HopperConfig.load(h.env.paths).profile(named: "work")!))
        XCTAssertEqual(try h.run(["uninstall-hooks", "--profile", "work"]).code, 0)
        XCTAssertFalse(HookInstaller.isInstalled(HopperConfig.load(h.env.paths).profile(named: "work")!))
    }

    func testSwitchOutsideASessionNeedsAnId() throws {
        XCTAssertEqual(try h.run(["switch"]).code, 1)
        XCTAssertEqual(try h.run(["switch", "--session", "nope"]).code, 1)
    }
}

/// `sessionhopper warmup`: settings, status and the open-window refusal through the real CLI (time-dependent sends are
/// covered in-process by WarmupTests with an injected clock).
final class WarmupCLITests: XCTestCase {
    var h: Harness!
    override func setUpWithError() throws { h = try Harness() }
    override func tearDown() { h.cleanup() }

    func testSettingsStatusAndRefusals() throws {
        XCTAssertTrue(try h.run(["warmup"]).stdout.contains("Warm-up: off"))
        XCTAssertEqual(try h.run(["warmup", "on"]).code, 0)
        XCTAssertEqual(try h.run(["warmup", "set", "mode", "fixed", "time", "06:30", "days", "mon,tue", "lead", "90", "delivery", "both", "scheduled-time", "05:00"]).code, 0)
        XCTAssertEqual(try h.run(["warmup", "off", "work"]).code, 0)
        var c = HopperConfig.load(h.env.paths)
        XCTAssertEqual(c.warmup.time, "06:30")
        XCTAssertEqual(c.warmup.days, [2, 3])
        XCTAssertEqual(c.warmup.delivery, "both")
        XCTAssertEqual(c.profile(named: "work")?.warmup?.enabled, false)
        let s = try h.run(["warmup", "--json"])
        XCTAssertEqual(s.code, 0, s.stderr)
        let rows = (json(s.stdout)?["profiles"] as? [[String: Any]]) ?? []
        XCTAssertEqual(rows.first { $0["profile"] as? String == "work" }?["enabled"] as? Bool, false)
        XCTAssertEqual(rows.first { $0["profile"] as? String == "default" }?["delivery"] as? String, "both")
        XCTAssertNotEqual(try h.run(["warmup", "set", "lead", "5"]).code, 0, "lead is 30 to 270")
        XCTAssertNotEqual(try h.run(["warmup", "set", "mode", "sometimes"]).code, 0)
        // Off for all also turns off profiles turned on by name (the kill switch).
        _ = try h.run(["warmup", "on", "work"])
        _ = try h.run(["warmup", "off"])
        c = HopperConfig.load(h.env.paths)
        XCTAssertFalse(c.warmupOn)
        _ = try h.run(["warmup", "default", "work"])
        XCTAssertNil(HopperConfig.load(h.env.paths).profile(named: "work")?.warmup)
    }

    func testNowIsRefusedWhileTheWindowIsOpen() throws {
        try FileIO.encode(ProfileLimits(fiveHour: LimitWindow(usedPercentage: 10, resetsAt: Date().timeIntervalSince1970 + 3600), sevenDay: nil,
                                        sampledAt: Date().timeIntervalSince1970), to: h.env.paths.limits("default"))
        let r = try h.run(["warmup", "now", "default"])
        XCTAssertEqual(r.code, 1)
        XCTAssertTrue(r.stdout.contains("refused, its window is open"), r.stdout + r.stderr)
        XCTAssertTrue(h.launches.filter { $0.contains("--model haiku") }.isEmpty, "nothing sent")
    }
}

/// `warmup cloud`: the fake `claude` plays a `-p` run that calls RemoteTrigger. It reads the action from the prompt
/// and `cloud-behave` (ok | refuse | lost | http403 | gone | wrongid | extra) for how the run goes.
final class WarmupCloudCLITests: XCTestCase {
    var h: Harness!
    override func setUpWithError() throws {
        h = try Harness()
        try h.scenario(#"""
            P=$(cat); echo "$P" >> "$T/prompts"
            B=$(cat "$T/cloud-behave" 2>/dev/null || echo ok)
            A=list; case "$P" in *'action "create"'*) A=create;; *'action "update"'*) A=update;; esac
            [ "$B" = refuse ] && { echo '{"type":"result","subtype":"success","is_error":false,"result":"I will not create scheduled tasks."}'; exit 0; }
            ID=$(printf '%s' "$P" | sed -n 's/.*trigger_id "\(trig_[A-Za-z0-9]*\)".*/\1/p' | head -1)
            [ "$B" = wrongid ] && ID=trig_OTHER
            printf '{"type":"assistant","message":{"content":[{"type":"tool_use","id":"tu1","name":"RemoteTrigger","input":{"action":"%s"%s}}]}}\n' "$A" "${ID:+,\"trigger_id\":\"$ID\"}"
            [ "$B" = lost ] && { echo '{"type":"result","subtype":"error_max_turns","is_error":true,"result":""}'; exit 1; }
            case "$B$A" in
              http403*) R='HTTP 403\n{\"error\":\"forbidden\"}';;
              gone*) R='HTTP 404\n{\"error\":\"not found\"}';;
              *create) R='HTTP 200\n{\"trigger\":{\"id\":\"trig_NEW1\",\"name\":\"ASH warm-up\",\"cron_expression\":\"x\",\"enabled\":true,\"next_run_at\":\"2030-01-01T04:00:00Z\"}}\nScheduled task runs at 2026-12-08T04:00:00Z: https://claude.ai/code/routines/trig_NEW1';;
              *update) R='HTTP 200\n{\"trigger\":{\"id\":\"trig_OLD1\",\"enabled\":false}}';;
              *) R='HTTP 200\n{\"data\":[{\"id\":\"trig_NEW1\",\"name\":\"ASH warm-up\",\"cron_expression\":\"CRON_TZ=UTC 0 6 * * *\",\"enabled\":true,\"next_run_at\":\"2030-01-01T06:00:00Z\"}]}';;
            esac
            printf '{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"tu1","content":"%s"}]}}\n' "$R"
            [ "$B" = extra ] && echo '{"type":"assistant","message":{"content":[{"type":"tool_use","id":"tu2","name":"RemoteTrigger","input":{"action":"delete","trigger_id":"trig_X9"}}]}}'
            echo '{"type":"result","subtype":"success","is_error":false,"result":"done"}'; exit 0
            """#)
    }
    override func tearDown() { h.cleanup() }

    func testCreateStoresTheJobAndLogsIt() throws {
        let r = try h.run(["warmup", "cloud", "create", "work", "time", "05:30", "days", "mon,fri"])
        XCTAssertEqual(r.code, 0, r.stderr)
        XCTAssertTrue(r.stdout.contains("trig_NEW1"), r.stdout)
        let w = HopperConfig.load(h.env.paths).profile(named: "work")?.warmup
        XCTAssertEqual(w?.cloudJobId, "trig_NEW1")
        XCTAssertEqual(w?.scheduledTime, "05:30")
        XCTAssertEqual(w?.scheduledDays, [2, 6])
        XCTAssertEqual(w?.delivery, "both")
        XCTAssertEqual(h.events().last?.detail, "cloud job created trig_NEW1 05:30")
        let launch = h.launches.last ?? ""
        XCTAssertTrue(launch.contains("--tools RemoteTrigger,Skill,ToolSearch --allowedTools RemoteTrigger,Skill,ToolSearch --permission-mode bypassPermissions --strict-mcp-config --setting-sources"), launch)
        XCTAssertTrue(launch.contains("--output-format stream-json"), launch)
        let prompt = h.read("prompts") ?? ""
        XCTAssertTrue(prompt.contains("sessionhopper warmup cloud create work"), "the prompt says the user asked for it")
        // The child's zone is the Mac's, not the test's (TZ=UTC runs): OneShotTests pins the full string.
        XCTAssertTrue(prompt.contains("CRON_TZ=") && prompt.contains(" 30 5 * * 1,5"), prompt)
        XCTAssertTrue(prompt.contains("Never call create a second time"))
        // status and --json show it even while warm-up is off.
        XCTAssertTrue(try h.run(["warmup"]).stdout.contains("cloud job trig_NEW1 05:30"))
        let rows = (json(try h.run(["warmup", "--json"]).stdout)?["profiles"] as? [[String: Any]]) ?? []
        let row = rows.first { $0["profile"] as? String == "work" }
        XCTAssertEqual(row?["cloudJob"] as? String, "trig_NEW1")
        XCTAssertEqual(row?["cloudTime"] as? String, "05:30")
        // `warmup default` keeps a live job known, with its time.
        _ = try h.run(["warmup", "default", "work"])
        XCTAssertEqual(HopperConfig.load(h.env.paths).profile(named: "work")?.warmup?.cloudJobId, "trig_NEW1")
        XCTAssertEqual(HopperConfig.load(h.env.paths).profile(named: "work")?.warmup?.scheduledTime, "05:30")
    }

    func testExistingJobNeedsReplaceAndReplaceTurnsTheOldOneOffFirst() throws {
        try h.config { c in
            var w = WarmupSettings(); w.cloudJobId = "trig_OLD1"; w.delivery = "both"
            c.profiles[c.profiles.firstIndex { $0.name == "default" }!].warmup = w
        }
        let r = try h.run(["warmup", "cloud", "create", "default"])
        XCTAssertEqual(r.code, 1)
        XCTAssertTrue(r.stderr.contains("--replace"), r.stderr)
        XCTAssertTrue(h.launches.isEmpty, "nothing ran")
        let r2 = try h.run(["warmup", "cloud", "create", "default", "--replace"])
        XCTAssertEqual(r2.code, 0, r2.stderr)
        let prompts = h.read("prompts") ?? ""
        XCTAssertTrue(prompts.contains(#"trigger_id "trig_OLD1""#), prompts)
        XCTAssertLessThan(prompts.range(of: #"action "update""#)!.lowerBound, prompts.range(of: #"action "create""#)!.lowerBound)
        XCTAssertEqual(HopperConfig.load(h.env.paths).profile(named: "default")?.warmup?.cloudJobId, "trig_NEW1")
        XCTAssertEqual(HopperConfig.load(h.env.paths).profile(named: "default")?.warmup?.scheduledTime, "06:00", "no warm-up time: 06:00")
    }

    func testOffClearsTheJob() throws {
        _ = try h.run(["warmup", "cloud", "create", "work", "delivery", "scheduled"])
        let r = try h.run(["warmup", "cloud", "off", "work"])
        XCTAssertEqual(r.code, 0, r.stderr)
        XCTAssertTrue(r.stdout.contains("https://claude.ai/code/routines/trig_NEW1"), r.stdout)
        let w = HopperConfig.load(h.env.paths).profile(named: "work")?.warmup
        XCTAssertNil(w?.cloudJobId)
        XCTAssertEqual(w?.delivery, "local")
        XCTAssertEqual(try h.run(["warmup", "cloud", "off", "work"]).code, 1, "nothing stored")
        // Deleted on claude.ai first: `off` still forgets it.
        _ = try h.run(["warmup", "cloud", "create", "work"])
        try h.write("gone", "cloud-behave")
        let g = try h.run(["warmup", "cloud", "off", "work"])
        XCTAssertEqual(g.code, 0, g.stderr)
        XCTAssertTrue(g.stdout.contains("already gone"), g.stdout)
        XCTAssertNil(HopperConfig.load(h.env.paths).profile(named: "work")?.warmup?.cloudJobId)
        try h.write("ok", "cloud-behave")
        let l = try h.run(["warmup", "cloud", "list", "work"])
        XCTAssertEqual(l.code, 0, l.stderr)
        XCTAssertTrue(l.stdout.contains("Stored: none") && l.stdout.contains("trig_NEW1  ASH warm-up"), l.stdout)
    }

    func testOffNeedsAnUpdateOnTheStoredJob() throws {
        _ = try h.run(["warmup", "cloud", "create", "work"])
        try h.write("wrongid", "cloud-behave")
        let r = try h.run(["warmup", "cloud", "off", "work"])
        XCTAssertEqual(r.code, 1)
        XCTAssertTrue(r.stderr.contains("update trig_OTHER") && r.stderr.contains("warmup cloud list work"), r.stderr)
        XCTAssertEqual(HopperConfig.load(h.env.paths).profile(named: "work")?.warmup?.cloudJobId, "trig_NEW1", "not forgotten")
        XCTAssertTrue(h.launches.last?.contains("--permission-mode bypassPermissions") == true)
    }

    func testUnexpectedRemoteTriggerCallsFailCreateAndOffAndWarnOnList() throws {
        try h.write("extra", "cloud-behave")
        var r = try h.run(["warmup", "cloud", "create", "work"])
        XCTAssertEqual(r.code, 1)
        XCTAssertTrue(r.stderr.contains("delete trig_X9") && r.stderr.contains("warmup cloud list work"), r.stderr)
        XCTAssertNil(HopperConfig.load(h.env.paths).profile(named: "work")?.warmup?.cloudJobId)
        try h.write("ok", "cloud-behave")
        _ = try h.run(["warmup", "cloud", "create", "work"])
        try h.write("extra", "cloud-behave")
        r = try h.run(["warmup", "cloud", "off", "work"])
        XCTAssertEqual(r.code, 1)
        XCTAssertTrue(r.stderr.contains("delete trig_X9"), r.stderr)
        XCTAssertEqual(HopperConfig.load(h.env.paths).profile(named: "work")?.warmup?.cloudJobId, "trig_NEW1")
        r = try h.run(["warmup", "cloud", "list", "work"])
        XCTAssertEqual(r.code, 0, r.stderr)
        XCTAssertTrue(r.stderr.contains("warning") && r.stderr.contains("delete trig_X9"), r.stderr)
        XCTAssertTrue(r.stdout.contains("trig_NEW1  ASH warm-up"), r.stdout)
        let launch = h.launches.last ?? ""
        XCTAssertTrue(launch.contains("--tools RemoteTrigger,ToolSearch --allowedTools RemoteTrigger,ToolSearch --strict-mcp-config"), launch)
        XCTAssertFalse(launch.contains("bypassPermissions"), "list runs without skipping the prompt")
    }

    func testEmptyDaysIsRefusedAndWarmupOffRemindsOfCloudJobs() throws {
        let r = try h.run(["warmup", "cloud", "create", "work", "days", ""])
        XCTAssertEqual(r.code, 1)
        XCTAssertTrue(r.stderr.contains("days is empty"), r.stderr)
        XCTAssertTrue(h.launches.isEmpty, "nothing ran")
        XCTAssertFalse(try h.run(["warmup", "off"]).stdout.contains("keep running on claude.ai"))
        _ = try h.run(["warmup", "cloud", "create", "work"])
        XCTAssertTrue(try h.run(["warmup", "off"]).stdout.contains("Cloud jobs keep running on claude.ai"))
    }

    func testGatewayIsRefused() throws {
        let key = h.t.appendingPathComponent("or.key").path
        XCTAssertEqual(try h.run(["profiles", "add", "gw", "--openrouter", "--model", "opus=anthropic/claude-opus-5", "--key-file", key]).code, 0)
        let r = try h.run(["warmup", "cloud", "create", "gw"])
        XCTAssertEqual(r.code, 1)
        XCTAssertTrue(r.stderr.contains("API-key profile"), r.stderr)
        XCTAssertTrue(h.launches.isEmpty)
    }

    func testRefusalLostResultAndHTTPErrorStoreNothing() throws {
        try h.write("refuse", "cloud-behave")
        var r = try h.run(["warmup", "cloud", "create", "work"])
        XCTAssertEqual(r.code, 1)
        XCTAssertTrue(r.stderr.contains("no cloud job was created: I will not"), r.stderr)
        try h.write("lost", "cloud-behave")
        r = try h.run(["warmup", "cloud", "create", "work"])
        XCTAssertEqual(r.code, 1)
        XCTAssertTrue(r.stderr.contains("a cloud job may exist anyway") && r.stderr.contains("warmup cloud list work"), r.stderr)
        try h.write("http403", "cloud-behave")
        r = try h.run(["warmup", "cloud", "create", "work"])
        XCTAssertTrue(r.stderr.contains("refused the cloud job (HTTP 403)"), r.stderr)
        XCTAssertNil(HopperConfig.load(h.env.paths).profile(named: "work")?.warmup?.cloudJobId)
    }
}

private func json(_ s: String) -> [String: Any]? { FileIO.jsonObject(Data(s.utf8)) }
