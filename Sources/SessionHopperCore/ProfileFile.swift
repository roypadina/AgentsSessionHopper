import Foundation

/// The portable profile list. Only fields named in this schema can leave the config.
public struct ProfileFile: Sendable {
    public static let filename = "AgentsSessionHopper profiles.json"
    static let app = "AgentsSessionHopper"
    static let maxBytes = 1_048_576

    struct Entry: Decodable, Sendable {
        var name: String
        var folder: String?
        var label: String?
        var priority: Int?
        var suggestThreshold: Double?
        var hardThreshold: Double?
        var weeklyBlockThreshold: Double?
        var extraUsage: Bool?
        var extraPriority: Int?

        var fields: Fields {
            [("name", quote(name)), ("folder", folder.map(quote)), ("label", label.map(quote)),
             ("priority", priority.map(String.init)), ("suggestThreshold", suggestThreshold.map(number)),
             ("hardThreshold", hardThreshold.map(number)), ("weeklyBlockThreshold", weeklyBlockThreshold.map(number)),
             ("extraUsage", extraUsage.map(String.init)), ("extraPriority", extraPriority.map(String.init))]
        }
    }

    struct Settings: Decodable, Sendable {
        var suggestThreshold: Double?
        var hardThreshold: Double?
        var weeklyBlockThreshold: Double?
        var autoMove: Bool?
        var moveNowAtHard: Bool?
        var waitForReset: Bool?
        var idleGuard: Bool?
        var guardIdleMinutes: Double?
        var alertStyles: [String: String]?
        var popups: [String: [String: Bool]]?

        func text(_ depth: Int) -> String {
            object([("suggestThreshold", suggestThreshold.map(number)), ("hardThreshold", hardThreshold.map(number)),
                    ("weeklyBlockThreshold", weeklyBlockThreshold.map(number)), ("autoMove", autoMove.map(String.init)),
                    ("moveNowAtHard", moveNowAtHard.map(String.init)), ("waitForReset", waitForReset.map(String.init)),
                    ("idleGuard", idleGuard.map(String.init)), ("guardIdleMinutes", guardIdleMinutes.map(number)),
                    ("alertStyles", alertStyles.map { dictionary($0, depth + 1) { quote($0) } }),
                    ("popups", popups.map { dictionary($0, depth + 1) { rules in
                        dictionary(rules, depth + 2) { String($0) }
                    } })], depth)
        }
    }

    let profiles: [Entry]
    let settings: Settings?
    public var hasPaidUse: Bool { profiles.contains { $0.extraUsage == true } }

    public struct Export: Sendable {
        public let data: Data
        public let included: [String]
        public let omitted: [String]

        public func write(to url: URL, force: Bool = false) throws {
            do {
                try data.write(to: url, options: force ? .atomic : .withoutOverwriting)
            } catch let error as CocoaError where error.code == .fileWriteFileExists {
                throw HopperError("The file already exists. Choose another file or use --force.")
            } catch {
                throw HopperError("The profile file could not be written.")
            }
        }
    }

    public static func export(env: HopperEnvironment) throws -> Export {
        try export(config: ProfileImport.snapshot(env.paths).config, home: env.home)
    }

