import AppKit
import PadinaDesignSystem
import SwiftUI
import XCTest
@testable import AgentsSessionHopper
@testable import SessionHopperCore

@MainActor
final class CopyForAgentPopupTests: XCTestCase {
    func testActionableAlertsAndQuestionsHaveThePrompt() throws {
        let actionable: Set<AlertKind> = [.noRoom, .usageWarning, .usageCritical, .paid, .guardStuck, .memory]
        for kind in AlertKind.allCases {
            let record = Popups.sampleRecord(kind)
            let item = Popups.item(record, percent: 88, config: Popups.sampleConfig)
            XCTAssertEqual(item.canCopy, actionable.contains(kind), kind.rawValue)
            guard actionable.contains(kind) else { XCTAssertNil(item.agentPrompt); continue }
            let prompt = try XCTUnwrap(item.agentPrompt)
            XCTAssertTrue(prompt.contains("Details: \"\(record.body)\""), prompt)
            XCTAssertTrue(prompt.contains("sessionhopper alerts log"))
            XCTAssertFalse(prompt.contains("Signing in"))
            XCTAssertEqual(prompt.contains("Move, hold"), [.noRoom, .guardStuck, .memory].contains(kind))
        }
        let config = Popups.sampleConfig
        for reason in ["limit", "login", "paused", "threshold"] {
            let group = Popups.sampleGroup(reason: reason, folders: ["~/Code/app"])
            let item = Popups.item(group, config: config, tilde: { $0 })
            let prompt = try XCTUnwrap(item.agentPrompt)
            XCTAssertTrue(item.canCopy)
            XCTAssertTrue(prompt.contains("Details: \"Continue this conversation on Personal?\""))
            XCTAssertTrue(prompt.contains("Folders: \"~/Code/app\""))
            XCTAssertTrue(prompt.contains("Move, hold"))
            XCTAssertFalse(prompt.contains("alerts log"))
            XCTAssertEqual(prompt.contains("Signing in"), reason == "login")
        }
        for group in [Popups.sampleGroup(reason: Suggestion.better), Popups.sampleGroup(reason: "unknown")] {
            XCTAssertFalse(Popups.item(group, config: config, tilde: { $0 }).canCopy)
        }
        let test = AlertRecord(kind: "test", profile: "*", title: "Test alert", body: "Test")
        XCTAssertFalse(Popups.item(test, percent: nil).canCopy)
    }

    func testCopyLeavesPopupsAndActionsAlone() {
        let previousWrite = AgentCopy.write
        let previousPresent = AlertPanel.present
        var copied: [String] = []
        var answers: [PopupRole] = []
        AgentCopy.write = { copied.append($0) }
        AlertPanel.present = { _ in }
        var question = Popups.sample(.usageWarning)
        question.key = AlertPanel.previewKey + "|copy-question-test"
        var news = Popups.sample(.warmup)
        news.key = AlertPanel.previewKey + "|copy-news-test"
        defer {
            AlertPanel.dismiss(key: question.key)
            AlertPanel.dismiss(key: news.key)
            AgentCopy.write = previousWrite
            AlertPanel.present = previousPresent
        }
        AlertPanel.show(question, style: .handoff, sound: false, current: { question }) { answers.append($0) }
        AlertPanel.show(news, style: .island, sound: false) { answers.append($0) }
        let keys = AlertPanel.openKeys
        let activity = AlertPanel.lastActivity
        AlertPanel.act(key: question.key, role: AgentCopy.id)
        AlertPanel.act(key: news.key, role: AgentCopy.id)
        XCTAssertEqual(copied, [question.agentPrompt].compactMap { $0 })
        XCTAssertEqual(AlertPanel.openKeys, keys)
        XCTAssertEqual(AlertPanel.lastActivity, activity)
        XCTAssertTrue(answers.isEmpty)
    }

    func test_renderCopyForAgent() throws {
        guard let output = ProcessInfo.processInfo.environment["ASH_COPY_RENDER_DIR"] else { throw XCTSkip("dev-only") }
        let dir = URL(fileURLWithPath: output)
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        PDApp.icon = NSImage(contentsOf: PopupRenderTests.repo.appendingPathComponent("Assets/icons/AppIcon-1024.png"))
        let item = try XCTUnwrap(PopupRenderTests.samples.last?.item)
        var content = item.content
        content.canSnooze = true
        for dark in [false, true] {
            let appearance = dark ? "dark" : "light"
            for shape in PopupShape.allCases {
                for copied in [false, true] {
                    let view = PopupView(content: content, shape: shape, expanded: true, showCopied: copied, onAction: { _ in })
                        .environment(\.pdTheme, Look.theme)
                    let name = "\(shape.rawValue)-\(copied ? "copied" : "copy")-\(appearance).png"
                    try PopupRenderTests.png(view, size: shape.panelSize(content), to: dir.appendingPathComponent(name), dark: dark)
                }
            }
            let closed = PopupView(content: content, shape: .capsule, onAction: { _ in }).environment(\.pdTheme, Look.theme)
            try PopupRenderTests.png(closed, size: PopupShape.capsule.panelSize(content),
                                    to: dir.appendingPathComponent("capsule-menu-\(appearance).png"), dark: dark)
            let block = BlockModel()
            block.rows = Array(PopupTests.rows(3).reversed()).map { row in
                var row = row
                row.content.canSnooze = true
                return row
            }
            if let row = block.rows.first(where: { !$0.urgent }) { block.state.toggle(row) }
            let group = AlertBlockContent(model: block) { _, _ in }
            try PopupRenderTests.png(group, size: CGSize(width: PopupBlockLayout.width, height: block.height),
                                    to: dir.appendingPathComponent("group-\(appearance).png"), dark: dark)
            let page = try XCTUnwrap(GuideApp.news.first { $0.id == "copy-for-agent" })
            let guide = VStack(spacing: 8) {
                GuideText(page: page, label: GuidePageLabel(badge: "New"), isNews: true)
                    .frame(width: GuideText.area.width, alignment: .leading)
                GuidePicture(art: page.art)
            }.padding().frame(maxWidth: .infinity, maxHeight: .infinity)
                .background(Color(nsColor: .windowBackgroundColor))
            try PopupRenderTests.png(guide, size: CGSize(width: 560, height: 430),
                                    to: dir.appendingPathComponent("whats-new-\(appearance).png"), dark: dark)
        }
    }
}
