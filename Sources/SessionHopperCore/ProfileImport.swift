import Foundation

/// Plans use values only. The same preview can be presented by a sheet or the CLI.
public enum ProfileImport {
    public struct Choices: Codable, Equatable, Sendable {
        public var settings: Bool
        public var allowPaid: Bool

        public init(settings: Bool = false, allowPaid: Bool = false) {
            self.settings = settings
            self.allowPaid = allowPaid
        }
    }

    public struct Snapshot: Sendable {
        public let config: HopperConfig
        fileprivate let bytes: Data?
        fileprivate let path: URL
    }

    public struct Facts: Codable, Equatable, Sendable {
        public enum Folder: String, Codable, Sendable { case free, profile, unsafe }
        public struct Place: Codable, Equatable, Sendable {
            public var folder: Folder
            public var spelling: String?
            public var owner: String?
            public init(_ folder: Folder, spelling: String? = nil, owner: String? = nil) {
                self.folder = folder
                self.spelling = spelling
                self.owner = owner
            }
        }
        /// Maps are keyed by the names in the file, before local spelling or folder fallbacks are applied.
        public var places: [String: Place]
        public var storedKeys: [String: Gateway.StoredKey]
        public init(places: [String: Place], storedKeys: [String: Gateway.StoredKey]) {
            self.places = places
            self.storedKeys = storedKeys
        }
    }

    public struct Plan: Sendable {
        public fileprivate(set) var adds: [String] = []
        public fileprivate(set) var changes: [String] = []
        public fileprivate(set) var leftOut: [String] = []
        public fileprivate(set) var stays: [String] = []
        public let choices: Choices
        public var hasPaidUse: Bool { file.hasPaidUse }
        /// The choice about paid use changes something: only a profile this import adds takes it from the file.
        public var offersPaidUse: Bool {
            added.contains { profile in file.profiles.contains { $0.name == profile.name && $0.extraUsage == true } }
        }
        public var hasChanges: Bool { refusal == nil && next != source.config }
        public fileprivate(set) var refusal: String?

        fileprivate let file: ProfileFile
        fileprivate let source: Snapshot
        fileprivate let home: URL
        fileprivate var next: HopperConfig
        fileprivate var newFolders: [Profile] = []

        fileprivate var added: [Profile] { Array(next.profiles.dropFirst(source.config.profiles.count)) }
    }

    public struct Login: Equatable, Sendable {
        public enum State: String, Sendable { case needsSignIn, signedIn, notChecked }
        public let name: String
        public let state: State
        public var sentence: String {
            switch state {
            case .needsSignIn: return "'\(name)' still needs a sign-in. Run sessionhopper login \(name)."
            case .signedIn: return "'\(name)' is signed in."
            case .notChecked: return "'\(name)' was not checked. To sign in, run sessionhopper login \(name)."
            }
        }
    }

    public struct Result: Sendable {
        public let added: [Profile]
        public let logins: [Login]
    }

    public typealias KeyCheck = (String, HopperEnvironment) -> Gateway.StoredKey

    private static let stale = HopperError("The settings have changed since. Look again.")
    private static let diskChanged = HopperError("The profile folders or stored keys have changed since. Look again.")
    private static let configUnreadable = HopperError("The current settings could not be read. Correct the settings file and try again.")

    public static func snapshot(_ paths: StatePaths) throws -> Snapshot {
        let bytes = try configBytes(paths)
        guard let bytes, !bytes.isEmpty else { return Snapshot(config: HopperConfig(), bytes: bytes, path: paths.config) }
        guard let config = try? JSONDecoder().decode(HopperConfig.self, from: bytes) else { throw configUnreadable }
        return Snapshot(config: config, bytes: bytes, path: paths.config)
    }

    private static func configBytes(_ paths: StatePaths) throws -> Data? {
        switch FileIO.kind(paths.config) {
        case .missing: return nil
        case .file:
            if let data = FileIO.read(paths.config) { return data }
            fallthrough
        default: throw configUnreadable
        }
    }

    private static func configMatches(_ bytes: Data?, at paths: StatePaths) -> Bool {
        do { return try configBytes(paths) == bytes }
        catch { return false }
    }

