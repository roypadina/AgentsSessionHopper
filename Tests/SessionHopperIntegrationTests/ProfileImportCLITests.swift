import Foundation
import XCTest

final class ProfileImportCLITests: XCTestCase {
    func testExportPreviewApplyAndUndo() throws {
        let from = try Harness()
        defer { from.cleanup() }
        let to = try Harness()
        defer { to.cleanup() }
        let name = "transfer-" + UUID().uuidString.prefix(12).lowercased()
        let folder = ".claude-" + name
        try from.write("{}", "home/\(folder)/settings.json")
        XCTAssertEqual(try from.run(["profiles", "import"]).code, 0)
        XCTAssertEqual(try from.run(["profiles", "extra", name, "on"]).code, 0)
        XCTAssertEqual(try from.run(["profiles", "label", name, "Travel"]).code, 0)
        let exported = try from.run(["profiles", "export", "-"])
        XCTAssertEqual(exported.code, 0)
        XCTAssertTrue(exported.stdout.hasSuffix("}\n"))
        XCTAssertTrue(exported.stderr.contains("In the file"))
        XCTAssertTrue(exported.stderr.contains("Not in the file"))
        XCTAssertTrue(exported.stderr.contains(name))
        let json = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(exported.stdout.utf8)) as? [String: Any])
        XCTAssertEqual(json["app"] as? String, "AgentsSessionHopper")
        try to.write(exported.stdout, "profiles.json")
        let file = to.t.appendingPathComponent("profiles.json").path
        let before = try XCTUnwrap(to.read("state/config.json"))
        for flags in [["--dry-run"], []] {
            let preview = try to.run(["profiles", "import", file] + flags)
            XCTAssertEqual(preview.code, flags.isEmpty ? 1 : 0)
            XCTAssertTrue(preview.stdout.contains("Adds"))
            XCTAssertTrue(preview.stdout.contains("Changes"))
            XCTAssertTrue(preview.stdout.contains("Left out"))
            XCTAssertTrue(preview.stdout.contains("Stays"))
            XCTAssertTrue(preview.stdout.contains("'\(name)'"))
            XCTAssertEqual(to.read("state/config.json"), before)
            XCTAssertFalse(FileManager.default.fileExists(atPath: to.home.appendingPathComponent(folder).path))
        }
        let paidLine = "The file asks for paid extra usage."
        XCTAssertTrue(try to.run(["profiles", "import", file, "--dry-run"]).stdout.contains(paidLine + " It stays off"))
        let report = try to.run(["profiles", "import", file, "--dry-run", "--json"])
        XCTAssertEqual(report.code, 0, report.stderr)
        let facts = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(report.stdout.utf8)) as? [String: Any])
        XCTAssertEqual(facts["asksPaidUse"] as? Bool, true)
        XCTAssertEqual(facts["allowPaid"] as? Bool, false)
        XCTAssertEqual(try to.run(["profiles", "import", file, "--json"]).code, 1)
        XCTAssertEqual(to.read("state/config.json"), before)
        let result = try to.run(["profiles", "import", file, "--yes"])
        XCTAssertEqual(result.code, 0, result.stderr)
        XCTAssertTrue(result.stdout.contains("'\(name)' is signed in."))
        let after = try to.run(["profiles", "export", "-"])
        XCTAssertEqual(after.code, 0)
        XCTAssertTrue(after.stdout.contains("\"label\": \"Travel\""))
        XCTAssertFalse(after.stdout.contains("\"extraUsage\": true"))
        let again = try to.run(["profiles", "import", file])
        XCTAssertEqual(again.code, 0)
        XCTAssertTrue(again.stdout.contains("Nothing to import."))
        let undoPreview = try to.run(["profiles", "import", "--undo"])
        XCTAssertEqual(undoPreview.code, 1)
        XCTAssertTrue(undoPreview.stdout.contains("Its folder and sign-in stay"))
        XCTAssertEqual(try to.run(["profiles", "import", "--undo", "--yes"]).code, 0)
        XCTAssertEqual(to.read("state/config.json"), before)
        XCTAssertTrue(FileManager.default.fileExists(atPath: to.home.appendingPathComponent(folder + "/projects").path))
        let optedIn = try to.run(["profiles", "import", file, "--yes", "--allow-paid"])
        XCTAssertEqual(optedIn.code, 0, optedIn.stderr)
        XCTAssertTrue(try to.run(["profiles", "export", "-"]).stdout.contains("\"extraUsage\": true"))
        let changed = try XCTUnwrap(to.read("state/config.json"))
        try to.write(changed + "\n", "state/config.json")
        let refused = try to.run(["profiles", "import", "--undo", "--yes"])
        XCTAssertEqual(refused.code, 1)
        XCTAssertTrue(refused.stderr.contains("The settings have changed since the import."))
        XCTAssertEqual(to.read("state/config.json"), changed + "\n")
    }

    func testExistingExportAndUnknownArguments() throws {
        let h = try Harness()
        defer { h.cleanup() }
        let file = h.t.appendingPathComponent("profile list.json").path
        try h.write("keep this", "profile list.json")
        let refused = try h.run(["profiles", "export", file])
        XCTAssertEqual(refused.code, 1)
        XCTAssertEqual(h.read("profile list.json"), "keep this")
        XCTAssertEqual(try h.run(["profiles", "export", file, "--force"]).code, 0)
        XCTAssertEqual(h.read("profile list.json"), try h.run(["profiles", "export", "-"]).stdout)
        let config = h.read("state/config.json")
        for args in [["import", "--unknown"], ["import", file, "extra"], ["import", "--undo", "--dry-run"], ["export", file, "--yes"]] {
            XCTAssertEqual(try h.run(["profiles"] + args).code, 1)
        }
        XCTAssertEqual(h.read("state/config.json"), config)
    }

    func testDryRunLeavesOutClashingThresholdAndKeyRemovalRefusesConfiguredName() throws {
        let from = try Harness()
        defer { from.cleanup() }
        let to = try Harness()
        defer { to.cleanup() }
        let name = "limit-" + UUID().uuidString.prefix(12).lowercased()
        let config: [String: Any] = [
            "suggestThreshold": 70,
            "profiles": [["name": name, "dir": from.home.appendingPathComponent(".claude-" + name).path,
                          "exportConfigDir": true, "hardThreshold": 80.5]]
        ]
        let bytes = try JSONSerialization.data(withJSONObject: config)
        try from.write(String(decoding: bytes, as: UTF8.self), "state/config.json")
        let exported = try from.run(["profiles", "export", "-"])
        XCTAssertEqual(exported.code, 0, exported.stderr)
        try to.write(exported.stdout, "profiles.json")
        let file = to.t.appendingPathComponent("profiles.json").path
        let before = try XCTUnwrap(to.read("state/config.json"))
        for option in ["--dry-run", "--yes"] {
            let preview = try to.run(["profiles", "import", file, option])
            XCTAssertEqual(preview.code, 0, preview.stderr)
            XCTAssertTrue(preview.stdout.contains("'\(name)' was left out."))
            XCTAssertTrue(preview.stdout.contains("85%"))
            XCTAssertTrue(preview.stdout.contains("80.5%"))
            XCTAssertEqual(to.read("state/config.json"), before)
        }
        let removed = try from.run(["profiles", "key", name.uppercased(), "--remove"])
        XCTAssertEqual(removed.code, 1)
        XCTAssertTrue(removed.stderr.contains("still in the profile list"))
    }
}

