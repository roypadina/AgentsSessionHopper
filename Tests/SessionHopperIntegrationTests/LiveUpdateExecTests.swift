import XCTest
@testable import SessionHopperCore

/// Live update (`LiveUpdate`): the binary is replaced under a running session. Runs a private copy of the binary,
/// so swapping it touches no other test.
final class LiveUpdateExecTests: XCTestCase {
    var h: Harness!

    override func setUpWithError() throws {
        h = try Harness()
        let missing = h.t.appendingPathComponent("missing-key").path
        try h.config { c in
            for i in c.profiles.indices { c.profiles[i].keyFile = missing }
        }
    }
    override func tearDown() { h.cleanup() }

    func copyOfTheBinary() throws -> URL {
        let bin = h.t.appendingPathComponent("bin")
        try FileManager.default.createDirectory(at: bin, withIntermediateDirectories: true)
        let exe = bin.appendingPathComponent("sessionhopper")
        try FileManager.default.copyItem(at: Harness.binary, to: exe)
        return exe
    }

    /// An update: a new file at the same path (new inode), as Sparkle, brew and a tarball install do.
    func replace(_ exe: URL) throws {
        let tmp = exe.deletingLastPathComponent().appendingPathComponent("new")
        try FileManager.default.copyItem(at: Harness.binary, to: tmp)
        XCTAssertEqual(rename(tmp.path, exe.path), 0)
    }

    static let longTurn = """
        echo $PPID > "$T/parent-1"
        emit SessionStart
        i=0; while [ ! -f "$T/go" ] && [ $i -lt 300 ]; do sleep 0.1; i=$((i+1)); done
        echo $PPID > "$T/parent-2"
        exit 0
        """

    func testReplacedBinaryTakesOverWithoutRestartingClaude() throws {
        let exe = try copyOfTheBinary()
        try h.scenario(Self.longTurn)
        let run = try h.start([], exe: exe, extraEnv: ["SESSIONHOPPER_LIVE_UPDATE": "1", "SESSIONHOPPER_LIVE_UPDATE_CHECK": "0.2"])
        guard h.waitFor("claude up", { h.read("parent-1") != nil }) else { _ = h.wait(run); return }
        let record = h.env.paths.session(h.sid).record
        guard h.waitFor("session record", { FileIO.exists(record) }) else { try h.write("", "go"); _ = h.wait(run); return }
        let started = FileIO.decode(SessionRecord.self, from: record)?.started
        XCTAssertNotNil(started)
        try replace(exe)
        let adopted = h.waitFor("live_update event", timeout: 10) { !h.events("live_update").isEmpty }
        XCTAssertEqual(FileIO.decode(SessionRecord.self, from: record)?.started, started)
        try h.write("", "go")
        let r = h.wait(run)
        XCTAssertTrue(adopted, r.stderr)
        XCTAssertEqual(r.code, 0, r.stderr)
        XCTAssertEqual(h.launches.count, 1, "claude was never restarted")
        XCTAssertEqual(h.read("parent-2"), h.read("parent-1"), "claude kept its parent")
        XCTAssertEqual(h.read("parent-1")?.trimmingCharacters(in: .whitespacesAndNewlines), String(run.process.processIdentifier),
                       "the supervisor kept its pid")
        XCTAssertEqual(h.events("live_update").map(\.trigger), ["live_update"])
        XCTAssertTrue(r.stderr.contains("without restarting the session"), r.stderr)
        XCTAssertFalse(FileManager.default.fileExists(atPath: h.env.paths.session(h.sid).adopt.path), "state file left behind")
    }

    func testAMoveAfterTheTakeoverStillWorks() throws {
        let exe = try copyOfTheBinary()
        // Launch 1 waits for the go file; launch 2 (after the move) ends at once.
        try h.scenario("if [ \"$N\" = 1 ]; then\n" + Self.longTurn + "\nfi\nexit 0")
        let run = try h.start([], exe: exe, extraEnv: ["SESSIONHOPPER_LIVE_UPDATE": "1", "SESSIONHOPPER_LIVE_UPDATE_CHECK": "0.2"])
        guard h.waitFor("claude up", { h.read("parent-1") != nil }) else { _ = h.wait(run); return }
        try replace(exe)
        guard h.waitFor("live_update event", timeout: 10, { !h.events("live_update").isEmpty }) else { try h.write("", "go"); _ = h.wait(run); return }
        XCTAssertEqual(try h.run(["switch", "work", "--now", "--session", h.sid]).code, 0)
        let r = h.wait(run)
        XCTAssertEqual(r.code, 0, r.stderr)
        XCTAssertEqual(h.launches.count, 2, "the adopted supervisor moved the session")
        XCTAssertTrue(h.launches.last?.hasPrefix(h.workDir.path) ?? false, h.launches.last ?? "none")
    }

    /// An update to a binary that cannot adopt (an older version): refused, and the probe never runs it with anything but
    /// `--version` (1.31.1 reads any other first word as claude arguments and starts a whole session).
    func testABinaryThatCannotAdoptIsRefusedSafely() throws {
        let exe = try copyOfTheBinary()
        try h.scenario(Self.longTurn)
        let run = try h.start([], exe: exe, extraEnv: ["SESSIONHOPPER_LIVE_UPDATE": "1", "SESSIONHOPPER_LIVE_UPDATE_CHECK": "0.2"])
        guard h.waitFor("claude up", { h.read("parent-1") != nil }) else { _ = h.wait(run); return }
        let old = h.t.appendingPathComponent("old-binary")
        try h.write("""
            #!/bin/sh
            [ "$1" = --version ] && { echo "sessionhopper 1.31.1"; exit 0; }
            echo "$*" >> '\(h.t.path)/old-started'; exit 1
            """, "old-binary", executable: true)
        XCTAssertEqual(rename(old.path, exe.path), 0)
        let refused = h.waitFor("refused event", timeout: 10) { !h.events("live_update").isEmpty }
        Thread.sleep(forTimeInterval: 1)
        try h.write("", "go")
        let r = h.wait(run)
        XCTAssertTrue(refused, r.stderr)
        XCTAssertEqual(h.events("live_update").map(\.trigger), ["refused"], "tried once, then left alone")
        // Claude Code's own hooks reach the replaced file too (`$SESSIONHOPPER_BIN hook`); only the probe matters here.
        let calls = (h.read("old-started") ?? "").split(separator: "\n").filter { !$0.hasPrefix("hook") && !$0.hasPrefix("statusline") }
        XCTAssertEqual(calls, [], "the probe ran the old binary with more than --version")
        XCTAssertEqual(h.read("parent-2"), h.read("parent-1"), "the session kept its supervisor")
        XCTAssertEqual(r.code, 0, r.stderr)
    }

    func testOffByDefault() throws {
        let exe = try copyOfTheBinary()
        try h.scenario(Self.longTurn)
        let run = try h.start([], exe: exe, extraEnv: ["SESSIONHOPPER_LIVE_UPDATE_CHECK": "0.2"])
        guard h.waitFor("claude up", { h.read("parent-1") != nil }) else { _ = h.wait(run); return }
        try replace(exe)
        Thread.sleep(forTimeInterval: 1.5)
        try h.write("", "go")
        let r = h.wait(run)
        XCTAssertEqual(r.code, 0, r.stderr)
        XCTAssertTrue(h.events("live_update").isEmpty, "live update ran without SESSIONHOPPER_LIVE_UPDATE=1")
    }
}