    public static func facts(for file: ProfileFile, in source: Snapshot, env: HopperEnvironment,
                             storedKey: KeyCheck = Gateway.storedKey) -> Facts {
        let homeEntries = try? FileIO.fm.contentsOfDirectory(atPath: env.home.path)
        let byFolder = Dictionary(grouping: homeEntries ?? [], by: ProfileFile.fold)
        let local = source.config.profiles
        let owners = local.map { (foldedPath(Profiles.effectiveDirectory($0, home: env.home).path), $0.name) }
        let names = Set(local.map { ProfileFile.fold($0.name) })
        var facts = Facts(places: [:], storedKeys: [:])
        for entry in file.profiles where !names.contains(ProfileFile.fold(entry.name)) {
            let folder = folderName(entry)
            let spellings = byFolder[ProfileFile.fold(folder)] ?? []
            let spelling = spellings.count == 1 ? spellings[0] : folder
            let dir = env.home.appendingPathComponent(spelling)
            let kind = FileIO.kind(dir)
            guard kind == .missing || kind == .directory else {
                facts.places[entry.name] = .init(.unsafe, spelling: spelling)
                continue
            }
            let path = foldedPath(dir.path)
            let owner = owners.first { $0.0 == path }?.1
            let status: Facts.Folder
            if homeEntries == nil || spellings.count > 1 || isStore(dir.path, source.config, home: env.home) {
                status = .unsafe
            } else if kind == .missing {
                status = .free
            } else {
                status = looksLikeProfile(dir, home: env.home) ? .profile : .unsafe
            }
            facts.places[entry.name] = .init(status, spelling: spelling, owner: owner)
            if owner == nil, status != .unsafe { facts.storedKeys[entry.name] = storedKey(entry.name, env) }
        }
        return facts
    }

    private static func foldedPath(_ path: String) -> String {
        ProfileFile.fold(McpShare.resolvedPath(URL(fileURLWithPath: path).standardizedFileURL))
    }

    static func isStore(_ path: String, _ config: HopperConfig, home: URL) -> Bool {
        let place = foldedPath(path)
        return [McpShare.store(config, home: home), home.appendingPathComponent(".claude-mcp-store").path].contains {
            McpShare.foldersOverlap(place, foldedPath($0))
        }
    }

    private static func folderName(_ entry: ProfileFile.Entry) -> String { entry.folder ?? ".claude-" + entry.name }

    private static func safeProfileFiles(_ dir: URL, home: URL) -> Bool {
        let files = [".credentials.json", ".claude.json", "settings.json", "settings.local.json"].map { dir.appendingPathComponent($0) }
        let defaultFile = ProfileFile.fold(dir.lastPathComponent) == ".claude" ? [home.appendingPathComponent(".claude.json")] : []
        return FileIO.kind(dir) == .directory && (files + defaultFile).allSatisfy {
            let kind = FileIO.kind($0)
            return kind == .missing || kind == .file
        }
    }

    private static func looksLikeProfile(_ dir: URL, home: URL) -> Bool {
        guard safeProfileFiles(dir, home: home) else { return false }
        if ProfileFile.fold(dir.lastPathComponent) == ".claude" { return true }
        return ["settings.json", ".claude.json", ".credentials.json"].contains { FileIO.kind(dir.appendingPathComponent($0)) == .file }
            || FileIO.kind(dir.appendingPathComponent("projects").resolvingSymlinksInPath()) == .directory
    }

    public static func plan(_ file: ProfileFile, in source: Snapshot, facts: Facts, choices: Choices = Choices(),
                            env: HopperEnvironment) -> Plan {
        plan(file, in: source, facts: facts, choices: choices, env: env, appSettings: choices.settings ? file.settings : nil)
    }

