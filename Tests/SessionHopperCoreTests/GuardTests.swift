import XCTest
@testable import SessionHopperCore

/// Idle guard, unit tier. Scenario IDs in the names: see docs/qa/switch-test-plan.md §2.20.
final class GuardTests: QACase {
    let sb = Sandbox()

    func testConfigDefaultsAndOldFileDecode() throws {
        let c = try JSONDecoder().decode(HopperConfig.self, from: Data(#"{"suggestThreshold":80}"#.utf8))
        XCTAssertTrue(c.idleGuard)
        XCTAssertEqual(c.guardIdleMinutes, 20)
        XCTAssertEqual(c.suggestThreshold, 80)
    }

    func testSaveRefusesIdleMinutesBelowTheFloor() throws {
        var c = HopperConfig()
        c.guardIdleMinutes = 1.5
        XCTAssertThrowsError(try c.save(sb.env().paths))
        c.guardIdleMinutes = 2
        c.idleGuard = false
        try c.save(sb.env().paths)
        let back = HopperConfig.load(sb.env().paths)
        XCTAssertEqual(back.guardIdleMinutes, 2)
        XCTAssertFalse(back.idleGuard)
    }

    func testGuardFilesSurviveARelaunchButWakeFilesDoNot() {
        let f = sb.env().paths.session("s")
        XCTAssertTrue(f.all.contains(f.guard))
        XCTAssertFalse(f.turnFiles.contains(f.guard))
        for u in [f.wake, f.woke, f.waiter] { XCTAssertTrue(f.turnFiles.contains(u)) }
    }
}
