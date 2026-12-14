import XCTest
@testable import SessionHopperCore

/// Live update (`LiveUpdate`): the binary is replaced under a running session. Runs a private copy of the binary,
/// so swapping it touches no other test.
final class LiveUpdateExecTests: XCTestCase {
    var h: Harness!

    override func setUpWithError() throws { h = try Harness() }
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
        try replace(exe)
        let adopted = h.waitFor("live_update event", timeout: 10) { !h.events("live_update").isEmpty }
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
