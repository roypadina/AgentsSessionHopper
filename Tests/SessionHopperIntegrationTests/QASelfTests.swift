import XCTest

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
}