    private static func plan(_ file: ProfileFile, in source: Snapshot, facts: Facts, choices: Choices,
                             env: HopperEnvironment, appSettings: ProfileFile.Settings?) -> Plan {
        var plan = Plan(choices: choices, file: file, source: source, home: env.home, next: source.config)
        let local = source.config.profiles
        let suggest = appSettings?.suggestThreshold ?? source.config.suggestThreshold
        let hard = appSettings?.hardThreshold ?? source.config.hardThreshold
        func conflict(_ entry: ProfileFile.Entry) -> String? {
            thresholdConflict(entry.suggestThreshold ?? suggest, entry.hardThreshold ?? hard)
        }
        var mapping: [String: String] = [:]
        var claimed: [String: String] = [:]
        for entry in file.profiles {
            let name = ProfileFile.fold(entry.name)
            let matches = local.indices.filter { ProfileFile.fold(local[$0].name) == name }
            if let index = matches.first {
                let p = local[index]
                if matches.count > 1 {
                    plan.leftOut.append("'\(entry.name)' matches more than one profile here. Give them different names and import again.")
                } else if p.isGateway {
                    plan.leftOut.append("'\(p.name)' is an API-key profile here. Remove it from the list and import again to use that name.")
                } else if choices.settings, let reason = conflict(entry) {
                    plan.leftOut.append("Settings for '\(p.name)' were left out. \(reason)")
                    plan.stays.append("'\(p.name)' stays as it is.")
                } else {
                    mapping[name] = p.name
                }
                continue
            }

            let folder = folderName(entry)
            let place = facts.places[entry.name] ?? .init(.unsafe)
            let spelling = place.spelling ?? folder
            let dir = env.home.appendingPathComponent(spelling)
            let display = env.tilde(dir.path)
            if let owner = place.owner {
                plan.leftOut.append("\(display) is '\(owner)' here. To use the name '\(entry.name)', remove '\(owner)' from the list (its folder and sign-in stay) and import again.")
            } else if let other = claimed[ProfileFile.fold(folder)] {
                plan.leftOut.append("\(display) is used by '\(other)' in this import. Export profiles with different folders and try again.")
            } else if place.folder == .unsafe || !ProfileFile.validFolder(spelling) || ProfileFile.fold(spelling) != ProfileFile.fold(folder) {
                plan.leftOut.append("\(display) cannot be used for '\(entry.name)'. Check that it is a Claude profile folder with no links to its settings or sign-in files, or move it aside and import again.")
            } else if facts.storedKeys[entry.name] == .present {
                plan.leftOut.append("A key or token is still stored for '\(entry.name)'. Run sessionhopper profiles key \(entry.name) --remove and import again.")
            } else if facts.storedKeys[entry.name] != .absent {
                plan.leftOut.append("Could not check for a stored key or token for '\(entry.name)'. Check the credential store and import again.")
            } else if local.contains(where: { $0.label.map(ProfileFile.fold) == name }) {
                plan.leftOut.append("'\(entry.name)' is already a label here. Change that label and import again.")
            } else if let reason = conflict(entry) {
                plan.leftOut.append("'\(entry.name)' was left out. \(reason)")
            } else {
                var p = Profile(name: entry.name, dir: dir.path, exportConfigDir: spelling != ".claude")
                p.extraUsage = choices.allowPaid && entry.extraUsage == true
                p.extraPriority = entry.extraPriority
                p.warmup = WarmupSettings()
                p.warmup?.enabled = false
                plan.next.profiles.append(p)
                mapping[name] = p.name
                claimed[ProfileFile.fold(folder)] = p.name
                var sentence = place.folder == .profile
                    ? "Add '\(p.name)' from \(display). It keeps the sign-in it has. Check that it is the right account."
                    : "Add '\(p.name)' in a new folder at \(display)."
                if !p.exportConfigDir { sentence += " It uses Claude's default sign-in." }
                if p.extraUsage == true { sentence += " Paid extra usage is allowed." }
                plan.adds.append(sentence)
                if place.folder == .free { plan.newFolders.append(p) }
            }
        }

        for entry in file.profiles {
            guard let name = mapping[ProfileFile.fold(entry.name)], let i = plan.next.profiles.firstIndex(where: { $0.name == name }) else { continue }
            let adding = i >= local.count
            var p = plan.next.profiles[i]
            let old = p
            if adding || choices.settings {
                if let label = entry.label, p.label != label, plan.next.profiles.contains(where: { other in
                    other.name != name && [other.name, other.label].compactMap { $0 }.contains {
                        ProfileFile.fold($0).utf8.elementsEqual(ProfileFile.fold(label).utf8)
                    }
                }) {
                    let action = adding ? "Add '\(name)' without its label." : "Keep the label for '\(name)' as it is."
                    plan.leftOut.append("\(action) The file's label is already used here. Change the label that uses it and import again.")
                } else {
                    p.label = entry.label
                }
                p.priority = entry.priority
                p.suggestThreshold = entry.suggestThreshold
                p.hardThreshold = entry.hardThreshold
                p.weeklyBlockThreshold = entry.weeklyBlockThreshold
                plan.next.profiles[i] = p
            }
            if !adding {
                let fields = [
                    change("Label", old.label, p.label),
                    change("Priority", old.priority, p.priority),
                    change("Suggest threshold", old.suggestThreshold, p.suggestThreshold),
                    change("Hard threshold", old.hardThreshold, p.hardThreshold),
                    change("Weekly block threshold", old.weeklyBlockThreshold, p.weeklyBlockThreshold)
                ].compactMap { $0 }
                if fields.isEmpty { plan.stays.append("'\(name)' stays as it is.") }
                plan.changes += fields.map { "'\(name)': " + $0 }
            }
        }
        if let settings = appSettings {
            let conflict = thresholdConflict(suggest, hard) ?? plan.next.profiles.lazy.compactMap { profile in
                thresholdConflict(profile.suggestThreshold ?? suggest, profile.hardThreshold ?? hard).map { "'\(profile.name)': " + $0 }
            }.first
            if let conflict {
                // Replan the profiles against the settings they would actually inherit.
                var fallback = Self.plan(file, in: source, facts: facts, choices: choices, env: env, appSettings: nil)
                fallback.leftOut.append("App settings were left out. \(conflict)")
                return fallback
            }
            plan.changes += applySettings(settings, to: &plan.next, mapping: mapping)
        } else if file.settings != nil {
            plan.stays.append("App settings stay as they are.")
        }
        if plan.next != source.config {
            do { try plan.next.validateForSave() }
            catch {
                plan.refusal = "The merged settings could not be saved. \(error)"
                plan.adds = []
                plan.changes = []
            }
        }
        return plan
    }

