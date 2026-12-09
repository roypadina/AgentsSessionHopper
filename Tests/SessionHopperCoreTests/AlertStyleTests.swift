import XCTest
@testable import SessionHopperCore

final class AlertStyleTests: XCTestCase {
    func test_defaultLadder() {
        let c = HopperConfig()
        XCTAssertEqual(c.alertStyle(for: "switch"), .handoff)
        XCTAssertEqual(c.alertStyle(for: "warmup"), .island)
        XCTAssertEqual(c.alertStyle(for: "paid"), .capsule)
        XCTAssertEqual(c.alertStyle(for: "usage-warning"), .handoff)
        XCTAssertEqual(c.alertStyle(for: "usage-critical"), .handoff)
        XCTAssertEqual(c.alertStyle(for: "no-room"), .handoff)
        XCTAssertEqual(c.alertStyle(for: "test"), .handoff)
        XCTAssertEqual(c.alertStyle(for: "bogus"), .handoff)
    }

    func test_questionKind() {
        XCTAssertEqual(AlertKind.forQuestion(reason: "threshold", hasTarget: true), .usageWarning)
        XCTAssertEqual(AlertKind.forQuestion(reason: "limit", hasTarget: true), .usageCritical)
        XCTAssertEqual(AlertKind.forQuestion(reason: "login", hasTarget: true), .usageCritical)
        XCTAssertEqual(AlertKind.forQuestion(reason: "threshold", hasTarget: false), .noRoom)
        XCTAssertEqual(AlertKind.forQuestion(reason: "limit", hasTarget: false), .noRoom)
    }

    private func load(_ json: String) -> HopperConfig {
        let box = Sandbox()
        let env = box.env()
        try! FileManager.default.createDirectory(at: env.paths.root, withIntermediateDirectories: true)
        try! json.write(to: env.paths.config, atomically: true, encoding: .utf8)
        return HopperConfig.load(env.paths)
    }

    func test_oldConfigLoadsWithLadder() {
        let c = load(#"{"profiles":[{"name":"a","dir":"/a","exportConfigDir":true}]}"#)
        XCTAssertEqual(c.profiles.map(\.name), ["a"])
        XCTAssertEqual(c.alertStyles, [:])
        XCTAssertEqual(c.alertStyle(for: "usage-warning"), .handoff)
    }

    func test_wrongTypeKeepsProfiles() {
        let c = load(#"{"profiles":[{"name":"a","dir":"/a","exportConfigDir":true}],"alertStyles":"island"}"#)
        XCTAssertEqual(c.profiles.map(\.name), ["a"])
        XCTAssertEqual(c.alertStyles, [:])
    }

    func test_unknownValuesFallBack() {
        let c = load(#"{"alertStyles":{"usage-warning":"hairline","no-room":"classic","bogus":"capsule"}}"#)
        XCTAssertEqual(c.alertStyle(for: "usage-warning"), .hairline)
        XCTAssertEqual(c.alertStyle(for: "no-room"), .handoff)
        XCTAssertEqual(c.alertStyle(for: "switch"), .handoff)
    }

    func test_roundTripAsObject() throws {
        let box = Sandbox()
        let env = box.env()
        var c = HopperConfig()
        c.alertStyles = ["switch": "hairline"]
        try c.save(env.paths)
        XCTAssertEqual(HopperConfig.load(env.paths).alertStyle(for: "switch"), .hairline)
        let obj = try JSONSerialization.jsonObject(with: Data(contentsOf: env.paths.config)) as? [String: Any]
        XCTAssertEqual(obj?["alertStyles"] as? [String: String], ["switch": "hairline"])
    }
}
