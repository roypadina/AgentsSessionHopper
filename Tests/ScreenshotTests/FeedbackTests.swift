import AppKit
import SwiftUI
import XCTest
@testable import AgentsSessionHopper
@testable import SessionHopperCore

@MainActor
final class FeedbackPromptTests: XCTestCase {
    private let day: TimeInterval = 86400
    private let install = Date(timeIntervalSince1970: 1_800_000_000)

    private func may(_ s: FeedbackPromptState, days: Double, uses: Int = 20, other: Date? = nil) -> Bool {
        s.mayAsk(now: install.addingTimeInterval(days * day), installDate: install, uses: uses, otherCardShownAt: other)
    }

    func testFirstAskNeedsSevenDaysAndTenHops() {
        let s = FeedbackPromptState()
        XCTAssertFalse(may(s, days: 6.9))
        XCTAssertFalse(may(s, days: 8, uses: 9))
        XCTAssertTrue(may(s, days: 7, uses: 10))
    }

    func testSentBugHoldsTipAskUntilNewVersionOrThirtyDays() throws {
        var s = FeedbackPromptState()
        XCTAssertFalse(s.holdsSupportAsk(now: install, appVersion: "1.29.0"))
        s.recordBugSent(now: install, appVersion: "1.29.0")
        XCTAssertTrue(s.holdsSupportAsk(now: install.addingTimeInterval(29 * day), appVersion: "1.29.0"))
        XCTAssertFalse(s.holdsSupportAsk(now: install.addingTimeInterval(30 * day), appVersion: "1.29.0"))
        XCTAssertFalse(s.holdsSupportAsk(now: install.addingTimeInterval(day), appVersion: "1.29.1"))
        let decoded = try JSONDecoder().decode(FeedbackPromptState.self, from: JSONEncoder().encode(s))
        XCTAssertEqual(decoded, s)
        XCTAssertNil(try JSONDecoder().decode(FeedbackPromptState.self, from: Data("{}".utf8)).bugSentAt)
    }

    func testSixtyDaysBetweenAsksAndQuietAfterAnswers() {
        var s = FeedbackPromptState()
        let shown = install.addingTimeInterval(8 * day)
        s.recordShown(shown)
        s.record(.notNow, now: shown)
        XCTAssertFalse(may(s, days: 8 + 59))
        XCTAssertTrue(may(s, days: 8 + 60))
        s.record(.report(.bug), now: shown)
        XCTAssertFalse(may(s, days: 8 + 119))
        XCTAssertTrue(may(s, days: 8 + 120))
    }

    func testNeverIsForeverAndThreeAsksPerInstall() {
        var s = FeedbackPromptState()
        s.record(.never, now: install)
        XCTAssertFalse(may(s, days: 5000))
        s = FeedbackPromptState()
        for i in 0..<3 { s.recordShown(install.addingTimeInterval(Double(10 + i * 100) * day)) }
        XCTAssertFalse(may(s, days: 1000))
    }

    /// The two cards: the feedback card goes first, and neither shows within 14 days of the other.
    func testFourteenDaysAwayFromTheKofiCard() {
        let tip = install.addingTimeInterval(10 * day)
        XCTAssertFalse(may(FeedbackPromptState(), days: 23.9, other: tip))
        XCTAssertTrue(may(FeedbackPromptState(), days: 24, other: tip))
        var kofi = SupportPromptState()  // with enough hops and days both could ask: the feedback card is asked first
        let feedbackShown = install.addingTimeInterval(20 * day)
        XCTAssertTrue(kofi.mayAsk(now: feedbackShown, installDate: install, hops: 30, appVersion: "1.29.0"))
        XCTAssertTrue(may(FeedbackPromptState(), days: 20, uses: 30, other: kofi.shownAt.max()))
        kofi.recordShown(feedbackShown)
        XCTAssertFalse(may(FeedbackPromptState(), days: 20 + 13.9, other: kofi.shownAt.max()))
    }

    func testGitHubFallbackUsesTheRealIssueFormFields() throws {
        // The fallback prefills the fields of .github/ISSUE_TEMPLATE; a renamed id would silently stop prefilling.
        let dir = PopupRenderTests.repo.appendingPathComponent(".github/ISSUE_TEMPLATE")
        let bug = try String(contentsOf: dir.appendingPathComponent("bug_report.yml"), encoding: .utf8)
        let feature = try String(contentsOf: dir.appendingPathComponent("feature_request.yml"), encoding: .utf8)
        let app = FeedbackApp(name: "AgentsSessionHopper", slug: "agentssessionhopper", repo: "roypadina/AgentsSessionHopper")
        XCTAssertTrue(bug.contains("id: \(app.bugField)"))
        XCTAssertTrue(feature.contains("id: \(app.featureField)"))
        let url = FeedbackClient.githubURL(app, kind: .feature, title: "Zoom & Meet", details: "x", diagnostics: ["v1"])
        let items = try XCTUnwrap(URLComponents(url: url, resolvingAgainstBaseURL: false)?.queryItems)
        XCTAssertEqual(items.first { $0.name == "template" }?.value, "feature_request.yml")
        XCTAssertEqual(items.first { $0.name == "title" }?.value, "Zoom & Meet")
        XCTAssertEqual(items.first { $0.name == "problem" }?.value, "x\n\nv1")
    }

