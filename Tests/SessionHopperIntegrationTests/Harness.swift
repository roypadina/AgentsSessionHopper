import Foundation
import XCTest
@testable import SessionHopperCore

/// Runs the built `sessionhopper` against a FAKE `claude` (a bash stub) in a temp home and state dir.
/// No real Claude Code, no login, no network, never the user's own profiles.
///
/// The stub logs each launch (`CLAUDE_CONFIG_DIR` and args) to `launches`, its cwd to `cwds`, its pid
/// to `pids`, then runs the test's `scenario` script with SID (conversation id) and N (launch number).
/// The scenario plays Claude Code: it pipes status-line and hook payloads into `$SESSIONHOPPER_BIN`,
/// exactly as Claude Code would run the commands we inject. Then the stub idles until SIGTERM.
final class Harness {
    let t: URL
    let home: URL
    let state: URL
    let work: URL
    var defaultDir: URL { home.appendingPathComponent(".claude") }
    var workDir: URL { home.appendingPathComponent(".claude-work") }
    var env: HopperEnvironment { HopperEnvironment(home: home, stateDir: state, selfPath: Harness.binary.path) }

    static let binary: URL = {
        // The same tests drive the C# engine of Windows (`Scripts/parity.sh` in AgentsSessionHopper-Windows).
        if let other = ProcessInfo.processInfo.environment["ASH_TEST_BIN"], !other.isEmpty { return URL(fileURLWithPath: other) }
        #if os(macOS)
        let products = Bundle.allBundles.first { $0.bundlePath.hasSuffix(".xctest") }!.bundleURL.deletingLastPathComponent()
        #else
        // Linux: the tests are one executable in the products folder.
        let products = Bundle.main.executableURL!.deletingLastPathComponent()
        #endif
        return products.appendingPathComponent("sessionhopper")
    }()

    init() throws {
        // Resolved (/private/var/...) so cwd comparisons are exact.
        let tmp = realpath(FileManager.default.temporaryDirectory.path, nil)!
        defer { free(tmp) }
        t = URL(fileURLWithPath: String(cString: tmp)).appendingPathComponent("hopper-it-\(UUID().uuidString.prefix(8))")
        home = t.appendingPathComponent("home")
        state = t.appendingPathComponent("state")
        work = t.appendingPathComponent("work")
        let fm = FileManager.default
        try fm.createDirectory(at: defaultDir.appendingPathComponent("projects"), withIntermediateDirectories: true)
        try fm.createDirectory(at: workDir, withIntermediateDirectories: true)
        try fm.createSymbolicLink(at: workDir.appendingPathComponent("projects"), withDestinationURL: defaultDir.appendingPathComponent("projects"))
        try fm.createDirectory(at: work, withIntermediateDirectories: true)
        try write("""
            #!/bin/bash
            T='\(t.path)'
            if [ "$1" = auth ]; then
              echo "${CLAUDE_CONFIG_DIR:-<unset>} $*" >> "$T/auths"
              [ -n "${CLAUDE_SECURESTORAGE_CONFIG_DIR:-}" ] && exit 1   # real claude reads "logged out" with a foreign secure-storage dir
              [ -f "$T/auth-delay" ] && sleep "$(cat "$T/auth-delay")"
              [ -f "$T/auth-exit" ] && exit "$(cat "$T/auth-exit")"
              [ -f "${CLAUDE_CONFIG_DIR:-$HOME/.claude}/logged-out" ] && exit 1; exit 0
            fi
            # the supervisor's version probe (idle guard) is not a launch
            [ "$SESSIONHOPPER_PROBE" = version ] && { cat "$T/claude-version" 2>/dev/null || echo "9.9.9 (stub)"; exit 0; }
            echo $$ >> "$T/pids"
            { printf '%s %s' "${CLAUDE_CONFIG_DIR:-<unset>}" "$*" | tr '\\n' ' '; echo; } >> "$T/launches"
            pwd >> "$T/cwds"
            case "$1" in --version) cat "$T/claude-version" 2>/dev/null || echo "9.9.9 (stub)"; exit 0;; esac
            SID=""; prev=""
            for a in "$@"; do { [ "$prev" = "--session-id" ] || [ "$prev" = "--resume" ]; } && SID="$a"; prev="$a"; done
            N=$(wc -l < "$T/launches" | tr -d ' ')
            if [ -f "$T/honest-resume" ] && case " $* " in *" --resume "*) true;; *) false;; esac && ! ls "${CLAUDE_CONFIG_DIR:-$HOME/.claude}"/projects/*/"$SID.jsonl" >/dev/null 2>&1; then echo "No conversation found with session ID: $SID" >&2; exit 1; fi
            # Claude Code saves a conversation once it has a prompt; `no-transcript` plays one that has none yet.
            [ -n "$SID" ] && [ ! -f "$T/no-transcript" ] && mkdir -p "$T/home/.claude/projects/-w" && touch "$T/home/.claude/projects/-w/$SID.jsonl"
            export SID N T
            emit() { printf '{"hook_event_name":"%s","session_id":"%s"%s}' "$1" "$SID" "$2" | "$SESSIONHOPPER_BIN" hook >> "$T/hook-out"; }
            usage() { printf '{"session_id":"%s","rate_limits":{"five_hour":{"used_percentage":%s,"resets_at":4102444800}}}' "$SID" "$1" | "$SESSIONHOPPER_BIN" statusline >> "$T/statusline-out"; }
            export -f emit usage
            . "$T/stub-lib.sh"
            trap 'exit 0' TERM
            [ -f "$T/scenario" ] && source "$T/scenario"
            while :; do wake_poll; sleep 0.1; done
            """, "claude", executable: true)
        try write(Harness.stubLib, "stub-lib.sh")
        _ = try run(["profiles", "import"])
    }

