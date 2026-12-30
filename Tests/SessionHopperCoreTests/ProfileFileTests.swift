import Foundation
import XCTest
@testable import SessionHopperCore

private func input(_ body: String, app: String = "AgentsSessionHopper", format: Int = 1) -> String {
    let bare = """
    {
      "app": "\(app)",
      "format": \(format),
      "check": "",
      \(body)
    }

    """
    return bare.replacingOccurrences(of: #""check": """#, with: "\"check\": \"\(ProfileFile.checksum(bare))\"")
}

private func list(_ entries: [[(String, String)]], settings: String? = nil) -> String {
    let profiles = entries.map { fields in
        "    {\n" + fields.map { "      \"\($0.0)\": \($0.1)" }.joined(separator: ",\n") + "\n    }"
    }.joined(separator: ",\n")
    return input("\"profiles\": " + (entries.isEmpty ? "[]" : "[\n" + profiles + "\n  ]") +
                 (settings.map { ",\n  \"settings\": " + $0 } ?? ""))
}

private func read(_ text: String) throws -> ProfileFile { try ProfileFile.read(Data(text.utf8)) }

private let refusals: [(String, String, String)] = [
    ("foreign", "{}", "This is not an AgentsSessionHopper profile file."),
    ("monitor", input("\"accounts\": []", app: "AgentsMonitor", format: 3), "This is an Agents Monitor account file. Import it in Agents Monitor."),
    ("newer", input("\"profiles\": null", format: 2), "This profile file was made by a newer version. Update this app first."),
    ("older", input("\"profiles\": []", format: 0), "This profile file format is not supported."),
    ("edited", list([[("name", "\"work\"")]]).replacingOccurrences(of: "work", with: "test"),
     "The profile file was changed or damaged after the export. Export it again."),
    ("BOM", "\u{FEFF}" + list([]), "The profile file was changed or damaged after the export. Export it again."),
    ("unknown key", input("\"profiles\": [],\n  \"future\": 1"), "The profile file was changed or damaged after the export. Export it again."),
    ("duplicate key", list([[("name", "\"work\""), ("name", "\"work\"")]]), "The profile file was changed or damaged after the export. Export it again."),
    ("wrong type", list([[("name", "\"work\""), ("priority", "\"1\"")]]), "The profile file was changed or damaged after the export. Export it again."),
    ("number spelling", list([[("name", "\"work\""), ("suggestThreshold", "85.00")]]), "The profile file was changed or damaged after the export. Export it again."),
    ("control character", list([[("name", "\"work\""), ("label", #""a\u000ab""#)]]), "The profile file has an unsafe label."),
    ("name clash", list([[("name", "\"work\"")], [("name", "\"Work\"")]]), "The profile file has duplicate profile names."),
    ("folder clash", list([[("name", "\"work\""), ("folder", "\".claude\"")], [("name", "\"two\""), ("folder", "\".Claude\"")]]),
     "The profile file has duplicate profile folders."),
    ("label clash", list([[("name", "\"work\""), ("label", "\"Two\"")], [("name", "\"two\"")]]),
     "The profile file has a label already used by another profile."),
    ("threshold range", list([[("name", "\"work\""), ("hardThreshold", "101")]]), "The profile file has invalid profile settings."),
    ("threshold order", list([[("name", "\"work\""), ("suggestThreshold", "95"), ("hardThreshold", "90")]]),
     "The profile file has invalid profile settings."),
    ("priority range", list([[("name", "\"work\""), ("priority", "2147483648")]]), "The profile file has invalid profile settings."),
    ("extra priority range", list([[("name", "\"work\""), ("extraPriority", "11")]]), "The profile file has invalid profile settings."),
    ("false extra usage", list([[("name", "\"work\""), ("extraUsage", "false")]]), "The profile file has invalid profile settings."),
    ("idle range", list([], settings: "{\n    \"guardIdleMinutes\": 241\n  }"), "The profile file has invalid app settings."),
    ("unknown style", list([], settings: "{\n    \"alertStyles\": {\n      \"switch\": \"ribbon\"\n    }\n  }"), "The profile file has invalid app settings."),
    ("unknown kind", list([], settings: "{\n    \"alertStyles\": {\n      \"unknown\": \"capsule\"\n    }\n  }"), "The profile file has invalid app settings."),
    ("unknown popup profile", list([], settings: "{\n    \"popups\": {\n      \"work\": {\n        \"paid\": true\n      }\n    }\n  }"),
     "The profile file has invalid app settings."),
    ("duplicate popup profiles", list([[("name", "\"work\"")]], settings: "{\n    \"popups\": {\n      \"Work\": {},\n      \"work\": {}\n    }\n  }"),
     "The profile file has duplicate pop-up settings."),
    ("too many", list((1...21).map { [("name", "\"p\($0)\"")] }), "The profile file has more than 20 profiles.")
] + ["CON", "COM1", "lpt0", "-flag", "C:", "work/test", #"work\test"#, "..", "ë"].map {
    let name = $0 == "ë" ? #""\u00eb""# : "\"\($0.replacingOccurrences(of: "\\", with: "\\\\"))\""
    return ("name " + $0, list([[("name", name)]]), "The profile file has an invalid profile name.")
} + [".claude-..", ".claude-a.", ".claude-mcp-store", ".claude-/bad", #".claude-a\b"#, "C:", ".claude-",
     ".claude-team_sk-hidden", ".claude-" + String(repeating: "a", count: 32), ".claude" + String(repeating: "1", count: 32)].map {
    ("folder " + $0, list([[("name", "\"work\""), ("folder", "\"\($0.replacingOccurrences(of: "\\", with: "\\\\"))\"")]]),
     "The profile file has an invalid profile folder.")
} + [#"a@\ufe0ftest.org"#, #"a/\ufe0fb"#, #"a\\\ufe0fb"#, #"sk-\ufe0fsample"#, #"Work SK-sample"#,
     #"a\u061cb"#, #"a\u200eb"#, #"a\u200fb"#, #"a\u202eb"#, #"a\u2066b"#, #"a\u2069b"#,
     #"a\u2028b"#, #"a\u2029b"#, String(repeating: #"a\u0301"#, count: 16)].map {
    ("unsafe label " + $0, list([[("name", "\"work\""), ("label", "\"" + $0 + "\"")]]), "The profile file has an unsafe label.")
}

private let safePortableText = list([[("name", "\"work\""), ("folder", "\".claude-desk-1\""), ("label", "\"Desk-1\"")]])

final class ProfileFileTests: XCTestCase {
    func testCanonicalBytesAndRefusalOrder() throws {
        XCTAssertEqual(ProfileFile.checksum("hello"), "a430d84680aabd0b")
        for (name, text, why) in refusals {
            XCTAssertThrowsError(try read(text), name) { XCTAssertEqual(String(describing: $0), why, name) }
        }
        let text = list([[("name", "\"work\""), ("label", #""Plan \"A\" \ud83d\ude80""#)]])
        XCTAssertNoThrow(try read(text))
        XCTAssertNoThrow(try read(text.replacingOccurrences(of: "\n", with: "\r\n")))
        XCTAssertThrowsError(try read("\u{FEFF}" + text))
        XCTAssertThrowsError(try read(text + "\n"))
        XCTAssertThrowsError(try ProfileFile.read(Data(repeating: 32, count: 1_048_577))) {
            XCTAssertEqual(String(describing: $0), "The profile file could not be read or is larger than 1 MB.")
        }
        let box = Sandbox()
        box.write(String(repeating: " ", count: 1_048_577), "large")
        XCTAssertThrowsError(try ProfileFile.read(from: box.root.appendingPathComponent("large")))
        XCTAssertThrowsError(try ProfileFile.read(from: box.root.appendingPathComponent("absent")))
        XCTAssertThrowsError(try ProfileFile.read(from: box.home))
        XCTAssertNoThrow(try read(safePortableText))
        box.write(text, "original.json")
        let link = box.root.appendingPathComponent("link.json")
        try FileManager.default.createSymbolicLink(at: link, withDestinationURL: box.root.appendingPathComponent("original.json"))
        XCTAssertNoThrow(try ProfileFile.read(from: link))
    }

    func testExportOnlyNamesFieldsItCanShare() throws {
        let box = Sandbox()
        var config = HopperConfig()
        var p = Profile(name: "work", dir: "/elsewhere/example", exportConfigDir: true, kind: "claude", keyFile: "key",
                        models: ["opus": "model"], baseURL: "https://example.test", resets: "monthly", label: "label")
        p.warmup = WarmupSettings()
        p.warmup?.mode = "smart"
        p.warmup?.time = "09:00"
        p.warmup?.scheduledTime = "10:00"
        p.warmup?.delivery = "local"
        p.warmup?.cloudJobId = "made-up job"
        config.profiles = [p]
        config.continuePrompt = "prompt"
        config.onSwitch = "command"
        config.onWake = "command"
        config.sessionRules = "rule"
        config.mcpStore = "store"
        config.warmup = p.warmup!
        config.alerts.ntfyServer = "server"
        config.alerts.ntfyTopic = "topic"
        config.alerts.ntfyTokenServer = "token server"
        config.alertStyles = ["switch": "capsule"]
        config.alerts.rules = ["work": ["paid": AlertRule(mac: true, ntfy: true, activeOnly: false)]]

        // Every encoded string gets a distinct value, including dictionary keys. Keep the portable identity
        // afterwards so fields on the profile itself pass through the export path.
        var samples: [String] = []
        func marker() -> String {
            let sample = "private-Sk-example-\(samples.count)@example.test"
            samples.append(sample)
            return sample
        }
        func poison(_ value: Any) -> Any {
            if let dict = value as? [String: Any] { return dict.mapValues(poison) }
            if let list = value as? [Any] { return list.map(poison) }
            if value is String { return marker() }
            return value
        }
        let encoded = try XCTUnwrap(JSONSerialization.jsonObject(with: JSONEncoder().encode(config)) as? [String: Any])
        var altered = try XCTUnwrap(poison(encoded) as? [String: Any])
        var profiles = try XCTUnwrap(altered["profiles"] as? [[String: Any]])
        profiles[0]["name"] = "work"
        profiles[0]["models"] = [marker(): marker()]
        altered["profiles"] = profiles
        altered["alertStyles"] = [marker(): "capsule", "switch": marker()]
        var alerts = try XCTUnwrap(altered["alerts"] as? [String: Any])
        alerts["rules"] = [marker(): ["paid": ["mac": true]], "work": [marker(): ["mac": true]]]
        altered["alerts"] = alerts
        config = try JSONDecoder().decode(HopperConfig.self, from: JSONSerialization.data(withJSONObject: altered))
        config.profiles.append(Profile(name: "api", dir: box.home.path, exportConfigDir: false, kind: Gateway.anthropic, keyFile: marker()))
        let exported = try ProfileFile.export(config: config, home: box.home)
        let file = String(decoding: exported.data, as: UTF8.self)
        for sample in samples { XCTAssertFalse(file.contains(sample)) }
        for field in ["folder", "label", "keyFile", "ntfy", "kind", "resets", "warmup", "alertStyles", "popups", "api"] {
            XCTAssertFalse(file.contains("\"\(field)\""), field)
        }
        XCTAssertEqual(try read(file).profiles.map(\.name), ["work"])
        XCTAssertTrue(exported.omitted.contains { $0.contains("usual folder") })
        XCTAssertTrue(exported.omitted.contains { $0.contains("label for 'work'") })
    }
}

final class ProfileImportTests: XCTestCase {
    private let noKey: ProfileImport.KeyCheck = { _, _ in .absent }

    private func source(_ box: Sandbox, _ config: HopperConfig = HopperConfig()) throws {
        try config.save(box.env().paths)
    }

    private func plan(_ box: Sandbox, _ text: String, choices: ProfileImport.Choices = .init(),
                      key: ProfileImport.KeyCheck? = nil) throws -> ProfileImport.Plan {
        let env = box.env()
        let file = try read(text)
        let before = try ProfileImport.snapshot(env.paths)
        let facts = ProfileImport.facts(for: file, in: before, env: env, storedKey: key ?? noKey)
        return ProfileImport.plan(file, in: before, facts: facts, choices: choices, env: env)
    }

    func testDefaultBasePaidConsentAndUndoWithoutOriginalConfig() throws {
        let box = Sandbox(), env = box.env()
        let text = list([[("name", "\"work\""), ("extraUsage", "true"), ("extraPriority", "7")],
                         [("name", "\"default\""), ("folder", "\".claude\"")]])
        let preview = try plan(box, text)
        XCTAssertTrue(preview.hasPaidUse)
        XCTAssertTrue(preview.offersPaidUse)
        XCTAssertFalse(preview.choices.allowPaid)
        let applied = try ProfileImport.apply(preview, env: env, storedKey: noKey)
        XCTAssertEqual(applied.logins.map(\.state), [.notChecked, .notChecked])
        let saved = try ProfileImport.snapshot(env.paths).config
        XCTAssertEqual(saved.profiles.map(\.name), ["work", "default"])
        XCTAssertEqual(saved.profiles.map(\.extraUsage), [false, false])
        XCTAssertEqual(saved.profiles.map { $0.warmup?.enabled }, [false, false])
        XCTAssertTrue(LoginStore.signedOut("work", env.paths))
        XCTAssertTrue(LoginStore.signedOut("default", env.paths))
        XCTAssertFalse(saved.profiles[1].exportConfigDir)
        let projects = box.home.appendingPathComponent(".claude/projects").resolvingSymlinksInPath().path
        let work = box.home.appendingPathComponent(".claude-work")
        XCTAssertEqual(work.appendingPathComponent("projects").resolvingSymlinksInPath().path, projects)
        XCTAssertEqual(try FileManager.default.contentsOfDirectory(atPath: work.path), ["projects"])
        let backup = try XCTUnwrap(FileManager.default.contentsOfDirectory(at: env.paths.backupsDir, includingPropertiesForKeys: nil).first)
        XCTAssertEqual((try FileManager.default.attributesOfItem(atPath: backup.path)[.posixPermissions] as? NSNumber)?.intValue, 0o700)
        XCTAssertTrue(FileIO.exists(backup.appendingPathComponent("no-before")))
        XCTAssertTrue(FileIO.exists(backup.appendingPathComponent("complete.json")))

        let undo = try XCTUnwrap(ProfileImport.planUndo(env: env))
        XCTAssertTrue(undo.sentences.contains { $0.contains("~/.claude-work") })
        XCTAssertNil(try ProfileImport.undo(undo, env: env))
        XCTAssertFalse(FileIO.exists(env.paths.config))
        XCTAssertNil(try ProfileImport.planUndo(env: env))
        XCTAssertTrue(FileIO.exists(work))
        XCTAssertNotNil(FileIO.read(env.paths.removedProfiles))
        let adopted = try plan(box, text, choices: .init(allowPaid: true))
        XCTAssertTrue(adopted.adds[0].contains("Check that it is the right account"))
        _ = try ProfileImport.apply(adopted, env: env, storedKey: noKey)
        XCTAssertEqual(try ProfileImport.snapshot(env.paths).config.profiles.map(\.extraUsage), [true, false])
    }

    func testExistingProfilesAndSettingsOptIn() throws {
        let box = Sandbox(), env = box.env()
        let root = box.profileDir(".claude", settings: #"{"hooks":{"example":"made-up"}} "#)
        var config = HopperConfig()
        config.profiles = [Profile(name: "Default", dir: root.path, exportConfigDir: true, priority: 4, label: "Local")]
        config.profiles[0].extraUsage = true
        config.profiles[0].warmup = WarmupSettings()
        config.profiles[0].warmup?.enabled = true
        config.parkBeforePaid = false
        config.onSwitch = "made-up command"
        config.alerts.ntfyTopic = "local-topic"
        config.alerts.rules = ["*": ["paid": AlertRule(mac: true, ntfy: true)], "Default": ["paid": AlertRule(mac: true)]]
        try source(box, config)
        let before = try Data(contentsOf: env.paths.config)
        let text = list([[("name", "\"default\""), ("folder", "\".claude-other\""), ("label", "\"Incoming\""), ("priority", "2")],
                         [("name", "\"work\""), ("label", "\"Local\"")]],
                        settings: "{\n    \"guardIdleMinutes\": 22.5,\n    \"popups\": {\n      \"*\": {\n        \"paid\": false\n      },\n      \"default\": {\n        \"switch\": true\n      }\n    }\n  }")
        let normal = try plan(box, text)
        XCTAssertTrue(normal.stays.contains("'Default' stays as it is."))
        XCTAssertTrue(normal.leftOut.contains { $0.contains("without its label") })
        let optedIn = try plan(box, text, choices: .init(settings: true))
        XCTAssertTrue(optedIn.changes.contains("'Default': Priority: 4 → 2."))
        _ = try ProfileImport.apply(optedIn, env: env, storedKey: noKey)
        let now = try ProfileImport.snapshot(env.paths).config
        XCTAssertEqual(now.profiles.map(\.name), ["Default", "work"])
        XCTAssertEqual(now.profiles.first?.dir, root.path)
        XCTAssertEqual(now.profiles.first?.exportConfigDir, true)
        XCTAssertEqual(now.profiles.first?.extraUsage, true)
        XCTAssertEqual(now.profiles.first?.warmup?.enabled, true)
        XCTAssertEqual(now.profiles.last?.label, "Local")
        XCTAssertEqual(now.profiles.last?.extraUsage, false)
        XCTAssertEqual(now.guardIdleMinutes, 22.5)
        XCTAssertEqual(now.onSwitch, config.onSwitch)
        XCTAssertEqual(now.alerts.ntfyTopic, "local-topic")
        XCTAssertEqual(now.alerts.rules["*"]?["paid"], AlertRule(mac: false, ntfy: true))
        XCTAssertEqual(now.alerts.rules["Default"]?["paid"], AlertRule(mac: true))
        XCTAssertEqual(now.alerts.rules["Default"]?["switch"], AlertRule(mac: true))
        XCTAssertFalse(FileIO.exists(box.home.appendingPathComponent(".claude-work/settings.json")))
        XCTAssertNil(try ProfileImport.undo(XCTUnwrap(ProfileImport.planUndo(env: env)), env: env))
        XCTAssertEqual(try Data(contentsOf: env.paths.config), before)
    }

    func testConflictsAndAdoptionNeverOpenProfileFiles() throws {
        let box = Sandbox()
        var config = HopperConfig()
        config.profiles = [Profile(name: "local", dir: box.profileDir(".claude").path, exportConfigDir: false),
                           Profile(name: "api", dir: box.home.path, exportConfigDir: false, kind: Gateway.anthropic)]
        config.mcpStore = box.home.appendingPathComponent(".claude-store").path
        try source(box, config)
        let fm = FileManager.default
        try fm.createSymbolicLink(at: box.home.appendingPathComponent(".claude-linked"), withDestinationURL: box.home.appendingPathComponent("gone"))
        let unsafe = box.profileDir(".claude-unsafe")
        try fm.createSymbolicLink(at: unsafe.appendingPathComponent(".credentials.json"), withDestinationURL: box.root.appendingPathComponent("other"))
        box.write("made-up settings", "home/.claude-adopt/settings.json")
        try fm.createDirectory(at: box.home.appendingPathComponent(".claude-random"), withIntermediateDirectories: true)
        let text = list([[("name", "\"rename\""), ("folder", "\".Claude\"")],
                         [("name", "\"API\"")], [("name", "\"oldkey\"")], [("name", "\"unknown\"")],
                         [("name", "\"linked\"")], [("name", "\"unsafe\"")], [("name", "\"random\"")],
                         [("name", "\"store\"")], [("name", "\"adopt\"")]])
        let keys: ProfileImport.KeyCheck = { name, _ in
            ["oldkey": .present, "unknown": .unknown][name] ?? .absent
        }
        let preview = try plan(box, text, key: keys)
        XCTAssertEqual(preview.leftOut.count, 8)
        XCTAssertTrue(preview.leftOut[0].contains("~/.claude is 'local'"))
        XCTAssertTrue(preview.leftOut[2].contains("sessionhopper profiles key oldkey --remove"))
        XCTAssertEqual(preview.adds.count, 1)
        XCTAssertTrue(preview.adds[0].contains("keeps the sign-in it has"))
        let result = try ProfileImport.apply(preview, env: box.env(), storedKey: keys)
        XCTAssertEqual(result.added.map(\.name), ["adopt"])
        XCTAssertEqual(FileIO.readString(box.home.appendingPathComponent(".claude-adopt/settings.json")), "made-up settings")
        XCTAssertFalse(FileIO.exists(box.home.appendingPathComponent(".claude-adopt/projects")))
    }

    func testRollsBackFoldersAndNewMarksOnFolderAndSaveFailures() throws {
        enum Fault: Error { case induced }
        let box = Sandbox(), env = box.env()
        let base = box.home.appendingPathComponent(".claude")
        try FileManager.default.createDirectory(at: base, withIntermediateDirectories: true)
        var config = HopperConfig()
        config.profiles = [Profile(name: "default", dir: base.path, exportConfigDir: false)]
        try source(box, config)
        let before = try Data(contentsOf: env.paths.config)
        LoginStore.record("a", loggedIn: false, env.paths)
        let preview = try plan(box, list([[("name", "\"a\"")], [("name", "\"b\"")]]))
        let a = box.home.appendingPathComponent(".claude-a")
        let b = box.home.appendingPathComponent(".claude-b")
        XCTAssertThrowsError(try ProfileImport.apply(preview, env: env, storedKey: noKey, makeFolder: { path in
            if path == b {
                XCTAssertEqual(FileIO.kind(a.appendingPathComponent("projects")), .link)
                throw Fault.induced
            }
            try FileIO.makePrivateDirectory(path)
        }, save: { _, _ in XCTFail("saved after folder failure") }))
        XCTAssertEqual(FileIO.kind(a), .missing)
        XCTAssertEqual(FileIO.kind(base.appendingPathComponent("projects")), .missing)
        XCTAssertEqual(try Data(contentsOf: env.paths.config), before)
        XCTAssertThrowsError(try ProfileImport.apply(preview, env: env, storedKey: noKey, makeFolder: FileIO.makePrivateDirectory,
                                                    save: { _, _ in
            XCTAssertTrue(LoginStore.signedOut("b", env.paths))
            try Data("keep".utf8).write(to: b.appendingPathComponent("outside-write"))
            throw Fault.induced
        }))
        XCTAssertEqual(try Data(contentsOf: env.paths.config), before)
        XCTAssertTrue(LoginStore.signedOut("a", env.paths))
        XCTAssertFalse(LoginStore.signedOut("b", env.paths))
        XCTAssertNil(try ProfileImport.planUndo(env: env))
        XCTAssertEqual(FileIO.kind(a), .missing)
        XCTAssertEqual(FileIO.kind(b.appendingPathComponent("projects")), .missing)
        XCTAssertEqual(FileIO.readString(b.appendingPathComponent("outside-write")), "keep")
    }

    func testRechecksProjectsLinkAndTargetBeforeSaving() throws {
        enum Change: CaseIterable { case replacedLink, redirectedLink, replacedTarget }
        for change in Change.allCases {
            let box = Sandbox(), env = box.env()
            let base = box.profileDir(".claude")
            let target = base.appendingPathComponent("projects")
            let other = box.profileDir(".claude-other").appendingPathComponent("projects")
            var config = HopperConfig()
            config.profiles = [Profile(name: "default", dir: base.path, exportConfigDir: false)]
            try source(box, config)
            let before = try Data(contentsOf: env.paths.config)
            let preview = try plan(box, list([[("name", "\"a\"")], [("name", "\"b\"")]]))
            let a = box.home.appendingPathComponent(".claude-a")
            let b = box.home.appendingPathComponent(".claude-b")
            let link = a.appendingPathComponent("projects")
            let replacement = change == .redirectedLink ? other : target
            let key: ProfileImport.KeyCheck = { name, _ in
                // The first key lookup is the preview recheck. Change history only after both links are made.
                if change == .replacedTarget, name == "a", FileIO.kind(b.appendingPathComponent("projects")) == .link {
                    do {
                        try FileIO.fm.moveItem(at: target, to: box.root.appendingPathComponent("original-target"))
                        try FileIO.makePrivateDirectory(target)
                    } catch { XCTFail("could not set up projects replacement: \(error)") }
                }
                return .absent
            }

            XCTAssertThrowsError(try ProfileImport.apply(preview, env: env, storedKey: key, makeFolder: { path in
                if path == b, change != .replacedTarget {
                    try FileIO.fm.moveItem(at: link, to: box.root.appendingPathComponent("original-link"))
                    try FileIO.fm.createSymbolicLink(at: link, withDestinationURL: replacement)
                }
                try FileIO.makePrivateDirectory(path)
            }, save: { _, _ in XCTFail("saved after the first projects link or its target changed") })) {
                XCTAssertEqual(String(describing: $0), "The projects link for 'a' could not be verified.")
            }
            XCTAssertEqual(try Data(contentsOf: env.paths.config), before)
            XCTAssertFalse(LoginStore.signedOut("a", env.paths))
            XCTAssertFalse(LoginStore.signedOut("b", env.paths))
            XCTAssertFalse(ProfileImport.hasUndoBackup(env.paths))
            XCTAssertEqual(FileIO.kind(b), .missing)
            if change == .replacedTarget {
                XCTAssertEqual(FileIO.kind(a), .missing)
            } else {
                XCTAssertEqual(link.resolvingSymlinksInPath().path, replacement.resolvingSymlinksInPath().path)
            }
        }
    }

    func testLinkToOwnedFolderIsRefusedBeforeLookingUpItsOwner() throws {
        let box = Sandbox()
        let base = box.profileDir(".claude")
        try FileIO.fm.createSymbolicLink(at: box.home.appendingPathComponent(".claude-alias"), withDestinationURL: base)
        var config = HopperConfig()
        config.profiles = [Profile(name: "base", dir: base.path, exportConfigDir: false)]
        try source(box, config)
        let preview = try plan(box, list([[("name", "\"alias\"")]]), key: { _, _ in
            XCTFail("a folder that cannot be used does not need a stored-key check")
            return .unknown
        })
        XCTAssertEqual(preview.leftOut.count, 1)
        XCTAssertTrue(preview.leftOut.first?.contains("~/.claude-alias cannot be used") == true)
        XCTAssertTrue(preview.adds.isEmpty)
    }

    func testFolderContainingMCPStoreCannotBeUsed() throws {
        let box = Sandbox()
        let nested = box.profileDir(".claude-nested")
        let store = nested.appendingPathComponent("vault")
        try FileIO.makePrivateDirectory(store)
        var config = HopperConfig()
        config.mcpStore = store.path
        try source(box, config)
        let preview = try plan(box, list([[("name", "\"nested\"")]]))
        XCTAssertEqual(preview.leftOut.count, 1)
        XCTAssertTrue(preview.leftOut.first?.contains("~/.claude-nested cannot be used") == true)
        XCTAssertTrue(preview.adds.isEmpty)

        config.profiles.append(Profile(name: "nested", dir: nested.path, exportConfigDir: true))
        let file = try ProfileFile.read(ProfileFile.export(config: config, home: box.home).data)
        XCTAssertNil(file.profiles.first { $0.name == "nested" }?.folder)
    }

    func testStaleConfigAndLiveSessionRefuse() throws {
        let box = Sandbox(), env = box.env()
        let text = list([[("name", "\"a\"")]])
        try source(box)
        let preview = try plan(box, text)
        box.write("{}", "state/config.json")
        XCTAssertThrowsError(try ProfileImport.apply(preview, env: env, storedKey: noKey)) {
            XCTAssertEqual(String(describing: $0), "The settings have changed since. Look again.")
        }
        let again = try plan(box, text)
        _ = try ProfileImport.apply(again, env: env, storedKey: noKey)
        let undo = try XCTUnwrap(ProfileImport.planUndo(env: env))
        let id = UUID().uuidString
        let record = SessionRecord(session: id, resume: id, pid: 0, child: getpid(), profile: "a", cwd: box.root.path, started: "")
        try FileIO.encode(record, to: env.paths.session(id).record)
        XCTAssertThrowsError(try ProfileImport.undo(undo, env: env)) {
            XCTAssertTrue(String(describing: $0).contains("A session is running"))
        }
        FileIO.remove(env.paths.session(id).record)
        let bytes = try Data(contentsOf: env.paths.config)
        try (bytes + Data("\n".utf8)).write(to: env.paths.config)
        XCTAssertThrowsError(try ProfileImport.planUndo(env: env)) {
            XCTAssertTrue(String(describing: $0).contains("Remove the added profiles by hand"))
        }
    }

    func testMergedThresholdClashesAreLeftOutBeforeApplying() throws {
        let box = Sandbox(), env = box.env()
        var config = HopperConfig()
        var p = Profile(name: "base", dir: box.profileDir(".claude").path, exportConfigDir: false)
        p.hardThreshold = 91
        config.profiles = [p]
        try source(box, config)
        let preview = try plan(box, list([[("name", "\"new\"")]], settings: "{\n    \"suggestThreshold\": 92\n  }"),
                               choices: .init(settings: true))
        XCTAssertTrue(preview.leftOut.contains { $0.contains("App settings") && $0.contains("92%") && $0.contains("91%") })
        XCTAssertEqual(preview.adds.count, 1)
        let incompatible = try plan(box, list([[("name", "\"too-low\""), ("hardThreshold", "80.5")]]))
        XCTAssertTrue(incompatible.leftOut.contains { $0.contains("85%") && $0.contains("80.5%") })
        XCTAssertFalse(incompatible.hasChanges)
        XCTAssertTrue(incompatible.adds.isEmpty)
        XCTAssertFalse(FileIO.exists(env.paths.backupsDir))
        _ = try ProfileImport.apply(preview, env: env, storedKey: noKey)
        XCTAssertEqual(try ProfileImport.snapshot(env.paths).config.suggestThreshold, 85)
        XCTAssertTrue(FileIO.exists(box.home.appendingPathComponent(".claude-new")))
    }

    func testEffectiveDefaultFolderIsExportedOwnedAndUsedForHistory() throws {
        let box = Sandbox(), env = box.env()
        let real = box.profileDir(".claude")
        let other = box.profileDir(".claude-unused")
        var config = HopperConfig()
        config.profiles = [Profile(name: "base", dir: other.path, exportConfigDir: false)]
        try source(box, config)
        let exported = try ProfileFile.export(env: env)
        XCTAssertEqual(try ProfileFile.read(exported.data).profiles.first?.folder, ".claude")
        XCTAssertTrue(exported.included.contains("base (.claude)"))
        let preview = try plan(box, list([[("name", "\"duplicate\""), ("folder", "\".claude\"")], [("name", "\"new\"")]]))
        XCTAssertTrue(preview.leftOut.contains { $0.contains("~/.claude is 'base'") })
        _ = try ProfileImport.apply(preview, env: env, storedKey: noKey)
        let link = box.home.appendingPathComponent(".claude-new/projects")
        XCTAssertEqual(link.resolvingSymlinksInPath().path, real.appendingPathComponent("projects").resolvingSymlinksInPath().path)
    }

    func testUndoRejectsDamagedBeforeAndKeepsBackupVisible() throws {
        let box = Sandbox(), env = box.env()
        try source(box)
        _ = try ProfileImport.apply(plan(box, list([[("name", "\"a\"")]])), env: env, storedKey: noKey)
        let dirs = try FileIO.fm.contentsOfDirectory(at: env.paths.backupsDir, includingPropertiesForKeys: nil)
        let backup = try XCTUnwrap(dirs.first)
        let file = backup.appendingPathComponent("before.json")
        let original = try Data(contentsOf: file)
        let after = try Data(contentsOf: env.paths.config)
        var changed = original
        changed[0] = 32
        for bytes in [Data(), changed] {
            try bytes.write(to: file)
            XCTAssertTrue(ProfileImport.hasUndoBackup(env.paths))
            XCTAssertThrowsError(try ProfileImport.planUndo(env: env))
        }
        let metadata = backup.appendingPathComponent("complete.json")
        var json = try XCTUnwrap(FileIO.jsonObject(FileIO.read(metadata)))
        json["beforeByteCount"] = changed.count
        json["beforeChecksum"] = ProfileFile.checksum(changed)
        try JSONSerialization.data(withJSONObject: json).write(to: metadata)
        XCTAssertThrowsError(try ProfileImport.planUndo(env: env))
        XCTAssertEqual(try Data(contentsOf: env.paths.config), after)
    }

    func testUndoRechecksAfterSessionScanAndRefusesUnreadableRecord() throws {
        let box = Sandbox(), env = box.env()
        _ = try ProfileImport.apply(plan(box, list([[("name", "\"a\"")]])), env: env, storedKey: noKey)
        let undo = try XCTUnwrap(ProfileImport.planUndo(env: env))
        let record = env.paths.session(UUID().uuidString).record
        try FileIO.write("{", to: record)
        XCTAssertTrue(ProfileImport.hasUndoBackup(env.paths))
        XCTAssertThrowsError(try ProfileImport.planUndo(env: env)) { XCTAssertTrue(String(describing: $0).contains("session")) }
        FileIO.remove(record)
        let changed = try Data(contentsOf: env.paths.config) + Data("\n".utf8)
        XCTAssertThrowsError(try ProfileImport.undo(undo, env: env, running: { _, _ in
            try? changed.write(to: env.paths.config)
            return false
        }))
        XCTAssertTrue(ProfileImport.hasUndoBackup(env.paths))
        XCTAssertEqual(try Data(contentsOf: env.paths.config), changed)
    }

    func testUndoRejectsMetadataThatConcealsAnAddedProfile() throws {
        let box = Sandbox(), env = box.env()
        let base = box.profileDir(".claude")
        var config = HopperConfig()
        config.profiles = [Profile(name: "base", dir: base.path, exportConfigDir: false)]
        try source(box, config)
        _ = try ProfileImport.apply(plan(box, list([[("name", "\"new\"")]])), env: env, storedKey: noKey)
        let undo = try XCTUnwrap(ProfileImport.planUndo(env: env))
        let after = try Data(contentsOf: env.paths.config)
        let backup = try XCTUnwrap(FileIO.fm.contentsOfDirectory(at: env.paths.backupsDir, includingPropertiesForKeys: nil).first)
        let metadata = backup.appendingPathComponent("complete.json")
        var json = try XCTUnwrap(FileIO.jsonObject(FileIO.read(metadata)))
        let id = UUID().uuidString
        let session = SessionRecord(session: id, resume: id, pid: getpid(), child: 0, profile: "new", cwd: box.home.path, started: "")
        try FileIO.encode(session, to: env.paths.session(id).record)
        for names in [[], ["base"]] as [[String]] {
            json["added"] = names
            try JSONSerialization.data(withJSONObject: json).write(to: metadata)
            XCTAssertThrowsError(try ProfileImport.planUndo(env: env)) {
                XCTAssertTrue(String(describing: $0).contains("backup could not be read"))
            }
            XCTAssertThrowsError(try ProfileImport.undo(undo, env: env))
            XCTAssertEqual(try Data(contentsOf: env.paths.config), after)
        }
    }

    func testUndoHoldsRemovalLockAndReportsLedgerFailures() throws {
        let box = Sandbox(), env = box.env()
        _ = try ProfileImport.apply(plan(box, list([[("name", "\"new\"")]])), env: env, storedKey: noKey)
        let undo = try XCTUnwrap(ProfileImport.planUndo(env: env))
        let after = try Data(contentsOf: env.paths.config)
        let lock = URL(fileURLWithPath: env.paths.removedProfiles.path + ".lock")
        try FileIO.makePrivateDirectory(lock)
        XCTAssertThrowsError(try ProfileImport.undo(undo, env: env)) {
            XCTAssertTrue(String(describing: $0).contains("removal records could not be locked"))
        }
        XCTAssertEqual(try Data(contentsOf: env.paths.config), after)
        XCTAssertTrue(ProfileImport.hasUndoBackup(env.paths))
        try FileIO.fm.removeItem(at: lock)
        try FileIO.makePrivateDirectory(env.paths.removedProfiles)
        let warning = try ProfileImport.undo(undo, env: env, running: { _, _ in
            let other = open(lock.path, O_RDWR | O_CLOEXEC)
            guard other >= 0 else { XCTFail("undo has not acquired the ledger lock"); return false }
            defer { close(other) }
            XCTAssertEqual(flock(other, LOCK_EX | LOCK_NB), -1)
            XCTAssertEqual(errno, EWOULDBLOCK)
            return false
        })
        XCTAssertEqual(warning, Gateway.unrecordedRemoval)
        XCTAssertFalse(FileIO.exists(env.paths.config))
        XCTAssertFalse(ProfileImport.hasUndoBackup(env.paths))
    }

    func testBackupParentMustBeARealFolder() throws {
        let box = Sandbox(), env = box.env()
        let preview = try plan(box, list([[("name", "\"a\"")]]))
        let target = box.root.appendingPathComponent("other-backups")
        try FileIO.fm.createDirectory(at: target, withIntermediateDirectories: true)
        try FileIO.fm.createDirectory(at: env.paths.root, withIntermediateDirectories: true)
        try FileIO.fm.createSymbolicLink(at: env.paths.backupsDir, withDestinationURL: target)
        XCTAssertThrowsError(try ProfileImport.apply(preview, env: env, storedKey: noKey))
        XCTAssertThrowsError(try ProfileImport.planUndo(env: env))
        XCTAssertFalse(ProfileImport.hasUndoBackup(env.paths))
        XCTAssertEqual(try FileIO.fm.contentsOfDirectory(atPath: target.path), [])
        XCTAssertFalse(FileIO.exists(box.home.appendingPathComponent(".claude-a")))
    }

    func testOnlyOrphanedDefaultCredentialsCanBeRemoved() throws {
        let box = Sandbox(), env = box.env()
        let key = box.root.appendingPathComponent("orphan.key")
        box.write("made-up", "orphan.key")
        let alias = box.root.appendingPathComponent("alias.key")
        try FileIO.fm.createSymbolicLink(at: alias, withDestinationURL: key)
        var config = HopperConfig()
        config.profiles = [Profile(name: "Used", dir: box.home.path, exportConfigDir: false, keyFile: alias.path)]
        try source(box, config)
        XCTAssertThrowsError(try Gateway.removeStoredProfileKey("used", env: env)) {
            XCTAssertTrue(String(describing: $0).contains("still in the profile list"))
        }
        XCTAssertThrowsError(try Gateway.requireOrphanedKey("orphan", defaultFile: key, paths: env.paths)) {
            XCTAssertTrue(String(describing: $0).contains("uses this key file"))
        }
        let id = UUID().uuidString
        let record = SessionRecord(session: id, resume: id, pid: getpid(), child: 0, profile: "Orphan", cwd: box.root.path, started: "")
        try FileIO.encode(record, to: env.paths.session(id).record)
        XCTAssertThrowsError(try Gateway.removeStoredProfileKey("orphan", env: env)) {
            XCTAssertTrue(String(describing: $0).contains("still be running"))
        }
        FileIO.remove(env.paths.session(id).record)
        XCTAssertThrowsError(try Gateway.removeStoredProfileKey("unused", env: env)) {
            XCTAssertTrue(String(describing: $0).contains("your own home"))
        }
        XCTAssertEqual(FileIO.readString(key), "made-up")
    }

    #if os(macOS)
    func testStoredKeyAsksForMetadataOnlyAndDistinguishesUnknown() {
        for (status, expected) in [(Int32(0), Gateway.StoredKey.present), (44, .absent), (124, .unknown)] {
            XCTAssertEqual(Gateway.storedKey("unused") { args in
                XCTAssertEqual(args, ["find-generic-password", "-s", Gateway.keychainService, "-a", "unused"])
                return status
            }, expected)
        }
    }
    #endif

    func testImportRechecksSettingsAtCommitAndLeavesAnAdoptedBaseAlone() throws {
        let box = Sandbox(), env = box.env()
        let adopted = box.home.appendingPathComponent(".claude")
        box.write("{}", "home/.claude/settings.json")
        let text = list([[("name", "\"default\""), ("folder", "\".claude\"")], [("name", "\"work\"")]])
        let preview = try plan(box, text)
        XCTAssertThrowsError(try ProfileImport.apply(preview, env: env, storedKey: noKey)) {
            XCTAssertTrue(String(describing: $0).contains("base profile has no projects folder"))
        }
        XCTAssertEqual(try FileManager.default.contentsOfDirectory(atPath: adopted.path), ["settings.json"])
        XCTAssertFalse(FileIO.exists(env.paths.config))
        try FileManager.default.createDirectory(at: adopted.appendingPathComponent("projects"), withIntermediateDirectories: true)
        let newDir = box.home.appendingPathComponent(".claude-work")
        XCTAssertThrowsError(try ProfileImport.apply(try plan(box, text), env: env, storedKey: noKey, makeFolder: { path in
            try FileIO.makePrivateDirectory(path)
            if path == newDir { box.write("{\"autoMove\":true}", "state/config.json") }
        }, save: { _, _ in XCTFail("overwrote a later settings change") })) {
            XCTAssertEqual(String(describing: $0), "The settings have changed since. Look again.")
        }
        XCTAssertEqual(FileIO.readString(env.paths.config), "{\"autoMove\":true}")
        XCTAssertFalse(FileIO.exists(newDir))
        XCTAssertFalse(LoginStore.signedOut("work", env.paths))
        XCTAssertNil(try ProfileImport.planUndo(env: env))
    }

    func testLoginCheckRunsApartFromApplyAndIgnoresCallerToken() throws {
        let box = Sandbox()
        var env = box.env(["CLAUDE_CODE_OAUTH_TOKEN": "test-token", "ANTHROPIC_API_KEY": "test-api-key"])
        let preview = try plan(box, list([[("name", "\"a\"")], [("name", "\"b\"")], [("name", "\"c\"")]]))
        let result = try ProfileImport.apply(preview, env: env, storedKey: noKey)
        XCTAssertEqual(result.logins.map(\.state), [.notChecked, .notChecked, .notChecked])
        box.write("""
        #!/bin/sh
        [ "$DISABLE_UPDATES" = 1 ] || exit 6
        [ -z "$CLAUDE_CODE_OAUTH_TOKEN$ANTHROPIC_API_KEY" ] || exit 7
        case "$CLAUDE_CONFIG_DIR" in
          */.claude-a) exit 0 ;;
          */.claude-b) exit 1 ;;
          *) exit 2 ;;
        esac
        """, "claude")
        env.claudeBin = box.root.appendingPathComponent("claude").path
        try FileManager.default.setAttributes([.posixPermissions: 0o700], ofItemAtPath: env.claudeBin)
        let checked = ProfileImport.checkLogins(result, env: env)
        XCTAssertEqual(checked.logins.map(\.state), [.signedIn, .needsSignIn, .notChecked])
        XCTAssertFalse(LoginStore.signedOut("a", env.paths))
        XCTAssertTrue(LoginStore.signedOut("b", env.paths))
        XCTAssertTrue(LoginStore.signedOut("c", env.paths))
    }
}

#if os(macOS)
extension VectorTests {
    @objc func testProfileFile() throws {
        let box = Sandbox(), env = box.env()
        let config: Obj = [
            "profiles": [
                ["name": "work", "dir": "@ROOT@/home/.claude-work", "exportConfigDir": true, "label": "Plan \"A\" 🚀", "suggestThreshold": 82.5, "extraUsage": true],
                ["name": "default", "dir": "@ROOT@/home/.claude", "exportConfigDir": false, "priority": 2, "weeklyBlockThreshold": 95.25],
                ["name": "other", "dir": "@ROOT@/private-config", "exportConfigDir": true, "label": "not-shared@example.test"],
                ["name": "api", "dir": "@ROOT@/home/.claude", "exportConfigDir": false, "kind": "anthropic", "keyFile": "/hidden/key"],
                ["name": "LPT1", "dir": "@ROOT@/home/.claude-old", "exportConfigDir": true]
            ],
            "guardIdleMinutes": 20.25, "onSwitch": "made-up command",
            "alertStyles": ["switch": "hairline", "paid": "island", "private": "hidden"],
            "alerts": ["ntfyTopic": "hidden", "rules": ["*": ["switch": ["mac": true, "ntfy": true], "paid": ["mac": false]],
                                                       "work": ["usage-warning": ["mac": true]], "api": ["paid": ["mac": true]]]]
        ]
        func snapshot(_ config: Obj) throws -> ProfileImport.Snapshot {
            box.write(try Self.text(config).replacingOccurrences(of: "@ROOT@", with: box.root.path), "state/config.json")
            return try ProfileImport.snapshot(env.paths)
        }
        let exported = try ProfileFile.export(config: snapshot(config).config, home: box.home)
        let text = String(decoding: exported.data, as: UTF8.self)
        let file = try read(text)
        let local: Obj = ["profiles": [["name": "WORK", "dir": "@ROOT@/home/.claude-local", "exportConfigDir": true, "priority": 4]],
                          "guardIdleMinutes": 30]
        let before = try snapshot(local)
        let facts = ProfileImport.Facts(places: ["default": .init(.profile), "other": .init(.free)],
                                        storedKeys: ["default": .absent, "other": .absent])
        let plans: [Obj] = try [false, true].map { settings in
            let choices = ProfileImport.Choices(settings: settings)
            let plan = ProfileImport.plan(file, in: before, facts: facts, choices: choices, env: env)
            return ["name": settings ? "settings too" : "append only", "config": local, "file": text,
                    "home_facts": try enc(facts), "choices": try enc(choices), "has_paid_use": plan.hasPaidUse,
                    "out": ["adds": plan.adds, "changes": plan.changes, "left_out": plan.leftOut, "stays": plan.stays]]
        }
        let blocked = ProfileImport.Facts(places: ["default": .init(.free, owner: "local"), "other": .init(.free)],
                                          storedKeys: ["other": .present])
        let plan = ProfileImport.plan(file, in: before, facts: blocked, env: env)
        let conflict: Obj = ["name": "occupied folder and stored key", "config": local, "file": text,
                             "home_facts": try enc(blocked), "choices": try enc(ProfileImport.Choices()), "has_paid_use": plan.hasPaidUse,
                             "out": ["adds": plan.adds, "changes": plan.changes, "left_out": plan.leftOut, "stays": plan.stays]]
        let portableConfig: Obj = ["profiles": [
            ["name": "desk", "dir": "@ROOT@/home/.claude-desk-1", "exportConfigDir": true, "label": "Desk-1"],
            ["name": "base", "dir": "@ROOT@/home/.claude-unused", "exportConfigDir": false, "label": "a@\u{FE0F}test.org"],
            ["name": "team", "dir": "@ROOT@/home/.claude-team_sk-hidden", "exportConfigDir": true, "label": "a\u{202E}b"]
        ]]
        let safeExport = try ProfileFile.export(config: snapshot(portableConfig).config, home: box.home)
        let thresholds = list([[("name", "\"low\""), ("hardThreshold", "80.5")]],
                              settings: "{\n    \"suggestThreshold\": 75,\n    \"hardThreshold\": 95\n  }")
        let stricter: Obj = ["profiles": [["name": "base", "dir": "@ROOT@/home/.claude", "exportConfigDir": false,
                                         "suggestThreshold": 60, "hardThreshold": 70], ["name": "old", "dir": "@ROOT@/home/.claude-old",
                                                                                         "exportConfigDir": true, "suggestThreshold": 96]]]
        let choices = ProfileImport.Choices(settings: true)
        let thresholdFacts = ProfileImport.Facts(places: ["low": .init(.free)], storedKeys: ["low": .absent])
        let thresholdPlan = try ProfileImport.plan(read(thresholds), in: snapshot(stricter), facts: thresholdFacts, choices: choices, env: env)
        let merged: Obj = ["name": "merged thresholds clash", "config": stricter, "file": thresholds,
                           "home_facts": try enc(thresholdFacts), "choices": try enc(choices), "has_paid_use": thresholdPlan.hasPaidUse,
                           "out": ["adds": thresholdPlan.adds, "changes": thresholdPlan.changes,
                                   "left_out": thresholdPlan.leftOut, "stays": thresholdPlan.stays]]
        var rejected: [Obj] = refusals.map { name, input, _ in ["name": name, "file": input, "refused": refusal { _ = try read(input) }] }
        rejected.append(["name": "oversize", "file": ["repeat": " ", "times": 1_048_577],
                         "refused": refusal { _ = try ProfileFile.read(Data(repeating: 32, count: 1_048_577)) }])
        try check("profile_file.json", [
            "export": [["name": "portable settings", "config": config, "out": text, "included": exported.included, "omitted": exported.omitted],
                       ["name": "effective folder and safe text", "config": portableConfig, "out": String(decoding: safeExport.data, as: UTF8.self),
                        "included": safeExport.included, "omitted": safeExport.omitted]],
            "read": [["name": "CRLF", "file": text.replacingOccurrences(of: "\n", with: "\r\n"), "refused": refusal { _ = try read(text.replacingOccurrences(of: "\n", with: "\r\n")) }],
                     ["name": "desk is not a key", "file": safePortableText, "refused": refusal { _ = try read(safePortableText) }]] + rejected,
            "plan": plans + [conflict, merged]
        ])
    }
}
#endif
