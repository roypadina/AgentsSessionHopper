import XCTest
@testable import SessionHopperCore

/// claude.ai limit resets read from Agents Monitor's usage cache (body shape recorded 2026-12-14, account data stripped).
final class LimitResetsTests: XCTestCase {
    let body = #"{"five_hour":{"utilization":12},"cedar_ember":{"next_grant_id":"g-6mo","grants":["#
        + #"{"id":"g","label":"New model launch: one Fable reset","resets_left":0,"usable_now":false,"ends_at":"2027-03-09T07:59:00+00:00"},"#
        + #"{"id":"g-6mo","label":"One more Fable reset at 6 months' tenure","resets_left":1,"usable_now":true,"paused":false,"ends_at":"2027-03-09T07:59:00+00:00"}]}}"#
    let now = ISO8601DateFormatter().date(from: "2026-12-14T07:00:00Z")!.timeIntervalSince1970
    /// The row shows the date in the user's locale ("Mar 9" or "9 Mar").
    func day(_ t: Double) -> String { Date(timeIntervalSince1970: t).formatted(.dateTime.month(.abbreviated).day()) }

    func testReadsTheProfilesCacheFileAndKeepsGrantsWithResetsLeft() throws {
        let home = FileManager.default.temporaryDirectory.appendingPathComponent("lr-\(UUID().uuidString)")
        defer { try? FileManager.default.removeItem(at: home) }
        let p = Profile(name: "claudroy", dir: home.appendingPathComponent(".claude-claudroy").path, exportConfigDir: true)
        let file = LimitResets.file(forDir: p.dir, home: home.path)
        XCTAssertEqual(file.lastPathComponent, ".claude-claudroy.usage.json")
        try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
        try JSONSerialization.data(withJSONObject: ["fetched_at": now, "body": body]).write(to: file)

        let grants = LimitResets.read(p, home: home.path, now: now + 60)
        XCTAssertEqual(grants.map(\.left), [1])
        XCTAssertEqual(LimitResets.read(p, home: home.path, now: now + LimitResets.maxAge), [], "an hour-old check is not shown")
        XCTAssertTrue(grants[0].usableNow)
        XCTAssertEqual(LimitResets.summary(grants, now: now), "1 limit reset · use by " + day(grants[0].expiresAt!))
    }

    func testNoCacheOrOldBodyOrGatewayIsNoResets() {
        let home = FileManager.default.temporaryDirectory.appendingPathComponent("lr-none").path
        XCTAssertEqual(LimitResets.read(Profile(name: "x", dir: "/nope/.claude", exportConfigDir: false), home: home, now: now), [])
        XCTAssertEqual(LimitResets.parse(Data(#"{"five_hour":{},"cedar_ember":null}"#.utf8)), [])
        XCTAssertEqual(LimitResets.parse(Data("not json".utf8)), [])
        XCTAssertEqual(LimitResets.read(Profile(name: "api", dir: "/p", exportConfigDir: false, kind: Gateway.anthropic, label: "k"), home: home, now: now), [])
    }

    func testSummaryDropsExpiredAndFlagsPaused() {
        let paused = LimitResets.Grant(label: "r", left: 2, expiresAt: now + 86400, usableNow: false)
        let expired = LimitResets.Grant(label: "old", left: 1, expiresAt: now - 1, usableNow: true)
        XCTAssertEqual(LimitResets.summary([expired, paused], now: now), "2 limit resets · use by \(day(now + 86400)) · not usable now")
        XCTAssertNil(LimitResets.summary([expired], now: now))
    }

    func testHintOnlyWhileAResetIsUsableNow() {
        let usable = LimitResets.Grant(label: "r", left: 1, expiresAt: now + 86400, usableNow: true)
        let paused = LimitResets.Grant(label: "p", left: 1, expiresAt: now + 86400, usableNow: false)
        let expired = LimitResets.Grant(label: "e", left: 1, expiresAt: now - 1, usableNow: true)
        XCTAssertEqual(LimitResets.hint([paused, usable], now: now), "Run /limit-reset in Claude Code on this profile")
        XCTAssertNil(LimitResets.hint([paused, expired], now: now))
        XCTAssertNil(LimitResets.hint([], now: now))
    }
}