    func cleanup() {
        // Kill exactly the pids the stub recorded - never by pattern.
        for pid in (read("pids") ?? "").split(separator: "\n").compactMap({ Int32($0) }) { kill(pid, SIGKILL) }
        try? FileManager.default.removeItem(at: t)
    }

    func write(_ text: String, _ name: String, executable: Bool = false) throws {
        let url = t.appendingPathComponent(name)
        try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        try text.write(to: url, atomically: true, encoding: .utf8)
        if executable { try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: url.path) }
    }

    func read(_ name: String) -> String? { try? String(contentsOf: t.appendingPathComponent(name), encoding: .utf8) }

    func scenario(_ body: String) throws { try write(body, "scenario") }

    var launches: [String] { (read("launches") ?? "").split(separator: "\n").map(String.init) }

    func config(_ change: (inout HopperConfig) -> Void) throws {
        var c = HopperConfig.load(env.paths)
        change(&c)
        try c.save(env.paths)
    }

    struct Result { var code: Int32; var stdout: String; var stderr: String }

    /// A started CLI process; `wait` collects it.
    final class Running {
        let process: Process
        let out: URL
        let args: [String]
        init(process: Process, out: URL, args: [String]) { self.process = process; self.out = out; self.args = args }
    }

    func start(_ args: [String], cwd: URL? = nil, exe: URL? = nil, extraEnv: [String: String] = [:],
               stdin: String? = nil, input: Pipe? = nil) throws -> Running {
        let p = Process()
        p.executableURL = exe ?? Harness.binary
        p.arguments = args
        p.currentDirectoryURL = cwd ?? work
        p.environment = [
            "HOME": home.path, "PATH": "/usr/bin:/bin",
            "SESSIONHOPPER_HOME": home.path, "SESSIONHOPPER_STATE_DIR": state.path,
            "SESSIONHOPPER_CLAUDE_BIN": t.appendingPathComponent("claude").path,
            "SESSIONHOPPER_KILL_GRACE": "3", "SESSIONHOPPER_POLL": "0.05", "SESSIONHOPPER_ASSUME_TTY": "1"
        ].merging(extraEnv) { $1 }
        let out = t.appendingPathComponent("out-\(UUID().uuidString.prefix(6))")
        FileManager.default.createFile(atPath: out.path + ".o", contents: nil)
        FileManager.default.createFile(atPath: out.path + ".e", contents: nil)
        p.standardOutput = try FileHandle(forWritingTo: URL(fileURLWithPath: out.path + ".o"))
        p.standardError = try FileHandle(forWritingTo: URL(fileURLWithPath: out.path + ".e"))
        if let input {
            p.standardInput = input
        } else if let stdin {
            try write(stdin, "stdin-\(out.lastPathComponent)")
            p.standardInput = try FileHandle(forReadingFrom: t.appendingPathComponent("stdin-\(out.lastPathComponent)"))
        } else {
            p.standardInput = FileHandle.nullDevice
        }
        try p.run()
        return Running(process: p, out: out, args: args)
    }

    func wait(_ r: Running, timeout: TimeInterval = 20) -> Result {
        let p = r.process
        let start = Date()
        let deadline = start.addingTimeInterval(timeout)
        // Linux: swift-corelibs Process sometimes never notices that a child exited (the supervisor sits there as a zombie, `isRunning`
        // stays true for ever; seen on test_P05). Reap it ourselves then. Not on macOS, where Foundation does it.
        var reaped: Int32?
        while p.isRunning && reaped == nil && Date() < deadline {
            Thread.sleep(forTimeInterval: 0.05)
            #if !os(macOS)
            var st: Int32 = 0
            if Date().timeIntervalSince(start) > 2, waitpid(p.processIdentifier, &st, WNOHANG) == p.processIdentifier { reaped = st }
            #endif
        }
        if reaped == nil, p.isRunning {
            kill(p.processIdentifier, SIGKILL)
            p.waitUntilExit()
            XCTFail("HARNESS: sessionhopper \(r.args.joined(separator: " ")) timed out")
        }
        let o = (try? String(contentsOfFile: r.out.path + ".o", encoding: .utf8)) ?? ""
        let e = (try? String(contentsOfFile: r.out.path + ".e", encoding: .utf8)) ?? ""
        // wait status: exit code in bits 8-15, or the signal in bits 0-6 (as terminationStatus reports it)
        let code = reaped.map { $0 & 0x7f == 0 ? ($0 >> 8) & 0xff : $0 & 0x7f } ?? p.terminationStatus
        return Result(code: code, stdout: o, stderr: e)
    }

    /// Runs the CLI in `cwd` (default: the work dir) and waits up to `timeout`.
    @discardableResult
    func run(_ args: [String], cwd: URL? = nil, exe: URL? = nil, extraEnv: [String: String] = [:], timeout: TimeInterval = 20,
             stdin: String? = nil, input: Pipe? = nil, onStart: ((Process) -> Void)? = nil) throws -> Result {
        let r = try start(args, cwd: cwd, exe: exe, extraEnv: extraEnv, stdin: stdin, input: input)
        onStart?(r.process)
        return wait(r, timeout: timeout)
    }

    func events() -> [HopperEvent] { EventLog.read(env.paths) }

    func sessionID(fromLaunch line: String) -> String? {
        let parts = line.split(separator: " ").map(String.init)
        for flag in ["--session-id", "--resume"] {
            if let i = parts.firstIndex(of: flag), i + 1 < parts.count { return parts[i + 1] }
        }
        return nil
    }
}

