import Foundation

/// Claude Code's session transcripts: `<config>/projects/<cwd with every non-alphanumeric as "-">/<id>.jsonl`.
/// The layout is not a documented interface; it is used only to list resumable sessions and to find the
/// directory a session belongs to. Hand-off itself only needs `claude --resume <id>`.
public enum Transcripts {
    public struct Info: Equatable, Sendable {
        public var id: String
        public var modified: Date
        public var firstPrompt: String
        public var cwd: String?
        /// The name `/resume` shows: `customTitle` (from `/rename`) else the automatic `aiTitle`.
        public var title: String?
    }

    public static func dirName(for cwd: String) -> String {
        String(cwd.map { $0.isASCII && ($0.isLetter || $0.isNumber || $0 == "-") ? $0 : "-" })
    }

    public static func find(_ id: String, projects: URL) -> URL? {
        let fm = FileManager.default
        for dir in (try? fm.contentsOfDirectory(atPath: projects.path)) ?? [] {
            let url = projects.appendingPathComponent(dir).appendingPathComponent("\(id).jsonl")
            if fm.fileExists(atPath: url.path) { return url }
        }
        return nil
    }

    /// Resumable sessions recorded in `cwd` (or in every directory with `allDirs`), newest first, minus `live` ones.
    public static func list(cwd: String, projects: URL, live: Set<String>, limit: Int, allDirs: Bool = false) -> [Info] {
        let fm = FileManager.default
        let dirs = allDirs
            ? ((try? fm.contentsOfDirectory(at: projects, includingPropertiesForKeys: nil)) ?? [])
            : [projects.appendingPathComponent(dirName(for: cwd))]
        var urls: [URL] = []
        for d in dirs { urls += (try? fm.contentsOfDirectory(at: d, includingPropertiesForKeys: [.contentModificationDateKey])) ?? [] }
        let files: [(URL, Date)] = urls
            .filter { $0.pathExtension == "jsonl" && !live.contains($0.deletingPathExtension().lastPathComponent) }
            .map { ($0, (try? $0.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate) ?? .distantPast) }
            .sorted { $0.1 > $1.1 }
        var out: [Info] = []
        for (url, date) in files where out.count < limit {
            // A pool per transcript (`pooled`): each one's read buffers go before the next is opened (400 of them held 150 MB).
            pooled {
                let head = scan(url)
                guard !head.sidechain, let prompt = head.prompt else { return }
                out.append(Info(id: url.deletingPathExtension().lastPathComponent, modified: date, firstPrompt: prompt, cwd: head.cwd, title: title(of: url)))
            }
        }
        return out
    }

    /// A session by the name `/resume` shows (exact match), newest first: this directory, then any.
    public static func resolve(name: String, cwd: String, projects: URL, live: Set<String>) -> String? {
        for all in [false, true] {
            if let hit = list(cwd: cwd, projects: projects, live: live, limit: .max, allDirs: all).first(where: { $0.title == name }) { return hit.id }
        }
        return idPrefix(name, projects: projects)
    }

    /// The one session whose id starts with `prefix` (`--resume 3f2a9c`, like a short git hash). nil: none or several.
    static func idPrefix(_ prefix: String, projects: URL) -> String? {
        let p = prefix.lowercased()
        guard p.count >= 4, p.allSatisfy({ $0.isHexDigit || $0 == "-" }) else { return nil }
        let fm = FileManager.default
        var hits = Set<String>()
        for dir in (try? fm.contentsOfDirectory(atPath: projects.path)) ?? [] {
            for f in (try? fm.contentsOfDirectory(atPath: projects.appendingPathComponent(dir).path)) ?? [] where f.hasSuffix(".jsonl") && f.hasPrefix(p) {
                hits.insert(String(f.dropLast(6)))
            }
        }
        return hits.count == 1 ? hits.first : nil
    }

