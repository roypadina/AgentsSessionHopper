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

    func testOnWakeDropsTheSessionTheAppWasOpenedFrom() throws {
        let paths = sb.env().paths
        let out = sb.root.appendingPathComponent("wake-env.log")
        setenv("ZMX_SESSION", "S1-P1-G1", 1); setenv("GHOSTEX_GLOBAL_SESSION_REF", "S1:P1:G1", 1)
        defer { unsetenv("ZMX_SESSION"); unsetenv("GHOSTEX_GLOBAL_SESSION_REF") }
        var c = HopperConfig()
        c.onWake = "env > '\(out.path).tmp' && mv '\(out.path).tmp' '\(out.path)'"
        try c.save(paths)
        EventLog.wake(paths)
        let deadline = Date().addingTimeInterval(5)
        while FileIO.readString(out) == nil, Date() < deadline { Thread.sleep(forTimeInterval: 0.05) }
        let env = try XCTUnwrap(FileIO.readString(out))
        XCTAssertTrue(env.contains("SESSIONHOPPER_EVENT=wake"))
        XCTAssertTrue(env.contains("HOME="))
        XCTAssertFalse(env.contains("ZMX_SESSION")) // no message: env holds token values
        XCTAssertFalse(env.contains("GHOSTEX_")) // no message: env holds token values
    }
}