    private static func thresholdConflict(_ suggest: Double, _ hard: Double) -> String? {
        guard !(suggest > 0 && suggest < hard && hard <= 100) else { return nil }
        func number(_ value: Double) -> String { Int(exactly: value).map(String.init) ?? String(value) }
        return "The suggest threshold (\(number(suggest))%) must be above 0% and below the hard threshold (\(number(hard))%), which can be at most 100%."
    }

    private static func change<T: Equatable>(_ title: String, _ old: T?, _ new: T?) -> String? {
        guard old != new else { return nil }
        func word(_ v: T?) -> String {
            guard let v else { return "default" }
            if let n = v as? Double { return ProfileFile.number(n) }
            if let b = v as? Bool { return b ? "on" : "off" }
            return String(describing: v)
        }
        return "\(title): \(word(old)) → \(word(new))."
    }

    private static func applySettings(_ settings: ProfileFile.Settings, to config: inout HopperConfig,
                                      mapping: [String: String]) -> [String] {
        var changes: [String] = []
        func assign<T: Equatable>(_ title: String, _ key: WritableKeyPath<HopperConfig, T>, _ value: T?) {
            guard let value, let sentence = change(title, config[keyPath: key], value) else { return }
            config[keyPath: key] = value
            changes.append(sentence)
        }
        assign("Suggest threshold", \.suggestThreshold, settings.suggestThreshold)
        assign("Hard threshold", \.hardThreshold, settings.hardThreshold)
        assign("Weekly block threshold", \.weeklyBlockThreshold, settings.weeklyBlockThreshold)
        assign("Automatic moves", \.autoMove, settings.autoMove)
        assign("Move now at hard threshold", \.moveNowAtHard, settings.moveNowAtHard)
        assign("Wait for reset", \.waitForReset, settings.waitForReset)
        assign("Idle guard", \.idleGuard, settings.idleGuard)
        assign("Guard idle minutes", \.guardIdleMinutes, settings.guardIdleMinutes)
        for (kind, style) in (settings.alertStyles ?? [:]).sorted(by: { $0.key < $1.key }) {
            if let sentence = change("Pop-up style for \(kind)", config.alertStyles[kind], style) {
                changes.append(sentence)
                config.alertStyles[kind] = style
            }
        }
        // Merge only the pop-up leaf. The ordinary wildcard setter also clears per-profile choices.
        for (target, rules) in (settings.popups ?? [:]).sorted(by: { $0.key < $1.key }) {
            guard let name = target == "*" ? "*" : mapping[ProfileFile.fold(target)] else { continue }
            for (kind, show) in rules.sorted(by: { $0.key < $1.key }) {
                var rule = config.alerts.rules[name]?[kind] ?? AlertRule()
                if let sentence = change("Pop-up for \(name), \(kind)", rule.mac, show) {
                    changes.append(sentence)
                    rule.mac = show
                    config.alerts.rules[name, default: [:]][kind] = rule
                }
            }
        }
        return changes
    }

