import Foundation

/// Live update: a supervisor whose binary was replaced on disk (Sparkle, brew, a new tarball) `exec`s the new binary
/// in place. The pid stays, so the running `claude` stays its child and never notices; the new image adopts it from
/// an `AdoptState` file. Opt-in while it is new: `SESSIONHOPPER_LIVE_UPDATE=1` in the session's environment.
public enum LiveUpdate {
    /// Bumped whenever `AdoptState` changes in a way an older reader cannot take.
    public static let schema = 1

    public static func enabled(_ vars: [String: String]) -> Bool { vars["SESSIONHOPPER_LIVE_UPDATE"] == "1" }

    /// Which file a path names now: a replaced binary has a new inode (or at least a new mtime).
    public struct Stamp: Equatable, Sendable {
        let dev: UInt64, ino: UInt64, mtime: Double
    }

    /// `path` with its links followed again (an update swaps the bundle behind a stable link).
    public static func stamp(_ path: String) -> Stamp? {
        var st = stat()
        guard stat(URL(fileURLWithPath: path).resolvingSymlinksInPath().path, &st) == 0 else { return nil }
        #if canImport(Darwin)
        let m = Double(st.st_mtimespec.tv_sec) + Double(st.st_mtimespec.tv_nsec) / 1e9
        #else
        let m = Double(st.st_mtim.tv_sec) + Double(st.st_mtim.tv_nsec) / 1e9
        #endif
        return Stamp(dev: UInt64(st.st_dev), ino: UInt64(st.st_ino), mtime: m)
    }

    /// Set on a `--version` probe: a binary that can adopt from this state file adds `answer` to its version output.
    public static let checkVar = "SESSIONHOPPER_ADOPT_CHECK"
    public static let answer = "adopt-ok schema \(schema)"

    /// Asks the new binary to read the real state file before we exec it. Only `--version` is safe to run on any version:
    /// an older binary reads any other first word as claude arguments and starts a whole session (1.31.1 does). An older,
    /// broken or other-schema binary prints no `answer`, and nothing happens.
    public static func canAdopt(_ exe: String, file: URL, env: [String: String]) -> Bool {
        let r = Shell.run(exe, ["--version"], timeout: 10, env: env.merging([checkVar: file.path]) { $1 })
        return r.status == 0 && r.stdout.split(separator: "\n").contains { $0 == answer }
    }

    /// The `--version` probe side: the extra line when `SESSIONHOPPER_ADOPT_CHECK` names a state file this binary can read.
    public static func versionExtra(_ vars: [String: String]) -> String? {
        guard let path = vars[checkVar], AdoptState.read(URL(fileURLWithPath: path)) != nil else { return nil }
        return answer
    }

    /// Last resort after an exec whose state could not be used: never leave the child without its parent. Waits for
    /// it and exits with its status, as the old supervisor would have at the end of the session.
    public static func waitOnly(_ pid: pid_t) -> Int32 {
        signal(SIGINT, SIG_IGN)
        signal(SIGQUIT, SIG_IGN)
        guard pid > 0 else { return 1 }
        while true { if let code = Spawn.reap(pid, block: true) { return code } }   // nil = EINTR
    }
}

/// Everything a running supervisor knows that the files do not: the new image continues from it.
public struct AdoptState: Codable, Equatable, Sendable {
    public var schema = LiveUpdate.schema
    public var sessionID: String
    public var resumeID: String
    public var child: Int32
    public var current: String
    public var previous: String?
    public var launches: Int
    public var request: PendingMove?
    public var waiterOK: Bool?
    public var guarded: Bool
    public var blocked: [String: Double]
    public var userTarget: String?
    public var userTargetAt: Double
    public var extraNoted: String?
    // LaunchOptions
    public var prefer: [String]
    public var only: Bool
    public var hold: String?
    public var claudeArgs: [String]

    public var options: LaunchOptions {
        var o = LaunchOptions()
        o.prefer = prefer
        o.only = only
        o.hold = hold
        o.sessionID = sessionID
        o.claudeArgs = claudeArgs
        return o
    }

    /// Owner-only: it holds the launch arguments.
    public func write(to url: URL) throws {
        try FileIO.encode(self, to: url)
        chmod(url.path, 0o600)
    }

    public static func read(_ url: URL) -> AdoptState? {
        guard let s = FileIO.decode(AdoptState.self, from: url), s.schema == LiveUpdate.schema, s.child > 0 else { return nil }
        return s
    }
}
