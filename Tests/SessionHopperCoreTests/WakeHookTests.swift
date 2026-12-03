import XCTest
@testable import SessionHopperCore

final class WakeHookTests: XCTestCase {
    let sb = Sandbox()

    func testOnWakeRunsTheCommandWithTheWakeEvent() throws {
        let paths = sb.env().paths
        let out = sb.root.appendingPathComponent("wake.log")
        EventLog.wake(paths) // no config, no command: nothing to run
        var c = HopperConfig()
        c.onWake = "echo \"$SESSIONHOPPER_EVENT\" > '\(out.path)'"
        try c.save(paths)
        XCTAssertEqual(HopperConfig.load(paths).onWake, c.onWake, "saved and loaded back")
        EventLog.wake(paths)
        let deadline = Date().addingTimeInterval(5)
        while FileIO.readString(out) != "wake\n", Date() < deadline { Thread.sleep(forTimeInterval: 0.05) }
        XCTAssertEqual(FileIO.readString(out), "wake\n")
    }
}
