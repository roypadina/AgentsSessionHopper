import XCTest
@testable import SessionHopperCore

final class CopyForAgentCLITests: XCTestCase {
    /// The commands a copied prompt names exist and only read.
    func testPromptCommandsRun() throws {
        let h = try Harness()
        defer { h.cleanup() }
        let prompt = CopyForAgent.prompt(title: "Work is stuck", detail: "Test", time: "today at 14:00", profileNames: [], alert: true,
                                         needsConsent: true, topic: nil, cliPath: "/fake/sessionhopper")
        let commands = prompt.split(separator: "\n").filter { $0.hasPrefix("sessionhopper ") }
        XCTAssertEqual(commands.count, 2)
        for command in commands {
            let result = try h.run(command.split(separator: " ").dropFirst().map(String.init))
            XCTAssertEqual(result.code, 0, result.stderr)
        }
        XCTAssertEqual(h.launches, [])
    }
}
