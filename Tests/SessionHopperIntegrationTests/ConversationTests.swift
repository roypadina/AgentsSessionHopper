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
}
