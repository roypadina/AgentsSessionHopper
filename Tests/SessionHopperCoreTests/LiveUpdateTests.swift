import XCTest
@testable import SessionHopperCore

final class LiveUpdateTests: XCTestCase {
    func state() -> AdoptState {
        AdoptState(sessionID: "s1", resumeID: "r1", child: 4242, current: "work", previous: "default", launches: 2,
                   request: PendingMove(to: "work", trigger: "auto", source: "engine"), waiterOK: true, guarded: true,
                   blocked: ["default": 5000], userTarget: "work", userTargetAt: 1000, extraNoted: nil,
                   prefer: ["work"], only: false, hold: nil, claudeArgs: ["--model", "opus"])
    }

    func testStateRoundTripsOwnerOnlyAndRefusesOtherSchemas() throws {
        let sb = Sandbox()
        let f = sb.root.appendingPathComponent("s1.adopt")
        try FileManager.default.createDirectory(at: sb.root, withIntermediateDirectories: true)
        try state().write(to: f)
        XCTAssertEqual(AdoptState.read(f), state())
        XCTAssertEqual((try FileManager.default.attributesOfItem(atPath: f.path)[.posixPermissions] as? NSNumber)?.intValue, 0o600)
        XCTAssertEqual(LiveUpdate.versionExtra([LiveUpdate.checkVar: f.path]), LiveUpdate.answer)
        XCTAssertNil(LiveUpdate.versionExtra([:]), "a plain --version prints nothing extra")
        let o = state().options
        XCTAssertEqual(o.sessionID, "s1")
        XCTAssertEqual(o.claudeArgs, ["--model", "opus"])
        XCTAssertFalse(o.sessionIsNew, "an adopted session is never started fresh")

        var future = state(); future.schema = LiveUpdate.schema + 1
        try future.write(to: f)
        XCTAssertNil(AdoptState.read(f), "an unknown schema is refused")
        XCTAssertNil(LiveUpdate.versionExtra([LiveUpdate.checkVar: f.path]))
        XCTAssertNil(LiveUpdate.versionExtra([LiveUpdate.checkVar: sb.root.appendingPathComponent("missing").path]))
    }

    func testStampSeesAReplacedFileBehindALink() throws {
        let sb = Sandbox()
        let dir = sb.root.appendingPathComponent("app")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        let real = dir.appendingPathComponent("sessionhopper"), link = sb.root.appendingPathComponent("bin-sessionhopper")
        try Data("v1".utf8).write(to: real)
        try FileManager.default.createSymbolicLink(at: link, withDestinationURL: real)
        let before = try XCTUnwrap(LiveUpdate.stamp(link.path))
        XCTAssertEqual(LiveUpdate.stamp(link.path), before, "nothing changed")
        // An update swaps the file (new inode), as Sparkle, brew and a tarball install do.
        let tmp = dir.appendingPathComponent("new")
        try Data("v2".utf8).write(to: tmp)
        XCTAssertEqual(rename(tmp.path, real.path), 0)
        XCTAssertNotEqual(LiveUpdate.stamp(link.path), before)
        XCTAssertNil(LiveUpdate.stamp(sb.root.appendingPathComponent("gone").path))
    }

    /// `brew upgrade` leaves the binary quarantined, so the probe is refused; clearing the quarantine changes only the
    /// ctime. The stamp must move then (a retry), while `sameFile` still sees the same file (no exec of the running one).
    func testAttributeChangeMovesTheStampButNotTheFile() throws {
        let sb = Sandbox()
        let f = sb.root.appendingPathComponent("sessionhopper")
        try Data("v1".utf8).write(to: f)
        let before = try XCTUnwrap(LiveUpdate.stamp(f.path))
        Thread.sleep(forTimeInterval: 0.02)
        XCTAssertEqual(chmod(f.path, 0o700), 0)
        let after = try XCTUnwrap(LiveUpdate.stamp(f.path))
        XCTAssertNotEqual(after, before, "an attribute change is seen")
        XCTAssertTrue(after.sameFile(before), "but it is the same file")
    }

    func testOffUnlessAskedFor() {
        XCTAssertFalse(LiveUpdate.enabled([:]))
        XCTAssertFalse(LiveUpdate.enabled(["SESSIONHOPPER_LIVE_UPDATE": "0"]))
        XCTAssertTrue(LiveUpdate.enabled(["SESSIONHOPPER_LIVE_UPDATE": "1"]))
    }
}
