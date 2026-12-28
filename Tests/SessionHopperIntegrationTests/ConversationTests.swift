import XCTest
@testable import SessionHopperCore

/// One conversation, one owner, and a move that goes on with the conversation the user is in.
final class ConversationTests: QACase {
    private let id = "5b0c7f2e-0000-4000-8000-00000000cafe"

    /// Both look before either has written its record: of two that start at the same moment one gets the conversation.
    func testTheSameConversationIsNotOpenedTwice() throws {
        try h.write("", "home/.claude/projects/-w/\(id).jsonl")
        try h.write("1", "auth-delay")
        try h.scenario("boot resume; nap 6; exit 0")
        let runs = [try h.start(["--resume", id]), try h.start(["--resume", id])]
        guard h.must(h.waitFor("a launch") { !self.h.launches.isEmpty }, "nothing started") else { return }
        h.quiet(1.5)
        XCTAssertEqual(h.launches.count, 1, h.launches.joined(separator: "\n"))
        XCTAssertNotNil(Sessions.find(id, h.env.paths), "the one that was refused removed the record of the other")
        let r = runs.map { h.wait($0) }
        XCTAssertEqual(r.map(\.code).sorted(), [0, 1], r.map(\.stderr).joined(separator: "\n--\n"))
        XCTAssertTrue(r.contains { $0.stderr.contains("is open in another process") }, r.map(\.stderr).joined(separator: "\n--\n"))
        XCTAssertTrue(h.sessionFiles(id).isEmpty, "\(h.sessionFiles(id))")
    }

