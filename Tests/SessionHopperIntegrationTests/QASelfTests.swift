import XCTest
@testable import SessionHopperCore

/// Proves the runner's PASS / XFAIL / XPASS / FAIL classification. ZZ-04 and ZZ-05 fail on purpose, so the class runs only
/// with ASH_QA_SELFTEST=1 (`ASH_QA_SELFTEST=1 Scripts/qa.sh fast --filter QASelfTests`: PASS, XFAIL, XPASS, FAIL, FAIL, exit 1).
final class QASelfTests: QACase {
    override func setUpWithError() throws {
        if ProcessInfo.processInfo.environment["ASH_QA_SELFTEST"] != "1" {
            QAResults.record(name, "SKIP", failed: false)   // tearDown may not run after a throwing setUp
            throw XCTSkip("runner self-test: set ASH_QA_SELFTEST=1")
        }
        try super.setUpWithError()
    }

    override func tearDown() {
        if h != nil { super.tearDown() }
    }

    func test_ZZ01_passes() {
        XCTAssertTrue(true)
    }

    func test_ZZ02_knownBugStillFailingIsXfail() throws {
        try skipXFailOnLinux()
        knownBug("ZZ-02", "self-test") { XCTAssertTrue(false, "the bug is still here") }
    }

    func test_ZZ03_knownBugFlippedIsXpass() throws {
        try skipXFailOnLinux()
        knownBug("ZZ-03", "self-test") { XCTAssertTrue(true) }
    }

    func test_ZZ04_failOutsideWrapperIsFail() {
        XCTFail("on purpose: a plain failure")
    }

    func test_ZZ05_harnessFailureInsideWrapperIsFail() {
        knownBug("ZZ-05", "self-test") { _ = h.must(false, "on purpose: setup broke inside the wrapper") }
    }

    /// The stub plays Claude Code's asyncRewake contract: a waiter that exits 2 starts one wake turn, the next Stop starts a new waiter.
    func test_ZZ06_aWaiterExitingTwoPlaysOneWakeTurn() throws {
        let hook = #"{"hooks":{"Stop":[{"hooks":[{"type":"command","command":"x hook --guard-wait","asyncRewake":true}]}]}}"#
        try h.scenario("""
            export SESSIONHOPPER_GUARD=1
            boot startup; prompt_as human "fix it"; echo "$LASTPID" > "$T/typed-id"; turn_ok; mark ready
            while [ ! -e "$T/finish" ]; do idle 1; done; exit 0
            """)
        let run = try h.start(["--settings", hook], extraEnv: ["SESSIONHOPPER_GUARD_POLL": "0.1"])
        guard h.must(h.waitFor("first Stop") { h.read("ready") != nil }, "the stub never reached its first Stop") else { return }
        let pool = h.sid
        guard h.must(h.waitFor("waiter registered") { h.sessionFiles(pool).contains("waiter") }, "the Stop started no waiter") else { return }
        try h.write("[sessionhopper] guard TEXT", "state/sessions/\(pool).wake")
        guard h.must(h.waitFor("wake turn") { h.read("wake-turn-1") != nil }, "no wake turn") else { return }
        XCTAssertEqual(h.read("wake-1.txt"), "[sessionhopper] guard TEXT", "the waiter's stderr is the wake text")
        XCTAssertEqual(h.sessionFiles(pool).contains("woke"), false, "the wake turn's prompt removed the claim")
        let tx = h.t.appendingPathComponent("home/.claude/projects/-w/\(pool).jsonl")
        let wakeID = try XCTUnwrap(h.read("wake-id-1")).trimmingCharacters(in: .whitespacesAndNewlines)
        XCTAssertEqual(Transcripts.promptOrigin(tx, promptId: wakeID), .taskNotification)
        XCTAssertEqual(Transcripts.promptOrigin(tx, promptId: try XCTUnwrap(h.read("typed-id")).trimmingCharacters(in: .whitespacesAndNewlines)), .human)
        XCTAssertEqual(GuardStore.read(h.env.paths.session(pool)).candidate?.promptId, try XCTUnwrap(h.read("typed-id")).trimmingCharacters(in: .whitespacesAndNewlines),
                       "the rewake prompt is not a candidate")
        XCTAssertTrue(h.hooks(1).filter { $0 == "Stop" }.count == 2, "the wake turn ended with its own Stop")
        XCTAssertTrue(h.waitFor("a third waiter (boot, Stop, the wake turn's Stop)") { (try? FileManager.default.contentsOfDirectory(atPath: h.t.path))?.filter { $0.hasPrefix("wkpid-") }.count == 3 })
        try h.write("", "finish")
        _ = h.wait(run)
    }
}
