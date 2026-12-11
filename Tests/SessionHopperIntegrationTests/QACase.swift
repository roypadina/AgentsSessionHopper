// Keep in sync with Tests/SessionHopperCoreTests/QACase.swift
import Foundation
import XCTest

/// Why a relaunch carries a prompt (docs/qa, "Resumed the work").
enum ResumeReason { case cut, limit, login, apiError, windDown, schedules, any }

/// Base class of the switch QA suite: one sandbox per test, a result line per scenario ID, `knownBug` for open bugs.
class QACase: XCTestCase {
    var h: Harness!
    /// "XFAIL" | "XPASS" | "SKIP", set by the helpers below.
    var qaMark: String?

    override func setUpWithError() throws { h = try Harness() }

    override func tearDown() {
        if let lost = h.read("sync-lost") { XCTFail("HARNESS: stub lost sync: \(lost)") }
        // Not hasSucceeded: corelibs returns false until the run stops.
        let failures = testRun?.totalFailureCount ?? 0
        // XPASS only when "expected failure did not occur" is the test's only failure; anything else failing is FAIL.
        QAResults.record(name, failures > 0 ? (qaMark == "XPASS" && failures == 1 ? "XPASS" : "FAIL") : (qaMark ?? "PASS"), failed: failures > 0)
        h.cleanup()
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

    /// QA plan 3.1: launch `n` was asked to resume with the right prompt, a turn started, nothing is stalled.
    func assertResumed(_ n: Int, _ why: ResumeReason = .any, session: String? = nil, resumeID: String? = nil,
                       jobs: [String] = [], crons: [String] = [], file: StaticString = #filePath, line: UInt = #line) {
        let s = session ?? h.sid
        let s8 = String(s.prefix(8))
        guard let argv = h.argv(n, session: s) else { XCTFail("launch \(n) of \(s8) never started", file: file, line: line); return }
        let i = argv.firstIndex(of: "--resume")
        XCTAssertTrue(i.map { $0 + 1 < argv.count && argv[$0 + 1] == (resumeID ?? s) } ?? false, "launch \(n) has no --resume <id>: \(argv)", file: file, line: line)
        let prompts = argv.filter { $0.hasPrefix(QA.promptPrefix) }
        XCTAssertEqual(prompts.count, 1, "launch \(n) needs exactly one [sessionhopper] prompt", file: file, line: line)
        XCTAssertEqual(argv.last, prompts.first, "the prompt must be the last argument", file: file, line: line)
        let p = prompts.first ?? ""
        let markers: [String: Bool] = [
            QA.cutMarker: why == .cut, QA.limitMarker: why == .limit, QA.loginMarker: why == .login
        ]
        switch why {
        case .cut, .limit, .login:
            XCTAssertTrue(p.contains(markers.first { $0.value }!.key), "prompt lacks the \(why) wording: \(p.prefix(200))", file: file, line: line)
        case .apiError:
            XCTAssertFalse(p.contains(QA.limitMarker) || p.contains(QA.loginMarker), "api error prompt names a limit/login: \(p.prefix(200))", file: file, line: line)
        case .windDown, .schedules:
            XCTAssertFalse(p.contains(QA.cutMarker) || p.contains(QA.redoMarker), "wind-down prompt claims a cut: \(p.prefix(200))", file: file, line: line)
            if why == .schedules { XCTAssertTrue(p.contains(QA.cronsHeader), "no schedules block: \(p.prefix(200))", file: file, line: line) }
        case .any: break
        }
        for x in jobs + crons { XCTAssertTrue(p.contains(x), "prompt does not list \(x)", file: file, line: line) }
        for ph in ["{reason}", "{jobs}", "{crons}", "{from}", "{to}"] { XCTAssertFalse(p.contains(ph), "placeholder \(ph) left in the prompt", file: file, line: line) }
        XCTAssertTrue(h.hooks(n, session: s).contains("UserPromptSubmit"), "launch \(n) never submitted the prompt", file: file, line: line)
        XCTAssertNotNil(h.read("submitted-\(s8)-\(n)"), "the engine never saw launch \(n)'s turn start (no busy file)", file: file, line: line)
        XCTAssertTrue(h.events(QA.evStalled, session: s).isEmpty, "session reported stalled", file: file, line: line)
    }

    /// The relaunch resumes without any prompt and starts no turn.
    func assertSilent(_ n: Int, session: String? = nil, file: StaticString = #filePath, line: UInt = #line) {
        let s = session ?? h.sid
        guard let argv = h.argv(n, session: s) else { XCTFail("launch \(n) of \(s.prefix(8)) never started", file: file, line: line); return }
        XCTAssertFalse(argv.contains { $0.hasPrefix("[sessionhopper]") }, "launch \(n) carries a prompt: \(argv.last ?? "")", file: file, line: line)
        XCTAssertNil(h.read("submitted-\(s.prefix(8))-\(n)"), "launch \(n) started a turn", file: file, line: line)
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