    private struct Backup: Codable {
        let added: [String]
        let madeFolders: [String]
        let hadConfig: Bool
        let beforeByteCount: Int
        let beforeChecksum: String
    }

    private struct Created {
        let url: URL
        let identity: FileIO.Identity
        let directory: Bool

        init(_ url: URL, directory: Bool) throws {
            guard let identity = FileIO.identity(url) else { throw diskChanged }
            self.url = url
            self.identity = identity
            self.directory = directory
        }

        func remove() {
            guard FileIO.identity(url) == identity else { return }
            if directory { _ = rmdir(url.path) } else { _ = unlink(url.path) }
        }
    }

    private struct ProjectsLink {
        let name: String
        let item: Created
        let projects: URL
        let target: URL
        let targetIdentity: FileIO.Identity

        func verify() throws {
            guard FileIO.kind(item.url) == .link, FileIO.identity(item.url) == item.identity,
                  resolvedPath(item.url) == target.path, resolvedPath(projects) == target.path,
                  FileIO.kind(target) == .directory, FileIO.identity(target) == targetIdentity else {
                throw HopperError("The projects link for '\(name)' could not be verified.")
            }
        }
    }

    private static func resolvedPath(_ url: URL) -> String? {
        guard let resolved = realpath(url.path, nil) else { return nil }
        defer { free(resolved) }
        return String(cString: resolved)
    }

    private static func locked<T>(_ paths: StatePaths, _ work: () throws -> T) throws -> T {
        do { try FileIO.fm.createDirectory(at: paths.root, withIntermediateDirectories: true) }
        catch { throw HopperError("The profile import could not be started. Check the settings folder and try again.") }
        let lock = open(paths.profileImportLock.path, O_CREAT | O_RDWR | O_CLOEXEC | O_NOFOLLOW, 0o600)
        guard lock >= 0 else { throw HopperError("The profile import could not be started. Check the settings folder and try again.") }
        defer { close(lock) }
        guard flock(lock, LOCK_EX) == 0 else { throw HopperError("The profile import could not be started. Try again.") }
        return try work()
    }

    public static func apply(_ plan: Plan, env: HopperEnvironment, storedKey: KeyCheck = Gateway.storedKey) throws -> Result {
        try apply(plan, env: env, storedKey: storedKey, makeFolder: FileIO.makePrivateDirectory, save: FileIO.write)
    }

