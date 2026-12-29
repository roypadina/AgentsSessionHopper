import Foundation

/// `install-hooks` / `uninstall-hooks`: optional, explicit, per profile. Makes sessions started WITHOUT
/// `sessionhopper` on that profile report usage too, by putting our status line (chaining the user's own)
/// and a StopFailure hook into the profile's `settings.json`. Idempotent; uninstall restores the user's
/// status line. A copy of the file is kept in `backups/` before every write.
/// Supervised sessions never need this: they get the same through `--settings`.
public enum HookInstaller {
    static func settingsURL(_ profile: Profile) -> URL {
        // Write through a symlinked settings.json instead of replacing the link.
        URL(fileURLWithPath: profile.dir).appendingPathComponent("settings.json").resolvingSymlinksInPath()
    }

    public static func hookCommand(_ selfPath: String, profile: String) -> String {
        "\(FileIO.shellQuote(selfPath)) hook --profile \(profile)"
    }

    public static func statusLineCommand(_ selfPath: String, profile: String) -> String {
        "\(FileIO.shellQuote(selfPath)) statusline --profile \(profile)"
    }

    public static func isInstalled(_ profile: Profile) -> Bool {
        guard let obj = FileIO.jsonObject(FileIO.read(settingsURL(profile))) else { return false }
        return StatusLineBridge.isOurs((obj["statusLine"] as? [String: Any])?["command"] as? String, kind: "statusline")
    }

    @discardableResult
    public static func install(_ profile: Profile, env: HopperEnvironment) throws -> [String] {
        var (obj, did) = try load(profile, env: env)
        var hooks = obj["hooks"] as? [String: Any] ?? [:]
        var (groups, _) = withoutOurs(hooks["StopFailure"])
        groups.append(["hooks": [["type": "command", "command": hookCommand(env.selfPath, profile: profile.name), "timeout": 10]]])
        hooks["StopFailure"] = groups
        obj["hooks"] = hooks
        did.append("StopFailure hook set")

        let existing = obj["statusLine"] as? [String: Any]
        let command = existing?["command"] as? String
        let destination = env.paths.savedStatusLine(profile.name)
        let previous = StatusLineBridge.savedStatusLine(command, fallback: profile.name, paths: env.paths)
        if !StatusLineBridge.isOurs(command, kind: "statusline") {
            if let existing {
                try FileIO.write(JSONSerialization.data(withJSONObject: existing, options: [.sortedKeys]), to: destination)
                did.append("your status line is kept and still shown")
            } else {
                FileIO.remove(destination)
            }
        } else if let previous, previous != destination {
            // The new wrapper uses this name. An open session may still use the old wrapper and its backup.
            if FileIO.exists(previous) {
                try FileIO.write(Data(contentsOf: previous), to: destination)
            } else {
                FileIO.remove(destination)
            }
        }
        var ours: [String: Any] = ["type": "command", "command": statusLineCommand(env.selfPath, profile: profile.name)]
        for key in ["padding", "refreshInterval", "hideVimModeIndicator"] { ours[key] = existing?[key] }
        obj["statusLine"] = ours
        did.append("status line set")
        try save(obj, profile)
        return did
    }

    @discardableResult
    public static func uninstall(_ profile: Profile, env: HopperEnvironment) throws -> [String] {
        var (obj, did) = try load(profile, env: env)
        let command = (obj["statusLine"] as? [String: Any])?["command"] as? String
        let saved = StatusLineBridge.savedStatusLine(command, fallback: profile.name, paths: env.paths)
        did += takeOut(&obj, profile, env.paths)
        try save(obj, profile)
        // One that cannot be read stays, for the user to look at.
        if let saved, FileIO.jsonObject(FileIO.read(saved)) != nil { FileIO.remove(saved) }
        return did
    }

    /// `profile`'s settings without what `install` put in, for a copy into another profile. nil: there is nothing of ours in them.
    static func settingsWithoutOurs(_ profile: Profile, paths: StatePaths?) -> Data? {
        guard var obj = FileIO.jsonObject(FileIO.read(settingsURL(profile))) else { return nil }
        guard !takeOut(&obj, profile, paths).isEmpty else { return nil }
        return try? JSONSerialization.data(withJSONObject: obj, options: [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes]) + Data("\n".utf8)
    }

    private static func takeOut(_ obj: inout [String: Any], _ profile: Profile, _ paths: StatePaths?) -> [String] {
        var did: [String] = []
        if var hooks = obj["hooks"] as? [String: Any] {
            let (groups, removed) = withoutOurs(hooks["StopFailure"])
            if removed {
                hooks["StopFailure"] = groups.isEmpty ? nil : groups
                obj["hooks"] = hooks.isEmpty ? nil : hooks
                did.append("StopFailure hook removed")
            }
        }
        let command = (obj["statusLine"] as? [String: Any])?["command"] as? String
        if StatusLineBridge.isOurs(command, kind: "statusline") {
            let saved = paths.flatMap { StatusLineBridge.savedStatusLine(command, fallback: profile.name, paths: $0) }
                .flatMap { FileIO.jsonObject(FileIO.read($0)) }
            obj["statusLine"] = saved
            did.append(saved == nil ? "status line removed" : "your status line restored")
        }
        return did
    }

    private static func load(_ profile: Profile, env: HopperEnvironment) throws -> ([String: Any], [String]) {
        let url = settingsURL(profile)
        guard FileManager.default.fileExists(atPath: profile.dir) else { throw HopperError("profile dir \(profile.dir) does not exist") }
        guard FileIO.exists(url) else { return ([:], []) }
        guard let data = FileIO.read(url) else { throw HopperError("\(url.path) cannot be read; nothing was changed") }
        guard !data.isEmpty else { return ([:], []) }
        guard let obj = FileIO.jsonObject(data) else {
            throw HopperError("\(url.path) is not a JSON object; fix it first, nothing was changed")
        }
        let stamp = Int(FileIO.now())
        let backup = env.paths.backupsDir.appendingPathComponent("\(profile.name)-settings-\(stamp).json")
        try FileIO.write(data, to: backup)
        return (obj, ["backup: \(env.tilde(backup.path))"])
    }

    private static func save(_ obj: [String: Any], _ profile: Profile) throws {
        // Key order changes (JSONSerialization does not keep it); content does not.
        let data = try JSONSerialization.data(withJSONObject: obj, options: [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes])
        try FileIO.write(data + Data("\n".utf8), to: settingsURL(profile))
    }

    private static func withoutOurs(_ any: Any?) -> (groups: [Any], removed: Bool) {
        var removed = false
        let groups = (any as? [Any] ?? []).compactMap { value -> Any? in
            guard var group = value as? [String: Any], let hooks = group["hooks"] as? [Any] else { return value }
            let kept = hooks.filter {
                !StatusLineBridge.isOurs(($0 as? [String: Any])?["command"] as? String, kind: "hook")
            }
            guard kept.count != hooks.count else { return value }
            removed = true
            guard !kept.isEmpty else { return nil }
            group["hooks"] = kept
            return group
        }
        return (groups, removed)
    }
}
