import XCTest
@testable import SessionHopperCore

final class LaunchMenuTests: XCTestCase {
    let names = ["work", "personal"]

    func testParse() {
        XCTAssertEqual(LaunchMenu.parse("", profiles: names, canWait: true), .wait)
        XCTAssertNil(LaunchMenu.parse("", profiles: names, canWait: false), "nothing to wait for")
        XCTAssertEqual(LaunchMenu.parse(" W\n", profiles: names, canWait: true), .wait)
        XCTAssertEqual(LaunchMenu.parse("2", profiles: names, canWait: true), .force("personal"))
        XCTAssertEqual(LaunchMenu.parse("Work", profiles: names, canWait: false), .force("work"))
        XCTAssertEqual(LaunchMenu.parse("q", profiles: names, canWait: true), .quit)
        XCTAssertNil(LaunchMenu.parse("3", profiles: names, canWait: true))
        XCTAssertNil(LaunchMenu.parse("0", profiles: names, canWait: true))
    }

    func testLines() {
        let l = LaunchMenu.lines([("work", "5h 99%")], waitLine: nil)
        XCTAssertFalse(l.contains { $0.contains("  w  ") }, "no wait line without a known reset")
        XCTAssertTrue(l.contains { $0.contains("1  start on work anyway") && $0.contains("5h 99%") })
        XCTAssertTrue(LaunchMenu.lines([], waitLine: "wait").contains { $0.contains("  w  wait") })
    }
}
