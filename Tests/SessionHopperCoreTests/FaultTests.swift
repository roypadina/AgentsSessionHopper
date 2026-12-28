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
}
