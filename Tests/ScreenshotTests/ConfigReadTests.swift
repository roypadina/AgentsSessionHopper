import Foundation
import XCTest
@testable import AgentsSessionHopper
import SessionHopperCore

final class ConfigReadTests: XCTestCase {
    @MainActor
    func testAChoiceKeepsWhatWasSavedSinceTheLastRead() throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root) }
        let env = HopperEnvironment(home: root, stateDir: root, selfPath: "/unused")
        var config = HopperConfig()
        config.profiles = [Profile(name: "one", dir: root.appendingPathComponent("one").path, exportConfigDir: true)]
        try config.save(env.paths)
        let model = AppModel(env: env, autoRefresh: false)
        var warmup = WarmupSettings()
        warmup.cloudJobId = "trig_made_up"
        config.profiles[0].warmup = warmup
        try config.save(env.paths)
        model.setPriority("one", 3)
        let saved = HopperConfig.load(env.paths).profiles[0]
        XCTAssertEqual(saved.warmup?.cloudJobId, "trig_made_up")
        XCTAssertEqual(saved.priority, 3)
    }

    @MainActor
    func testUnreadableConfigAtLaunchAndAfterRepair() async throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root) }
        let env = HopperEnvironment(home: root, stateDir: root, selfPath: "/unused")
        let invalid = Data("{".utf8)
        try invalid.write(to: env.paths.config)
        let model = AppModel(env: env, autoRefresh: false)
        XCTAssertTrue(model.lastError?.contains("config.json cannot be read") == true)
        XCTAssertNil(model.usageSettings(), "An unreadable config must not supply default settings for a usage report")

        model.lastError = nil
        XCTAssertTrue(model.lastError?.contains("config.json cannot be read") == true)
        var repaired = HopperConfig()
        repaired.profiles = [Profile(name: "one", dir: root.appendingPathComponent("one").path, exportConfigDir: true)]
        try JSONEncoder().encode(repaired).write(to: env.paths.config)
        model.refresh()
        XCTAssertNil(model.lastError)
        XCTAssertEqual(model.usageSettings()?["planProfiles"], "1-2")

        try invalid.write(to: env.paths.config)
        model.refresh()
        XCTAssertTrue(model.lastError?.contains("config.json cannot be read") == true)
        XCTAssertNil(model.usageSettings(), "A read failure also blocks reporting from a cached config")
    }
}
