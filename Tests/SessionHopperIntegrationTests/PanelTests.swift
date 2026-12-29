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
        let missingKey = h.t.appendingPathComponent("missing-key").path
        try h.config { c in
            for i in c.profiles.indices { c.profiles[i].keyFile = missingKey }
        }
        try h.scenario(#"""
            who=default; [ -n "$CLAUDE_CONFIG_DIR" ] && who=work
            echo "$who $CLAUDE_CODE_ENTRYPOINT ${SID:-new}" >> "$T/panel-env"
            S=${SID:-5b0c7f2e-0000-4000-8000-00000000beef}
            case " $* " in *" --fork-session "*) S=5b0c7f2e-0000-4000-8000-00000000f0f0;; esac
            mkdir -p "$T/home/.claude/projects/-w" && touch "$T/home/.claude/projects/-w/$S.jsonl"
            echo "{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"$S\"}"
            # behave "self": a turn claude starts by itself, over once `release-self` exists
            if [ "$(cat "$T/behave-$who" 2>/dev/null)" = self ]; then
              echo '{"type":"assistant","message":{"content":[{"type":"text","text":"a job is done"}]}}'
              i=0; while [ ! -e "$T/release-self" ] && [ $i -lt 400 ]; do i=$((i+1)); nap 0.05; done
              echo '{"type":"result","subtype":"success","is_error":false,"result":"own turn over"}'
            fi
            n=0
            while IFS= read -r line; do
              echo "$who $line" >> "$T/panel-in"
              case "$line" in
                *'"subtype":"initialize"'*)
                  id=$(printf '%s' "$line" | sed 's/.*"request_id":"\([^"]*\)".*/\1/')
                  echo "{\"type\":\"control_response\",\"response\":{\"subtype\":\"success\",\"request_id\":\"$id\"}}";;
                *'"type":"user"'*)
                  # as the real one: a message whose uuid the conversation has already is skipped, without a word
                  uuid=$(printf '%s' "$line" | sed -n 's/.*"uuid":"\([^"]*\)".*/\1/p')
                  [ -n "$uuid" ] && { grep -qxF "$uuid" "$T/known" 2>/dev/null && continue; echo "$uuid" >> "$T/known"; }
                  echo "$line"
                  # behave "hold": the n-th message is answered only once `release-<n>` exists (bounded to 20 s)
                  if [ "$(cat "$T/behave-$who" 2>/dev/null)" = hold ]; then
                    n=$((n+1)); echo "$n" >> "$T/held"; i=0; while [ ! -e "$T/release-$n" ] && [ $i -lt 400 ]; do i=$((i+1)); nap 0.05; done
                  fi
                  case "$(cat "$T/behave-$who" 2>/dev/null || echo ok)" in
                    ok|hold) echo '{"type":"rate_limit_event","rate_limit_info":{"status":"allowed","unifiedWindows":{"five_hour":{"utilization":0.4,"resetsAt":4102444800}}}}'
                        echo "{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":false,\"result\":\"panel answer from $who\",\"user_message_uuid\":\"$uuid\"}";;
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
        XCTAssertTrue(r.stdout.contains("\"panel answer from default\""), r.stdout)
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

    func testAMoveAfterReorderingDoesNotGetTheOldFirstProfilesToken() throws {
        try h.scenario(try String(contentsOf: h.t.appendingPathComponent("scenario"), encoding: .utf8)
            .replacingOccurrences(of: "S=${SID:-", with: """
                echo "$who ${CLAUDE_CODE_OAUTH_TOKEN:-none}" >> "$T/tokens"
                [ $who = default ] && "$SESSIONHOPPER_BIN" profiles order work,default > /dev/null
                S=${SID:-
                """))
        try h.write("limit", "behave-default")
        let r = try h.run([claude] + flags, extraEnv: ["CLAUDE_CODE_OAUTH_TOKEN": "fake-caller-token", "SESSIONHOPPER_BIN": Harness.binary.path],
                          stdin: initialize + "\n" + hello + "\n")
        XCTAssertTrue(r.stdout.contains("panel answer from work"), r.stderr)
        XCTAssertEqual(h.read("tokens"), "default fake-caller-token\nwork none\n")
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

    /// Claude Code skips a message whose name (`uuid`) the conversation already has, and the failed one is in there.
    func testATurnThatIsDoneAgainIsNotSkippedAsKnown() throws {
        try h.write("limit", "behave-default")
        let named = #"{"type":"user","uuid":"aaaa1111-0000-4000-8000-000000000001","message":{"role":"user","content":"hello"}}"#
        let r = try h.run([claude] + flags, stdin: initialize + "\n" + named + "\n")
        XCTAssertTrue(r.stdout.contains("panel answer from work"), "the turn was not done again: \(r.stdout)")
        let known = (h.read("known") ?? "").split(separator: "\n").map(String.init)
        XCTAssertEqual(known.count, 2, "sent again under a new name")
        XCTAssertTrue(r.stdout.contains(#""user_message_uuid":"aaaa1111-0000-4000-8000-000000000001""#), "the panel knows its own name only: \(r.stdout)")
        for k in known.dropFirst() { XCTAssertFalse(r.stdout.contains(k), "the new name reached the panel: \(r.stdout)") }
    }

    /// `--fork-session` makes a copy with an id of its own: a move goes on with the copy, not with its parent.
    func testAForkMovesAsItself() throws {
        let fork = "5b0c7f2e-0000-4000-8000-00000000f0f0"
        let pipe = Pipe()
        let run = try h.start([claude] + flags + ["--resume", sid, "--resume-session-at", "m1", "--fork-session"], input: pipe)
        pipe.fileHandleForWriting.write(Data((initialize + "\n" + hello + "\n").utf8))
        if h.waitFor("the record of the copy", timeout: 10, { Sessions.find(fork, self.h.env.paths) != nil }) {
            XCTAssertNil(Sessions.find(sid, h.env.paths), "the parent is not what runs here")
            h.must(try h.run(["switch", "work", "--session", fork]).code == 0, "switch failed")
            h.waitFor("the move") { h.launches.count > 1 }
            XCTAssertTrue(h.launches.last?.hasSuffix("--resume \(fork)") == true, h.launches.joined(separator: "\n"))
            XCTAssertFalse(h.launches.last?.contains("--resume-session-at") == true, "said again it would cut off all that came since")
        }
        finish(run, pipe)
        XCTAssertNil(Sessions.find(fork, h.env.paths))
    }

    /// A turn Claude Code starts by itself (a finished background job) has no message of the panel, and is a turn all the same.
    func testATurnClaudeStartedByItselfIsNotCut() throws {
        try h.write("self", "behave-default")
        let pipe = Pipe()
        let run = try h.start([claude] + flags, input: pipe)
        pipe.fileHandleForWriting.write(Data((initialize + "\n").utf8))
        guard h.must(h.waitFor("the panel session record") { Sessions.find(self.sid, self.h.env.paths) != nil }, "no session record") else { return }
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        h.quiet(4)   // two idle checks
        XCTAssertTrue(h.events("switch").isEmpty, "the running turn was cut")
        try h.write("", "release-self")
        h.waitFor("the move after the turn") { !h.events("switch").isEmpty }
        finish(run, pipe)
    }

    /// Sent during a turn, a second message waits in Claude Code: a move at the end of the first one must not lose it.
    func testASecondMessageDuringATurnIsNotLost() throws {
        guard let (run, pipe) = try startHeld() else { return }
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        pipe.fileHandleForWriting.write(Data(#"{"type":"user","message":{"role":"user","content":"second"}}"#.utf8 + [10]))
        h.quiet(0.5)
        try h.write("", "release-1")
        h.quiet(1)
        try h.write("", "release-2")
        h.waitFor("the move") { !h.events("switch").isEmpty }
        try? pipe.fileHandleForWriting.close()
        let r = h.wait(run)
        XCTAssertEqual(count(r.stdout, "\"panel answer from "), 2, "one of the two messages got no answer: \(r.stdout)")
        XCTAssertEqual(count(r.stdout, "\"content\":\"second\""), 1, r.stdout)
    }

    /// Two panels (or a panel and a terminal) on one conversation: the second is refused and takes nothing away from the first.
    func testAConversationIsOpenInOnePanelOnly() throws {
        guard let (run, pipe) = try startHeld() else { return }
        let second = try h.run([claude] + flags + ["--resume", sid], stdin: initialize + "\n")
        XCTAssertEqual(second.code, 1, second.stdout)
        XCTAssertTrue(second.stderr.contains("is open in another process"), second.stderr)
        XCTAssertNotNil(Sessions.find(sid, h.env.paths), "the second one removed the record of the first")
        finish(run, pipe)
        XCTAssertFalse(h.sessionFiles(sid).contains("lock"), "\(h.sessionFiles(sid))")
    }

    /// Nothing of such a run is saved: a program may start the next one while the one before still ends.
    func testRunsThatSaveNothingMayOverlap() throws {
        let args = [claude] + flags + ["-p", "--no-session-persistence", "--session-id", sid]
        try h.write("hold", "behave-default")
        // Two at work: one is told its name, the other gets the same one from claude.
        let pipes = [Pipe(), Pipe()]
        let runs = try zip([args, Array(args.dropLast(2))], pipes).map { try h.start($0, input: $1) }
        pipes.forEach { $0.fileHandleForWriting.write(Data((hello + "\n").utf8)) }
        guard h.must(h.waitFor("both claudes hold") { self.h.read("held") == "1\n1\n" }, "hello never reached claude") else { return }
        XCTAssertEqual(h.sessionFiles(sid), [], "files two runs would share")
        try h.write("ok", "behave-default")
        let began = Date()
        let second = try h.run(args, stdin: hello + "\n")
        XCTAssertEqual(second.code, 0, second.stderr)
        XCTAssertTrue(second.stdout.contains("panel answer from default"), second.stdout)
        XCTAssertLessThan(Date().timeIntervalSince(began), 5, "it waited for the others")
        try h.write("", "release-1")
        pipes.forEach { try? $0.fileHandleForWriting.close() }
        for run in runs { XCTAssertTrue(h.wait(run).stdout.contains("panel answer from default")) }
    }

    private func contents() throws -> [String: Data] {
        let dir = h.env.paths.sessionsDir
        return try Dictionary(uniqueKeysWithValues: FileManager.default.contentsOfDirectory(atPath: dir.path).map { ($0, try Data(contentsOf: dir.appendingPathComponent($0))) })
    }

    /// Beside one that is saved it takes nothing away, and one that is saved is still refused: also when the words are only the value of a flag.
    func testARunThatSavesNothingLeavesTheSavedOneAlone() throws {
        guard let (run, pipe) = try startHeld() else { return }
        try FileIO.encode(PendingMove(to: "work", trigger: "confirm", source: "cli"), to: h.env.paths.session(sid).pending)
        guard h.must(h.waitFor("claude holds") { self.h.read("held") != nil }, "it never held") else { return }
        try h.write("ok", "behave-default")
        let before = try contents()
        let beside = try h.run([claude] + flags + ["--no-session-persistence", "--resume", sid], stdin: hello + "\n")
        XCTAssertEqual(beside.code, 0, beside.stderr)
        XCTAssertEqual(try contents(), before, "it touched the files of the saved one")
        let words = try h.run([claude] + flags + ["--append-system-prompt", "--no-session-persistence", "--session-id", sid], stdin: hello + "\n")
        XCTAssertEqual(words.code, 1, words.stdout)
        XCTAssertTrue(words.stderr.contains("is open in another process"), words.stderr)
        finish(run, pipe)
    }

    /// It cannot be resumed, so a move would lose the answer: the caller gets the limit, and its next start another profile.
    func testARunThatSavesNothingIsNotMoved() throws {
        try h.write("limit", "behave-default")
        let args = [claude] + flags + ["--no-session-persistence", "--session-id", sid]
        let r = try h.run(args, stdin: hello + "\n")
        XCTAssertTrue(r.stdout.contains("You have hit your session limit"), r.stdout)
        XCTAssertTrue(r.stderr.contains("this run is not saved"), r.stderr)
        XCTAssertEqual(h.events("switch").count, 0)
        XCTAssertTrue(try h.run(args, stdin: hello + "\n").stdout.contains("panel answer from work"))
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
