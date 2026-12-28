import XCTest
@testable import SessionHopperCore

/// Promises the engine makes about settings, requests, logs and conversations, each with the way it once failed.
final class FaultTests: XCTestCase {
    let sb = Sandbox()
    let fm = FileManager.default
    lazy var env = sb.env()
    var paths: StatePaths { env.paths }

    func text(_ u: URL) -> String? { try? String(contentsOf: u, encoding: .utf8) }
    func put(_ s: String, _ u: URL, age: TimeInterval = 0) {
        try! fm.createDirectory(at: u.deletingLastPathComponent(), withIntermediateDirectories: true)
        try! s.write(to: u, atomically: true, encoding: .utf8)
        try! fm.setAttributes([.modificationDate: Date(timeIntervalSinceNow: -age)], ofItemAtPath: u.path)
    }

    // MARK: The first prompt

    func testARelaunchDropsThePromptAnywhere() {
        for (args, kept) in [
            ("fix the tests|--model|opus", "--model|opus"),
            ("fix|--dangerously-skip-permissions", "--dangerously-skip-permissions"),
            ("--dangerously-skip-permissions|fix|--model|opus", "--dangerously-skip-permissions|--model|opus"),
            ("--model=opus|fix", "--model=opus"),
            ("--append-system-prompt|be brief", "--append-system-prompt|be brief"),
            ("--append-system-prompt|- be brief|fix it", "--append-system-prompt|- be brief"),
            ("--add-dir|a|b c|--verbose|fix", "--add-dir|a|b c|--verbose"),
            ("--allowedTools|Bash(npm test)|Read|--model|opus|fix", "--allowedTools|Bash(npm test)|Read|--model|opus"),
            ("--new-flag|word|fix", "--new-flag|word"),
            ("--verbose|--|--model is a word here", "--verbose"),
            ("-w|feature|fix", "-w|feature"),
            (#"--managed-settings|{"a": 1}|--model|opus|fix"#, #"--managed-settings|{"a": 1}|--model|opus"#),
            ("--prompt-suggestions|off", "--prompt-suggestions|off")
        ] {
            XCTAssertEqual(LaunchPlan.relaunchArgs(args.components(separatedBy: "|")), kept.components(separatedBy: "|"), args)
        }
    }

    // MARK: A share that a crash or a power cut ended

    private let full = "line 1\nline 2\nline 3\n", stamp = "20261227-101112"

    private func two() -> (base: Profile, work: Profile) {
        (Profile(name: "default", dir: sb.profileDir(".claude").path, exportConfigDir: false),
         Profile(name: "work", dir: sb.profileDir(".claude-work").path, exportConfigDir: true))
    }

    func testAShareThatWasCutOffIsFinished() throws {
        for cut in ["folder moved away, nothing copied", "some files copied", "a copy half written", "a copy half written under its final name",
                    "the base's older file moved aside, the newer not in place yet", "everything copied, not linked",
                    "an empty folder where the link should be", "Claude Code made a new folder and wrote into it"] {
            let sb = Sandbox()
            let base = sb.profileDir(".claude"), work = sb.profileDir(".claude-work")
            let b = Profile(name: "default", dir: base.path, exportConfigDir: false), w = Profile(name: "work", dir: work.path, exportConfigDir: true)
            let projects = work.appendingPathComponent("projects"), target = base.appendingPathComponent("projects")
            let backup = work.appendingPathComponent("projects.ash-backup-\(stamp)")
            try fm.removeItem(at: projects)
            for n in ["1", "2", "3"] { put(full + n, backup.appendingPathComponent("-a/\(n).jsonl"), age: 100) }
            put("line 1\n", target.appendingPathComponent("-a/2.jsonl"), age: 500)
            put("only in the base", target.appendingPathComponent("-b/9.jsonl"), age: 500)
            func copied(_ n: String) throws {
                let to = target.appendingPathComponent("-a/\(n).jsonl")
                try? fm.removeItem(at: to)
                try fm.copyItem(at: backup.appendingPathComponent("-a/\(n).jsonl"), to: to)
            }
            switch cut {
            case "some files copied": try copied("1")
            case "a copy half written": put("line 1\nli", target.appendingPathComponent("-a/1.jsonl.ash-copy"))
            case "a copy half written under its final name": put("line 1\nli", target.appendingPathComponent("-a/1.jsonl"))
            case "the base's older file moved aside, the newer not in place yet":
                put("line 1\n", backup.appendingPathComponent(".replaced-in-default/-a/2.jsonl"), age: 500)
                try fm.removeItem(at: target.appendingPathComponent("-a/2.jsonl"))
            case "everything copied, not linked": for n in ["1", "2", "3"] { try copied(n) }
            case "an empty folder where the link should be": try fm.createDirectory(at: projects, withIntermediateDirectories: true)
            case "Claude Code made a new folder and wrote into it":
                put("new", projects.appendingPathComponent("-c/7.jsonl"))
                put("line 9\n", projects.appendingPathComponent("-a/3.jsonl"))
            default: break
            }
            func isLink() -> Bool { (try? fm.destinationOfSymbolicLink(atPath: projects.path)) != nil }

            let plan = try Setup.share(w, base: b, dryRun: true)
            XCTAssertTrue(plan.contains { $0.hasPrefix("projects: ") && $0.contains(backup.lastPathComponent) }, "\(cut): \(plan)")
            XCTAssertFalse(isLink(), "\(cut): a dry run changes nothing")

            let did = try Setup.share(w, base: b, dryRun: false)
            XCTAssertTrue(did.contains { $0.hasPrefix("projects: ") && $0.contains(backup.lastPathComponent) }, "\(cut): \(did)")
            XCTAssertTrue(isLink(), cut)
            for n in ["1", "2", "3"] {
                XCTAssertEqual(text(projects.appendingPathComponent("-a/\(n).jsonl")), full + n, "\(cut): \(n)")
                XCTAssertEqual(text(backup.appendingPathComponent("-a/\(n).jsonl")), full + n, "\(cut): the backup of \(n) stays")
            }
            XCTAssertEqual(text(projects.appendingPathComponent("-b/9.jsonl")), "only in the base", cut)
            if cut.hasPrefix("Claude Code made") { XCTAssertEqual(text(projects.appendingPathComponent("-c/7.jsonl")), "new") }
            let all = try fm.subpathsOfDirectory(atPath: target.path)
            XCTAssertFalse(all.contains { $0.hasSuffix(".ash-copy") || $0.contains(".replaced") }, "\(cut): \(all)")
            XCTAssertTrue(try Setup.share(w, base: b, dryRun: false).allSatisfy { $0.hasSuffix("already shared") }, cut)
        }
    }

    /// The place for a replaced copy can be taken by the one of an earlier try: both stay, and the search for a free name ends.
    func testACopyThatWasReplacedEarlierIsNotReplacedItself() throws {
        let (b, w) = two()
        let work = URL(fileURLWithPath: w.dir), base = URL(fileURLWithPath: b.dir), backup = work.appendingPathComponent("projects.ash-backup-\(stamp)")
        try fm.removeItem(at: work.appendingPathComponent("projects"))
        put(full, backup.appendingPathComponent("-a/1.jsonl"), age: 10)
        for (n, name) in ["1.jsonl", "1.jsonl.2"].enumerated() { put("earlier \(n)", backup.appendingPathComponent(".replaced-in-default/-a/\(name)")) }
        put("old", base.appendingPathComponent("projects/-a/1.jsonl"), age: 500)
        _ = try Setup.share(w, base: b, dryRun: false)
        let kept = ["1.jsonl", "1.jsonl.2", "1.jsonl.3"].map { text(backup.appendingPathComponent(".replaced-in-default/-a/\($0)")) }
        XCTAssertEqual(kept, ["earlier 0", "earlier 1", "old"])
        XCTAssertEqual(text(base.appendingPathComponent("projects/-a/1.jsonl")), full)
    }

    func testAddingAProfileFinishesACutOffShareToo() throws {
        let (b, w) = two()
        let work = URL(fileURLWithPath: w.dir)
        try fm.removeItem(at: work.appendingPathComponent("projects"))
        put(full, work.appendingPathComponent("projects.ash-backup-\(stamp)/-a/1.jsonl"))
        let did = try Profiles.create(name: "work", dir: work, base: b, home: sb.home, shareSetup: false)
        XCTAssertTrue(did.contains { $0.contains("projects.ash-backup-\(stamp)") }, "\(did)")
        XCTAssertEqual(text(work.appendingPathComponent("projects/-a/1.jsonl")), full)
    }

    func testABackupOfTheRegistryOrAFileIsNotMerged() throws {
        let (b, w) = two()
        let work = URL(fileURLWithPath: w.dir), base = URL(fileURLWithPath: b.dir)
        put("{}", work.appendingPathComponent("sessions.ash-backup-\(stamp)/1.json"))
        put("# base", base.appendingPathComponent("CLAUDE.md"))
        put("# mine", work.appendingPathComponent("CLAUDE.md.ash-backup-\(stamp)"))
        let did = try Setup.share(w, base: b, dryRun: false)
        XCTAssertTrue(did.contains("sessions: linked"), "\(did)")
        XCTAssertTrue(did.contains("CLAUDE.md: linked"), "\(did)")
        XCTAssertEqual(try fm.contentsOfDirectory(atPath: base.appendingPathComponent("sessions").path), [])
        XCTAssertEqual(text(base.appendingPathComponent("CLAUDE.md")), "# base")
    }

    func testAMergeNeverPutsAnOlderOrShorterConversationOverAnother() throws {
        for (mine, myAge, theirs, theirAge, expected) in [
            ("a\nb\n", 10.0, "a\n", 500.0, "a\nb\n"),           // ours is newer and longer
            ("a\nb\n", 500, "a\nb\nc\n", 10, "a\nb\nc\n"),      // the base went on with it
            ("a\nb\n", 500, "a\n", 10, "a\nb\n"),               // the base has only its beginning, whatever its date says
            ("a\n", 10, "a\nb\nc\n", 500, "a\nb\nc\n"),         // newer by date, but shorter
            ("a\nb\nc\n", 500, "x\n", 10, "x\n")                // older, and not the same conversation: the base's stays, ours is in the backup
        ] {
            let sb = Sandbox()
            let base = sb.profileDir(".claude"), work = sb.profileDir(".claude-work")
            put(mine, work.appendingPathComponent("projects/-a/1.jsonl"), age: myAge)
            put(theirs, base.appendingPathComponent("projects/-a/1.jsonl"), age: theirAge)
            _ = try Setup.share(Profile(name: "work", dir: work.path, exportConfigDir: true), base: Profile(name: "default", dir: base.path, exportConfigDir: false), dryRun: false)
            XCTAssertEqual(text(base.appendingPathComponent("projects/-a/1.jsonl")), expected, "\(mine) \(theirs)")
            let kept = try fm.subpathsOfDirectory(atPath: work.path).filter { $0.hasSuffix("1.jsonl") }.compactMap { text(work.appendingPathComponent($0)) }
            XCTAssertTrue(Set([mine, theirs]).isSubset(of: kept + [expected]), "nothing is lost: \(kept)")
        }
    }

    // MARK: config.json

    func testASettingsFileThatCannotBeReadIsNeverReplaced() throws {
        var c = HopperConfig()
        c.profiles = [profile("a"), profile("b")]
        try c.save(paths)
        XCTAssertEqual(HopperConfig.load(paths).profiles.count, 2)
        let broken = #"{"profiles": [{"name": "a", "dir": "/p/a"}, "#
        put(broken, paths.config)
        var changed = HopperConfig.load(paths)
        XCTAssertEqual(changed.profiles.count, 2, "a running session keeps the profiles it knew")
        changed.autoMove.toggle()
        XCTAssertThrowsError(try changed.save(paths)) { XCTAssertTrue("\($0)".contains(self.paths.config.path), "\($0)") }
        XCTAssertEqual(text(paths.config), broken)
        XCTAssertThrowsError(try HopperConfig().save(paths))
        XCTAssertEqual(text(paths.config), broken)

        try c.save({ try! fm.removeItem(at: paths.config); return paths }())
        XCTAssertNil(HopperConfig.problem(paths))
    }

    func testAProblemNamesThePlaceInTheFile() {
        XCTAssertNil(HopperConfig.problem(paths), "no file is no problem")
        put(#"{"profiles": [{"name": "a", "dir": 5, "exportConfigDir": true}]}"#, paths.config)
        XCTAssertTrue(HopperConfig.problem(paths)?.contains("(at profiles.0.dir)") == true, HopperConfig.problem(paths) ?? "nil")
    }

    func testASettingsFileThatMayNotBeOpenedIsNeverReplaced() throws {
        try XCTSkipIf(getuid() == 0, "root opens every file")
        var c = HopperConfig()
        c.profiles = [profile("a"), profile("b")]
        try c.save(paths)
        XCTAssertEqual(HopperConfig.load(paths).profiles.count, 2)
        chmod(paths.config.path, 0)
        defer { chmod(paths.config.path, 0o600) }
        XCTAssertEqual(HopperConfig.load(paths).profiles.count, 2)
        XCTAssertNotNil(HopperConfig.problem(paths))
        XCTAssertThrowsError(try HopperConfig().save(paths))
    }

    // MARK: Requests

    private func liveSession(_ id: String = "aaaa1111-0000-0000-0000-000000000000") -> SessionFiles {
        let f = paths.session(id)
        try! FileIO.encode(SessionRecord(session: id, resume: id, pid: getpid(), child: getpid(), profile: "a", cwd: "/", started: "t"), to: f.record)
        return f
    }

    /// The session takes a move in the same moment the user cancels it: one of the two gets it, and "cancelled" is true.
    func testACancelAndTheSessionNeverBothHaveTheMove() throws {
        let f = liveSession()
        let id = "aaaa1111-0000-0000-0000-000000000000"
        var both = 0, tooLate = 0
        for i in 0..<800 {
            try FileIO.encode(PendingMove(to: "b", trigger: "confirm", source: "cli"), to: f.pending)
            let ready = DispatchSemaphore(value: 0), done = DispatchSemaphore(value: 0)
            nonisolated(unsafe) var sessionGotIt = false
            let mine = f.pending.path, there = f.pending.path + "-of-the-session"
            Thread.detachNewThread {
                ready.signal()
                usleep(UInt32(i % 80) * 10)   // each part of a cancel is met by some round
                sessionGotIt = rename(mine, there) == 0
                done.signal()
            }
            ready.wait()
            var said = false
            do { said = try Control.cancelMove(session: id, env: env) != nil } catch { tooLate += 1; XCTAssertTrue("\(error)".contains("already begun"), "\(error)") }
            done.wait()
            if said && sessionGotIt { both += 1 }
            XCTAssertTrue(said || sessionGotIt, "the move is lost")
        }
        XCTAssertEqual(both, 0, "said cancelled, and moved all the same")
    }

    /// A move that is not the one it was decided on goes back, and never over a newer one.
    func testARequestIsTakenOnce() throws {
        let f = liveSession(), one = PendingMove(to: "b", trigger: "auto", source: "engine"), two = PendingMove(to: "c", trigger: "confirm", source: "cli")
        try FileIO.encode(two, to: f.pending)
        XCTAssertNil(Supervisor.take(f.pending, f, decided: one))
        XCTAssertEqual(FileIO.decode(PendingMove.self, from: f.pending), two, "the newer request is still there")
        XCTAssertEqual(Supervisor.take(f.pending, f, decided: two), two)
        XCTAssertNil(Supervisor.take(f.pending, f))
        XCTAssertEqual(Set(try fm.contentsOfDirectory(atPath: paths.sessionsDir.path)), [f.record.lastPathComponent])
    }

    func testAHoldDropsWhatTheEngineQueuedAndKeepsTheUsersMove() throws {
        let f = liveSession(), id = "aaaa1111-0000-0000-0000-000000000000"
        for (trigger, source, stays) in [("park", "engine", false), ("auto", "engine", false), ("paused", "engine", false), ("confirm", "cli", true)] {
            FileIO.remove(f.hold)
            try FileIO.encode(PendingMove(to: "b", trigger: trigger, source: source), to: f.pending)
            try Control.setHold(session: id, on: true, env: env)
            XCTAssertTrue(FileIO.exists(f.hold))
            XCTAssertEqual(FileIO.exists(f.pending), stays, trigger)
        }
    }

    func testABrokenRequestIsRemoved() {
        let f = liveSession()
        put("not json", f.pending)
        XCTAssertNil(Supervisor.asked(f.pending, f))
        XCTAssertFalse(FileIO.exists(f.pending))
    }

    // MARK: The owner of a conversation

    func testOneOwnerPerConversation() throws {
        let first = try XCTUnwrap(Owner.of("x", paths))
        XCTAssertNil(Owner.of("x", paths))
        XCTAssertNotNil(Owner.of("y", paths), "another conversation")
        first.release()
        let second = Owner.of("x", paths)
        XCTAssertNotNil(second)
        first.release()
        XCTAssertNil(Owner.of("x", paths), "a second release of the first takes nothing from the next holder")
        second?.release()
        XCTAssertFalse(FileIO.exists(paths.session("x").lock))
    }

    // MARK: Profiles

    /// Our hooks name the profile they report for: in a copy they would give its usage to the profile it was copied from.
    func testCopiedSettingsHaveNoHooksOfTheOtherProfile() throws {
        let (b, w) = two()
        let work = URL(fileURLWithPath: w.dir)
        put(#"{"model":"opus","statusLine":{"type":"command","command":"my line"},"hooks":{"Stop":[{"hooks":[{"type":"command","command":"mine"}]}]}}"#, URL(fileURLWithPath: b.dir).appendingPathComponent("settings.json"))
        try HookInstaller.install(b, env: env)
        XCTAssertTrue(HookInstaller.isInstalled(b), "HARNESS: nothing of ours in the base")
        _ = try Profiles.create(name: "work", dir: work, base: b, home: sb.home, shareSetup: true, paths: paths)
        XCTAssertFalse(HookInstaller.isInstalled(w))
        let got = text(work.appendingPathComponent("settings.json")) ?? ""
        XCTAssertFalse(got.contains("sessionhopper"), got)
        let obj = try XCTUnwrap(json(got))
        XCTAssertEqual(obj["model"] as? String, "opus")
        XCTAssertEqual((obj["statusLine"] as? [String: Any])?["command"] as? String, "my line")
        XCTAssertNotNil((obj["hooks"] as? [String: Any])?["Stop"], "the user's own hooks are copied")
        XCTAssertTrue(HookInstaller.isInstalled(b), "the base keeps its own")
    }

    /// On macOS a stored key is in the real user's Keychain, whatever home a test plays: nothing there may be touched.
    /// That it goes is tested on Linux, where it is a file (`ConversationTests`).
    func testNoKeyIsLookedForUnderAnotherHome() {
        XCTAssertNil(Gateway.forgetOldKey(profile("a"), env: env))
    }

    // MARK: The ntfy token

    func testTheNtfyTokenStaysWithItsServer() throws {
        var c = HopperConfig()
        c.alerts.ntfyServer = "https://one.example"
        c.alerts.ntfyTopic = "t"
        try c.save(paths)
        XCTAssertTrue(HopperConfig.load(paths).alerts.ntfyTokenFits, "a token stored by an older version goes where it went")
        // Settings saves while the user types.
        for server in ["https://two", "https://two.example"] {
            var c = HopperConfig.load(paths)
            c.alerts.ntfyServer = server
            try c.save(paths)
            XCTAssertFalse(HopperConfig.load(paths).alerts.ntfyTokenFits, server)
        }
        c = HopperConfig.load(paths)
        c.alerts.ntfyServer = "https://one.example"
        try c.save(paths)
        XCTAssertTrue(HopperConfig.load(paths).alerts.ntfyTokenFits, "back at its own server")
        c.alerts.ntfyServer = nil
        try c.save(paths)
        XCTAssertNil(HopperConfig.load(paths).alerts.ntfyTokenServer)
    }

    // MARK: Conversations and logs

    /// A picture in the first message makes one long line.
    func testAFirstMessageOverAMegabyteDoesNotHideTheConversation() {
        let projects = sb.profileDir(".claude").appendingPathComponent("projects")
        let id = "5b0c7f2e-0000-4000-8000-00000000cafe"
        let image = String(repeating: "A", count: 3 * 1024 * 1024)
        let file = projects.appendingPathComponent("-w/\(id).jsonl")
        put(#"{"type":"user","cwd":"/w","message":{"role":"user","content":[{"type":"image","source":{"data":"\#(image)"}},{"type":"text","text":"what is this"}]}}"# + "\n"
            + #"{"type":"assistant","message":{"stop_reason":"end_turn","content":[]}}"# + "\n", file)
        XCTAssertEqual(Transcripts.list(cwd: "/w", projects: projects, live: [], limit: 5).map(\.id), [id])
        XCTAssertEqual(Transcripts.cwd(of: file), "/w")
    }

    func testNoControlCharactersReachTheTerminal() {
        XCTAssertEqual(Transcripts.printable("a\u{1b}[2Jb\u{7}c\u{9b}d\te\nf"), "a [2Jb c d e\nf")
        XCTAssertEqual(Transcripts.printable("שלום é 👩‍👩‍👧"), "שלום é 👩‍👩‍👧")
    }

    func testADamagedLineHidesOnlyItself() throws {
        EventLog.append(HopperEvent(type: "run", session: "s", to: "a"), paths)
        Alerts.append(AlertRecord(id: "1", ts: "t", kind: "noRoom", profile: "a", title: "x", body: "y", mac: true, ntfy: false), paths)
        for url in [paths.events, paths.alerts] {
            let h = try FileHandle(forWritingTo: url)
            try h.seekToEnd()
            try h.write(contentsOf: Data([0x7b, 0xff, 0xfe, 0xc3, 0x0a]))
            try h.close()
        }
        EventLog.append(HopperEvent(type: "switch", session: "s", to: "b"), paths)
        Alerts.append(AlertRecord(id: "2", ts: "t", kind: "noRoom", profile: "a", title: "x", body: "y", mac: true, ntfy: false), paths)
        XCTAssertEqual(EventLog.read(paths).map(\.type), ["run", "switch"])
        XCTAssertEqual(Alerts.read(paths).map(\.id), ["1", "2"])
        EventLog.prune(paths, days: 90, now: Date(timeIntervalSinceNow: 200 * 86400))
        XCTAssertEqual(EventLog.read(paths).count, 0, "old entries go in spite of the damaged line")
    }
}