    /// `title(of:)` for a live session, for callers that ask every few seconds (the menu-bar app): the transcript's
    /// path is looked up once, and its tail is read again only when the file changed.
    static func cachedTitle(_ id: String, projects: URL) -> String? {
        titleLock.lock()
        defer { titleLock.unlock() }
        let url = titleCache[id]?.url ?? find(id, projects: projects)
        guard let url else { return nil }
        let mtime = (try? url.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate) ?? .distantPast
        if let hit = titleCache[id], hit.mtime == mtime { return hit.title }
        let t = title(of: url)
        titleCache[id] = (url, mtime, t)
        return t
    }
    private static let titleLock = NSLock()
    // Guarded by `titleLock`.
    nonisolated(unsafe) private static var titleCache: [String: (url: URL, mtime: Date, title: String?)] = [:]

    private static let titlePattern = try! NSRegularExpression(pattern: #""(customTitle|aiTitle)":"((?:[^"\\]|\\.)*)""#)

    /// Titles are re-written through the transcript, so the last 64 KB hold the current one.
    // shortcut: a title set once and never repeated in the last 64 KB is missed; read more if that shows up.
    static func title(of url: URL) -> String? {
        let found = titles(of: url)
        return found["customTitle"] ?? found["aiTitle"]
    }

    /// `customTitle` and `aiTitle`, each as last written in the transcript tail.
    static func titles(of url: URL) -> [String: String] {
        guard let h = try? FileHandle(forReadingFrom: url) else { return [:] }
        defer { try? h.close() }
        let size = (try? h.seekToEnd()) ?? 0
        try? h.seek(toOffset: size > 65_536 ? size - 65_536 : 0)
        let text = String(decoding: (try? h.readToEnd()) ?? Data(), as: UTF8.self)
        var found: [String: String] = [:]
        for m in titlePattern.matches(in: text, range: NSRange(text.startIndex..., in: text)) {
            guard let k = Range(m.range(at: 1), in: text), let v = Range(m.range(at: 2), in: text),
                  let s = try? JSONSerialization.jsonObject(with: Data("\"\(text[v])\"".utf8), options: .fragmentsAllowed) as? String else { continue }
            found[String(text[k])] = s
        }
        return found
    }

    /// Where a resume of `id` must run when the process is in `cwd`: the session's launch folder, or nil to stay.
    /// Called before every launch, so a supervisor whose folder drifted (started by an older version, then live-updated)
    /// lands back in the launch folder at its next move.
    /// `matchOnly`: only a folder whose name the transcript's folder carries, never the first-`cwd` guess (a name that
    /// never matches, such as a shortened long path, would otherwise move a correctly placed session at a later launch).
    public static func resumeFolder(_ id: String, projects: URL, from cwd: String, matchOnly: Bool = false) -> String? {
        guard let t = find(id, projects: projects), case let folder = t.deletingLastPathComponent().lastPathComponent,
              folder != dirName(for: cwd), let dir = self.cwd(of: t), dir != cwd, !matchOnly || dirName(for: dir) == folder,
              FileManager.default.fileExists(atPath: dir) else { return nil }
        return dir
    }

    /// The folder the session was launched in: Claude Code names the transcript's folder after it, while each record's
    /// `cwd` follows the shell (a `cd` into a repo before `/compact` puts that repo first). First record whose `cwd`
    /// maps to the transcript's folder name, else the first such parent of the first `cwd` (every record written after
    /// a `cd` into a sub-folder), else the first `cwd` seen (first 1 MB).
    public static func cwd(of url: URL) -> String? {
        guard let h = try? FileHandle(forReadingFrom: url) else { return nil }
        defer { try? h.close() }
        let data = head(h)
        let launchDir = url.deletingLastPathComponent().lastPathComponent
        var first: String?
        for line in data.split(separator: UInt8(ascii: "\n")) {
            guard let c = FileIO.jsonObject(Data(line))?["cwd"] as? String else { continue }
            if dirName(for: c) == launchDir { return c }
            first = first ?? c
        }
        var p = first ?? ""
        while p.count > 1 {   // a string that always shortens: URL keeps appending ".." to a path that has one
            p = (p as NSString).deletingLastPathComponent
            if dirName(for: p) == launchDir { return p }
        }
        return first
    }

    /// The first megabyte, and on to the end of a line it cuts: a first message with a picture in it is one long line.
    private static func head(_ h: FileHandle) -> Data {
        let window = 1024 * 1024, newline = UInt8(ascii: "\n")
        var data = (try? h.read(upToCount: window)) ?? Data()
        while data.count >= window, data.last != newline, data.count < 32 * window, let more = try? h.read(upToCount: window), !more.isEmpty {
            guard let end = more.firstIndex(of: newline) else { data += more; continue }
            return data + more[...end]
        }
        return data
    }

    /// For a terminal: titles, prompts and folders can hold control characters, which would run there. Line ends stay.
    public static func printable(_ s: String) -> String {
        guard s.unicodeScalars.contains(where: { $0 != "\n" && $0.properties.generalCategory == .control }) else { return s }
        return String(String.UnicodeScalarView(s.unicodeScalars.map { $0 != "\n" && $0.properties.generalCategory == .control ? " " : $0 }))
    }

    /// Did the conversation's last turn end with Claude Code's reply written? Decided by the last main-thread
    /// message or turn-end marker in the transcript tail: an `end_turn` reply, a user interrupt or a Stop
    /// marker = finished; a tool result, an unanswered prompt or a pending tool call = cut off. Slash commands,
    /// `<…>` system-injected prompts and meta entries don't decide. No transcript, or nothing recognisable
    /// = finished: the format is not a documented interface, so unknown means "today's behavior".
    public static func turnFinished(_ url: URL?) -> Bool { lastTurn(url).finished }

    /// `turnFinished`, plus whether the turn ended on a user interrupt and the deciding record's own time (nil without a `timestamp`).
    public static func lastTurn(_ url: URL?) -> (finished: Bool, interrupted: Bool, at: Double?) {
        guard let url, let h = try? FileHandle(forReadingFrom: url) else { return (true, false, nil) }
        defer { try? h.close() }
        let size = (try? h.seekToEnd()) ?? 0
        try? h.seek(toOffset: size > 524_288 ? size - 524_288 : 0)
        // A cut-off first line fails to parse and is skipped.
        for line in ((try? h.readToEnd()) ?? Data()).split(separator: UInt8(ascii: "\n")).reversed() {
            guard let rec = FileIO.jsonObject(Data(line)), rec["isSidechain"] as? Bool != true else { continue }
            let at = (rec["timestamp"] as? String).flatMap(isoDate)?.timeIntervalSince1970
            switch rec["type"] as? String {
            case "system":
                if ["turn_duration", "stop_hook_summary"].contains(rec["subtype"] as? String ?? "") { return (true, false, at) }
            case "assistant":
                if rec["isApiErrorMessage"] as? Bool == true { return (false, false, at) }
                // "No response requested." is what Claude Code writes on resume after a cut-off: that one was handled.
                return ((rec["message"] as? [String: Any])?["stop_reason"] as? String == "end_turn"
                    || text(of: rec).trimmingCharacters(in: .whitespacesAndNewlines) == "No response requested.", false, at)
            case "user":
                if ["isMeta", "isCompactSummary", "isVisibleInTranscriptOnly"].contains(where: { rec[$0] as? Bool == true }) { continue }
                let t = text(of: rec).trimmingCharacters(in: .whitespacesAndNewlines)
                if t.hasPrefix("<") || t.hasPrefix("/") { continue }
                let interrupt = t.hasPrefix("[Request interrupted by user")
                return (interrupt, interrupt, at)
            default:
                continue
            }
        }
        return (true, false, nil)
    }

    /// Who sent the prompt: what the guard needs to tell a new request (human, peer) from machinery.
    public enum PromptOrigin: Equatable, Sendable { case human, peer, taskNotification, system, other }

    /// The user record with this `promptId`, from the last 512 KB. nil = no such record (yet, or Claude Code too old to write one).
    /// Cron and `/loop` fires have no `origin`, only `promptSource: "system"`. A turn's tool results carry the same `promptId`
    /// (probed live) but neither field: only the record that has one decides.
    public static func promptOrigin(_ url: URL?, promptId: String) -> PromptOrigin? {
        guard let url, let h = try? FileHandle(forReadingFrom: url) else { return nil }
        defer { try? h.close() }
        let size = (try? h.seekToEnd()) ?? 0
        try? h.seek(toOffset: size > 524_288 ? size - 524_288 : 0)
        var bare = false   // a prompt record with neither field: a Claude Code that does not write them
        for line in ((try? h.readToEnd()) ?? Data()).split(separator: UInt8(ascii: "\n")).reversed() {
            guard let rec = FileIO.jsonObject(Data(line)), rec["type"] as? String == "user", rec["promptId"] as? String == promptId else { continue }
            let kind = (rec["origin"] as? [String: Any])?["kind"] as? String
            if kind == nil && rec["promptSource"] == nil {
                let blocks = (rec["message"] as? [String: Any])?["content"] as? [[String: Any]]
                if rec["isMeta"] as? Bool != true, blocks?.allSatisfy({ $0["type"] as? String == "tool_result" }) != true { bare = true }
                continue
            }
            switch kind {
            case "human": return .human
            case "peer": return .peer
            case "task-notification": return .taskNotification
            case nil: return rec["promptSource"] as? String == "system" ? .system : .human
            default: return .other
            }
        }
        return bare ? .human : nil
    }

    static func text(of rec: [String: Any]) -> String {
        let msg = rec["message"] as? [String: Any]
        if let s = msg?["content"] as? String { return s }
        return (msg?["content"] as? [[String: Any]] ?? []).compactMap { $0["text"] as? String }.joined(separator: " ")
    }

    /// First user prompt, cwd and first timestamp, from the first 1 MB (attachments before the first prompt can pass 256 KB).
    static func scan(_ url: URL) -> (prompt: String?, cwd: String?, sidechain: Bool, started: Date?) {
        guard let h = try? FileHandle(forReadingFrom: url) else { return (nil, nil, false, nil) }
        defer { try? h.close() }
        let data = head(h)
        var cwd: String?
        var started: Date?
        for line in data.split(separator: UInt8(ascii: "\n")) {
            guard let rec = FileIO.jsonObject(Data(line)) else { continue }
            if rec["isSidechain"] as? Bool == true { return (nil, cwd, true, started) }
            cwd = cwd ?? rec["cwd"] as? String
            started = started ?? (rec["timestamp"] as? String).flatMap(isoDate)
            guard rec["type"] as? String == "user", let msg = rec["message"] as? [String: Any] else { continue }
            var text = msg["content"] as? String
            if text == nil, let blocks = msg["content"] as? [[String: Any]] {
                text = blocks.compactMap { $0["text"] as? String }.joined(separator: " ")
            }
            if let t = text?.trimmingCharacters(in: .whitespacesAndNewlines), !t.isEmpty, !t.hasPrefix("<") {
                return (t.split(whereSeparator: \.isWhitespace).joined(separator: " "), cwd, false, started)
            }
        }
        return (nil, cwd, false, started)
    }

    private static func isoDate(_ s: String) -> Date? {
        let f = ISO8601DateFormatter()
        f.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        return f.date(from: s) ?? ISO8601DateFormatter().date(from: s)
    }

    /// What a session is, for the block printed when it ends, so the id is not all the user gets.
    public struct Summary: Equatable, Sendable {
        /// `/rename`'s title, else the automatic one.
        public var name: String?
        /// The automatic title when `/rename` named the session, else the first prompt (cut to 100 characters).
        public var about: String?
        public var started: Date?
        public var lastActive: Date?
        /// The last few prompts, oldest first: what the session was last working on.
        public var recent: [String] = []
    }

    public static func summary(of url: URL) -> Summary {
        let head = scan(url)
        let t = titles(of: url)
        var about = t["customTitle"] == nil ? head.prompt : t["aiTitle"] ?? head.prompt
        if let a = about, a.count > 100 { about = a.prefix(99) + "…" }
        return Summary(name: t["customTitle"] ?? t["aiTitle"], about: about, started: head.started, lastActive: lastTimestamp(of: url),
                       recent: lastPrompts(of: url, count: 3).filter { $0 != about })
    }

    /// The last `count` prompts the user typed, oldest first, each cut to 100 characters. Skips what
    /// `turnFinished` skips (meta, slash commands, `<…>` injected text) plus interrupts and tool results.
    /// Tool output can fill megabytes after the last prompt, so the window widens until `count` are found.
    // shortcut: stops at the last 32 MB; read more if a longer tail without prompts shows up.
    static func lastPrompts(of url: URL, count: Int) -> [String] {
        guard let h = try? FileHandle(forReadingFrom: url) else { return [] }
        defer { try? h.close() }
        let size = (try? h.seekToEnd()) ?? 0
        var out: [String] = []
        for window: UInt64 in [524_288, 4_194_304, 33_554_432] {
            out = []
            try? h.seek(toOffset: size > window ? size - window : 0)
            collectPrompts(((try? h.readToEnd()) ?? Data()), count: count, into: &out)
            if out.count == count || size <= window { break }
        }
        return out.reversed()
    }

    private static func collectPrompts(_ data: Data, count: Int, into out: inout [String]) {
        for line in data.split(separator: UInt8(ascii: "\n")).reversed() where out.count < count {
            guard let rec = FileIO.jsonObject(Data(line)), rec["type"] as? String == "user", rec["isSidechain"] as? Bool != true,
                  !["isMeta", "isCompactSummary", "isVisibleInTranscriptOnly"].contains(where: { rec[$0] as? Bool == true }) else { continue }
            let t = text(of: rec).split(whereSeparator: \.isWhitespace).joined(separator: " ")
            if t.isEmpty || t.hasPrefix("<") || t.hasPrefix("/") || t.hasPrefix("[Request interrupted by user") { continue }
            out.append(t.count > 100 ? t.prefix(99) + "…" : t)
        }
    }

    /// The newest `timestamp` in the last 256 KB. Not the file's mtime: records without a timestamp (cost, bridge
    /// state) get appended while no one uses the session.
    static func lastTimestamp(of url: URL) -> Date? {
        guard let h = try? FileHandle(forReadingFrom: url) else { return nil }
        defer { try? h.close() }
        let size = (try? h.seekToEnd()) ?? 0
        try? h.seek(toOffset: size > 262_144 ? size - 262_144 : 0)
        for line in ((try? h.readToEnd()) ?? Data()).split(separator: UInt8(ascii: "\n")).reversed() {
            if let ts = FileIO.jsonObject(Data(line))?["timestamp"] as? String, let d = isoDate(ts) { return d }
        }
        return nil
    }

    /// Conversations held open right now: ours, plus Claude Code's own `<config>/sessions/<pid>.json`
    /// registry (undocumented, best effort). A live one must not be resumed a second time.
    public static func liveIDs(config: HopperConfig, paths: StatePaths) -> Set<String> {
        var ids = Set(Sessions.live(paths).flatMap { [$0.record.session, $0.record.resume, FileIO.readString(paths.session($0.record.session).current)].compactMap { $0 } })
        for p in config.profiles {
            let dir = URL(fileURLWithPath: p.dir).appendingPathComponent("sessions")
            for f in (try? FileManager.default.contentsOfDirectory(at: dir, includingPropertiesForKeys: nil)) ?? [] where f.pathExtension == "json" {
                guard let rec = FileIO.jsonObject(FileIO.read(f)),
                      let pid = (rec["pid"] as? NSNumber)?.int32Value, let sid = rec["sessionId"] as? String,
                      FileIO.isAlive(pid) else { continue }
                ids.insert(sid)
            }
        }
        return ids
    }
}

/// The numbered resume picker: pages of `page` rows, "m" for the next page, a number picks a row on
/// screen, anything else (or end of input) cancels. Numbering runs on across pages.
public enum Picker {
    public static func choose(count: Int, page: Int = 10, row: (Int) -> String, read: () -> String?, write: (String) -> Void) -> Int? {
        var shown = 0
        while true {
            let end = min(shown + page, count)
            let width = String(end).count
            for i in shown..<end { write(String(repeating: " ", count: width - String(i + 1).count) + "\(i + 1). \(row(i))\n") }
            shown = end
            let more = shown < count
            write(more ? "Resume which? number, m for more, Enter to cancel: " : "Resume which? number, Enter to cancel: ")
            guard let line = read()?.trimmingCharacters(in: .whitespaces) else { return nil }
            if line == "m", more { continue }
            guard let n = Int(line), (1...shown).contains(n) else { return nil }
            return n - 1
        }
    }
}