    public static func export(config: HopperConfig, home: URL) throws -> Export {
        var included = ["Profile names are written as shown."]
        var omitted = ["Sign-ins, API keys and API-key profiles, ntfy, on-switch and on-wake commands, session rules and prompt, warm-up, app-wide paid-use rules, pauses, shared MCP logins and plugins, and history."]
        var entries: [Entry] = []
        for p in config.profiles where !p.isGateway {
            guard validName(p.name) else {
                omitted.append("A profile was left out because its name cannot be used on both systems.")
                continue
            }
            let path = p.exportConfigDir ? p.dir : Profiles.effectiveDirectory(p, home: home).path
            let folder = portableFolder(path, config: config, home: home)
            included.append("\(p.name) (\(folder ?? ".claude-" + p.name))")
            if folder == nil { omitted.append("'\(p.name)' gets the usual folder on the other computer.") }
            let label = p.label.flatMap { safeText($0) ? $0 : nil }
            if p.label != nil, label == nil { omitted.append("The label for '\(p.name)' was left out because it is not safe to share.") }
            entries.append(Entry(name: p.name, folder: folder, label: label, priority: p.priority,
                                 suggestThreshold: p.suggestThreshold.map(rounded), hardThreshold: p.hardThreshold.map(rounded),
                                 weeklyBlockThreshold: p.weeklyBlockThreshold.map(rounded),
                                 extraUsage: (p.extraUsage ?? !config.parkBeforePaid) ? true : nil, extraPriority: p.extraPriority))
        }
        let names = Set(entries.map(\.name))
        let styles = config.alertStyles.filter { knownKind($0.key) && AlertStyle(rawValue: $0.value) != nil }
        var popups: [String: [String: Bool]] = [:]
        for (name, rules) in config.alerts.rules where names.contains(name) || name == "*" {
            let switches = rules.filter { knownKind($0.key) }.compactMapValues(\.mac)
            if !switches.isEmpty { popups[name] = switches }
        }
        let file = ProfileFile(profiles: entries, settings: Settings(
            suggestThreshold: rounded(config.suggestThreshold), hardThreshold: rounded(config.hardThreshold),
            weeklyBlockThreshold: rounded(config.weeklyBlockThreshold), autoMove: config.autoMove,
            moveNowAtHard: config.moveNowAtHard, waitForReset: config.waitForReset, idleGuard: config.idleGuard,
            guardIdleMinutes: rounded(config.guardIdleMinutes), alertStyles: styles.isEmpty ? nil : styles,
            popups: popups.isEmpty ? nil : popups))
        try file.validate()
        included.append("Profile settings, thresholds, automatic moves, idle guard and pop-up settings.")
        if file.hasPaidUse { included.append("Permission for paid extra usage is in the file. It is off on import unless you allow it.") }
        return Export(data: Data(file.text().utf8), included: included, omitted: omitted)
    }

    private static let unreadable = HopperError("The profile file could not be read or is larger than 1 MB.")
    private static let foreign = HopperError("This is not an AgentsSessionHopper profile file.")
    private static let changed = HopperError("The profile file was changed or damaged after the export. Export it again.")

    public static func read(from url: URL) throws -> ProfileFile {
        let fd = open(url.path, O_RDONLY | O_NONBLOCK | O_CLOEXEC)
        guard fd >= 0 else { throw unreadable }
        let handle = FileHandle(fileDescriptor: fd, closeOnDealloc: true)
        defer { try? handle.close() }
        var info = stat()
        guard fstat(fd, &info) == 0, info.st_mode & S_IFMT == S_IFREG else { throw unreadable }
        var data = Data()
        while data.count <= maxBytes {
            do {
                guard let chunk = try handle.read(upToCount: maxBytes + 1 - data.count), !chunk.isEmpty else { break }
                data.append(chunk)
            } catch { throw unreadable }
        }
        return try read(data)
    }

    public static func read(_ data: Data) throws -> ProfileFile {
        guard data.count <= maxBytes else { throw unreadable }
        guard let input = String(data: data, encoding: .utf8) else { throw foreign }
        let decoder = JSONDecoder()
        struct App: Decodable { let app: String }
        struct Format: Decodable { let format: Double }
        guard let app = try? decoder.decode(App.self, from: data).app else { throw foreign }
        if app == "AgentsMonitor" || app == "Agents Monitor" {
            throw HopperError("This is an Agents Monitor account file. Import it in Agents Monitor.")
        }
        guard app == Self.app else { throw foreign }
        let format = try? decoder.decode(Format.self, from: data).format
        guard format == 1 else {
            if let format, format > 1 { throw HopperError("This profile file was made by a newer version. Update this app first.") }
            throw HopperError("This profile file format is not supported.")
        }
        struct Payload: Decodable {
            let profiles: [Entry]
            let settings: Settings?
        }
        guard let body = try? decoder.decode(Payload.self, from: data) else { throw changed }
        let file = ProfileFile(profiles: body.profiles, settings: body.settings)
        guard !data.starts(with: [0xef, 0xbb, 0xbf]),
              file.text().utf8.elementsEqual(input.replacingOccurrences(of: "\r\n", with: "\n").utf8) else {
            throw changed
        }
        try file.validate()
        return file
    }

    static func fold(_ text: String) -> String {
        String(decoding: text.utf8.map { (65...90).contains($0) ? $0 + 32 : $0 }, as: UTF8.self)
    }