    func testGitHubFallbackStaysShortForHebrewAndEmoji() {
        let app = FeedbackApp(name: "AgentsSessionHopper", slug: "agentssessionhopper", repo: "roypadina/AgentsSessionHopper")
        let url = FeedbackClient.githubURL(app, kind: .bug, title: "באג", details: String(repeating: "מעבר 🔔 ", count: 600), diagnostics: ["v1"])
        XCTAssertLessThanOrEqual(url.absoluteString.utf8.count, 6000)
        XCTAssertTrue(url.absoluteString.contains("what-happened="))
    }
}

@MainActor
final class UsageDataTests: XCTestCase {
    func testNeverSendsOrCountsUnderXCTest() {
        XCTAssertTrue(UsageData.blocked)
    }

    /// The report is the whole list of what is ever sent: this pins its keys and the settings snapshot's values.
    func testReportHoldsOnlyTheDocumentedKeys() throws {
        var c = HopperConfig()
        c.profiles = [Profile(name: "secret-work-account", dir: "/Users/someone/.claude-secret", exportConfigDir: true, label: "Private label"),
                      Profile(name: "key", dir: "/Users/someone/.claude-key", exportConfigDir: false, kind: "openrouter",
                              keyFile: "/Users/someone/openrouter.key", baseURL: "https://gateway.example.org")]
        c.alerts.ntfyServer = "https://ntfy.example.org"
        c.alerts.ntfyTopic = "secret-topic"
        c.continuePrompt = "private prompt text"
        c.sessionRules = "private rules text"
        c.onSwitch = "/Users/someone/bin/private-hook"
        c.onWake = "echo wake"
        c.mcpStore = "/Users/someone/private-store"
        c.gatewayUse = "my own value"
        let settings = UsageSettings.snapshot(c)
        let report = UsageData.report(installDate: Date(timeIntervalSinceNow: -10 * 86400), settings: settings,
                                      counts: ["hops": 3], now: Date())
        XCTAssertEqual(Set(report.keys), ["app", "install", "day", "version", "build", "os", "arch", "lang",
                                          "installAge", "settings", "counts", "otherApps"])
        XCTAssertEqual(Set(settings.keys), ["planProfiles", "keyProfiles", "autoMove", "parkBeforePaid", "moveNowAtHard", "waitForReset",
                                            "gatewayUse", "defaultThresholds", "extraUsage", "customPriorities", "pausedProfile",
                                            "phoneAlerts", "warmup", "popupStyles", "continuePrompt", "sessionRules", "onSwitchCommand",
                                            "onWakeCommand", "sharedMcpStore", "idleGuard", "guardIdle", "weeklyHoldFrom",
                                            "weeklyHoldOwn", "ownThresholds", "extraPrioritySet", "warmupMode", "warmupDelivery",
                                            "warmupFollow", "warmupPreview", "warmupKeepAwake", "warmupMax", "warmupLead", "warmupOwn",
                                            "warmupCloud", "alertRules", "alertNtfyKinds", "alertMacOff", "profileLabels", "shareMcp",
                                            "sharePlugins", "keyOpenRouter", "keyAnthropic", "keyGateway", "styleSwitched",
                                            "styleNoRoom", "styleUsageWarning", "styleUsageCritical", "stylePaid", "styleWarmup",
                                            "styleGuardStuck", "styleMemory"])
        XCTAssertEqual(settings["gatewayUse"], "other")
        XCTAssertEqual(settings["planProfiles"], "1-2")
        XCTAssertEqual(settings["phoneAlerts"], "true")
        XCTAssertEqual(report["installAge"] as? String, "8-30")
        let text = String(data: try JSONSerialization.data(withJSONObject: report), encoding: .utf8)!
        for secret in ["secret-work", "Private", "someone", "example.org", "secret-topic", "private", "echo wake", "openrouter.key"] {
            XCTAssertFalse(text.contains(secret), "\(secret) must never be in the report")
        }
        XCTAssertTrue(settings.values.allSatisfy { $0.count <= 12 }, "settings carry enums/bools/buckets only")
    }

    func testBuckets() {
        XCTAssertEqual(UsageData.bucket(0), "0")
        XCTAssertEqual(UsageData.bucket(4), "3-5")
        XCTAssertEqual(UsageData.bucket(50), "11+")
    }
}