// MARK: - QA suite extensions (docs/qa): per-launch identity, sync, status, profiles

extension Harness {
    /// Conversation id of the first launch.
    var sid: String { launches.first.flatMap { sessionID(fromLaunch: $0) } ?? "" }

    /// Conversation id the stub of `role` last ran under (`ROLE` goes in through `extraEnv`).
    func sid(role: String) -> String? { read("sid-\(role)")?.trimmingCharacters(in: .whitespacesAndNewlines) }

    private func s8(_ session: String?) -> String { String((session ?? sid).prefix(8)) }

    func argv(_ n: Int, session: String? = nil) -> [String]? {
        guard let raw = read("argv-\(s8(session))-\(n)") else { return nil }
        var parts = raw.components(separatedBy: "\0")
        if parts.last == "" { parts.removeLast() }
        return parts
    }

    func prompt(_ n: Int, session: String? = nil) -> String? {
        guard let last = argv(n, session: session)?.last, last.hasPrefix(QA.promptPrefix) else { return nil }
        return last
    }

    func childEnv(_ n: Int, session: String? = nil) -> [String: String] {
        var out: [String: String] = [:]
        for line in (read("env-\(s8(session))-\(n)") ?? "").split(separator: "\n") {
            guard let eq = line.firstIndex(of: "=") else { continue }
            out[String(line[..<eq])] = String(line[line.index(after: eq)...])
        }
        return out
    }