    static func validName(_ name: String) -> Bool {
        let bytes = name.utf8
        guard let first = bytes.first, wordByte(first), bytes.count <= 32,
              bytes.allSatisfy({ wordByte($0) || $0 == 45 }) else { return false }
        let folded = fold(name)
        return !["con", "prn", "aux", "nul"].contains(folded) &&
            !(bytes.count == 4 && (folded.hasPrefix("com") || folded.hasPrefix("lpt")) && folded.utf8.last.map(digit) == true)
    }

    static func validFolder(_ folder: String) -> Bool {
        let lower = fold(folder)
        guard lower.utf8.starts(with: ".claude".utf8), lower != ".claude-mcp-store" else { return false }
        let suffix = lower.utf8.dropFirst(7)
        if suffix.allSatisfy(digit) { return suffix.count < 32 }
        guard suffix.first == 45 else { return false }
        let tail = suffix.dropFirst()
        return (1...64).contains(tail.count) && tail.last != 46 && !zip(tail, tail.dropFirst()).contains { $0 == 46 && $1 == 46 } &&
            tail.allSatisfy { wordByte($0) || $0 == 45 || $0 == 46 } &&
            !hasKeyPrefix(tail) && !tail.split(whereSeparator: { [45, 46, 95].contains($0) }).contains { $0.count >= 32 }
    }

    private static func digit(_ b: UInt8) -> Bool { (48...57).contains(b) }
    private static func asciiAlphanumeric(_ b: UInt8) -> Bool { digit(b) || (65...90).contains(b) || (97...122).contains(b) }
    private static func wordByte(_ b: UInt8) -> Bool {
        asciiAlphanumeric(b) || b == 95
    }

    /// These bytes are ASCII, and cannot occur inside a multibyte scalar.
    private static func hasKeyPrefix(_ folded: some Collection<UInt8>) -> Bool {
        var atBoundary = true
        for i in folded.indices {
            if atBoundary, folded[i...].starts(with: [115, 107, 45]) { return true }
            atBoundary = !asciiAlphanumeric(folded[i])
        }
        return false
    }

    private static func safeText(_ text: String) -> Bool {
        let scalars = text.unicodeScalars
        return (1...64).contains(scalars.count) &&
            !scalars.contains {
                switch $0.value {
                case 0x061C, 0x200E, 0x200F, 0x2028...0x202E, 0x2066...0x2069, 64, 47, 92: return true
                default: return $0.properties.generalCategory == .control
                }
            } && !hasKeyPrefix(fold(text).utf8) &&
            !scalars.split(whereSeparator: { CharacterSet.whitespacesAndNewlines.contains($0) }).contains { $0.count >= 32 }
    }

    private static func portableFolder(_ path: String, config: HopperConfig, home: URL) -> String? {
        let dir = URL(fileURLWithPath: path).standardizedFileURL
        let name = dir.lastPathComponent
        guard path.hasPrefix("/"), dir.deletingLastPathComponent().path == home.standardizedFileURL.path,
              validFolder(name), FileIO.kind(dir) != .link, !ProfileImport.isStore(dir.path, config, home: home) else { return nil }
        return name
    }

    private static func knownKind(_ key: String) -> Bool { AlertKind(rawValue: key) != nil }