@MainActor
final class FeedbackMenuTests: XCTestCase {
    func testFeedbackItemsAndOptionPreview() throws {
        let items = StatusMenu.shared.menu().items
        let bug = try XCTUnwrap(items.firstIndex { $0.title == "Report a Bug…" })
        XCTAssertEqual(items[bug + 1].title, "Show Feedback Prompt Now")
        XCTAssertTrue(items[bug + 1].isAlternate)
        XCTAssertEqual(items[bug + 1].keyEquivalentModifierMask, .option)
        XCTAssertEqual(items[bug + 2].title, "Request a Feature…")
    }

    /// Review renders of the feedback card and form (light + dark): `RENDER_FEEDBACK=1 swift test --filter FeedbackMenuTests`
    /// → build/feedback/*.png (gitignored).
    func testRenderFeedback() throws {
        try XCTSkipUnless(ProcessInfo.processInfo.environment["RENDER_FEEDBACK"] == "1", "dev-only")
        let dir = PopupRenderTests.repo.appendingPathComponent("build/feedback")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        let app = FeedbackApp(name: "AgentsSessionHopper", slug: "agentssessionhopper", repo: "roypadina/AgentsSessionHopper",
                              compiledEndpoint: "http://127.0.0.1:8787",
                              diagnostics: { ["Profiles: 3 plan, 1 pay-per-use", "Auto-move: off", "Phone alerts: on", "Warm-up: off"] },
                              supporterNote: "Tipped on Ko-fi? Add your Ko-fi name and your request goes to the front of my queue.")
        let colors = SupportPrompt.feedbackColors
        for dark in [false, true] {
            let mode = dark ? "dark" : "light"
            let png = { (view: AnyView, size: CGSize, name: String) in
                try PopupRenderTests.png(view, size: size, to: dir.appendingPathComponent("\(name)-\(mode).png"), dark: dark)
            }
            try png(AnyView(FeedbackCardView(appName: "AgentsSessionHopper", accent: colors.accent, onAccent: colors.onAccent)
                .background(Color(nsColor: .windowBackgroundColor))), CGSize(width: 396, height: 270), "card")
            for kind in FeedbackKind.allCases {
                let model = FeedbackFormModel(app: app, kind: kind)
                if kind == .bug { model.title = "Move stalled after a limit"; model.details = "The session stayed on the full account." }
                try png(AnyView(FeedbackForm(model: model).background(Color(nsColor: .windowBackgroundColor))), CGSize(width: 500, height: 520), "form-\(kind.rawValue)")
            }
            let sent = FeedbackFormModel(app: app, kind: .bug)
            sent.phase = .sent(42, URL(string: "https://github.com/roypadina/AgentsSessionHopper/issues/42")!)
            try png(AnyView(FeedbackForm(model: sent).background(Color(nsColor: .windowBackgroundColor))), CGSize(width: 500, height: 220), "form-sent")
        }
    }
}


final class UsageDataWelcomeTests: XCTestCase {
    @MainActor func testWelcomeHoldsSendChecksUntilCloseAndKeepsOptOut() async {
        _ = NSApplication.shared
        let window = NSWindow(contentRect: .zero, styleMask: [.titled], backing: .buffered, defer: false)
        window.isReleasedWhenClosed = false
        let defaults = UserDefaults.standard
        let keys = ["usageDataEnabled", "usageDataInstallID", "usageDataCounts", "usageDataSentDay",
                    UsageData.lastReportKey, "usageDataRunning"]
        let saved = keys.compactMap { key in defaults.object(forKey: key).map { (key, $0) } }
        let endpoint = UsageData.endpoint
        defer {
            UsageData.endpoint = endpoint
            for key in keys { defaults.removeObject(forKey: key) }
            for (key, value) in saved { defaults.set(value, forKey: key) }
        }

        var endpointChecks = 0
        UsageData.endpoint = { endpointChecks += 1; return "" }  // no relay can be reached
        UsageData.holdUntilClosed(window)
        UsageData.sendIfDue(installDate: nil, settings: [:])
        XCTAssertTrue(UsageData.awaitingWelcome)
        XCTAssertEqual(endpointChecks, 0)

        UsageData.enabled = false
        window.close()
        XCTAssertFalse(UsageData.awaitingWelcome)
        UsageData.sendIfDue(installDate: nil, settings: [:])
        XCTAssertGreaterThan(endpointChecks, 0)
        XCTAssertEqual(defaults.object(forKey: "usageDataEnabled") as? Bool, false)

        let reopened = NSWindow(contentRect: .zero, styleMask: [.titled], backing: .buffered, defer: false)
        reopened.isReleasedWhenClosed = false
        UsageData.holdUntilClosed(reopened)
        XCTAssertFalse(UsageData.enabled)
        reopened.close()
        XCTAssertFalse(UsageData.awaitingWelcome)
    }
}
