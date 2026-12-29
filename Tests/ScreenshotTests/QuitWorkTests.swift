import AppKit
import XCTest
@testable import AgentsSessionHopper
import SessionHopperCore

@MainActor
final class QuitWorkTests: XCTestCase {
    func testQuitWaitsForProfileFileWritePastDeadline() async throws {
        let model = try fixture(script: "exit 0")
        defer { try? FileManager.default.removeItem(at: model.env.home) }
        let gate = DispatchSemaphore(value: 0)
        let write = Task { try await model.writeProfileFile { _ in gate.wait() } }
        try await waitUntil { model.profileFileWriting }
        var replied = false
        XCTAssertEqual(model.requestTermination(wait: 0.01, drain: 0.01) { replied = true }, .terminateLater)
        try await Task.sleep(for: .milliseconds(100))
        XCTAssertFalse(replied)
        gate.signal()
        waitInModalRunLoop { replied }
        try await write.value
        XCTAssertFalse(model.profileFileWriting)
    }

    private func fixture(script: String, savedJob: Bool = false) throws -> AppModel {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        let claude = root.appendingPathComponent("claude")
        try ("#!/bin/sh\n" + script).write(to: claude, atomically: true, encoding: .utf8)
        try FileManager.default.setAttributes([.posixPermissions: 0o700], ofItemAtPath: claude.path)
        let env = HopperEnvironment(home: root, stateDir: root, claudeBin: claude.path, selfPath: "/unused",
                                    vars: ["HOME": root.path, "PATH": "/usr/bin:/bin", "DISABLE_UPDATES": "1"])
        var config = HopperConfig()
        config.profiles = ["one", "two"].map {
            Profile(name: $0, dir: root.appendingPathComponent($0).path, exportConfigDir: true,
                    keyFile: root.appendingPathComponent("missing-test-key").path)
        }
        if savedJob {
            var warmup = WarmupSettings()
            warmup.cloudJobId = "trig_old"
            config.profiles[0].warmup = warmup
        }
        try config.save(env.paths)
        return AppModel(env: env, autoRefresh: false)
    }

    func testQuitHasADelegateWhileCloudWorkIsActive() async throws {
        let model = try fixture(script: "exit 1\n")
        defer { try? FileManager.default.removeItem(at: model.env.home) }
        model.cloudJob("one", time: 360)
        XCTAssertTrue(model.cloudBusy.contains("one"))
        XCTAssertTrue(AppDelegate().responds(to: NSSelectorFromString("applicationShouldTerminate:")),
                      "AppKit otherwise exits immediately during cloud work")
        try await waitUntil { model.cloudBusy.isEmpty }
    }

    func testQuitHasADelegateWhileSkillInstallIsActive() async throws {
        let model = try fixture(script: "exit 0\n")
        defer { try? FileManager.default.removeItem(at: model.env.home) }
        model.checkPlugins(install: true)
        XCTAssertTrue(model.busy)
        XCTAssertTrue(AppDelegate().responds(to: NSSelectorFromString("applicationShouldTerminate:")),
                      "AppKit otherwise exits before all profiles are visited")
        try await waitUntil { !model.busy }
    }

    func testCloudCreateAndOffAreSavedBeforeReply() async throws {
        for turningOff in [false, true] {
            let call = turningOff
                ? #"{"action":"update","trigger_id":"trig_old"}"#
                : #"{"action":"create"}"#
            let model = try fixture(script: cloudReply(call) + "\n", savedJob: turningOff)
            defer { try? FileManager.default.removeItem(at: model.env.home) }
            var replies = 0
            var savedID: String?
            model.cloudJob("one", time: turningOff ? nil : 360)
            XCTAssertEqual(model.requestTermination {
                replies += 1
                savedID = HopperConfig.load(model.env.paths).profile(named: "one")?.warmup?.cloudJobId
            }, .terminateLater)
            XCTAssertEqual(model.requestTermination { XCTFail("The second quit must not replace the first reply") },
                           .terminateLater)
            waitInModalRunLoop { replies == 1 }
            XCTAssertEqual(savedID, turningOff ? nil : "trig_new")
            XCTAssertEqual(model.requestTermination { XCTFail("No work remains") }, .terminateNow)
        }
    }