    private func validate() throws {
        let names = Set(profiles.map { Self.fold($0.name) })
        var seen = Set<String>(), folders = Set<String>(), labels = Set<Data>()
        for p in profiles {
            guard Self.validName(p.name) else { throw HopperError("The profile file has an invalid profile name.") }
            if let folder = p.folder, !Self.validFolder(folder) { throw HopperError("The profile file has an invalid profile folder.") }
            if let label = p.label, !Self.safeText(label) { throw HopperError("The profile file has an unsafe label.") }
            guard p.priority.map({ Int32(exactly: $0) != nil }) ?? true,
                  p.extraPriority.map({ (1...10).contains($0) }) ?? true,
                  p.extraUsage != false,
                  Self.percentages(p.suggestThreshold, p.hardThreshold, p.weeklyBlockThreshold),
                  Self.percentages(p.suggestThreshold ?? settings?.suggestThreshold, p.hardThreshold ?? settings?.hardThreshold, nil)
            else { throw HopperError("The profile file has invalid profile settings.") }
        }
        if let s = settings {
            guard Self.percentages(s.suggestThreshold, s.hardThreshold, s.weeklyBlockThreshold),
                  s.guardIdleMinutes.map({ (HopperConfig.minGuardIdleMinutes...HopperConfig.maxGuardIdleMinutes).contains($0) }) ?? true,
                  s.alertStyles?.allSatisfy({ Self.knownKind($0.key) && AlertStyle(rawValue: $0.value) != nil }) ?? true,
                  s.popups?.allSatisfy({ ($0.key == "*" || names.contains(Self.fold($0.key))) && $0.value.keys.allSatisfy(Self.knownKind) }) ?? true
            else { throw HopperError("The profile file has invalid app settings.") }
            if let popups = s.popups, Set(popups.keys.map(Self.fold)).count != popups.count {
                throw HopperError("The profile file has duplicate pop-up settings.")
            }
        }
        for p in profiles {
            let name = Self.fold(p.name)
            guard seen.insert(name).inserted else { throw HopperError("The profile file has duplicate profile names.") }
            if let folder = p.folder, !folders.insert(Self.fold(folder)).inserted {
                throw HopperError("The profile file has duplicate profile folders.")
            }
            if let label = p.label.map(Self.fold), !labels.insert(Data(label.utf8)).inserted || (label != name && names.contains(label)) {
                throw HopperError("The profile file has a label already used by another profile.")
            }
        }
        guard profiles.count <= 20 else { throw HopperError("The profile file has more than 20 profiles.") }
    }

    private static func percentages(_ suggest: Double?, _ hard: Double?, _ weekly: Double?) -> Bool {
        [suggest, hard, weekly].compactMap { $0 }.allSatisfy { $0 > 0 && $0 <= 100 } &&
            !(suggest.map { s in hard.map { s >= $0 } ?? false } ?? false)
    }

    // Reprinting checks every byte, including duplicate keys, extra fields, and the checksum.
    private func text() -> String {
        let entries = profiles.isEmpty ? "[]" : "[\n" + profiles.map { "    " + Self.object($0.fields, 2) }
            .joined(separator: ",\n") + "\n  ]"
        func withCheck(_ value: String) -> String {
            Self.object([("app", Self.quote(Self.app)), ("format", "1"), ("check", Self.quote(value)),
                         ("profiles", entries), ("settings", settings?.text(1))], 0) + "\n"
        }
        return withCheck(Self.checksum(withCheck("")))
    }

    static func checksum(_ text: String) -> String {
        checksum(text.utf8)
    }

    static func checksum(_ bytes: some Sequence<UInt8>) -> String {
        let hash = bytes.reduce(UInt64(14695981039346656037)) { ($0 ^ UInt64($1)) &* 1099511628211 }
        return String(format: "%016llx", hash)
    }

    typealias Fields = [(String, String?)]
    private static func object(_ fields: Fields, _ depth: Int) -> String {
        let indent = String(repeating: "  ", count: depth)
        let lines = fields.compactMap { key, value in value.map { indent + "  " + quote(key) + ": " + $0 } }
        return lines.isEmpty ? "{}" : "{\n" + lines.joined(separator: ",\n") + "\n" + indent + "}"
    }

    private static func dictionary<T>(_ values: [String: T], _ depth: Int, _ text: (T) -> String) -> String {
        object(values.keys.sorted(by: { $0.utf16.lexicographicallyPrecedes($1.utf16) }).map { ($0, values[$0].map(text)) }, depth)
    }

    private static func quote(_ value: String) -> String {
        var result = "\""
        for unit in value.utf16 {
            switch unit {
            case 34: result += "\\\""
            case 92: result += "\\\\"
            case 32...126: result.unicodeScalars.append(UnicodeScalar(unit)!)
            default: result += String(format: "\\u%04x", unit)
            }
        }
        return result + "\""
    }

    private static let posix = Locale(identifier: "en_US_POSIX")
    static func number(_ value: Double) -> String {
        guard value.isFinite else { return String(value) }
        var text = String(format: "%.2f", locale: posix, value == 0 ? 0 : value)
        while text.last == "0" { text.removeLast() }
        if text.last == "." { text.removeLast() }
        return text == "-0" ? "0" : text
    }

    private static func rounded(_ value: Double) -> Double { Double(number(value)) ?? value }
}
