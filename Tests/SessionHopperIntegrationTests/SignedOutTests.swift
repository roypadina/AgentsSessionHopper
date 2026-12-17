import XCTest
@testable import SessionHopperCore

/// Profiles that are not logged in (the fake `claude auth status` fails when `<profile dir>/logged-out` exists) are never
/// picked by a start, a `run` or a panel session; one the user names fails at once with the login command.
final class SignedOutTests: XCTestCase {
    var h: Harness!

    override func setUpWithError() throws { h = try Harness() }
    override func tearDown() { h.cleanup() }

    func logOut(_ dir: URL) { FileManager.default.createFile(atPath: dir.appendingPathComponent("logged-out").path, contents: nil) }

    func testStartSkipsAProfileThatIsNotLoggedIn() throws {
        logOut(h.defaultDir)   // first in order, no usage sample: "usage unknown"
        try h.scenario("exit 0")
        let r = try h.run([])
        XCTAssertEqual(h.launches.count, 1, r.stderr)
        XCTAssertTrue(h.launches.first?.hasPrefix(h.workDir.path) == true, "started on the signed-out profile: \(h.launches)")
        XCTAssertTrue(r.stderr.contains("default: not logged in (sessionhopper login default), skipping it"), r.stderr)
        XCTAssertTrue(LoginStore.signedOut("default", h.env.paths), "not remembered")
    }

    func testANamedProfileThatIsNotLoggedInFailsWithTheLoginCommand() throws {
        logOut(h.workDir)
        try h.scenario("exit 0")
        for args in [["-P", "work"], ["--only", "work"], ["--hold", "work"]] {
            let r = try h.run(args)
            XCTAssertEqual(r.code, 1, args.joined(separator: " "))
            XCTAssertTrue(r.stderr.contains("work: not logged in (sessionhopper login work)"), r.stderr)
        }
        XCTAssertEqual(h.launches, [], "a Claude Code was started")
    }

    func testEveryProfileNotLoggedInNeverStartsADeadSession() throws {
        logOut(h.defaultDir)
        logOut(h.workDir)
        try h.scenario("exit 0")
        let began = Date()
        let r = try h.run([], extraEnv: ["SESSIONHOPPER_NO_MENU": "1"], timeout: 10)
        XCTAssertLessThan(Date().timeIntervalSince(began), 8, "it waited instead of saying why")
        XCTAssertNotEqual(r.code, 0, r.stderr)
        XCTAssertEqual(h.launches, [], r.stderr)
        XCTAssertTrue(r.stderr.contains("no profile is logged in, so nothing starts. Log one in: sessionhopper login default"), r.stderr)
        XCTAssertTrue(r.stderr.contains("not logged in (sessionhopper login work)"), r.stderr)
    }

    func testALoginMadeElsewhereCountsAtTheNextLaunch() throws {
        logOut(h.defaultDir)
        try h.scenario("exit 0")
        _ = try h.run([])
        XCTAssertTrue(LoginStore.signedOut("default", h.env.paths))
        try FileManager.default.removeItem(at: h.defaultDir.appendingPathComponent("logged-out"))   // `claude auth login` outside us
        _ = try h.run([])
        XCTAssertEqual(h.launches.count, 2)
        XCTAssertTrue(h.launches[1].hasPrefix("<unset>"), "the logged-in first profile was not used again: \(h.launches)")
        XCTAssertFalse(LoginStore.signedOut("default", h.env.paths))
    }

    func testRunSkipsAndNamedRunFails() throws {
        try h.scenario(#"echo '{"type":"result","subtype":"success","is_error":false,"result":"ok"}'; exit 0"#)
        logOut(h.defaultDir)
        let r = try h.run(["run", "--", "-p", "hi"])
        XCTAssertEqual(r.code, 0, r.stderr)
        XCTAssertEqual(h.launches.count, 1)
        XCTAssertTrue(h.launches[0].hasPrefix(h.workDir.path), h.launches[0])
        let named = try h.run(["run", "-P", "default", "--only", "--", "-p", "hi"])
        XCTAssertNotEqual(named.code, 0)
        XCTAssertTrue(named.stderr.contains("default: not logged in (sessionhopper login default)"), named.stderr)
        XCTAssertEqual(h.launches.count, 1, "a run started on the signed-out profile")
    }

    func testStatusAndProfilesShowNotLoggedIn() throws {
        logOut(h.workDir)
        let s = try h.run(["status"])
        XCTAssertTrue(s.stdout.contains("not logged in (sessionhopper login work)"), s.stdout)
        let p = try h.run(["profiles", "list"])
        XCTAssertTrue(p.stdout.contains("not logged in (sessionhopper login work)"), p.stdout)
        let j = try h.run(["status", "--json"])
        XCTAssertEqual(try JSONDecoder().decode(HopperSnapshot.self, from: Data(j.stdout.utf8)).signedOut, ["work"])
    }
}