    func testQuitWaitsForBothCloudOperations() async throws {
        let model = try fixture(script: cloudReply(#"{"action":"create"}"#) + "\n")
        defer { try? FileManager.default.removeItem(at: model.env.home) }
        model.cloudJob("one", time: 360)
        model.cloudJob("two", time: 420)
        var schedules: [String?]?
        XCTAssertEqual(model.requestTermination {
            schedules = HopperConfig.load(model.env.paths).profiles.map { $0.warmup?.scheduledTime }
        }, .terminateLater)
        try await waitUntil { schedules != nil }
        XCTAssertEqual(schedules, ["06:00", "07:00"])
    }

    func testQuitDeadlineDrainsKnownCloudResultAndRecordsUnknownResult() async throws {
        for known in [true, false] {
            let model = try fixture(script: (known ? cloudReply(#"{"action":"create"}"#) + "\n" : "") + """
                touch "$HOME/ready"
                exec /bin/sleep 4
                """)
            defer { try? FileManager.default.removeItem(at: model.env.home) }
            model.cloudJob("one", time: 360)
            try await waitUntil { FileManager.default.fileExists(atPath: model.env.home.appendingPathComponent("ready").path) }
            var replied = false
            XCTAssertEqual(model.requestTermination(wait: 0.05, drain: 1) { replied = true }, .terminateLater)
            try await waitUntil { replied }
            let savedID = HopperConfig.load(model.env.paths).profile(named: "one")?.warmup?.cloudJobId
            XCTAssertEqual(savedID, known ? "trig_new" : nil)
            let interruption = EventLog.read(model.env.paths, last: 10).first { $0.trigger == "cloud-interrupted" }
            XCTAssertEqual(interruption?.to, known ? nil : "one")
            if !known {
                let reopened = AppModel(env: model.env, autoRefresh: false)
                XCTAssertTrue(reopened.cloudErrors["one"]?.contains("Check claude.ai/code/routines") == true)
            }
        }
    }

    func testSkillReachesEachProfileBeforeReply() async throws {
        let model = try fixture(script: """
            case "$2" in
                list) test -f "$CLAUDE_CONFIG_DIR.installed" && echo '"agents-session-hopper@padina"'; exit 0 ;;
                install) touch "$CLAUDE_CONFIG_DIR.installed" ;;
            esac
            """)
        defer { try? FileManager.default.removeItem(at: model.env.home) }
        model.checkPlugins(install: true)
        var installed: [String: Bool]?
        XCTAssertEqual(model.requestTermination { installed = model.pluginState }, .terminateLater)
        try await waitUntil { installed != nil }
        XCTAssertEqual(installed, ["one": true, "two": true])
    }

    func testQuitDeadlineStopsStartingSkillSteps() async throws {
        let model = try fixture(script: """
            case "$2" in
                marketplace)
                    touch "$HOME/marketplace"
                    exec /bin/sleep 1
                    ;;
                install) touch "$CLAUDE_CONFIG_DIR.installed" ;;
            esac
            """)
        defer { try? FileManager.default.removeItem(at: model.env.home) }
        model.checkPlugins(install: true)
        try await waitUntil { FileManager.default.fileExists(atPath: model.env.home.appendingPathComponent("marketplace").path) }
        var replied = false
        XCTAssertEqual(model.requestTermination(wait: 0.05, drain: 0.15) { replied = true }, .terminateLater)
        waitInModalRunLoop { replied }
        XCTAssertTrue(model.busy, "The quit reply came before the active child ended")
        XCTAssertTrue(EventLog.read(model.env.paths, last: 10).contains { $0.type == "setup" })
        try await waitUntil { !model.busy }
        XCTAssertFalse(FileManager.default.fileExists(atPath: model.env.home.appendingPathComponent("one.installed").path))
        XCTAssertFalse(FileManager.default.fileExists(atPath: model.env.home.appendingPathComponent("two.installed").path))
    }

    private func cloudReply(_ input: String) -> String {
        #"""
        cat <<'EOF'
        {"type":"assistant","message":{"content":[{"type":"tool_use","id":"call","name":"RemoteTrigger","input":\#(input)}]}}
        {"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"call","content":"HTTP 200\n{\"trigger\":{\"id\":\"trig_new\"}}"}]}}
        EOF
        """#
    }

    private func waitInModalRunLoop(_ done: () -> Bool) {
        let end = Date().addingTimeInterval(5)
        while !done(), Date() < end {
            RunLoop.main.run(mode: .modalPanel, before: Date().addingTimeInterval(0.05))
        }
        XCTAssertTrue(done(), "The quit reply must arrive in AppKit's modal run loop")
    }

    private func waitUntil(_ done: () -> Bool) async throws {
        let clock = ContinuousClock()
        let end = clock.now + .seconds(5)
        while !done(), clock.now < end { try await Task.sleep(for: .milliseconds(10)) }
        XCTAssertTrue(done(), "Fake work did not finish")
    }
}