    static func apply(_ plan: Plan, env: HopperEnvironment, storedKey: KeyCheck, makeFolder: (URL) throws -> Void,
                      save: (Data, URL) throws -> Void) throws -> Result {
        guard env.home == plan.home, env.paths.config == plan.source.path,
              configMatches(plan.source.bytes, at: env.paths) else { throw stale }
        if let refusal = plan.refusal { throw HopperError(refusal) }
        guard plan.hasChanges else { return Result(added: [], logins: []) }
        try plan.next.validateForSave()
        let after = try FileIO.encoded(plan.next)
        return try locked(env.paths) {
            guard configMatches(plan.source.bytes, at: env.paths) else { throw stale }
            let current = facts(for: plan.file, in: plan.source, env: env, storedKey: storedKey)
            let again = Self.plan(plan.file, in: plan.source, facts: current, choices: plan.choices, env: env)
            guard again.next == plan.next, again.newFolders == plan.newFolders else { throw diskChanged }

            let newNames = Set(plan.newFolders.map(\.name))
            var roots: [URL: FileIO.Identity] = [:]
            for p in plan.added where !newNames.contains(p.name) {
                let dir = URL(fileURLWithPath: p.dir)
                guard let identity = FileIO.identity(dir) else { throw diskChanged }
                roots[dir] = identity
            }
            let parent = env.paths.backupsDir
            let time = String(format: "%020lld", Int64(FileIO.now() * 1_000_000))
            let backup = parent.appendingPathComponent("profiles-import-\(time)-\(UUID().uuidString)")
            let before = plan.source.bytes ?? Data()
            let backupKind = FileIO.kind(parent)
            guard backupKind == .missing || backupKind == .directory else { throw backupFolderProblem }
            do {
                if backupKind == .missing { try FileIO.makePrivateDirectory(parent) }
                guard FileIO.kind(parent) == .directory else { throw backupFolderProblem }
                try FileIO.makePrivateDirectory(backup)
                try Gateway.writePrivate(before, to: backup.appendingPathComponent(plan.source.bytes == nil ? "no-before" : "before.json"))
                try Gateway.writePrivate(after, to: backup.appendingPathComponent("after.json"))
            } catch {
                throw HopperError("The profile import backup could not be written. Check the settings folder and try again.")
            }

            var created: [Created] = []
            var saved = false
            do {
                let links = try makeFolders(plan, env: env, makeFolder: makeFolder, created: &created)
                let metadata = Backup(added: plan.added.map(\.name),
                                      madeFolders: created.filter(\.directory).map { env.tilde($0.url.path) },
                                      hadConfig: plan.source.bytes != nil, beforeByteCount: before.count,
                                      beforeChecksum: ProfileFile.checksum(before))
                let pending = backup.appendingPathComponent("pending.json")
                try Gateway.writePrivate(FileIO.encoded(metadata), to: pending)
                for item in created where item.directory { roots[item.url] = item.identity }
                for p in plan.added {
                    let dir = URL(fileURLWithPath: p.dir)
                    guard storedKey(p.name, env) == .absent,
                          !isStore(p.dir, plan.next, home: env.home),
                          newNames.contains(p.name) ? safeProfileFiles(dir, home: env.home) : looksLikeProfile(dir, home: env.home)
                    else { throw diskChanged }
                    if let mark = try LoginStore.markForImport(p.name, env.paths) {
                        created.append(try Created(mark, directory: false))
                    }
                }
                if !plan.added.isEmpty {
                    let homeEntries = try FileIO.fm.contentsOfDirectory(atPath: env.home.path)
                    let spellings = Dictionary(grouping: homeEntries, by: ProfileFile.fold)
                    guard roots.allSatisfy({ FileIO.identity($0.key) == $0.value }),
                          plan.added.allSatisfy({ profile in
                              let folder = URL(fileURLWithPath: profile.dir).lastPathComponent
                              return spellings[ProfileFile.fold(folder)] == [folder]
                          }) else { throw diskChanged }
                }
                for link in links { try link.verify() }
                guard configMatches(plan.source.bytes, at: env.paths) else { throw stale }
                try save(after, env.paths.config)
                saved = true
                if rename(pending.path, backup.appendingPathComponent("complete.json").path) != 0 {
                    throw HopperError("The profile import backup could not be completed.")
                }
            } catch {
                // A writer outside import may since have made its own changes. Keep the folders and backup in that case.
                if saved {
                    guard configMatches(after, at: env.paths) else { throw stale }
                    try restore(plan.source.bytes, at: env.paths.config)
                }
                for item in created.reversed() { item.remove() }
                if let error = error as? HopperError { throw error }
                throw HopperError("The profile import could not be saved. Check the profile and settings folders and try again.")
            }
            return Result(added: plan.added, logins: plan.added.map { Login(name: $0.name, state: .notChecked) })
        }
    }

