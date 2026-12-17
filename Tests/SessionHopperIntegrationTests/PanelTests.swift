import XCTest
@testable import SessionHopperCore

/// `sessionhopper <claude> <flags>`: how the VS Code extension calls `claudeCode.claudeProcessWrapper`.
/// The fake `claude` plays a panel process: stream-json in and out, answers `initialize`, echoes user messages
/// (`--replay-user-messages`), and answers each one per `behave-<default|work>` (ok | limit).
final class PanelTests: QACase {
    var claude: String { h.t.appendingPathComponent("claude").path }
    let flags = ["--output-format", "stream-json", "--verbose", "--input-format", "stream-json", "--replay-user-messages"]
    let sid = "5b0c7f2e-0000-4000-8000-00000000beef"
    let initialize = #"{"type":"control_request","request_id":"init-1","request":{"subtype":"initialize"}}"#
    let hello = #"{"type":"user","message":{"role":"user","content":"hello"}}"#

    override func setUpWithError() throws {
        try super.setUpWithError()
        try h.scenario(#"""
            who=default; [ -n "$CLAUDE_CONFIG_DIR" ] && who=work
            echo "$who $CLAUDE_CODE_ENTRYPOINT ${SID:-new}" >> "$T/panel-env"
            S=${SID:-5b0c7f2e-0000-4000-8000-00000000beef}
            mkdir -p "$T/home/.claude/projects/-w" && touch "$T/home/.claude/projects/-w/$S.jsonl"
            echo "{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"$S\"}"
            n=0
            while IFS= read -r line; do
              echo "$who $line" >> "$T/panel-in"
              case "$line" in
                *'"subtype":"initialize"'*)
                  id=$(printf '%s' "$line" | sed 's/.*"request_id":"\([^"]*\)".*/\1/')
                  echo "{\"type\":\"control_response\",\"response\":{\"subtype\":\"success\",\"request_id\":\"$id\"}}";;
                *'"type":"user"'*)
                  echo "$line"
                  # behave "hold": the n-th message is answered only once `release-<n>` exists (bounded to 20 s)
                  if [ "$(cat "$T/behave-$who" 2>/dev/null)" = hold ]; then
                    n=$((n+1)); i=0; while [ ! -e "$T/release-$n" ] && [ $i -lt 400 ]; do i=$((i+1)); nap 0.05; done
                  fi
                  case "$(cat "$T/behave-$who" 2>/dev/null || echo ok)" in
                    ok|hold) echo '{"type":"rate_limit_event","rate_limit_info":{"status":"allowed","unifiedWindows":{"five_hour":{"utilization":0.4,"resetsAt":4102444800}}}}'
                        echo "{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":false,\"result\":\"panel answer from $who\"}";;
                    limit) echo '{"type":"rate_limit_event","rate_limit_info":{"status":"rejected","rateLimitType":"five_hour","resetsAt":4102444800}}'
                        echo '{"type":"assistant","message":{"content":[{"type":"text","text":"You have hit your session limit"}]}}'
                        echo '{"type":"result","subtype":"success","is_error":true,"result":"You have hit your session limit"}';;
                  esac;;
              esac
            done
            exit 0
            """#)
    }

    func count(_ s: String, _ needle: String) -> Int { s.components(separatedBy: needle).count - 1 }

    func testPassesTheStreamThroughAndRecordsUsage() throws {
        let r = try h.run([claude] + flags, extraEnv: ["CLAUDE_CODE_ENTRYPOINT": "claude-vscode"], stdin: initialize + "\n" + hello + "\n")
        XCTAssertEqual(r.code, 0, r.stderr)
        XCTAssertTrue(r.stdout.hasPrefix(#"{"type":"system","subtype":"init""#), r.stdout)
        XCTAssertTrue(r.stdout.contains(#""request_id":"init-1""#), "the extension's own request is answered")
        XCTAssertTrue(r.stdout.hasSuffix("\"panel answer from default\"}\n"), r.stdout)
        XCTAssertEqual(h.read("panel-env"), "default claude-vscode new\n", "the extension's own variables survive")
        XCTAssertEqual(LimitStore.read("default", h.env.paths)?.fiveHour?.usedPercentage, 40)
        XCTAssertEqual(h.events().last.map { [$0.type, $0.to, $0.source] }, ["run", "default", "vscode"])
        XCTAssertNil(Sessions.find(sid, h.env.paths), "the session record goes when the panel closes")
    }

    func testALimitMovesTheConversationAndRedoesTheTurnWithoutThePanelNoticing() throws {
        try h.write("limit", "behave-default")
        let r = try h.run([claude] + flags, stdin: initialize + "\n" + hello + "\n")
        XCTAssertEqual(r.code, 0, r.stderr)
        XCTAssertTrue(r.stdout.contains("panel answer from work"), r.stdout)
        XCTAssertFalse(r.stdout.contains("session limit"), "the failed turn never reaches the panel")
        XCTAssertFalse(r.stdout.contains("rejected"))
        XCTAssertEqual(count(r.stdout, #""subtype":"init""#), 1, "the new claude's init is swallowed")
        XCTAssertEqual(count(r.stdout, "init-1"), 1, "the replayed initialize's answer is swallowed")
        XCTAssertEqual(count(r.stdout, "\"content\":\"hello\""), 1, "the replayed message's echo is swallowed")
        XCTAssertEqual(h.read("panel-in")?.split(separator: "\n").filter { $0.hasPrefix("work ") }.count, 2,
                       "work got the extension's initialize and the same message again")
        XCTAssertTrue(h.launches.last?.contains("--resume \(sid)") == true, h.launches.joined(separator: "\n"))
        XCTAssertEqual(h.events().last.map { [$0.type, $0.from, $0.to, $0.trigger] }, ["switch", "default", "work", "limit"])
        XCTAssertTrue(r.stderr.contains("moved this conversation from default to work (limit)"), r.stderr)
    }

    func testALimitMoveOntoAnAPIKeyGivesAPaidAlertAndLabelsToTheHook() throws {
        let key = h.t.appendingPathComponent("api.key")
        try "sk-ant-api03-test".write(to: key, atomically: true, encoding: .utf8)
        try FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: key.path)
        let hook = h.t.appendingPathComponent("hook-env")
        try h.config { c in
            c.profiles = c.profiles.map { $0.name == "work"
                ? Profile(name: "work", dir: $0.dir, exportConfigDir: false, kind: Gateway.anthropic, keyFile: key.path, label: "paid-key") : $0 }
            c.onSwitch = "env | grep '^SESSIONHOPPER_' > '\(hook.path)'"
        }
        // The API-key profile is told apart by its key, not a config dir.
        try h.scenario(try String(contentsOf: h.t.appendingPathComponent("scenario"), encoding: .utf8)
            .replacingOccurrences(of: #"[ -n "$CLAUDE_CONFIG_DIR" ] && who=work"#, with: #"[ -n "$ANTHROPIC_API_KEY" ] && who=work"#))
        try h.write("limit", "behave-default")
        let r = try h.run([claude] + flags, stdin: initialize + "\n" + hello + "\n")
        XCTAssertEqual(r.code, 0, r.stderr)
        XCTAssertTrue(r.stdout.contains("panel answer from work"), r.stdout)
        XCTAssertEqual(h.events().last.map { [$0.type, $0.from, $0.to] }, ["switch", "default", "work"])
        XCTAssertEqual(Alerts.read(h.env.paths).filter { $0.kind == "paid" }.map(\.profile), ["work"])
        let deadline = Date().addingTimeInterval(5)
        while (try? String(contentsOf: hook, encoding: .utf8))?.contains("SESSIONHOPPER_TO_LABEL") != true && Date() < deadline { Thread.sleep(forTimeInterval: 0.05) }
        let env = (try? String(contentsOf: hook, encoding: .utf8)) ?? ""
        XCTAssertTrue(env.contains("SESSIONHOPPER_TO=work\n"), env)
        XCTAssertTrue(env.contains("SESSIONHOPPER_TO_LABEL=paid-key\n"), env)
        XCTAssertTrue(env.contains("SESSIONHOPPER_FROM_LABEL=default\n"), env)
        XCTAssertTrue(try h.run(["profiles"]).stdout.contains("paid-key (name: work)"))
    }

    func testAConfirmedSwitchMovesAtTheTurnEnd() throws {
        try FileIO.encode(PendingMove(to: "work", trigger: "confirm", source: "cli"), to: h.env.paths.session(sid).pending)
        let r = try h.run([claude] + flags, stdin: initialize + "\n" + hello + "\n")
        XCTAssertTrue(r.stdout.contains("panel answer from default"), r.stdout)
        XCTAssertEqual(h.events().last.map { [$0.type, $0.from, $0.to, $0.trigger] }, ["switch", "default", "work", "confirm"])
        XCTAssertEqual(h.read("panel-in")?.split(separator: "\n").filter { $0.hasPrefix("work ") }, ["work " + initialize],
                       "an idle move replays only the startup request")
    }

    /// Starts a panel on a held message; returns the process, its stdin and the pipe to write more lines to.
    private func startHeld() throws -> (Harness.Running, Pipe)? {
        try h.write("hold", "behave-default")
        let pipe = Pipe()
        let run = try h.start([claude] + flags, input: pipe)
        pipe.fileHandleForWriting.write(Data((initialize + "\n" + hello + "\n").utf8))
        guard h.must(h.waitFor("the message reached claude") { (self.h.read("panel-in") ?? "").contains("\"content\":\"hello\"") }, "hello never reached claude"),
              h.must(h.waitFor("the panel session record") { Sessions.find(self.sid, self.h.env.paths) != nil }, "no session record") else { return nil }
        return (run, pipe)
    }

    private func finish(_ run: Harness.Running, _ pipe: Pipe) {
        for n in 1...3 { try? h.write("", "release-\(n)") }
        try? pipe.fileHandleForWriting.close()
        _ = h.wait(run)
    }

    /// OP-01 XFAIL-S: `switch --now` on a panel session promises "within a second" but moves only at a turn end.
    func test_OP01_nowOnAPanelSessionKeepsItsPromise() throws {
        try skipXFailOnLinux()
        guard let (run, pipe) = try startHeld() else { return }
        let r = try h.run(["switch", "work", "--now", "--session", sid])
        h.must(r.code == 0, "switch --now failed: \(r.stderr)")
        h.quiet(1.2)
        let moved = !h.events("switch").isEmpty
        knownBug("OP-01", "stdout promises a restart within a second, but a panel moves only at the turn end (main.swift:293-294; PanelWrapper.swift:216-229, :259-261)") {
            XCTAssertTrue(!r.stdout.contains("within a second") || moved, "promised a move within a second, none happened: \(r.stdout)")
        }
        finish(run, pipe)
    }

    /// OP-02 GUARD: a queued move is deferred while a message is handled, and done at the next turn end.
    func test_OP02_aQueuedMoveWaitsForTheMessageInFlight() throws {
        guard let (run, pipe) = try startHeld() else { return }
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        pipe.fileHandleForWriting.write(Data(#"{"type":"user","message":{"role":"user","content":"second"}}"#.utf8 + [10]))
        h.quiet(1.5)
        XCTAssertTrue(h.events("switch").isEmpty, "moved while a message was being handled")
        XCTAssertFalse((h.read("panel-in") ?? "").contains("work "), "work started while a message was being handled")
        for n in 1...3 { try h.write("", "release-\(n)") }
        h.waitFor("the move") { !h.events("switch").isEmpty }
        let sw = h.events("switch").last
        XCTAssertEqual([sw?.from, sw?.to, sw?.trigger], ["default", "work", "confirm"])
        try? pipe.fileHandleForWriting.close()
        _ = h.wait(run)
    }

    func testOtherCallsRunOnTheChosenProfile() throws {
        try FileIO.encode(ProfileLimits(fiveHour: LimitWindow(usedPercentage: 99, resetsAt: 4_102_444_800), sevenDay: nil,
                                        sampledAt: Date().timeIntervalSince1970), to: h.env.paths.limits("default"))
        _ = try h.run([claude, "auth", "status", "--json"])
        XCTAssertTrue((h.read("auths") ?? "").contains(h.workDir.path), h.read("auths") ?? "")
    }

    /// A panel session never starts on a profile that is not logged in (no usage sample: "usage unknown" is not room).
    func testPanelSkipsAProfileThatIsNotLoggedIn() throws {
        // default first and full: without the check the panel would take work, whose "usage unknown" read as room.
        try FileIO.encode(ProfileLimits(fiveHour: LimitWindow(usedPercentage: 99, resetsAt: 4_102_444_800), sevenDay: nil,
                                        sampledAt: Date().timeIntervalSince1970), to: h.env.paths.limits("default"))
        FileManager.default.createFile(atPath: h.workDir.appendingPathComponent("logged-out").path, contents: nil)
        _ = try h.run([claude, "auth", "status", "--json"])
        let calls = (h.read("auths") ?? "").split(separator: "\n")
        XCTAssertEqual(calls.last.map(String.init), "<unset> auth status --json", calls.joined(separator: " | "))
        XCTAssertTrue(LoginStore.signedOut("work", h.env.paths))
    }

    /// A queued move to a profile that is not logged in is dropped once, never retried at every idle check.
    func testPanelDropsAMoveToAProfileThatIsNotLoggedIn() throws {
        guard let (run, pipe) = try startHeld() else { return }
        func probes() -> Int { (h.read("auths") ?? "").split(separator: "\n").filter { $0.hasPrefix(h.workDir.path) && $0.hasSuffix("auth status") }.count }
        let before = probes()   // the start's own checks
        FileManager.default.createFile(atPath: h.workDir.appendingPathComponent("logged-out").path, contents: nil)
        try FileIO.encode(PendingMove(to: "work", trigger: "confirm", source: "cli"), to: h.env.paths.session(sid).pending)
        for n in 1...3 { try h.write("", "release-\(n)") }
        h.waitFor("the move is dropped") { !FileIO.exists(self.h.env.paths.session(self.sid).pending) }
        h.quiet(5)   // two idle checks at least
        XCTAssertEqual(probes() - before, 1, "work probed again and again")
        XCTAssertTrue(h.events("switch").isEmpty, "moved to a profile that is not logged in")
        XCTAssertFalse(FileIO.exists(h.env.paths.session(sid).pending), "the move is still queued")
        try? pipe.fileHandleForWriting.close()
        _ = h.wait(run)
    }

    /// The first profile is never marked (it may run on a caller's token), so the panel's own pick checks it.
    func testPanelSkipsAFirstProfileThatIsNotLoggedIn() throws {
        FileManager.default.createFile(atPath: h.defaultDir.appendingPathComponent("logged-out").path, contents: nil)
        _ = try h.run([claude, "auth", "status", "--json"])
        let calls = (h.read("auths") ?? "").split(separator: "\n")
        XCTAssertEqual(calls.last.map(String.init), "\(h.workDir.path) auth status --json", calls.joined(separator: " | "))
    }
}
