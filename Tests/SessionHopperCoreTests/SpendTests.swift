import XCTest
@testable import SessionHopperCore

final class SpendTests: XCTestCase {
    func testKeyMatchByHint() {
        let keys: [(id: String, hint: String?)] = [("apikey_A", "sk-ant-api03-abc...wxyz"), ("apikey_B", nil), ("apikey_C", "sk-ant-api03-def...wxyz")]
        XCTAssertEqual(Spend.keyID(for: "sk-ant-api03-abcXXXXXXXXXXXXXXXwxyz", in: keys), "apikey_A")
        XCTAssertNil(Spend.keyID(for: "sk-ant-api03-zzzXXXXXXXXXXXXXXXwxyz", in: keys), "no hint fits")
        let twins = keys + [("apikey_D", "sk-ant-api03-abc...wxyz")]
        XCTAssertNil(Spend.keyID(for: "sk-ant-api03-abcXXXXXXXXXXXXXXXwxyz", in: twins), "two fit: never guess")
    }

    func testCostCentsAndUsagePriced() throws {
        let cost = try Spend.decodeCost(Data("""
        {"data":[{"group":{"api_key_id":"apikey_A"},"cost":{"currency":"USD","amount":"1234.5"}},
                 {"group":{"api_key_id":null},"cost":{"currency":"USD","amount":"100"}}],
         "has_more":true,"next_page":"page_X","data_refreshed_at":"2026-12-02T10:00:00Z"}
        """.utf8))
        XCTAssertEqual(cost.rows[0].key, "apikey_A")
        XCTAssertEqual(cost.rows[0].usd, 12.345, accuracy: 1e-9)
        XCTAssertNil(cost.rows[1].key)
        XCTAssertEqual(cost.next, "page_X")
        XCTAssertNotNil(cost.refreshedAt)

        let usage = try Spend.decodeUsage(Data("""
        {"data":[{"starting_at":"2026-12-02T10:00:00Z","ending_at":"2026-12-02T11:00:00Z","results":[
          {"api_key_id":"apikey_A","model":"claude-opus-5-5","speed":"standard","uncached_input_tokens":1000000,"output_tokens":1000000,
           "cache_read_input_tokens":0,"cache_creation":{"ephemeral_5m_input_tokens":0,"ephemeral_1h_input_tokens":0}},
          {"api_key_id":"apikey_A","model":"claude-opus-5-5","speed":"fast","uncached_input_tokens":1000000,"output_tokens":0}]}],
         "has_more":false,"next_page":null}
        """.utf8))
        XCTAssertEqual(usage.rows.map(\.usd), [24, 8], "1M in + 1M out at $4/$20; fast mode doubles")
        XCTAssertFalse(usage.hasMore)
    }

    func testSplitNeverTrustsTheLastDay() {
        let f = ISO8601DateFormatter()
        let now = f.date(from: "2026-12-02T20:30:00Z")!
        let start = Spend.windowStart(now: now)
        XCTAssertEqual(f.string(from: start), "2026-11-02T00:00:00Z")
        XCTAssertEqual(f.string(from: Spend.split(refreshedAt: f.date(from: "2026-12-02T17:04:11Z"), windowStart: start, now: now)), "2026-12-01T00:00:00Z")
        XCTAssertEqual(f.string(from: Spend.split(refreshedAt: f.date(from: "2026-11-30T09:40:00Z"), windowStart: start, now: now)), "2026-11-30T09:00:00Z")
        XCTAssertEqual(Spend.split(refreshedAt: nil, windowStart: start, now: now), start)
    }

    func testOpenRouterKeyAndText() throws {
        let u = try Spend.decodeOpenRouterKey(Data(#"{"data":{"label":"x","usage":40.5,"usage_daily":1.25,"usage_weekly":3,"usage_monthly":12.5,"limit":null}}"#.utf8))
        XCTAssertEqual(Spend.openRouterLine(day: u.day, month: u.month), Spend.Line(amount: "$12.50", period: "this month · $1.25 today"))
        XCTAssertEqual(Spend.anthropicLine(5504.712), Spend.Line(amount: "$5,504.71", period: "last 30 days"))
        XCTAssertThrowsError(try Spend.decodeOpenRouterKey(Data(#"{"error":{"code":401}}"#.utf8)))
    }
}