    private static func makeFolders(_ plan: Plan, env: HopperEnvironment, makeFolder: (URL) throws -> Void,
                                    created: inout [Created]) throws -> [ProjectsLink] {
        guard !plan.newFolders.isEmpty else { return [] }
        let home = env.home
        guard let base = plan.source.config.profiles.first(where: { !$0.isGateway })
            ?? plan.added.first(where: { ProfileFile.fold(URL(fileURLWithPath: $0.dir).lastPathComponent) == ".claude" })
            ?? plan.added.first else { return [] }
        let baseDir = Profiles.effectiveDirectory(base, home: home)
        let newBase = plan.newFolders.contains { $0.name == base.name }
        func make(_ url: URL) throws -> Created {
            try makeFolder(url)
            return try Created(url, directory: true)
        }
        if newBase { created.append(try make(baseDir)) }
        let projects = baseDir.appendingPathComponent("projects")
        // An adopted profile is left alone. If it has no history yet, it cannot serve new folders.
        guard FileIO.kind(baseDir) == .directory, !isStore(baseDir.path, plan.next, home: home) else {
            throw HopperError("The base profile folder cannot be used. Check it and import again.")
        }
        if FileIO.kind(projects) == .missing {
            if !newBase, plan.added.contains(where: { $0.name == base.name }) {
                throw HopperError("The base profile has no projects folder. Start Claude there once and import again.")
            }
            created.append(try make(projects))
        }
        guard let resolved = resolvedPath(projects) else { throw HopperError("The base projects folder cannot be used. Check it and import again.") }
        let target = URL(fileURLWithPath: resolved)
        guard FileIO.kind(target) == .directory, !isStore(target.path, plan.next, home: home),
              let identity = FileIO.identity(target) else {
            throw HopperError("The base projects folder cannot be used. Check it and import again.")
        }
        var links: [ProjectsLink] = []
        for p in plan.newFolders where p.name != base.name {
            let dir = URL(fileURLWithPath: p.dir)
            created.append(try make(dir))
            let link = dir.appendingPathComponent("projects")
            try FileIO.fm.createSymbolicLink(at: link, withDestinationURL: target)
            let item = try Created(link, directory: false)
            created.append(item)
            let verification = ProjectsLink(name: p.name, item: item, projects: projects, target: target, targetIdentity: identity)
            try verification.verify()
            links.append(verification)
        }
        return links
    }

    /// Call on a background worker after applying. Uncertain checks leave the signed-out mark in place.
    public static func checkLogins(_ result: Result, env: HopperEnvironment) -> Result {
        let logins = result.added.map { p -> Login in
            func stillHere() -> Bool {
                guard let config = try? snapshot(env.paths).config, let local = config.profile(named: p.name) else { return false }
                return local == p && !isStore(p.dir, config, home: env.home)
                    && safeProfileFiles(URL(fileURLWithPath: p.dir), home: env.home)
            }
            guard stillHere(), let signedIn = Claude.importedLogin(p, env: env), stillHere() else {
                return Login(name: p.name, state: .notChecked)
            }
            LoginStore.record(p.name, loggedIn: signedIn, env.paths)
            return Login(name: p.name, state: signedIn ? .signedIn : .needsSignIn)
        }
        return Result(added: result.added, logins: logins)
    }

    public struct Undo: Sendable {
        public let sentences: [String]
        fileprivate let backup: URL
        fileprivate let before: Data?
        fileprivate let after: Data
        fileprivate let removed: [Profile]
    }

    private static let manualUndo = "Remove the added profiles by hand with sessionhopper profiles remove <name>."
    private static let backupFolderProblem = HopperError("The import backups folder must be a real folder.")
    private static let unreadableBackup = HopperError("The import backup could not be read. \(manualUndo)")

    public static func hasUndoBackup(_ paths: StatePaths) -> Bool { (try? latestBackup(paths)) != nil }

    private static func latestBackup(_ paths: StatePaths) throws -> URL? {
        let kind = FileIO.kind(paths.backupsDir)
        if kind == .missing { return nil }
        guard kind == .directory else { throw backupFolderProblem }
        guard let dirs = try? FileIO.fm.contentsOfDirectory(at: paths.backupsDir, includingPropertiesForKeys: nil) else {
            throw HopperError("The import backups could not be read. \(manualUndo)")
        }
        return dirs.sorted(by: { $0.lastPathComponent > $1.lastPathComponent }).first(where: {
            $0.lastPathComponent.hasPrefix("profiles-import-") && FileIO.kind($0) == .directory
                && FileIO.kind($0.appendingPathComponent("complete.json")) == .file
        })
    }

