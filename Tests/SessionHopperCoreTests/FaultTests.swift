import XCTest
@testable import SessionHopperCore

/// Promises the engine makes about settings, requests, logs and conversations, each with the way it once failed.
final class FaultTests: XCTestCase {
    let sb = Sandbox()
    let fm = FileManager.default
    lazy var env = sb.env()
    var paths: StatePaths { env.paths }

    func text(_ u: URL) -> String? { try? String(contentsOf: u, encoding: .utf8) }
    func put(_ s: String, _ u: URL, age: TimeInterval = 0) {
        try! fm.createDirectory(at: u.deletingLastPathComponent(), withIntermediateDirectories: true)
        try! s.write(to: u, atomically: true, encoding: .utf8)
        try! fm.setAttributes([.modificationDate: Date(timeIntervalSinceNow: -age)], ofItemAtPath: u.path)
    }

    // MARK: The first prompt

    func testARelaunchDropsThePromptAnywhere() {
        for (args, kept) in [
            ("fix the tests|--model|opus", "--model|opus"),
            ("fix|--dangerously-skip-permissions", "--dangerously-skip-permissions"),
            ("--dangerously-skip-permissions|fix|--model|opus", "--dangerously-skip-permissions|--model|opus"),
            ("--model=opus|fix", "--model=opus"),
            ("--append-system-prompt|be brief", "--append-system-prompt|be brief"),
            ("--append-system-prompt|- be brief|fix it", "--append-system-prompt|- be brief"),
            ("--add-dir|a|b c|--verbose|fix", "--add-dir|a|b c|--verbose"),
            ("--allowedTools|Bash(npm test)|Read|--model|opus|fix", "--allowedTools|Bash(npm test)|Read|--model|opus"),
            ("--new-flag|word|fix", "--new-flag|word"),
            ("--verbose|--|--model is a word here", "--verbose"),
            ("-w|feature|fix", "-w|feature"),
            (#"--managed-settings|{"a": 1}|--model|opus|fix"#, #"--managed-settings|{"a": 1}|--model|opus"#),
            ("--prompt-suggestions|off", "--prompt-suggestions|off")
        ] {
            XCTAssertEqual(LaunchPlan.relaunchArgs(args.components(separatedBy: "|")), kept.components(separatedBy: "|"), args)
        }
    }

    // MARK: Conversations and logs

    /// A picture in the first message makes one long line.
    func testAFirstMessageOverAMegabyteDoesNotHideTheConversation() {
        let projects = sb.profileDir(".claude").appendingPathComponent("projects")
        let id = "5b0c7f2e-0000-4000-8000-00000000cafe"
        let image = String(repeating: "A", count: 3 * 1024 * 1024)
        let file = projects.appendingPathComponent("-w/\(id).jsonl")
        put(#"{"type":"user","cwd":"/w","message":{"role":"user","content":[{"type":"image","source":{"data":"\#(image)"}},{"type":"text","text":"what is this"}]}}"# + "\n"
            + #"{"type":"assistant","message":{"stop_reason":"end_turn","content":[]}}"# + "\n", file)
        XCTAssertEqual(Transcripts.list(cwd: "/w", projects: projects, live: [], limit: 5).map(\.id), [id])
        XCTAssertEqual(Transcripts.cwd(of: file), "/w")
    }

    func testNoControlCharactersReachTheTerminal() {
        XCTAssertEqual(Transcripts.printable("a\u{1b}[2Jb\u{7}c\u{9b}d\te\nf"), "a [2Jb c d e\nf")
        XCTAssertEqual(Transcripts.printable("שלום é 👩‍👩‍👧"), "שלום é 👩‍👩‍👧")
    }

    func testADamagedLineHidesOnlyItself() throws {
        EventLog.append(HopperEvent(type: "run", session: "s", to: "a"), paths)
        Alerts.append(AlertRecord(id: "1", ts: "t", kind: "noRoom", profile: "a", title: "x", body: "y", mac: true, ntfy: false), paths)
        for url in [paths.events, paths.alerts] {
            let h = try FileHandle(forWritingTo: url)
            try h.seekToEnd()
            try h.write(contentsOf: Data([0x7b, 0xff, 0xfe, 0xc3, 0x0a]))
            try h.close()
        }
        EventLog.append(HopperEvent(type: "switch", session: "s", to: "b"), paths)
        Alerts.append(AlertRecord(id: "2", ts: "t", kind: "noRoom", profile: "a", title: "x", body: "y", mac: true, ntfy: false), paths)
        XCTAssertEqual(EventLog.read(paths).map(\.type), ["run", "switch"])
        XCTAssertEqual(Alerts.read(paths).map(\.id), ["1", "2"])
        EventLog.prune(paths, days: 90, now: Date(timeIntervalSinceNow: 200 * 86400))
        XCTAssertEqual(EventLog.read(paths).count, 0, "old entries go in spite of the damaged line")
    }
}
