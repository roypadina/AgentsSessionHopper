import XCTest
@testable import SessionHopperCore

/// Issue #79: a supervisor grew by gigabytes over a day, because nothing drained the autorelease pool of its poll loop.
final class MemoryTests: XCTestCase {
    let sb = Sandbox()

    /// Runs the supervisor's real watch loop (1 ms poll) over a child that only sleeps, for `seconds`, then ends the child.
    /// `pending`: a move is queued while the transcript's last turn is unfinished, so every pass reads the transcript's
    /// tail: the heaviest thing the loop does (7 GB an hour before the fix). `sample` is taken twice while the loop runs,
    /// `seconds` apart: once it has ended, its thread has let go of everything and a leak no longer shows.
    private func watching<T>(vars: [String: String] = [:], pending: Bool, seconds: Double, sample: () -> T) throws -> (env: HopperEnvironment, first: T, last: T) {
        var env = sb.env(vars)
        env.pollInterval = 0.001
        var config = HopperConfig()
        config.profiles = [Profile(name: "default", dir: sb.profileDir(".claude").path, exportConfigDir: false),
                           Profile(name: "other", dir: sb.profileDir(".claude-other").path, exportConfigDir: true)]
        try config.save(env.paths)
        let id = UUID().uuidString.lowercased()
        let files = env.paths.session(id)
        if pending {
            let dir = Profiles.projectsDir(config, home: env.home).appendingPathComponent("-w")
            try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
            let result = #"{"type":"user","timestamp":"2026-12-14T09:00:00.000Z","message":{"content":[{"type":"tool_result","content":""# + String(repeating: "x", count: 2000) + #""}]}}"#
            try (Array(repeating: result, count: 32).joined(separator: "\n") + "\n").write(to: dir.appendingPathComponent("\(id).jsonl"), atomically: true, encoding: .utf8)
            try FileIO.encode(PendingMove(to: "other", trigger: "confirm", source: "cli"), to: files.pending)
        }
        let pid = try Spawn.run("/bin/sleep", args: ["600"], env: [:])
        nonisolated(unsafe) let supervisor = Supervisor(env: env, options: LaunchOptions(), say: { _ in })
        let profiles = config.profiles
        let ended = DispatchSemaphore(value: 0)
        Thread.detachNewThread {
            _ = supervisor.watch(pid, profile: profiles[0], order: profiles, files: files, sessionID: id, relaunch: false, guarded: false)
            ended.signal()
        }
        Thread.sleep(forTimeInterval: 0.5)   // past the first passes: caches, lazy statics
        let first = sample()
        Thread.sleep(forTimeInterval: seconds)
        let last = sample()
        kill(pid, SIGKILL)
        XCTAssertEqual(ended.wait(timeout: .now() + 10), .success, "the loop ends when its child does")
        return (env, first, last)
    }

    #if canImport(Darwin)
    /// Bytes malloc has handed out and not got back, over every zone.
    private func mallocInUse() -> Int {
        var s = malloc_statistics_t()
        malloc_zone_statistics(nil, &s)
        return s.size_in_use
    }

    /// Around 1,000 passes over a 64 KB transcript tail. Without a pool per pass each one keeps its tail and the errors
    /// of its probes for files that are not there: tens of MB here. With it, nothing is left behind.
    func testWatchLoopDoesNotGrow() throws {
        let run = try watching(pending: true, seconds: 2) { mallocInUse() }
        let grown = run.last - run.first
        XCTAssertLessThan(grown, 8 << 20, "the watch loop kept \(grown / 1024) KB over about 1,000 passes")
    }

    /// `run` and the VS Code panel parse every line of claude's stream on a thread nothing drains. Each parse used to leave
    /// its reader and a copy of the line behind (2.3 KB here), enough to break the heap up: a 41 MB stream cost `run` 1.6 GB.
    /// Each parse now cleans up after itself: 2,000 lines leave under 100 KB (they left 4.4 MB).
    func testParsingAStreamLeavesNothingBehind() {
        let line = #"{"type":"assistant","message":{"content":[{"type":"text","text":""# + String(repeating: "x", count: 2000) + #""}]}}"#
        let parsed = DispatchSemaphore(value: 0), measured = DispatchSemaphore(value: 0)
        let before = mallocInUse()
        Thread.detachNewThread {
            for _ in 0..<2000 { _ = FileIO.jsonObject(Data(line.utf8)) }
            parsed.signal()
            measured.wait()   // stay alive: a thread that ends lets go of everything, and the leak no longer shows
        }
        parsed.wait()
        let grown = mallocInUse() - before
        measured.signal()
        XCTAssertLessThan(grown, 1 << 20, "2,000 parsed lines kept \(grown / 1024) KB")
    }
    #endif

    func testSupervisorPastTheMemoryLimitSaysSoOnce() throws {
        // A 1 MB limit, looked at on every evaluation: this test process is well past it.
        let env = try watching(vars: ["SESSIONHOPPER_MEMORY_LIMIT_MB": "1", "SESSIONHOPPER_MEMORY_CHECK": "0"], pending: false, seconds: 1.3) { () }.env
        let events = EventLog.read(env.paths).filter { $0.type == "memory" }
        XCTAssertEqual(events.count, 1, "once per supervisor, not on every look")
        let alerts = Alerts.read(env.paths).filter { $0.kind == AlertKind.memory.rawValue }
        XCTAssertEqual(alerts.count, 1)
        XCTAssertEqual(alerts.first?.mac, true, "on by default: nobody watches a supervisor's memory")
        XCTAssertTrue(alerts.first?.body.contains(events.first?.detail ?? "?") == true, alerts.first?.body ?? "")
        XCTAssertEqual(AlertKind.memory.defaultStyle, .capsule)
    }

    func testFootprintReadsALiveProcess() {
        XCTAssertGreaterThan(Footprint.bytes() ?? 0, 1 << 20, "this test process holds more than 1 MB")
        XCTAssertNil(Footprint.bytes(pid: 99_999_999))
        XCTAssertEqual(Footprint.text(38 << 20), "38 MB")
        XCTAssertEqual(Footprint.text(7987 << 20), "7.8 GB")
    }

    func testDoctorListsTheSessionsThatHoldTooMuch() {
        let small = (SessionRecord(session: "aaaa", profile: "p", cwd: "/w/small"), UInt64(38 << 20))
        let big = (SessionRecord(session: "bbbb", profile: "p", cwd: "/w/big"), UInt64(7987 << 20))
        XCTAssertNil(Doctor.memory([], tilde: { $0 }))
        let fine = Doctor.memory([small], tilde: { $0 })
        XCTAssertEqual(fine?.level, .ok)
        XCTAssertTrue(fine?.message.contains("38 MB") == true)
        let warn = Doctor.memory([small, big], tilde: { $0 })
        XCTAssertEqual(warn?.level, .warn)
        XCTAssertTrue(warn?.message.contains("1 of 2") == true, warn?.message ?? "")
        XCTAssertTrue(warn?.message.contains("7.8 GB  /w/big  sessionhopper --resume bbbb") == true, warn?.message ?? "")
        XCTAssertFalse(warn?.message.contains("/w/small") == true, "only the heavy ones are listed")
    }
}