extension ProfileImportCLITests {
    /// The file asks for paid extra usage for a profile that is already in the list: import changes nothing about it,
    /// so the preview must neither say paid use "stays off" when it is on here, nor point to --allow-paid when that does nothing.
    func testPaidUseWordsForAProfileThatIsAlreadyHere() throws {
        let h = try Harness()
        defer { h.cleanup() }
        XCTAssertEqual(try h.run(["profiles", "extra", "default", "on"]).code, 0)
        let file = h.t.appendingPathComponent("profiles.json").path
        XCTAssertEqual(try h.run(["profiles", "export", file]).code, 0)

        let on = try h.run(["profiles", "import", file, "--dry-run"]).stdout
        XCTAssertFalse(on.contains("It stays off"), "paid extra usage is on for 'default' here:\n\(on)")

        XCTAssertEqual(try h.run(["profiles", "extra", "default", "off"]).code, 0)
        let off = try h.run(["profiles", "import", file, "--dry-run"]).stdout
        let allowed = try h.run(["profiles", "import", file, "--dry-run", "--allow-paid"]).stdout
        XCTAssertTrue(off.contains("Nothing to import."))
        XCTAssertTrue(allowed.contains("Nothing to import."))
        XCTAssertFalse(off.contains("unless you add --allow-paid"), "--allow-paid changes nothing here:\n\(off)")
    }
}
