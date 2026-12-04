import XCTest
@testable import SessionHopperCore

final class SuggestionGroupTests: XCTestCase {
    func session(_ id: String, _ sug: Suggestion?) -> LiveSession {
        LiveSession(record: SessionRecord(session: id, resume: id, pid: 1, child: 2, profile: sug?.from ?? "x", cwd: "/c/\(id)", started: id),
                    busy: false, held: false, pending: nil, suggestion: sug, waitingUntil: nil)
    }

    func testOneCardPerProfileAndQuestion() {
        let near = { (pct: Double) in Suggestion(from: "work", to: "personal", percent: pct, reason: "threshold") }
        var dismissed = near(99)
        dismissed.dismissed = true
        let snap = HopperSnapshot(config: HopperConfig(), limits: [:], sessions: [
            session("1", near(90)), session("2", near(100)), session("3", near(100)),
            session("4", Suggestion(from: "work", to: nil, percent: 100, reason: "limit")),
            session("5", Suggestion(from: "spare", to: "personal", percent: 92, reason: "threshold")),
            session("6", dismissed), session("7", nil),
        ], events: [], now: 0)
        let g = snap.attentionGroups
        XCTAssertEqual(g.map(\.sessions.count), [3, 1, 1])
        XCTAssertEqual(g[0].suggestion.percent, 100, "the fullest of the group")
        XCTAssertEqual(g[0].id, "work|threshold|personal")
    }
}