    public static func planUndo(env: HopperEnvironment) throws -> Undo? {
        guard let latest = try latestBackup(env.paths) else { return nil }
        guard let meta = FileIO.decode(Backup.self, from: latest.appendingPathComponent("complete.json")),
              let after = backupBytes("after.json", in: latest),
              let config = try? JSONDecoder().decode(HopperConfig.self, from: after)
        else { throw unreadableBackup }
        guard let before = backupBytes(meta.hadConfig ? "before.json" : "no-before", in: latest),
              before.count == meta.beforeByteCount, ProfileFile.checksum(before) == meta.beforeChecksum,
              meta.hadConfig || before.isEmpty,
              let original = before.isEmpty ? HopperConfig() : try? JSONDecoder().decode(HopperConfig.self, from: before)
        else { throw unreadableBackup }
        let originalNames = Set(original.profiles.map(\.name))
        let removed = config.profiles.filter { !originalNames.contains($0.name) }
        guard removed.map(\.name) == meta.added else { throw unreadableBackup }
        let sentences = ["Restore the settings from before the import."] + removed.map {
            "Remove '\($0.name)' from the list. Its folder and sign-in stay at \(env.tilde($0.dir))."
        }
        let undo = Undo(sentences: sentences, backup: latest, before: meta.hadConfig ? before : nil, after: after, removed: removed)
        try checkUndo(undo, env: env)
        return undo
    }

    /// Returns the warning to show when settings were restored but the removal ledger could not be written.
    public static func undo(_ plan: Undo, env: HopperEnvironment) throws -> String? {
        try undo(plan, env: env, running: Profiles.hasRunningSession)
    }

    static func undo(_ plan: Undo, env: HopperEnvironment, running: (Set<String>, StatePaths) -> Bool) throws -> String? {
        try locked(env.paths) {
            guard let latest = try planUndo(env: env), latest.backup == plan.backup, latest.before == plan.before,
                  latest.after == plan.after, latest.removed == plan.removed else { throw stale }
            func restoreBackup() throws {
                let complete = plan.backup.appendingPathComponent("complete.json")
                let undone = plan.backup.appendingPathComponent("undone.json")
                guard rename(complete.path, undone.path) == 0 else { throw HopperError("The import backup could not be updated. \(manualUndo)") }
                do {
                    try checkUndo(plan, env: env, running: running)
                    try checkUndoBytes(plan, env: env)
                    try restore(plan.before, at: env.paths.config)
                } catch {
                    _ = rename(undone.path, complete.path)
                    throw error
                }
            }
            if plan.removed.isEmpty {
                try restoreBackup()
                return nil
            }
            return try Gateway.withRemovalLock(env.paths) {
                try restoreBackup()
                return Gateway.recordRemovals(plan.removed, paths: env.paths) ? nil : Gateway.unrecordedRemoval
            }
        }
    }

    private static func backupBytes(_ name: String, in dir: URL) -> Data? {
        let url = dir.appendingPathComponent(name)
        return FileIO.kind(url) == .file ? FileIO.read(url) : nil
    }

    private static func checkUndo(_ plan: Undo, env: HopperEnvironment,
                                  running: (Set<String>, StatePaths) -> Bool = Profiles.hasRunningSession) throws {
        try checkUndoBytes(plan, env: env)
        let removed = Set(plan.removed.map(\.name))
        if running(removed, env.paths) {
            throw HopperError("A session is running on an added profile. End the session and try again, or remove the added profiles by hand with sessionhopper profiles remove <name>.")
        }
    }

    private static func checkUndoBytes(_ plan: Undo, env: HopperEnvironment) throws {
        guard configMatches(plan.after, at: env.paths) else {
            throw HopperError("The settings have changed since the import. \(manualUndo)")
        }
    }

    private static func restore(_ bytes: Data?, at config: URL) throws {
        if let bytes {
            do { try FileIO.write(bytes, to: config) }
            catch { throw HopperError("The previous settings could not be restored. \(manualUndo)") }
        } else if unlink(config.path) != 0 {
            throw HopperError("The previous settings could not be restored. \(manualUndo)")
        }
    }
}
