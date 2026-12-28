import XCTest
@testable import SessionHopperCore

/// One conversation, one owner, and a move that goes on with the conversation the user is in.
final class ConversationTests: QACase {
    private let id = "5b0c7f2e-0000-4000-8000-00000000cafe"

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
