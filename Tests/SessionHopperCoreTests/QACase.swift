// Keep in sync with Tests/SessionHopperIntegrationTests/QACase.swift
import Foundation
import XCTest

/// Base class of the switch QA suite: a result line per scenario ID, `knownBug` for open bugs.
class QACase: XCTestCase {
    /// "XFAIL" | "XPASS" | "SKIP", set by the helpers below.
    var qaMark: String?

    override func tearDown() {
        // Not hasSucceeded: corelibs returns false until the run stops.
        let failures = testRun?.totalFailureCount ?? 0
        // XPASS only when "expected failure did not occur" is the test's only failure; anything else failing is FAIL.
        QAResults.record(name, failures > 0 ? (qaMark == "XPASS" && failures == 1 ? "XPASS" : "FAIL") : (qaMark ?? "PASS"), failed: failures > 0)
    }

    func skipXFailOnLinux() throws {
        #if !os(macOS)
        qaMark = "SKIP"
        throw XCTSkip("known bug: XCTExpectFailure is Apple-only")
        #endif
    }

    func slowOnly() throws {
        if ProcessInfo.processInfo.environment["ASH_QA_SLOW"] != "1" {
            qaMark = "SKIP"
            throw XCTSkip("slow tier")
        }
    }

    /// Strongest mark wins: HARNESS > XPASS > XFAIL.
    private func bump(_ mark: String) {
        let rank = ["XFAIL": 1, "XPASS": 2, "HARNESS": 3]
        if rank[mark, default: 0] > rank[qaMark ?? "", default: 0] { qaMark = mark }
    }

    /// Put only the asserts that encode the bug in here. Fails while the bug is open stay green (XFAIL); passing = XPASS (fails the test).
    func knownBug(_ id: String, _ ref: String, file: StaticString = #filePath, line: UInt = #line, _ asserts: () -> Void) {
        #if os(macOS)
        let f = BugFlags()
        let options = XCTExpectedFailure.Options()
        options.issueMatcher = { issue in
            if issue.compactDescription.contains("HARNESS:") { f.harness = true; return false }   // stays a real failure
            f.bug = true
            return true
        }
        XCTExpectFailure("\(id): \(ref)", options: options) { asserts() }
        bump(f.harness ? "HARNESS" : f.bug ? "XFAIL" : "XPASS")
        #else
        asserts()
        #endif
    }
}

#if os(macOS)
final class BugFlags: @unchecked Sendable { var bug = false; var harness = false }
#endif

enum QAResults {
    /// Appends `<ID> <RESULT> <name>` to `$ASH_QA_RESULTS`. One POSIX write, so parallel workers do not interleave lines.
    static func record(_ testName: String, _ result: String, failed: Bool) {
        guard let path = ProcessInfo.processInfo.environment["ASH_QA_RESULTS"], !path.isEmpty,
              let re = try? NSRegularExpression(pattern: "test_([A-Z]+)([0-9]+)_"),
              let m = re.firstMatch(in: testName, range: NSRange(testName.startIndex..., in: testName)),
              let a = Range(m.range(at: 1), in: testName), let b = Range(m.range(at: 2), in: testName) else { return }
        let line = "\(testName[a])-\(testName[b]) \(result) \(testName)\n"
        let fd = open(path, O_WRONLY | O_APPEND | O_CREAT, 0o644)
        guard fd >= 0 else { return }
        _ = line.withCString { write(fd, $0, strlen($0)) }
        close(fd)
    }
}