    /// nil = the default profile (the stub saw no `CLAUDE_CONFIG_DIR`).
    func profileDir(_ n: Int, session: String? = nil) -> String? { childEnv(n, session: session)["CLAUDE_CONFIG_DIR"] }

    func hooks(_ n: Int, session: String? = nil) -> [String] {
        let want = "\(s8(session)) \(n) "
        return (read("hooks.log") ?? "").split(separator: "\n").map(String.init)
            .filter { $0.hasPrefix(want) }.map { String($0.dropFirst(want.count)) }
    }

    func hookOutputs(_ n: Int, _ name: String, session: String? = nil) -> [String] {
        let prefix = "\(s8(session))-\(n)-"
        let dir = t.appendingPathComponent("hook-out.d")
        let files = ((try? FileManager.default.contentsOfDirectory(atPath: dir.path)) ?? []).filter { f in
            // <s8>-<n>-<seq 4>-<name>-<6 random>
            guard f.hasPrefix(prefix), f.count > prefix.count + 5 + 7 else { return false }
            return String(f.dropFirst(prefix.count + 5).dropLast(7)) == name
        }.sorted()
        return files.map { (try? String(contentsOf: dir.appendingPathComponent($0), encoding: .utf8)) ?? "" }
    }

    func launchCount(session: String? = nil) -> Int {
        let prefix = "argv-\(s8(session))-"
        return ((try? FileManager.default.contentsOfDirectory(atPath: t.path)) ?? []).filter { $0.hasPrefix(prefix) }.count
    }

    /// Polls every 50 ms. The timeout message has no `HARNESS:` prefix on purpose: a missing move is often the bug.
    @discardableResult
    /// Default 30 s: a pass returns at once; only a hang pays it. 10 s was too tight for a scenario with ~5 hook spawns under CPU load (J-06).
    func waitFor(_ what: String, timeout: TimeInterval = 30, file: StaticString = #filePath, line: UInt = #line, _ cond: () -> Bool) -> Bool {
        let deadline = Date().addingTimeInterval(timeout)
        while Date() < deadline {
            if cond() { return true }
            Thread.sleep(forTimeInterval: 0.05)
        }
        if cond() { return true }
        XCTFail("timed out waiting for \(what)", file: file, line: line)
        return false
    }

    /// The one allowed sleep: "nothing happened" is only checked after a sync point.
    func quiet(_ seconds: TimeInterval = 2) { Thread.sleep(forTimeInterval: seconds) }

    @discardableResult
    func must(_ cond: Bool, _ msg: String, file: StaticString = #filePath, line: UInt = #line) -> Bool {
        if !cond { XCTFail("HARNESS: \(msg)", file: file, line: line) }
        return cond
    }

    /// `status --json` as plain JSON, so keys that do not exist yet can still be read.
    func status() throws -> [String: Any] {
        let r = try run(["status", "--json"])
        return (try JSONSerialization.jsonObject(with: Data(r.stdout.utf8)) as? [String: Any]) ?? [:]
    }

    func sessionStatus(_ sid: String) throws -> [String: Any]? {
        ((try status())["sessions"] as? [[String: Any]])?.first { ($0["record"] as? [String: Any])?["session"] as? String == sid }
    }

    func sessionFiles(_ sid: String) -> Set<String> {
        let names = (try? FileManager.default.contentsOfDirectory(atPath: state.appendingPathComponent("sessions").path)) ?? []
        return Set(names.filter { $0.hasPrefix(sid + ".") }.map { String($0.dropFirst(sid.count + 1)) })
    }

    func markTime(_ name: String) -> Date? {
        (try? FileManager.default.attributesOfItem(atPath: t.appendingPathComponent(name).path))?[.modificationDate] as? Date
    }

    func events(_ type: String, session: String? = nil) -> [HopperEvent] {
        events().filter { $0.type == type && (session == nil || $0.session == session) }
    }

    func addProfile(_ name: String, shareProjects: Bool = true) throws {
        let dir = home.appendingPathComponent(".claude-\(name)")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        if shareProjects {
            try FileManager.default.createSymbolicLink(at: dir.appendingPathComponent("projects"), withDestinationURL: defaultDir.appendingPathComponent("projects"))
        }
        try config { $0.profiles.append(Profile(name: name, dir: dir.path, exportConfigDir: true)) }
    }