    /// `/resume` inside Claude Code goes on with another conversation in the same process, as `/clear` does.
    private func moveAfter(_ change: String) throws -> [String]? {
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; turn_ok
               SID=\(id); \(change); emit UserPromptSubmit; tx user again; turn_ok
               mark there; nap 8; exit 0;;
            2) boot resume; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("the other conversation") { h.read("there") != nil }, "launch 1 never changed the conversation") else { return nil }
        let sid = h.sid
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        h.waitFor("launch 2") { h.launchCount(session: sid) >= 2 }
        _ = h.wait(run)
        return h.argv(2, session: sid)
    }

    func testAfterResumeInsideClaudeAMoveTakesThatConversation() throws {
        let argv = try moveAfter(#"emit SessionStart ',"source":"resume"'"#) ?? []
        XCTAssertEqual(argv.firstIndex(of: "--resume").map { argv[$0 + 1] }, id, "\(argv)")
    }

    /// The hook of `/clear` could not write its note: the next one of our own Claude makes up for it.
    func testANewConversationThatCouldNotBeWrittenDownIsFoundByTheNextHook() throws {
        let argv = try moveAfter(":") ?? []
        XCTAssertEqual(argv.firstIndex(of: "--resume").map { argv[$0 + 1] }, id, "\(argv)")
    }

    /// A `claude` started inside the session inherits its environment: its conversation is not ours.
    func testAnotherProgramsConversationIsNotFollowed() throws {
        try h.write(#"printf '{"hook_event_name":"%s","session_id":"\#(id)"%s}' "$1" "$2" | "$SESSIONHOPPER_BIN" hook > /dev/null"#, "nested.sh")
        let argv = try moveAfter("""
            SID=$POOL; perl -e 'system("/bin/bash", @ARGV)' "$T/nested.sh" SessionStart ',"source":"resume"'
            perl -e 'system("/bin/bash", @ARGV)' "$T/nested.sh" UserPromptSubmit ''
            """) ?? []
        XCTAssertEqual(argv.firstIndex(of: "--resume").map { argv[$0 + 1] }, h.sid, "\(argv)")
    }

    /// `spare` keeps its conversations in a folder of its own: elsewhere the session would start empty under the same id.
    func testASessionDoesNotStartEmptyWhereItsConversationIsNot() throws {
        try h.addProfile("spare", shareProjects: false)
        try h.config { $0.autoMove = true }
        try h.write("", "no-transcript")
        try h.write("", "honest-resume")
        try h.scenario("""
            case "$SN" in
            1) mkdir -p "$CLAUDE_CONFIG_DIR/projects/-w"; own() { echo "$1" >> "$CLAUDE_CONFIG_DIR/projects/-w/$SID.jsonl"; }
               boot startup; own '{"type":"user","message":{"content":"go"}}'; emit UserPromptSubmit
               own '{"type":"assistant","message":{"stop_reason":"end_turn","content":[]}}'; emit StopFailure ',"error":"rate_limit"'
               mark stopped; nap 5; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start(["-P", "spare"])
        guard h.must(h.waitFor("the limit stop") { h.read("stopped") != nil }, "launch 1 never stopped") else { return }
        let sid = h.sid
        h.quiet(1.5)
        let r = h.wait(run)
        XCTAssertEqual(h.launchCount(session: sid), 1, h.launches.joined(separator: "\n") + r.stderr)
    }

    /// Until Claude Code names it in its own list, only our note shows which conversation the first window went on with.
    func testASecondWindowOnTheConversationTheFirstWentToIsRefused() throws {
        try h.scenario("""
            case "$SID" in
            \(id)) boot resume; mark second; nap 2; exit 0;;
            *) boot startup; emit UserPromptSubmit; tx user go; turn_ok
               SID=\(id); emit SessionStart ',"source":"resume"'; emit UserPromptSubmit; tx user again; turn_ok
               mark there; nap 12; exit 0;;
            esac
            """)
        let run = try h.start([])
        guard h.must(h.waitFor("the other conversation") { h.read("there") != nil }, "launch 1 never changed the conversation") else { return }
        let r = try h.run(["--resume", id])
        XCTAssertEqual(r.code, 1, "opened twice: \(r.stderr)")
        finish(run)
    }

    /// `claude` can be a script that runs the real one: a copy made there is ours too.
    func testAForkBehindAWrapperScriptIsFollowed() throws {
        try FileManager.default.moveItem(at: h.t.appendingPathComponent("claude"), to: h.t.appendingPathComponent("claude-real"))
        try h.write("#!/bin/bash\n( exec -a claude /bin/bash \"\(h.t.path)/claude-real\" \"$@\" )\nexit $?\n", "claude", executable: true)
        let argv = try moveAfter(#"emit SessionStart ',"source":"fork"'"#) ?? []
        XCTAssertEqual(argv.firstIndex(of: "--resume").map { argv[$0 + 1] }, id, "\(argv)")
    }

    /// A profile that kept its conversations to itself and shares them by now is a target like any other.
    func testAMoveGoesToAProfileThatSharesByNow() throws {
        try h.addProfile("spare", shareProjects: false)
        try h.scenario("boot startup; emit UserPromptSubmit; tx user go; turn_ok; mark \"up$SN\"; nap 20; exit 0")
        try h.write("", "home/.claude/projects/-w/\(id).jsonl")
        let run = try h.start(["--resume", id])
        guard h.must(h.waitFor("launch 1") { h.read("up1") != nil }, "launch 1 never came up") else { return }
        try FileManager.default.createSymbolicLink(at: h.home.appendingPathComponent(".claude-spare/projects"), withDestinationURL: h.defaultDir.appendingPathComponent("projects"))
        h.must(try h.run(["switch", "spare", "--session", id]).code == 0, "switch failed")
        h.waitFor("launch 2", timeout: 10) { h.launchCount(session: id) >= 2 }
        XCTAssertEqual(h.profileDir(2, session: id).map { ($0 as NSString).lastPathComponent }, ".claude-spare")
        finish(run)
    }

    #if os(macOS)
    /// The place a request is taken to cannot be used: Claude Code goes on, and we do not spin.
    func testARequestThatCannotBeTakenMakesNoBusyLoop() throws {
        guard let run = try idle() else { return }
        let f = h.env.paths.session(h.sid)
        try FileManager.default.createDirectory(at: f.taken.appendingPathComponent("x"), withIntermediateDirectories: true)
        h.must(try h.run(["switch", "work", "--session", h.sid]).code == 0, "switch failed")
        func cpu() -> Double {
            var i = rusage_info_v2(), base = mach_timebase_info_data_t()
            mach_timebase_info(&base)
            _ = withUnsafeMutablePointer(to: &i) { $0.withMemoryRebound(to: rusage_info_t?.self, capacity: 1) { proc_pid_rusage(run.process.processIdentifier, RUSAGE_INFO_V2, $0) } }
            return Double(i.ri_user_time + i.ri_system_time) * Double(base.numer) / Double(base.denom) / 1e9
        }
        let before = cpu()
        h.quiet(2)
        XCTAssertLessThan(cpu() - before, 1, "seconds of CPU in 2 s")
        XCTAssertTrue(run.process.isRunning)
        finish(run)
    }
    #endif

    private func finish(_ run: Harness.Running) {
        if run.process.isRunning { run.process.terminate() }
        _ = h.wait(run)
    }

    private func idle() throws -> Harness.Running? {
        try h.scenario("""
            case "$SN" in
            1) boot startup; emit UserPromptSubmit; tx user go; turn_ok; mark idle; nap 8; exit 0;;
            2) boot resume; mark l2; nap 2; exit 0;;
            *) exit 0;;
            esac
            """)
        let run = try h.start([])
        return h.must(h.waitFor("idle") { h.read("idle") != nil }, "launch 1 never went idle") ? run : nil
    }

    /// `hold on` came while the engine was writing its own request: that one must not run.
    func testAHoldAlsoStopsWhatTheEngineQueuedInTheSameMoment() throws {
        guard let run = try idle() else { return }
        let sid = h.sid, f = h.env.paths.session(sid)
        h.must(try h.run(["hold", "on", "--session", sid]).code == 0, "hold failed")
        for (to, trigger) in [(PendingMove.park, "park"), ("work", "auto")] {
            try FileIO.encode(PendingMove(to: to, trigger: trigger, source: "engine"), to: f.pending)
            h.waitFor("the \(trigger) dropped", timeout: 4) { !FileIO.exists(f.pending) }
        }
        h.quiet(1)
        XCTAssertEqual(h.launchCount(session: sid), 1, "moved in spite of the hold")
        XCTAssertTrue(h.events("park").isEmpty, "parked in spite of the hold")
        XCTAssertEqual(h.events("cancelled").map(\.detail), ["recheck", "recheck"])
        finish(run)
    }

    /// The clock went back an hour: what was written before is not "just now" for an hour.
    func testAClockSetBackDoesNotHoldAMove() throws {
        guard let run = try idle() else { return }
        let sid = h.sid, f = h.env.paths.session(sid)
        for u in [f.woke, f.jobs] {
            try "".write(to: u, atomically: true, encoding: .utf8)
            try FileManager.default.setAttributes([.modificationDate: Date(timeIntervalSinceNow: 3600)], ofItemAtPath: u.path)
        }
        h.must(try h.run(["switch", "work", "--session", sid]).code == 0, "switch failed")
        XCTAssertTrue(h.waitFor("launch 2", timeout: 6) { h.launchCount(session: sid) >= 2 })
        finish(run)
    }

    /// A title comes from the conversation, and a terminal runs the control characters in it.
    func testAListOfSessionsPrintsNoControlCharacters() throws {
        try h.write(#"{"type":"user","cwd":"/w","message":{"role":"user","content":"hello \u001b]0;owned\u0007 there"}}"# + "\n", "home/.claude/projects/-w/\(id).jsonl")
        let r = try h.run(["sessions", "--all-dirs"])
        XCTAssertTrue(r.stdout.contains("hello"), r.stdout + r.stderr)
        XCTAssertFalse(r.stdout.contains("\u{1b}") || r.stdout.contains("\u{7}"), r.stdout.debugDescription)
    }

    /// The commands that change settings say what is wrong with the file, and leave it as it is.
    func testABrokenSettingsFileIsNamedAndKept() throws {
        try "{ not json".write(to: h.env.paths.config, atomically: true, encoding: .utf8)
        for args in [["profiles", "import"], ["config", "auto-move", "on"], ["alerts", "set", "all", "switched", "ntfy", "on"]] {
            let r = try h.run(args)
            XCTAssertNotEqual(r.code, 0, "\(args): \(r.stdout)")
            XCTAssertTrue(r.stderr.contains("cannot be read"), "\(args): \(r.stderr)")
            XCTAssertEqual(try String(contentsOf: h.env.paths.config, encoding: .utf8), "{ not json", "\(args)")
        }
    }

    #if os(Linux)
    /// A stored token wins over the profile's own sign-in: a new profile must not run on the one an earlier profile left.
    func testANewProfileDoesNotGetTheKeyOfAnEarlierOneOfThatName() throws {
        let old = Profile(name: "fresh", dir: "", exportConfigDir: true)
        _ = try Gateway.storeKey("sk-old", for: old, env: h.env)
        let r = try h.run(["profiles", "add", "fresh", "--no-login"])
        XCTAssertEqual(r.code, 0, r.stderr)
        XCTAssertTrue(r.stdout.contains("Removed the key or token"), r.stdout)
        XCTAssertNil(try? Gateway.key(old, env: h.env))
    }
    #endif
}
