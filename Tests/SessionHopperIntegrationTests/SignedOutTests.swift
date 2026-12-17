import XCTest
@testable import SessionHopperCore

/// Profiles that are not logged in (the fake `claude auth status` fails when `<profile dir>/logged-out` exists) are never
/// picked by a start, a `run` or a panel session; one the user names fails at once with the login command.
final class SignedOutTests: XCTestCase {
    var h: Harness!

    override func setUpWithError() throws { h = try Harness() }
    override func tearDown() { h.cleanup() }

    func logOut(_ dir: URL) { FileManager.default.createFile(atPath: dir.appendingPathComponent("logged-out").path, contents: nil) }
    /// `default` (the first profile) at 99%: the next pick is `work`.
    func fillDefault() throws {
        try FileIO.encode(ProfileLimits(fiveHour: LimitWindow(usedPercentage: 99, resetsAt: 4_102_444_800), sevenDay: nil,
                                        sampledAt: Date().timeIntervalSince1970), to: h.env.paths.limits("default"))
    }

    func testStartSkipsAProfileThatIsNotLoggedIn() throws {
        logOut(h.defaultDir)   // first in order, no usage sample: "usage unknown"
        try h.scenario("exit 0")
        let r = try h.run([])
        XCTAssertEqual(h.launches.count, 1, r.stderr)
        XCTAssertTrue(h.launches.first?.hasPrefix(h.workDir.path) == true, "started on the signed-out profile: \(h.launches)")
        XCTAssertTrue(r.stderr.contains("default: not logged in (sessionhopper login default), skipping it"), r.stderr)
        // The first Claude profile may run on a caller's CLAUDE_CODE_OAUTH_TOKEN, so its "not logged in" is never shared.
        XCTAssertFalse(LoginStore.signedOut("default", h.env.paths))
    }

    func testAnUnclearCheckNeverMarksAProfile() throws {
        try fillDefault()
        try h.write("127", "auth-exit")   // a claude that would not start (mid-upgrade), not a dead login
        try h.scenario("exit 0")
        _ = try h.run([])
        XCTAssertFalse(LoginStore.signedOut("work", h.env.paths))
        XCTAssertTrue(h.launches.first?.hasPrefix(h.workDir.path) == true, h.launches.joined(separator: " | "))
    }

    func testManualGatewayNeverOpensTheKeyWhenNoClaudeProfileIsLoggedIn() throws {
        let key = h.t.appendingPathComponent("or.key")
        XCTAssertEqual(try h.run(["profiles", "add", "gw", "--openrouter", "--key-file", key.path]).code, 0)
        try Gateway.writePrivate(Data("sk-or-test\n".utf8), to: key)
        try h.config { $0.gatewayUse = "manual" }
        logOut(h.defaultDir)
        logOut(h.workDir)
        try h.scenario("exit 0")
        let r = try h.run([], extraEnv: ["SESSIONHOPPER_NO_MENU": "1"], timeout: 10)
        XCTAssertEqual(h.launches, [], r.stderr)
        XCTAssertTrue(r.stderr.contains("no profile is logged in"), r.stderr)
    }

    func testDelegateToANamedProfileThatIsNotLoggedInFails() throws {
        logOut(h.workDir)
        let r = try h.run(["delegate", "-P", "work", "do a thing"])
        XCTAssertEqual(r.code, 1)
        XCTAssertTrue(r.stderr.contains("work: not logged in (sessionhopper login work)"), r.stderr)
        XCTAssertEqual(h.launches, [])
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
        try fillDefault()
        try h.config { $0.waitForReset = false }   // the only room left is default's reset: do not wait for it here
        logOut(h.workDir)
        try h.scenario("exit 0")
        _ = try h.run([], extraEnv: ["SESSIONHOPPER_NO_MENU": "1"], timeout: 10)
        XCTAssertEqual(h.launches.count, 0, "started on a full or signed-out profile")
        XCTAssertTrue(LoginStore.signedOut("work", h.env.paths), "not remembered")
        try FileManager.default.removeItem(at: h.workDir.appendingPathComponent("logged-out"))   // `claude auth login` outside us
        _ = try h.run([])
        XCTAssertEqual(h.launches.count, 1)
        XCTAssertTrue(h.launches[0].hasPrefix(h.workDir.path), "the logged-in profile was not used again: \(h.launches)")
        XCTAssertFalse(LoginStore.signedOut("work", h.env.paths))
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