    /// An Anthropic-API-key profile. `keyFile` is always a path inside the sandbox (never the real Keychain);
    /// `keyFile: false` = the path does not exist ("no key").
    func addGateway(_ name: String, keyFile: Bool = true) throws {
        let dir = home.appendingPathComponent(".claude-\(name)")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        // As `profiles add` makes it: a session can only move to a profile that shares its history.
        try FileManager.default.createSymbolicLink(at: dir.appendingPathComponent("projects"), withDestinationURL: defaultDir.appendingPathComponent("projects"))
        let key = t.appendingPathComponent("\(name).key")
        if keyFile { try Gateway.writePrivate(Data("sk-test-fake\n".utf8), to: key) }
        try config { $0.profiles.append(Profile(name: name, dir: dir.path, exportConfigDir: true, kind: Gateway.anthropic, keyFile: key.path)) }
    }

    func limits(_ profile: String, five: Double, resets: Double = 4102444800) throws {
        try LimitStore.write(ProfileLimits(fiveHour: LimitWindow(usedPercentage: five, resetsAt: resets), sevenDay: nil, sampledAt: 0),
                             profile: profile, env.paths)
    }
}

extension Harness {
    /// Sourced by the stub after its own helpers. Bash 3.2 subset (see docs/qa): no mapfile, no ${v,,}, no sed -i.
    static let stubLib = #"""
    # per-launch identity, keyed on the supervised session (stays the same after /clear); SN counts its launches
    POOL="${SESSIONHOPPER_SESSION_ID:-${SID:-none}}"; S8=$(printf %.8s "$POOL")
    SN=$(( $(cat "$T/sn-$S8" 2>/dev/null || echo 0) + 1 )); echo "$SN" > "$T/sn-$S8"
    OWED=""; for a in "$@"; do case "$a" in "[sessionhopper]"*) OWED=1;; esac; done
    env | grep -E '^(CLAUDE_CONFIG_DIR|CLAUDECODE|CLAUDE_CODE_|SESSIONHOPPER_|ANTHROPIC_)' \
      | sed -E 's/^((ANTHROPIC_[A-Z_]*(KEY|TOKEN)|CLAUDE_CODE_OAUTH_TOKEN)=).*/\1<set>/' > "$T/env-$S8-$SN"
    [ -n "$ROLE" ] && echo "$SID" > "$T/sid-$ROLE"
    touch "$T/up-$S8-$SN"
    # last, so a launch counted by its argv file already has its env and sid files
    printf '%s\0' "$@" > "$T/argv-$S8-$SN"
    export POOL S8 SN OWED
    mark() { touch "$T/$1"; }
    wait_file() { local i=0; while [ ! -e "$1" ]; do i=$((i+1)); [ $i -ge $(( ${2:-10} * 20 )) ] && { echo "wait_file $1" >> "$T/sync-lost"; exit 97; }; sleep 0.05; done; }
    wait_gone() { local i=0; while [ -e "$1" ]; do i=$((i+1)); [ $i -ge $(( ${2:-10} * 20 )) ] && { echo "wait_gone $1" >> "$T/sync-lost"; exit 97; }; sleep 0.05; done; }
    sf() { echo "$SESSIONHOPPER_STATE_DIR/sessions/$POOL.$1"; }
    # a sleep that SIGTERM interrupts at once (a foreground sleep defers the trap until it ends)
    nap() { sleep "$1" & wait $!; }
    _hook() { # <journal name> <event> <extra json> [quiet]
      printf '%s %s %s\n' "$S8" "$SN" "$1" >> "$T/hooks.log"
      local seq; seq=$(wc -l < "$T/hooks.log" | tr -d ' '); mkdir -p "$T/hook-out.d"
      local o; o=$(mktemp "$T/hook-out.d/$S8-$SN-$(printf %04d "$seq")-$1-XXXXXX")
      printf '{"hook_event_name":"%s","session_id":"%s"%s}' "$2" "$SID" "$3" | "$SESSIONHOPPER_BIN" hook > "$o"
      [ -n "$4" ] || cat "$o" >> "$T/hook-out"
      case "$2" in Stop|SessionStart) case "$3" in *agent_id*) ;; *) [ -n "$WAITER_ON" ] && start_waiter "$2" "$3";; esac;; esac; return 0; }
    emit() { _hook "$1" "$1" "$2"; }
    emit_sub() { _hook "sub:$1" "$1" ",\"agent_id\":\"sub1\",\"agent_type\":\"general-purpose\"$2"; }
    boot() { _hook SessionStart SessionStart ",\"source\":\"${1:-startup}\"" quiet; }
    # transcript lines, same shapes as ResumePromptTests. Text args must not contain " or \.
    # every record gets a ms ISO 8601 timestamp like Claude Code writes (BSD date has no ms; perl is on macOS and the swift image)
    tx_for() { local f="$T/home/.claude/projects/-w/$1.jsonl" ts; mkdir -p "${f%/*}"
      ts=$(perl -MTime::HiRes=time -MPOSIX=strftime -e '$t=time; printf "%s.%03dZ", strftime("%Y-%m-%dT%H:%M:%S", gmtime($t)), ($t-int($t))*1000'); case "$2" in
      user) printf '{"type":"user","message":{"content":"%s"}}\n' "${3:-go}";;
      reply) echo '{"type":"assistant","message":{"stop_reason":"end_turn","content":[{"type":"text","text":"Done."}]}}';;
      user_as) case "$3" in  # <who> <prompt id> <text>: who = human | queued | peer | task | cron (origin / promptSource / isMeta as probed live)
        human) printf '{"type":"user","promptId":"%s","origin":{"kind":"human"},"promptSource":"typed","message":{"content":"%s"}}\n' "$4" "${5:-go}";;
        queued) printf '{"type":"user","promptId":"%s","origin":{"kind":"human"},"promptSource":"queued","message":{"content":"%s"}}\n' "$4" "${5:-go}";;
        peer) printf '{"type":"user","promptId":"%s","origin":{"kind":"peer"},"promptSource":"system","isMeta":true,"message":{"content":"%s"}}\n' "$4" "${5:-Another Claude session sent a message}";;
        task) printf '{"type":"user","promptId":"%s","origin":{"kind":"task-notification","producer":"session-task"},"promptSource":"system","message":{"content":"%s"}}\n' "$4" "${5:-<task-notification>}";;
        cron) printf '{"type":"user","promptId":"%s","promptSource":"system","isMeta":true,"message":{"content":"%s"}}\n' "$4" "${5:-go}";;
        esac;;
      tool_use) echo '{"type":"assistant","message":{"stop_reason":"tool_use","content":[]}}';;
      tool_result) echo '{"type":"user","message":{"content":[{"type":"tool_result","content":"ok"}]}}';;
      interrupt) echo '{"type":"user","message":{"content":[{"type":"text","text":"[Request interrupted by user for tool use]"}]}}';;
      api_error) echo '{"type":"assistant","isApiErrorMessage":true,"message":{"content":[{"type":"text","text":"API Error"}]}}';;
      no_response) echo '{"type":"assistant","message":{"stop_reason":"stop_sequence","content":[{"type":"text","text":"No response requested."}]}}';;
      stop_summary) echo '{"type":"system","subtype":"stop_hook_summary"}';;
      esac | sed "s/^{/{\"timestamp\":\"$ts\",/" >> "$f"; }
    tx() { tx_for "$SID" "$@"; }
    turn_ok() { tx reply; emit Stop ',"background_tasks":[]'; }
    turn_fail() { tx api_error; emit StopFailure ",\"error\":\"${1:-rate_limit}\"$2"; }
    # the launch got a [sessionhopper] prompt: play the user turn it starts; "submitted" only if the engine saw busy
    submit_owed() { [ -n "$OWED" ] || return 1; tx user "[sessionhopper] continue"; emit UserPromptSubmit
      if [ -e "$(sf busy)" ]; then mark "submitted-$S8-$SN"; else mark "submit-ignored-$S8-$SN"; return 1; fi; }
    # --- idle guard: what Claude Code does with the asyncRewake hook. CONTRACT: live-ig-report.md IG1/IG2 (rerun the live probe on each Claude Code update).
    json_esc() { printf '%s' "$1" | perl -MJSON::PP -0777 -ne 'print JSON::PP->new->allow_nonref->encode($_)'; }
    # a prompt reaches the main agent: UserPromptSubmit (with prompt + prompt_id) first, then the transcript record
    prompt_as() { local id="${3:-p-$$-$RANDOM$RANDOM}"; LASTPID=$id
      emit UserPromptSubmit ",\"prompt\":$(json_esc "$2"),\"prompt_id\":\"$id\""; tx user_as "$1" "$id" "$2"; }
    # Claude Code starts one waiter per Stop / SessionStart that the settings give an asyncRewake hook, and leaves old ones running
    WAITER_ON=""; case "$*" in *"hook --guard-wait"*) WAITER_ON=1;; esac
    start_waiter() { # <event> <extra json>
      local n tag; n=$(( $(cat "$T/wk-$S8-$SN" 2>/dev/null || echo 0) + 1 )); echo $n > "$T/wk-$S8-$SN"; tag="$S8-$SN-$n"
      printf '{"hook_event_name":"%s","session_id":"%s"%s}' "$1" "$SID" "$2" > "$T/wkin-$tag"
      ( "$SESSIONHOPPER_BIN" hook --guard-wait < "$T/wkin-$tag" 2> "$T/wkerr-$tag" & wp=$!; echo $wp > "$T/wkpid-$tag"; wait $wp; echo $? > "$T/wkexit-$tag" ) & }
    # claude sends SIGTERM to its hooks when it exits
    waiters_term() { local f p; for f in "$T"/wkpid-"$S8-$SN"-*; do [ -e "$f" ] || continue; p=$(cat "$f"); kill -TERM "$p" 2>/dev/null; done; return 0; }
    trap waiters_term EXIT
    # a waiter exited 2: Claude Code starts a turn. UPS carries the rewake wrapper, the record says task-notification / system.
    wake_body() { tx reply; emit Stop ',"stop_hook_active":true,"background_tasks":[]'; }
    wake_turn() { # <waiter tag>
      local n id txt; n=$(( $(cat "$T/wake-count" 2>/dev/null || echo 0) + 1 )); echo $n > "$T/wake-count"
      cp "$T/wkerr-$1" "$T/wake-$n.txt"
      [ -e "$T/wake-hold" ] && { mark "wake-held-$n"; return 0; }   # Claude Code holds it (the user types, a dialog is up): no turn
      [ -e "$T/wake-ups-delay" ] && nap "$(cat "$T/wake-ups-delay")"
      txt=$(printf '<task-notification>\n<summary>Stop hook feedback</summary>\n</task-notification>\n<system-reminder>\nStop hook blocking error from command "Stop": %s\n</system-reminder>' "$(cat "$T/wkerr-$1")")
      id="wk-$$-$n"; echo "$id" > "$T/wake-id-$n"
      emit UserPromptSubmit ",\"prompt\":$(json_esc "$txt"),\"prompt_id\":\"$id\""; tx user_as task "$id"
      mark "wake-turn-$n"; wake_body; }
    wake_poll() { local f; [ -n "$WAITER_ON" ] || return 0
      for f in "$T"/wkexit-"$S8-$SN"-*; do [ -e "$f" ] || continue
        case "$f" in *.played) continue;; esac
        [ "$(cat "$f")" = 2 ] || continue
        mv "$f" "$f.played"; wake_turn "${f#$T/wkexit-}"; return 0; done; return 0; }
    # a nap that plays wakes
    idle() { local i=0; while [ $i -lt $(( $1 * 10 )) ]; do wake_poll; sleep 0.1 & wait $!; i=$((i+1)); done; }
    ignore_term() { trap '' TERM; }
    slow_exit() { trap 'mark term-seen-$S8-$SN; sleep 1; exit 0' TERM; }
    usage_at() { printf '{"session_id":"%s","rate_limits":{"five_hour":{"used_percentage":%s,"resets_at":%s}}}' "$SID" "$1" "$2" | "$SESSIONHOPPER_BIN" statusline >> "$T/statusline-out"; }
    set_limits() { printf '{"rate_limits":{"five_hour":{"used_percentage":%s,"resets_at":%s}}}' "$2" "${3:-4102444800}" | SESSIONHOPPER_PROFILE="$1" "$SESSIONHOPPER_BIN" statusline > /dev/null; }
    in_s() { echo $(( $(date +%s) + $1 )); }
    export -f json_esc prompt_as start_waiter wake_turn wake_poll idle mark wait_file wait_gone sf nap _hook emit emit_sub boot tx_for tx turn_ok turn_fail submit_owed usage_at set_limits in_s
    """#
}
