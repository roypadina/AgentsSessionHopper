#if os(macOS)   // the Mac judges the vectors: Foundation on Linux reads some odd JSON and words some dates in its own way
import Foundation
import XCTest
@testable import SessionHopperCore

/// The shared test vectors in `vectors/` (see `vectors/README.md`): what this engine answers for fixed inputs, read by the C# tests
/// of the Windows engine. A failure here means this engine changed: when that is wanted, write the files again with
/// `ASH_WRITE_VECTORS=1 swift test --filter VectorTests` and look at the diff, it is a change the other engine needs too.
final class VectorTests: XCTestCase {
    typealias Obj = [String: Any]
    typealias Groups = [String: [Obj]]

    static let dir = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
        .appendingPathComponent("vectors")
    static let write = ProcessInfo.processInfo.environment["ASH_WRITE_VECTORS"] == "1"

    // MARK: Pinned time zone and language

    static let timeZone = "America/New_York"
    private var oldZone = TimeZone.current
    private var oldArguments: [String: Any] = [:]

    override func setUpWithError() throws {
        oldZone = NSTimeZone.default
        NSTimeZone.default = try XCTUnwrap(TimeZone(identifier: Self.timeZone))
        // Texts with a day or a month follow the user's language; the arguments domain wins over the user's settings, for this process only.
        oldArguments = UserDefaults.standard.volatileDomain(forName: UserDefaults.argumentDomain)
        UserDefaults.standard.setVolatileDomain(oldArguments.merging(["AppleLocale": "en_US", "AppleLanguages": ["en-US"]]) { $1 }, forName: UserDefaults.argumentDomain)
        XCTAssertEqual(ProfileLimits.clock(1_800_000_000, now: 0), "Fri 03:00", "time zone and language are not pinned")
    }

    override func tearDown() {
        NSTimeZone.default = oldZone
        UserDefaults.standard.setVolatileDomain(oldArguments, forName: UserDefaults.argumentDomain)
    }

    // MARK: Files

    /// ASCII only, so invisible characters stay visible and no editor or git filter changes them.
    static func text(_ v: Any) throws -> String {
        let d = try JSONSerialization.data(withJSONObject: v, options: [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes])
        var out = ""
        for u in String(decoding: d, as: UTF8.self).unicodeScalars {
            if u.value < 0x7F { out.unicodeScalars.append(u) } else { for x in String(u).utf16 { out += String(format: "\\u%04x", x) } }
        }
        return out + "\n"
    }

    /// Compares entry by entry, not the bytes of the files: another system may print the same JSON with other white space.
    func check(_ file: String, _ groups: Groups) throws {
        var groups = groups
        groups["settings"] = [["name": "settings", "time_zone": Self.timeZone, "language": "en-US", "now": now]]
        for (g, list) in groups {
            let names = list.compactMap { $0["name"] as? String }
            XCTAssertEqual(names.count, list.count, "\(file) \(g): an entry has no name")
            XCTAssertEqual(Set(names).count, names.count, "\(file) \(g): two entries have the same name")
        }
        let url = Self.dir.appendingPathComponent(file)
        if Self.write {
            try FileManager.default.createDirectory(at: Self.dir, withIntermediateDirectories: true)
            try Data(Self.text(groups).utf8).write(to: url)
        }
        guard let data = FileManager.default.contents(atPath: url.path) else { return XCTFail("vectors/\(file) is missing: run with ASH_WRITE_VECTORS=1") }
        let stored = try XCTUnwrap(JSONSerialization.jsonObject(with: data) as? Groups, "\(file) is not groups of entries")
        XCTAssertEqual(stored.keys.sorted(), groups.keys.sorted(), "\(file): groups")
        for (g, list) in groups.sorted(by: { $0.key < $1.key }) {
            let old = stored[g] ?? []
            XCTAssertEqual(old.count, list.count, "\(file) \(g): number of entries")
            for (now, was) in zip(list, old) {
                let a = try Self.text(JSONSerialization.jsonObject(with: Data(Self.text(now).utf8))), b = try Self.text(was)
                if a != b { XCTFail("vectors/\(file), \(g), \"\(now["name"] ?? "?")\": this engine and the file differ\nengine: \(a.prefix(3000))\nfile: \(b.prefix(3000))") }
            }
        }
    }

    // MARK: Helpers

    /// Friday 15 January 2027, 03:00 in New York.
    let now: Double = 1_800_000_000

    func opt(_ v: Any?) -> Any { v ?? NSNull() }
    func dec<T: Decodable>(_ type: T.Type, _ o: Any) throws -> T {
        try JSONDecoder().decode(type, from: JSONSerialization.data(withJSONObject: o, options: .fragmentsAllowed))
    }
    func enc<T: Encodable>(_ v: T?) throws -> Any {
        guard let v else { return NSNull() }
        return try JSONSerialization.jsonObject(with: JSONEncoder().encode(v), options: .fragmentsAllowed)
    }
    func parsed(_ s: String?) -> Any { s.flatMap { try? JSONSerialization.jsonObject(with: Data($0.utf8)) } ?? NSNull() }
    /// The text of the error `body` throws, or null.
    func refusal(_ body: () throws -> Void) -> Any { do { try body(); return NSNull() } catch { return "\(error)" } }
    /// `@ROOT@` in inputs and outputs stands for the test folder.
    func unroot(_ v: Any, _ box: Sandbox) -> Any {
        switch v {
        case let s as String: return s.replacingOccurrences(of: box.root.path, with: "@ROOT@")
        case let a as [Any]: return a.map { unroot($0, box) }
        case let o as Obj: return o.mapValues { unroot($0, box) }
        default: return v
        }
    }
    // Entries with files: names are relative to the test folder (`state/…`, `home/…`), contents are text.

    func put(_ files: [String: String], _ box: Sandbox) { for (name, text) in files { box.write(text.replacingOccurrences(of: "@ROOT@", with: box.root.path).replacingOccurrences(of: "@PID@", with: "\(getpid())"), name) } }

    /// Every file of the state folder but the locks: JSON as JSON, a `.jsonl` as a list, all else as text.
    func stateFiles(_ box: Sandbox, since t0: Double) -> Obj {
        var out: Obj = [:]
        for case let name as String in FileManager.default.enumerator(atPath: box.state.path) ?? .init() where !(name as NSString).lastPathComponent.hasPrefix(".") {
            var isDir: ObjCBool = false
            let url = box.state.appendingPathComponent(name)
            guard FileManager.default.fileExists(atPath: url.path, isDirectory: &isDir), !isDir.boolValue else { continue }
            let text = FileIO.readString(url) ?? ""
            out["state/" + name] = name.hasSuffix(".jsonl") ? text.split(separator: "\n").map { parsed(String($0)) } : parsed(text) is Obj ? parsed(text) : text
        }
        return settled(unroot(out, box), since: t0) as! Obj
    }

    /// What differs from run to run becomes a word: a time of this run `@NOW@`, a time stamp `@TS@`, an alert's id `@ID@`, our process id `@PID@`.
    func settled(_ v: Any, since t0: Double) -> Any {
        switch v {
        case let a as [Any]: return a.map { settled($0, since: t0) }
        case let o as Obj:
            return Dictionary(uniqueKeysWithValues: o.map { k, v -> (String, Any) in
                if k == "ts", v is String { return (k, "@TS@") }
                if k == "id", (v as? String)?.range(of: #"^\d{8}-\d{6}-[0-9a-f]{4}$"#, options: .regularExpression) != nil { return (k, "@ID@") }
                if k == "pid", (v as? NSNumber)?.int32Value == getpid() { return (k, "@PID@") }
                return (k, settled(v, since: t0))
            })
        case let n as NSNumber where n.doubleValue >= t0 - 2 && n.doubleValue <= FileIO.now() + 2: return "@NOW@"
        default: return v
        }
    }

    /// Lists of cases become entries here: long literals in one expression are too much for the compiler.
    func each<T>(_ list: [T], _ f: (T) throws -> Obj) rethrows -> [Obj] { try list.map(f) }

    /// A Claude profile and an API-key profile, as in `config.json`.
    func P(_ name: String, _ more: Obj = [:]) -> Obj { ["name": name, "dir": "/p/\(name)", "exportConfigDir": true].merging(more) { $1 } }
    func G(_ name: String, _ more: Obj = [:]) -> Obj { P(name, ["kind": "anthropic"]).merging(more) { $1 } }

    /// A profile's limits as in `profiles/<p>.limits.json`; reset times are seconds from `now`.
    func L(_ five: Double? = nil, week: Double? = nil, spend: Double? = nil, in fiveIn: Double? = 7200, weekIn: Double? = 200_000, age: Double = 0, session: String? = nil) -> Obj {
        func w(_ p: Double, _ r: Double?) -> Obj { var o: Obj = ["used_percentage": p]; if let r { o["resets_at"] = now + r }; return o }
        var o: Obj = ["sampled_at": now - age]
        if let five { o["five_hour"] = w(five, fiveIn) }
        if let week { o["seven_day"] = w(week, weekIn) }
        if let spend { o["spend_limit"] = w(spend, fiveIn) }
        if let session { o["session"] = session }
        return o
    }

    // MARK: policy.json

    struct World {
        var name: String, profiles: [Obj], set: Obj = [:], limits: [String: Obj] = [:], current = "a", held = false
        var spent: [String: Double] = [:], signedOut: [String] = []
    }

    func show(_ d: SessionHopperCore.Decision) -> Obj {
        switch d {
        case .none: return ["do": "none"]
        case .suggest(let to, let p): return ["do": "suggest", "to": to, "percent": p]
        case .autoMove(let to, let p): return ["do": "auto_move", "to": to, "percent": p]
        case .park(let p): return ["do": "park", "percent": p]
        }
    }
    func show(_ s: Slot?) -> Any { opt(s.map { ["profile": $0.name, "extra": $0.extra] as Obj }) }

    func policyEntry(_ w: World) throws -> Obj {
        let config: Obj = ["profiles": w.profiles].merging(w.set) { $1 }
        let c = try dec(HopperConfig.self, config), order = c.profiles
        let policy = Policy(config: c, limits: try w.limits.mapValues { try dec(ProfileLimits.self, $0) }, now: now, extraSpent: w.spent, signedOut: Set(w.signedOut))
        let current = try XCTUnwrap(c.profile(named: w.current))
        let d = policy.evaluate(current: current, order: order, held: w.held)
        var out: Obj = ["evaluate": show(d), "urgent": policy.isUrgent(d, current: current)]
        out["pick_fresh"] = show(policy.pickSlot(order))
        out["pick_staying"] = show(policy.pickSlot(order, current: w.current))
        out["pick_leaving"] = show(policy.pickSlot(order, excluding: w.current))
        out["automatic"] = policy.automatic(order).map(\.name)
        out["use_order"] = policy.useOrder(order).map { ["profile": $0.slot.name, "extra": $0.slot.extra, "priority": $0.priority] as Obj }
        out["slot_kind"] = policy.slotKind(current)
        out["better_than_current"] = order.filter { policy.isBetter($0.name, than: current, order: order) }.map(\.name)
        out["next_room"] = opt(policy.nextRoom(order).map { ["profile": $0.profile.name, "at": $0.at] as Obj })
        out["skipped"] = policy.pick(order).map { policy.skipped(order, before: $0) } ?? policy.skipped(order, before: Profile(name: "?", dir: "", exportConfigDir: true))
        out["profiles"] = Dictionary(uniqueKeysWithValues: order.map { p in
            (p.name, ["percent": opt(policy.percent(p.name)), "paused": policy.paused(p.name), "hold_note": opt(policy.holdNote(p.name)), "allows_extra": policy.allowsExtra(p),
                      "extra_room": policy.extraRoom(p), "on_extra": policy.onExtra(p)] as Obj)
        })
        return ["name": w.name, "config": config, "limits": w.limits, "extra_spent": w.spent, "signed_out": w.signedOut, "now": now, "current": w.current, "held": w.held, "out": out]
    }

    func testPolicy() throws {
        let ab = [P("a"), P("b")], auto: Obj = ["autoMove": true], free: Obj = ["parkBeforePaid": false]
        var worlds: [World] = []
        func world(_ name: String, _ profiles: [Obj], _ set: Obj = [:], _ limits: [String: Obj] = [:], current: String = "a", held: Bool = false, spent: [String: Double] = [:], out: [String] = []) {
            worlds.append(World(name: name, profiles: profiles, set: set, limits: limits, current: current, held: held, spent: spent, signedOut: out))
        }
        world("nothing known", ab)
        world("room everywhere", ab, [:], ["a": L(40), "b": L(10)])
        world("exactly at the suggest threshold", ab, [:], ["a": L(85), "b": L(10)])
        world("near the limit, no sample of the other", ab, [:], ["a": L(90)])
        world("near the limit, move by itself", ab, auto, ["a": L(90), "b": L(10)])
        world("near the limit, held", ab, auto, ["a": L(90), "b": L(10)], held: true)
        world("near the limit, the other one too", ab, [:], ["a": L(90), "b": L(88)])
        world("the weekly window decides", ab, [:], ["a": L(10, week: 91), "b": L(10)])
        world("a window that reset says nothing", ab, [:], ["a": L(99, in: -1), "b": L(10)])
        world("past the park threshold, other has room", ab, [:], ["a": L(98), "b": L(10)])
        world("past the park threshold, move by itself", ab, auto, ["a": L(98), "b": L(90)])
        world("past the park threshold, all full: park", ab, [:], ["a": L(98), "b": L(99, in: 3600)])
        world("past the park threshold, held", ab, [:], ["a": L(98), "b": L(99)], held: true)
        world("all full, paid usage allowed", ab, free, ["a": L(98), "b": L(99)])
        world("all full, paid usage allowed, this profile says no", [P("a", ["extraUsage": false]), P("b", ["extraUsage": false])], free, ["a": L(98), "b": L(99)])
        world("on extra usage at 100", ab, free, ["a": L(100), "b": L(100)])
        world("on extra usage, a plan has room again", ab, free, ["a": L(100), "b": L(20)])
        world("extra usage ran out", ab, free, ["a": L(100), "b": L(100)], spent: ["a": now + 60])
        world("extra usage may work again now", ab, free, ["a": L(100), "b": L(100)], spent: ["a": now])
        world("extra usage of another profile is placed better", [P("a", ["extraUsage": true]), P("b", ["extraUsage": true, "extraPriority": 3])], [:], ["a": L(98), "b": L(98)])
        world("only the other one allows extra usage", [P("a"), P("b", ["extraUsage": true])], [:], ["a": L(98), "b": L(98)])
        world("only the other one allows extra usage, move by itself", [P("a"), P("b", ["extraUsage": true])], auto, ["a": L(98), "b": L(98)])
        world("extra usage placed after the API key", [P("a", ["extraUsage": true, "extraPriority": 12]), G("k")], [:], ["a": L(98)])
        world("move at once past the park threshold", ab, ["autoMove": true, "moveNowAtHard": true], ["a": L(98), "b": L(10)])
        world("park at once past the park threshold", ab, ["moveNowAtHard": true], ["a": L(98), "b": L(98)])
        world("a question is never urgent", [P("a", ["extraUsage": true]), P("b")], ["moveNowAtHard": true], ["a": L(98), "b": L(10)])
        world("move at once, but under the park threshold", ab, ["autoMove": true, "moveNowAtHard": true], ["a": L(90), "b": L(10)])
        world("fallback account not used for a warning", [P("a"), P("b", ["priority": 2])], [:], ["a": L(90)])
        world("fallback account past the park threshold", [P("a", ["extraUsage": true]), P("b", ["priority": 2])], [:], ["a": L(98)])
        world("fallback account past the park threshold, move by itself", [P("a"), P("b", ["priority": 2])], auto, ["a": L(98)])
        world("on the fallback, the main one has room", [P("a"), P("b", ["priority": 2])], [:], ["a": L(10), "b": L(20)], current: "b")
        world("on the fallback, the main one has room, move by itself", [P("a"), P("b", ["priority": 2])], auto, ["a": L(10)], current: "b")
        world("on the fallback, the main one is between the thresholds", [P("a"), P("b", ["priority": 2])], [:], ["a": L(90), "b": L(20)], current: "b")
        world("on the API key, a plan has room", [P("a"), G("k")], [:], ["a": L(10)], current: "k")
        world("on the API key, plans full", [P("a"), G("k")], [:], ["a": L(98)], current: "k")
        world("plans full, API key last", [G("k"), P("a"), P("b")], [:], ["a": L(98), "b": L(99)])
        world("API key in the order like any profile", [G("k"), P("a")], ["gatewayUse": "order"], ["a": L(90)])
        world("API key only when asked", [P("a"), G("k")], ["gatewayUse": "manual"], ["a": L(98)])
        world("API key only when asked, nothing else in the order", [G("k"), G("m")], ["gatewayUse": "manual"], [:], current: "k")
        world("API key out of credit", [P("a"), G("k")], [:], ["a": L(98), "k": L(spend: 100, in: 900)])
        world("paused", [P("a", ["pausedUntil": now + 1800]), P("b")], [:], ["a": L(5), "b": L(10)])
        world("paused, move by itself", [P("a", ["pausedUntil": now + 1800]), P("b")], ["autoMove": true, "moveNowAtHard": true], ["b": L(10)])
        world("paused, nowhere to go", [P("a", ["pausedUntil": now + 1800]), P("b")], [:], ["b": L(98)])
        world("paused, nowhere to go, paid usage allowed", [P("a", ["pausedUntil": now + 1800]), P("b", ["extraUsage": false])], free, ["b": L(98)])
        world("paused and held", [P("a", ["pausedUntil": now + 1800]), P("b")], [:], ["b": L(10)], held: true)
        world("paused for ever, the other one full", [P("a", ["pausedUntil": Profile.pausedForever]), P("b")], [:], ["b": L(98)], current: "b")
        world("the pause is over", [P("a", ["pausedUntil": now]), P("b")], [:], ["a": L(5)])
        world("held on a paused API key", [P("a"), G("k", ["pausedUntil": now + 60])], [:], ["a": L(5)], current: "k", held: true)
        world("held on an API key, a plan has room", [P("a"), G("k")], auto, ["a": L(5)], current: "k", held: true)
        world("weekly hold on the other one", ab, ["weeklyBlockThreshold": 90], ["a": L(98), "b": L(10, week: 92)])
        world("weekly hold, reset time unknown", ab, ["weeklyBlockThreshold": 90], ["a": L(98), "b": L(99, week: 92.5, weekIn: nil)])
        world("weekly hold off for one profile", [P("a"), P("b", ["weeklyBlockThreshold": 100])], ["weeklyBlockThreshold": 90], ["a": L(98), "b": L(10, week: 92)])
        world("weekly hold on every plan, API key only when asked", [P("a"), G("k")], ["weeklyBlockThreshold": 50, "gatewayUse": "manual"], ["a": L(10, week: 60)])
        world("the other one is not logged in", ab, [:], ["a": L(90)], out: ["b"])
        world("first one not logged in", [P("a"), P("b"), P("c")], [:], ["b": L(98, in: 600), "c": L(97, in: 300)], current: "c", out: ["a"])
        world("thresholds of its own", [P("a", ["suggestThreshold": 50, "hardThreshold": 60]), P("b", ["suggestThreshold": 20])], [:], ["a": L(61), "b": L(30)])
        world("no reset time known", ab, [:], ["a": L(98, in: nil), "b": L(98, in: nil)])
        world("two windows over, the later one counts", ab, [:], ["a": L(98, week: 99), "b": L(98, week: 99, weekIn: 90_000)])

        var groups: Groups = ["worlds": try each(worlds, policyEntry)]
        typealias M = (name: String, order: [Obj], asked: [Obj], use: String, keep: String?)
        let filters: [M] = [("not manual", [P("a"), G("k")], [P("a"), G("k")], "last", nil), ("manual", [P("a"), G("k")], [P("a"), G("k")], "manual", nil),
                            ("manual, every plan dropped before", [G("k")], [P("a"), G("k")], "manual", nil), ("manual, only keys asked for", [G("k")], [G("k")], "manual", nil),
                            ("manual, the one in use stays", [P("a"), G("k"), G("m")], [P("a"), G("k"), G("m")], "manual", "k")]
        groups["manual_filtered"] = try each(filters) { f in
            let r = Policy.manualFiltered(try dec([Profile].self, f.order), asked: try dec([Profile].self, f.asked), gatewayUse: f.use, keep: f.keep)
            return ["name": f.name, "order": f.order, "asked": f.asked, "gateway_use": f.use, "keep": opt(f.keep), "out": r.map(\.name)]
        }
        try check("policy.json", groups)
    }

    // MARK: limits.json

    func testLimits() throws {
        var groups: Groups = [:]
        typealias M = (name: String, stored: Obj?, last: Obj?, report: Obj)
        let merges: [M] = [
            ("first report", nil, nil, L(10, week: 5, session: "s")),
            ("grew", L(10, week: 5, age: 60), L(10, week: 5, age: 60), L(12, week: 5, session: "s")),
            ("redraw of old numbers", L(50), L(10), L(10)),
            ("lower in the same window is older", L(50), L(20), L(30)),
            ("lower, but this session saw it fall", L(50), L(50), L(30)),
            ("lower, this session never reported", L(50), nil, L(30)),
            ("lower, window moved by a minute", L(50), nil, L(30, in: 7260)),
            ("lower, a new window", L(50), nil, L(1, in: 7261)),
            ("lower, an earlier reset than the stored guess", L(100, in: 7200), nil, L(1, in: 3600)),
            ("stored window reset since", L(99, in: -5), nil, L(3)),
            ("reported window reset since", L(50), nil, L(99, in: -5)),
            ("reported one has no reset time", L(50), nil, L(40, in: nil)),
            ("one window new, the other old", L(50, week: 50), L(50, week: 40), L(40, week: 60)),
            ("window missing in the report stays", L(50, week: 50), nil, L(week: 51)),
            ("spend limit raised", L(spend: 90), L(spend: 90), L(spend: 45)),
            ("spend limit unchanged", L(spend: 100), L(spend: 90), L(spend: 90)),
            ("spend limit past its reset still counts", L(spend: 90), nil, L(spend: 20, in: -5))
        ]
        groups["merge"] = try each(merges) { m in
            let out = try dec(ProfileLimits.self, m.report).merged(over: m.stored.map { try dec(ProfileLimits.self, $0) }, last: m.last.map { try dec(ProfileLimits.self, $0) }, now: now)
            return ["name": m.name, "stored": opt(m.stored), "last": opt(m.last), "report": m.report, "now": now, "out": try enc(out)]
        }

        let line: [(String, Obj)] = [
            ("both windows", ["session_id": "s", "rate_limits": ["five_hour": ["used_percentage": 12.5, "resets_at": now + 60], "seven_day": ["used_percentage": 3, "resets_at": now + 90]]]),
            ("one window, no reset", ["rate_limits": ["seven_day": ["used_percentage": 3]]]),
            ("spend limit", ["session_id": "s", "rate_limits": ["spend_limit": ["used_percentage": 80, "resets_at": now + 60]]]),
            ("no window", ["session_id": "s", "rate_limits": [String: Any]()]), ("no limits", ["session_id": "s"]),
            ("wrong types", ["session_id": 7, "rate_limits": ["five_hour": ["used_percentage": "12"], "seven_day": ["used_percentage": 4, "resets_at": "soon"]]]),
            ("limits are a list", ["rate_limits": [1, 2]]), ("null window", ["rate_limits": ["five_hour": NSNull(), "seven_day": ["used_percentage": 4, "resets_at": NSNull()]]])
        ]
        groups["from_status_line"] = try each(line) { ["name": $0.0, "in": $0.1, "now": now, "out": try enc(ProfileLimits.fromStatusLine($0.1, now: now))] }

        let states: [(String, Obj?)] = [
            ("no sample", nil), ("5 h fullest", L(98, week: 20)), ("week fullest, another day", L(20, week: 50.5)), ("rounds up", L(50.5)), ("rounds down", L(50.49)), ("equal windows", L(40, week: 40)),
            ("spend fullest", L(10, spend: 30)), ("no reset time", L(40, in: nil)), ("reset since", L(40, in: 0)), ("5 h reset since, week live", L(99, week: 10, in: -10)),
            ("stale", L(40, age: 600)), ("almost stale", L(40, age: 599)), ("reset since and stale", L(40, in: -10, age: 90 * 60)), ("days old", L(week: 40, age: 3 * 86_400)), ("empty", L()),
            ("over 100", L(130)), ("resets in under half a minute", L(40, in: 29))
        ]
        groups["state"] = try each(states) { s in
            let l = try s.1.map { try dec(ProfileLimits.self, $0) }
            let b = l?.blocking(now: now)
            return ["name": s.0, "limits": opt(s.1), "now": now, "out": ["label": ProfileLimits.label(l, now: now), "note": opt(l?.note(now: now)), "percent": opt(l?.percent(now: now)), "blocking": opt(b?.name)] as Obj]
        }

        let free: [(String, Obj, Double)] = [("under", L(50), 97), ("one over", L(98), 97), ("two over, the later one", L(98, week: 99), 97), ("one of them has no reset time", L(98, week: 99, in: nil), 97),
                                            ("over, but reset since", L(98, in: -1), 97), ("exactly at the limit", L(97), 97), ("spend", L(spend: 100), 97)]
        groups["free_at"] = try each(free) { ["name": $0.0, "limits": $0.1, "limit": $0.2, "now": now, "out": opt(try dec(ProfileLimits.self, $0.1).freeAt(under: $0.2, now: now))] }
        let pace: [(String, Obj, Double)] = [
            ("gets there before the reset", L(60, in: 7200), 90), ("does not get there", L(30, in: 7200), 90), ("already there", L(95, in: 7200, age: 30), 90), ("too early for a pace", L(20, in: 18_000 - 599), 90),
            ("just late enough for a pace", L(20, in: 18_000 - 600), 90), ("no use", L(0, in: 7200), 90), ("the week first", L(60, week: 89, in: 7200, weekIn: 100_000), 90), ("no reset time", L(60, in: nil), 90),
            ("reset since", L(60, in: -1), 90), ("spend has no pace", L(spend: 89), 90), ("sample from before", L(60, in: 3600, age: 3600), 90)
        ]
        groups["reaches"] = try each(pace) { ["name": $0.0, "limits": $0.1, "limit": $0.2, "now": now, "out": opt(try dec(ProfileLimits.self, $0.1).reaches($0.2, now: now))] }

        let times: [(String, Double)] = [("same day", 7200), ("last second of the day", 75_599), ("next day", 75_600), ("earlier the same day", -10_799), ("the day before", -10_801), ("a week ahead, same weekday", 604_800),
                                         ("half a minute", 30), ("under half a minute", 29.9), ("99 minutes", 99 * 60 + 29), ("100 minutes", 99 * 60 + 30), ("two and a half hours", 9000), ("now", 0), ("after summer time begins", 60 * 86_400)]
        groups["reset_at"] = each(times) { t in
            ["name": t.0, "at": now + t.1, "now": now, "clock": ProfileLimits.clock(now + t.1, now: now), "relative": opt(ProfileLimits.relative(now + t.1, now: now)), "out": ProfileLimits.resetAt(now + t.1, now: now)]
        }
        let ages: [Double] = [0, 59.9, 60, 89 * 60 + 59, 90 * 60, 47 * 3600 + 3599, 48 * 3600, 5 * 86_400 + 86_399]
        groups["age"] = each(ages) { ["name": "\($0) s", "seconds": $0, "out": ProfileLimits.age($0)] }
        try check("limits.json", groups)
    }

    // MARK: config.json

    func testConfig() throws {
        let box = Sandbox()
        var groups: Groups = [:]
        let p = #"{"name":"a","dir":"/p/a","exportConfigDir":true}"#
        let files: [(String, String)] = [
            ("empty file", ""), ("empty object", "{}"), ("not JSON", "profiles: a"), ("a list", "[]"), ("null", "null"), ("byte order mark", "\u{FEFF}{\"autoMove\":true}"),
            ("comma too many", #"{"autoMove":true,}"#), ("comment", "{\"autoMove\":true} // mine"), ("the key twice", #"{"suggestThreshold":50,"suggestThreshold":60}"#),
            ("unknown keys", #"{"autoMove":true,"colour":"red","profiles":[{"name":"a","dir":"/p/a","exportConfigDir":true,"colour":{"x":1}}]}"#),
            ("null means missing", #"{"autoMove":null,"profiles":null,"suggestThreshold":null,"onSwitch":null,"warmup":null,"alertStyles":null}"#),
            ("whole numbers for numbers", #"{"suggestThreshold":70,"hardThreshold":80.5}"#), ("number as text", #"{"suggestThreshold":"70"}"#), ("1 for true", #"{"autoMove":1}"#), ("true for a number", #"{"suggestThreshold":true}"#),
            ("text for true", #"{"autoMove":"yes"}"#), ("number for a text", #"{"onSwitch":5}"#),
            ("profile", "{\"profiles\":[\(p)]}"), ("profile without a folder", #"{"profiles":[{"name":"a","exportConfigDir":true}]}"#), ("profile without exportConfigDir", #"{"profiles":[{"name":"a","dir":"/p/a"}]}"#),
            ("one broken profile loses the whole file", "{\"autoMove\":true,\"profiles\":[\(p),{\"name\":\"b\"}]}"), ("same name twice", "{\"profiles\":[\(p),\(p)]}"),
            ("priority 2.0", #"{"profiles":[{"name":"a","dir":"/p/a","exportConfigDir":true,"priority":2.0}]}"#), ("priority 1.5", #"{"profiles":[{"name":"a","dir":"/p/a","exportConfigDir":true,"priority":1.5}]}"#),
            ("priority too big", #"{"profiles":[{"name":"a","dir":"/p/a","exportConfigDir":true,"priority":99999999999999999999}]}"#), ("unknown kind", #"{"profiles":[{"name":"a","dir":"/p/a","exportConfigDir":true,"kind":"other"}]}"#),
            ("forgiving keys with wrong types", #"{"autoMove":true,"alertStyles":{"switch":1},"idleGuard":"no","guardIdleMinutes":"5","weeklyBlockThreshold":[90]}"#),
            ("alert styles are a list", #"{"autoMove":true,"alertStyles":["island"]}"#), ("values out of range still load", #"{"suggestThreshold":-5,"hardThreshold":500,"gatewayUse":"never","guardIdleMinutes":0}"#),
            ("alerts without rules", #"{"autoMove":true,"alerts":{"ntfyTopic":"t"}}"#), ("alerts with rules", #"{"alerts":{"rules":{"*":{"switch":{"mac":true}},"a":{"other":{"ntfy":false}}}}}"#), ("a rule of a wrong type", #"{"autoMove":true,"alerts":{"rules":{"a":{"switch":{"mac":"yes"}}}}}"#),
            ("warm-up", #"{"warmup":{"enabled":true,"days":[1,2],"leadMinutes":90}}"#), ("warm-up of a wrong type", #"{"autoMove":true,"warmup":{"days":"mon"}}"#), ("warm-up, unknown mode still loads", #"{"warmup":{"mode":"clever"}}"#),
            ("text outside ASCII", "{\"sessionRules\":\"\u{5E9}\u{5DC}\u{5D5}\u{5DD} \\u05e9 \u{1F600}\",\"continuePrompt\":\"a/b\\nc\"}"), ("half a surrogate pair", #"{"autoMove":true,"sessionRules":"\ud83d"}"#)
        ]
        groups["decode"] = try each(files) { f in
            // A place of its own: a file that cannot be read gives what was read there before.
            let paths = StatePaths(root: box.root.appendingPathComponent(f.0))
            try FileIO.write(f.1, to: paths.config)
            let c = HopperConfig.load(paths)
            return ["name": f.0, "file": f.1, "out": try enc(c), "defaults": c == HopperConfig()]
        }
        groups["decode"]!.append(["name": "no file", "file": NSNull(), "out": try enc(HopperConfig.load(StatePaths(root: box.root.appendingPathComponent("none")))), "defaults": true])

        let full: Obj = [
            "profiles": [P("a", ["label": "Main", "priority": 2, "suggestThreshold": 60, "hardThreshold": 70.5, "weeklyBlockThreshold": 80, "pausedUntil": now, "sharePlugins": true, "extraUsage": false, "extraPriority": 7, "mcpShare": true,
                                 "warmup": ["enabled": true, "time": "06:30", "days": [2, 3], "delivery": "both", "scheduledTime": "05:00", "cloudJobId": "trig_1"] as Obj]),
                         ["name": "k", "dir": "/p/k", "exportConfigDir": true, "kind": "gateway", "keyFile": "~/k", "baseURL": "https://llm.example.com/v1", "resets": "weekly", "models": ["opus": "x/opus", "haiku": "x/haiku"]] as Obj],
            "suggestThreshold": 50, "hardThreshold": 99.5, "autoMove": true, "parkBeforePaid": false, "moveNowAtHard": true, "waitForReset": false, "continuePrompt": "go {to}", "gatewayUse": "order", "onSwitch": "echo 'a/b'", "onWake": "echo w",
            "mcpStore": "/p/store", "alerts": ["ntfyServer": "https://ntfy.example.com", "ntfyTopic": "t", "rules": ["*": ["switch": ["mac": true, "ntfy": false, "activeOnly": false]]]] as Obj, "sessionRules": "be kind",
            "warmup": ["enabled": false, "mode": "fixed", "leadMinutes": 60, "followResets": false, "maxPerDay": 3, "dryRun": true, "keepAwake": false, "scheduledDays": [1], "followResetsWhenScheduled": false] as Obj,
            "alertStyles": ["switch": "island"], "idleGuard": false, "guardIdleMinutes": 5, "weeklyBlockThreshold": 95]
        let c = try dec(HopperConfig.self, full)
        try c.save(box.env().paths)
        XCTAssertEqual(HopperConfig.load(box.env().paths), c)
        groups["round_trip"] = [["name": "every key set", "in": full, "out": parsed(FileIO.readString(box.env().paths.config))]]

        let w = { (o: Obj) -> Obj in ["warmup": o] }
        let saves: [(String, Obj)] = [
            ("defaults", [:]), ("suggest is 0", ["suggestThreshold": 0]), ("suggest equals park", ["suggestThreshold": 97]), ("park over 100", ["hardThreshold": 100.5]), ("park at 100", ["hardThreshold": 100]),
            ("own suggest over the shared park", ["profiles": [P("a", ["suggestThreshold": 98])]]), ("own park under the shared suggest", ["profiles": [P("a", ["hardThreshold": 80.9])]]), ("own thresholds fit", ["profiles": [P("a", ["suggestThreshold": 10, "hardThreshold": 20])]]),
            ("gateway use", ["gatewayUse": "never"]), ("guard minutes too few", ["guardIdleMinutes": 1.9]), ("guard minutes too many", ["guardIdleMinutes": 241]), ("weekly block 0", ["weeklyBlockThreshold": 0]), ("own weekly block over 100", ["profiles": [P("a", ["weeklyBlockThreshold": 101])]]),
            ("warm-up mode", w(["mode": "clever"])), ("warm-up delivery", w(["delivery": "post"])), ("warm-up time", w(["time": "25:00"])), ("warm-up scheduled time", w(["scheduledTime": "6"])), ("warm-up lead", w(["leadMinutes": 29])),
            ("warm-up max per day", w(["maxPerDay": 7])), ("warm-up days", w(["days": [0]])), ("warm-up scheduled days", w(["scheduledDays": [1, 8]])), ("own warm-up", ["profiles": [P("a", w(["mode": "clever"]))]]),
            ("two reasons: the first is given", ["gatewayUse": "never", "suggestThreshold": 0])
        ]
        groups["save"] = try each(saves) { s in let c = try dec(HopperConfig.self, s.1); return ["name": s.0, "config": s.1, "refused": refusal { try c.save(box.env().paths) }] }

        let one = L(50, week: 50)
        let pauses: [(String, String, Obj?)] = [("minutes", "30m", nil), ("half hours", "1.5h", nil), ("days", "1d", nil), ("for ever", "forever", nil), ("until the 5 h reset", "5h-reset", one), ("5 h reset not known", "5h-reset", nil), ("5 h reset is past", "5h-reset", L(5, in: -5)),
                                                ("until the weekly reset", "weekly-reset", one), ("zero", "0m", nil), ("negative", "-5m", nil), ("no unit", "30", nil), ("unknown unit", "3w", nil), ("empty", "", nil), ("only a unit", "h", nil), ("infinite", "infh", nil), ("not a number", "nanm", nil),
                                                ("space", "3 h", nil), ("capital unit", "3H", nil), ("with an exponent", "1e2m", nil), ("plus sign", "+5m", nil), ("no leading zero", ".5h", nil)]
        groups["pause_end"] = try each(pauses) { ["name": $0.0, "in": $0.1, "limits": opt($0.2), "now": now, "out": opt(Profile.pauseEnd($0.1, limits: try $0.2.map { try dec(ProfileLimits.self, $0) }, now: now))] }

        let three: Obj = ["profiles": [P("a", ["label": "Main"]), P("b", ["label": ""]), P("c")], "weeklyBlockThreshold": 90]
        let cfg = try dec(HopperConfig.self, three)
        let orders: [(String, [String], Bool)] = [("nothing asked", [], false), ("one first", ["c"], false), ("two first", ["c", "a"], false), ("only one", ["b"], true), ("only nothing", [], true), ("unknown name", ["b", "x"], false), ("other case is another name", ["A"], false), ("the same one twice", ["b", "b"], false)]
        groups["order"] = each(orders) { o in
            var names: [String]?
            let why = refusal { names = try cfg.order(prefer: o.1, only: o.2).map(\.name) }
            return ["name": o.0, "config": three, "prefer": o.1, "only": o.2, "out": opt(names), "refused": why]
        }
        let labels: [(String, String, String)] = [("a label in use", "main", "b"), ("a name in use", "C", "a"), ("its own label", "Main", "a"), ("free", "Side", "a"), ("an empty label shows the name", "B", "a")]
        groups["label_clashes"] = each(labels) { ["name": $0.0, "config": three, "label": $0.1, "for": $0.2, "out": cfg.labelClashes($0.1, for: $0.2)] }
        groups["display"] = each(["a", "b", "gone"]) { ["name": $0, "config": three, "out": cfg.display($0), "suggest": cfg.suggest($0), "park": cfg.hard($0), "weekly_block": opt(cfg.weeklyBlock($0))] }
        try check("config.json", groups)
    }

    // MARK: launch_plan.json

    func testLaunchPlan() throws {
        let box = Sandbox()
        var groups: Groups = [:]
        let own: Obj = ["type": "command", "command": "mine", "padding": 2, "refreshInterval": 5, "colour": "red"]
        let caller: Obj = ["model": "opus", "statusLine": ["type": "command", "command": "theirs"], "hooks": ["Stop": [["hooks": [["type": "command", "command": "x"]]]], "PreToolUse": [["matcher": "Bash"]]]]
        let settings: [(String, String, Obj?, Obj?, Bool)] = [
            ("plain", "/opt/x/sessionhopper", nil, nil, false), ("with the guard's waiter", "/opt/x/sessionhopper", nil, nil, true), ("the user's status line passes on three keys", "/opt/x/sessionhopper", own, nil, false),
            ("the caller's settings and hooks stay", "/opt/x/sessionhopper", nil, caller, true), ("a space and a quote in the path", "/Volumes/My Disk/it's/sessionhopper", nil, nil, false),
            ("the caller's hooks are of a wrong type", "/x", nil, ["hooks": "none"], false), ("one of the caller's hooks is of a wrong type", "/x", nil, ["hooks": ["Stop": "none"]], false)
        ]
        groups["settings"] = each(settings) { s in
            ["name": s.0, "self_path": s.1, "user_status_line": opt(s.2), "caller": opt(s.3), "guard_waiter": s.4,
             "out": parsed(LaunchPlan.settingsJSON(selfPath: s.1, userStatusLine: s.2, caller: s.3, guardWaiter: s.4))]
        }

        let file = #"{"model":"haiku","hooks":{"Stop":[{"b":1}]}}"#
        box.write(file, "caller.json"); box.write("[1]", "list.json")
        let path = box.root.path
        let args: [(String, [String])] = [
            ("none", ["--model", "opus"]), ("inline", ["-c", "--settings", #"{"a":1}"#, "go"]), ("with an equals sign", [#"--settings={"a":1}"#]), ("file", ["--settings", path + "/caller.json"]), ("missing file stays", ["--settings", path + "/none.json"]),
            ("a list is not settings", ["--settings", path + "/list.json"]), ("not JSON stays", ["--settings", "opus"]), ("nothing behind it", ["go", "--settings"]),
            ("two: hooks add up, the later key wins", ["--settings", #"{"model":"opus","a":1,"hooks":{"Stop":[{"a":1}]}}"#, "x", "--settings", path + "/caller.json"]), ("empty object", ["--settings", "{}"])
        ]
        groups["extract_settings"] = each(args) { a in
            let r = LaunchPlan.extractSettings(a.1)
            return ["name": a.0, "files": ["@ROOT@/caller.json": file, "@ROOT@/list.json": "[1]"], "args": unroot(a.1, box), "out_args": unroot(r.args, box), "out_settings": opt(r.settings)]
        }

        let relaunch: [(String, [String])] = [("empty", []), ("only a prompt", ["fix the tests"]), ("one word", ["hello"]), ("ends with a flag", ["hello", "-c"]), ("flag value", ["--model", "opus"]), ("prompt behind a flag", ["--verbose", "fix the tests"]),
                                              ("prompt behind a flag value", ["--model", "opus", "hello"]), ("a tab counts as white space", ["--x", "a\tb"]), ("a no-break space too", ["--x", "a\u{A0}b"]), ("prompt that starts with a dash", ["-x y"]), ("empty prompt", ["a", ""])]
        groups["relaunch_args"] = each(relaunch) { ["name": $0.0, "args": $0.1, "out": LaunchPlan.relaunchArgs($0.1)] }

        let unsaved: [(String, [String])] = [("alone", ["--no-session-persistence"]),
                                             ("last", ["-p", "hi", "--session-id", "s", "--no-session-persistence"]),
                                             ("first", ["--no-session-persistence", "-p", "hi"]),
                                             ("behind a value", ["--tools", "", "--no-session-persistence"]),
                                             ("behind a flag whose value may be left out", ["--resume", "--no-session-persistence"]),
                                             ("behind the value it has", ["--resume", "s", "--no-session-persistence"]),
                                             ("behind a flag nobody knows", ["--new-flag", "--no-session-persistence"]),
                                             ("none", []),
                                             ("not there", ["-p", "hi", "--session-id", "s"]),
                                             ("in the prompt", ["-p", "use --no-session-persistence here"]),
                                             ("the prompt itself", ["-p", "--", "--no-session-persistence"]),
                                             ("value of another flag", ["--append-system-prompt", "--no-session-persistence"]),
                                             ("first of many values", ["--allowedTools", "--no-session-persistence"]),
                                             ("with a value, which claude refuses", ["--no-session-persistence=true"]),
                                             ("cut short, refused too", ["--no-session-persist"]),
                                             ("other case", ["--No-Session-Persistence"])]
        groups["saves_nothing"] = each(unsaved) { ["name": $0.0, "args": $0.1, "out": LaunchPlan.savesNothing($0.1)] }

        struct C { var name: String, jobs: [String] = [], crons: [String] = [], limit = false, login = false, from = "a", to = "b", template: String? = nil, stale = false, wind = false, schedules = false }
        let prompts = [
            C(name: "cut off"), C(name: "jobs and schedules", jobs: ["shell 1 - make", "x"], crons: ["*/5 * * * * - check"]), C(name: "jobs may be old", jobs: ["x"], stale: true), C(name: "limit", limit: true), C(name: "login", login: true),
            C(name: "login before limit", limit: true, login: true), C(name: "wind down", jobs: ["x"], crons: ["y"], wind: true), C(name: "wind down, but it stopped on a limit", limit: true, wind: true), C(name: "only schedules", jobs: ["x"], crons: ["y"], schedules: true),
            C(name: "own text", jobs: ["x"], template: " Go on from {from} to {to}: {reason}{jobs}{crons} {other} {to} \n"), C(name: "blank own text", template: " \n"), C(name: "a placeholder inside a value is filled too", jobs: ["{to}"], template: "{jobs}")
        ]
        groups["continue_prompt"] = each(prompts) { c in
            ["name": c.name, "jobs": c.jobs, "crons": c.crons, "limit_stop": c.limit, "login_failed": c.login, "from": c.from, "to": c.to, "template": opt(c.template), "jobs_stale": c.stale, "wind_down": c.wind, "schedules_only": c.schedules,
             "out": LaunchPlan.continuePrompt(jobs: c.jobs, crons: c.crons, limitStop: c.limit, loginFailed: c.login, from: c.from, to: c.to, template: c.template, jobsStale: c.stale, windDown: c.wind, schedulesOnly: c.schedules)]
        }

        // Every profile has a key file here, so nothing asks a real key store. Values are made up.
        try Gateway.writePrivate(Data("made-up-key\n".utf8), to: box.root.appendingPathComponent("k.key"))
        let key = path + "/k.key", none = path + "/none.key"
        let base = ["PATH": "/bin", "CLAUDECODE": "1", "CLAUDE_CODE_SESSION_ID": "s", "CLAUDE_CONFIG_DIR": "/old", "CLAUDE_CODE_OAUTH_TOKEN": "made-up-caller", "ANTHROPIC_API_KEY": "made-up-old", "SESSIONHOPPER_PROFILE": "z"]
        let foreign = base.merging(["SESSIONHOPPER_TOKEN_PROFILE": "b"]) { $1 }
        let list = [P("a", ["keyFile": none]), P("b", ["keyFile": none]), P("t", ["keyFile": key]), P("d", ["keyFile": none, "exportConfigDir": false]), G("k", ["keyFile": key]), G("g", ["keyFile": none]),
                    P("o", ["keyFile": key, "kind": "openrouter", "models": ["opus": "x/opus"]])]
        try dec(HopperConfig.self, ["profiles": list]).save(box.env().paths)
        let config = HopperConfig.load(box.env().paths)
        let children: [(String, String, [String: String], String?)] = [
            ("first Claude profile keeps the caller's token", "a", base, "mine"), ("another one does not", "b", base, nil), ("a token of another profile is not handed on", "a", foreign, nil), ("own token", "t", base, nil),
            ("without CLAUDE_CONFIG_DIR", "d", base, nil), ("API key", "k", base, nil), ("API key missing", "g", base, nil), ("OpenRouter", "o", base, nil)
        ]
        groups["child_environment"] = try each(children) { c in
            var e = LaunchPlan.childEnvironment(base: c.2, profile: try XCTUnwrap(config.profile(named: c.1)), sessionID: "sid", env: box.env(), userStatusCommand: c.3)
            // shortcut: the Windows engine has no mark for the caller's token yet; when it does, delete this and write the vectors again
            if c.0 == "first Claude profile keeps the caller's token" {
                XCTAssertEqual(e.removeValue(forKey: Gateway.tokenOwner), c.1)
            }
            return ["name": c.0, "key_files": ["@ROOT@/k.key": "made-up-key\n"], "config": unroot(["profiles": list] as Obj, box), "profile": c.1, "base": c.2, "session": "sid", "self_path": box.env().selfPath, "user_status_line": opt(c.3), "out": unroot(e, box)]
        }
        try check("launch_plan.json", groups)
    }

    // MARK: gateway.json

    func testGateway() throws {
        var groups: Groups = [:]
        let profiles: [(String, Obj)] = [
            ("anthropic", G("k")), ("anthropic ignores the address", G("k", ["baseURL": "https://llm.example.com"])), ("openrouter", G("k", ["kind": "openrouter"])), ("own gateway", G("k", ["kind": "gateway", "baseURL": "http://127.0.0.1:4000/v1"])),
            ("own gateway without an address", G("k", ["kind": "gateway"])), ("own gateway, address without a host", G("k", ["kind": "gateway", "baseURL": "llm"])), ("models", G("k", ["kind": "openrouter", "models": ["opus": "x/opus", "haiku": "x/h"]]))
        ]
        groups["environment"] = try each(profiles) { x in
            let p = try dec(Profile.self, x.1)
            return ["name": x.0, "profile": x.1, "key": "made-up", "out": Gateway.environment(p, key: "made-up"), "kind_name": Gateway.kindName(p), "is_gateway": p.isGateway]
        }
        let map: Obj = G("k", ["models": ["opus": "x/opus", "sonnet": "x/s=1"]])
        let args: [(String, Obj, [String])] = [("no map", G("k"), ["--model", "opus"]), ("mapped", map, ["-p", "--model", "opus", "--model=sonnet"]), ("not in the map", map, ["--model", "haiku"]), ("nothing behind it", map, ["--model"]), ("a word that is no model stays", map, ["opus"]),
                                               ("other case is another name", map, ["--model", "Opus"])]
        groups["model_args"] = try each(args) { ["name": $0.0, "profile": $0.1, "args": $0.2, "out": Gateway.modelArgs($0.2, try dec(Profile.self, $0.1))] }
        let midnight = 1_799_971_200.0   // Friday 15 January 2027, 00:00 UTC
        let resets: [(String, String?, Double)] = [("daily is the default", nil, now), ("daily, exactly at midnight", "daily", midnight), ("daily, a second before", "daily", midnight - 1), ("weekly", "weekly", now), ("weekly, on a Monday at midnight", "weekly", midnight + 3 * 86_400),
                                                   ("monthly", "monthly", now), ("monthly, last second of the year", "monthly", 1_798_761_599), ("monthly, on the 1st at midnight", "monthly", 1_798_761_600), ("unknown word is daily", "yearly", now)]
        groups["next_reset"] = try each(resets) { r in ["name": r.0, "resets": opt(r.1), "now": r.2, "out": Gateway.nextReset(try dec(Profile.self, G("k", r.1.map { ["resets": $0] } ?? [:])), now: r.2)] }
        let urls = ["https://llm.example.com", "http://127.0.0.1:4000/v1", "HTTPS://LLM.example.com", "ftp://llm.example.com", "llm.example.com", "https://", "https:///x", "", "https:llm", "https://exa mple.com", "https://[::1]:80", "https://a:b", "https://user@h", " https://h"]
        groups["valid_url"] = each(urls) { ["name": "\"\($0)\"", "in": $0, "out": Gateway.validURL($0)] }

        let box = Sandbox()
        let keyFile = box.root.appendingPathComponent("s/k.key").path
        let p = try dec(Profile.self, G("k", ["keyFile": keyFile]))
        let keys: [(String, String)] = [("letters and signs", "made-up_KEY.1:/x"), ("white space around", " \n made-up \r\n"), ("empty", ""), ("only white space", " \n"), ("space inside", "made up"), ("letter outside ASCII", "mad\u{E9}"), ("quote", "made\"up"), ("two lines", "made\nup"),
                                        ("512 characters", String(repeating: "x", count: 512)), ("513 characters", String(repeating: "x", count: 513))]
        groups["store_key"] = each(keys) { k in
            try? FileManager.default.removeItem(atPath: keyFile)
            let why = refusal { try Gateway.storeKey(k.1, for: p, env: box.env()) }
            return ["name": k.0, "in": k.1, "refused": why, "stored": opt(try? Gateway.key(p, env: box.env()))]
        }
        try check("gateway.json", groups)
    }

    // MARK: guard.json

    func testGuard() throws {
        var groups: Groups = [:]
        // Each entry changes some facts of the plain one: armed, quiet for longer than the threshold, a waiter is there.
        let facts: [(String, (inout IdleGuard.Facts) -> Void)] = [
            ("plain: wake it", { _ in }), ("off", { $0.enabled = false }), ("not armed", { $0.phase = .unarmed }), ("done", { $0.phase = .done }), ("waits for the user", { $0.phase = .wait }), ("gave up before", { $0.phase = .gaveup }),
            ("busy", { $0.busy = true }), ("jobs or schedules", { $0.jobsOrCrons = true }), ("a move is on its way", { $0.moveMachinery = true }), ("held", { $0.held = true }), ("the user stopped it", { $0.userStopped = true }), ("would cost", { $0.costBlocked = true }),
            ("not quiet long enough", { $0.idle = 1199.9 }), ("exactly at the threshold", { $0.idle = 1200 }), ("all checks used", { $0.nudges = 3 }), ("one check left", { $0.nudges = 2 }), ("another session was checked just now", { $0.spacingOK = false }),
            ("all checks used, another session was checked just now", { $0.nudges = 3; $0.spacingOK = false }), ("no waiter, can start again", { $0.waiterAlive = false; $0.canRelaunch = true }), ("no waiter, cannot start again", { $0.waiterAlive = false }),
            ("wake taken, young", { $0.woke = true; $0.wokeAge = 1199 }), ("wake taken, old", { $0.woke = true; $0.wokeAge = 1200 }), ("wake taken, age unknown", { $0.woke = true }), ("wake written, young", { $0.wakeAge = 29.9 }),
            ("wake not taken, can start again", { $0.wakeAge = 30; $0.canRelaunch = true }), ("wake not taken, can start again, another session was checked just now", { $0.wakeAge = 30; $0.canRelaunch = true; $0.spacingOK = false }),
            ("wake not taken, cannot start again", { $0.wakeAge = 30 }), ("wake not taken, all checks used", { $0.wakeAge = 30; $0.nudges = 3 }), ("wake written, but busy", { $0.wakeAge = 30; $0.busy = true })
        ]
        groups["decide"] = each(facts) { x in
            var f = IdleGuard.Facts()
            f.idle = 1300; f.waiterAlive = true
            x.1(&f)
            return ["name": x.0, "facts": ["enabled": f.enabled, "phase": f.phase.rawValue, "busy": f.busy, "jobs_or_crons": f.jobsOrCrons, "move_machinery": f.moveMachinery, "held": f.held, "user_stopped": f.userStopped, "cost_blocked": f.costBlocked,
                                           "idle": f.idle, "threshold": f.threshold, "nudges": f.nudges, "max_nudges": f.maxNudges, "woke": f.woke, "wake_age": opt(f.wakeAge), "woke_age": opt(f.wokeAge), "take_wait": f.takeWait,
                                           "waiter_alive": f.waiterAlive, "can_relaunch": f.canRelaunch, "spacing_ok": f.spacingOK] as Obj, "out": "\(IdleGuard.decide(f))"]
        }
        let texts: [(Int, Double)] = [(1, 20), (2, 20), (3, 20), (4, 20), (1, 0.5), (1, 1), (1, 1.5), (1, 0.999), (1, 0.01)]
        groups["text"] = each(texts) { ["name": "check \($0.0), \($0.1) minutes", "check": $0.0, "idle_minutes": $0.1, "out": IdleGuard.text(check: $0.0, idleMinutes: $0.1)] }
        let jitters: [(String, Double)] = [("aaaaaaaa-0000-0000-0000-000000000009", 120), ("aaaaaaaa-0000-0000-0000-00000000000a", 120), ("aaaaaaaa-0000-0000-0000-000000000009", 0), ("aaaaaaaa-0000-0000-0000-000000000009", 7.5), ("", 120), ("\u{5E9}\u{1F600}", 120)]
        groups["jitter"] = each(jitters) { ["name": "\"\($0.0)\", at most \($0.1)", "session": $0.0, "max": $0.1, "out": IdleGuard.jitter(session: $0.0, max: $0.1)] }
        groups["jitter_max"] = each([10, 480, 1200, 0]) { ["name": "\($0) s", "idle": $0, "out": IdleGuard.jitterMax(idle: $0)] }

        // One clock and one stamp each, looked at step by step.
        let ticks: [(String, [(Double, Double, Bool)])] = [
            ("counts up", [(100, 1000, false), (110, 1010, false), (130, 1030, false)]), ("a change starts again", [(100, 1000, false), (110, 1010, true), (130, 1030, false)]), ("slept for a minute", [(100, 1000, false), (110, 1010, false), (111, 1071, false), (121, 1081, false)]),
            ("almost a minute of sleep is ignored", [(100, 1000, false), (111, 1070.9, false)]), ("wall clock set back", [(100, 1000, false), (110, 500, false)])
        ]
        groups["clock"] = each(ticks) { t in
            var c = IdleGuard.Clock()
            return ["name": t.0, "steps": t.1.map { ["uptime": $0.0, "wall": $0.1, "changed": $0.2, "idle": c.idle(uptime: $0.0, wall: $0.1, changed: $0.2)] as Obj }]
        }
        var stamp = IdleGuard.Stamp()
        let seen: [(Bool, Double)] = [(false, 5), (true, 10), (true, 14), (false, 15), (true, 20)]
        groups["stamp"] = [["name": "there, gone, there again", "steps": seen.map { ["present": $0.0, "uptime": $0.1, "age": opt(stamp.age(present: $0.0, uptime: $0.1))] as Obj }]]
        let files: [(String, String)] = [("all keys", #"{"state":"wait","off":true,"note":"n","nudges":2,"relaunched":true,"candidate":{"promptId":"p","time":5},"since":7.5}"#), ("no optional key", #"{"state":"armed","off":false,"nudges":0,"relaunched":false,"since":0}"#),
                                         ("a key is missing: as if there were no file", #"{"state":"armed","off":false,"nudges":2,"relaunched":false}"#), ("unknown state", #"{"state":"asleep","off":true,"nudges":0,"relaunched":false,"since":0}"#)]
        let box = Sandbox(), f = box.env().paths.session("s")
        groups["file"] = try each(files) { x in try FileIO.write(x.1, to: f.guard); return ["name": x.0, "file": x.1, "out": try enc(GuardStore.read(f))] }
        try check("guard.json", groups)
    }

    // MARK: alert_style.json, limit_resets.json

    func testAlertStyle() throws {
        var groups: Groups = [:]
        groups["kinds"] = each(AlertKind.allCases) { ["name": $0.rawValue, "label": $0.label, "default_style": $0.defaultStyle.rawValue, "priority": $0.priority, "for_api_key_profile": AlertKind.kinds(gateway: true).contains($0), "for_claude_profile": AlertKind.kinds(gateway: false).contains($0)] }
        let styles: [(String, [String: String], String)] = [("chosen", ["switch": "island"], "switch"), ("not chosen", ["switch": "island"], "paid"), ("test counts as switch", ["switch": "hairline"], "test"), ("unknown kind counts as switch", [:], "nonsense"), ("unknown style", ["paid": "balloon"], "paid"), ("other case is unknown", ["paid": "Island"], "paid")]
        groups["style"] = each(styles) { s in var c = HopperConfig(); c.alertStyles = s.1; return ["name": s.0, "alert_styles": s.1, "kind": s.2, "out": c.alertStyle(for: s.2).rawValue] }
        let questions: [(String, Bool)] = [("limit", true), ("login", true), ("threshold", true), ("better", true), ("limit", false)]
        groups["for_question"] = each(questions) { ["name": "\($0.0), \($0.1 ? "with" : "without") a target", "reason": $0.0, "has_target": $0.1, "out": AlertKind.forQuestion(reason: $0.0, hasTarget: $0.1).rawValue] }
        try check("alert_style.json", groups)
    }

    func testLimitResets() throws {
        var groups: Groups = [:]
        func grant(_ more: Obj = [:]) -> Obj { ["label": "Free reset", "resets_left": 1, "ends_at": "2027-03-09T12:00:00Z", "usable_now": true].merging(more) { $1 } }
        func body(_ grants: [Obj]) -> Obj { ["cedar_ember": ["grants": grants]] }
        let cases: [(String, Obj)] = [
            ("one", body([grant()])), ("two, the sooner one first", body([grant(["resets_left": 2]), grant(["label": "Sooner", "ends_at": "2027-02-01T14:00:00+02:00"])])), ("no end", body([grant(["ends_at": NSNull()])])), ("end with fractions is not read", body([grant(["ends_at": "2027-03-09T12:00:00.123Z"])])),
            ("expired", body([grant(["ends_at": "2027-01-15T07:59:59Z"])])), ("expired and live", body([grant(["ends_at": "2027-01-01T00:00:00Z"]), grant()])), ("none left", body([grant(["resets_left": 0])])), ("not usable now", body([grant(["usable_now": false])])), ("paused", body([grant(["paused": true])])),
            ("no label", body([["resets_left": 1]])), ("wrong types", body([grant(["resets_left": "1"]), grant(["label": 5, "usable_now": "yes"])])), ("no grants", body([])), ("another shape", ["cedar_ember": [1]]), ("nothing", [:])
        ]
        groups["parse"] = try each(cases) { c in
            let g = LimitResets.parse(try JSONSerialization.data(withJSONObject: c.1))
            return ["name": c.0, "body": c.1, "now": now, "out": g.map { ["label": $0.label, "left": $0.left, "expires_at": opt($0.expiresAt), "usable_now": $0.usableNow] as Obj }, "summary": opt(LimitResets.summary(g, now: now)), "hint": opt(LimitResets.hint(g, now: now))]
        }
        let box = Sandbox()
        let text = try String(decoding: JSONSerialization.data(withJSONObject: body([grant()]), options: .sortedKeys), as: UTF8.self)
        let reads: [(String, Obj, String?)] = [("fresh", P("a", ["dir": "/p/.claude-a"]), #"{"fetched_at":\#(now - 3599)}"#), ("an hour old", P("a", ["dir": "/p/.claude-a"]), #"{"fetched_at":\#(now - 3600)}"#), ("API-key profile", G("k", ["dir": "/p/.claude-a"]), #"{"fetched_at":\#(now)}"#), ("no file", P("b"), nil), ("no time", P("a", ["dir": "/p/.claude-a/"]), "{}")]
        groups["read"] = try each(reads) { r in
            let file = LimitResets.file(forDir: try dec(Profile.self, r.1).dir, home: box.home.path)
            var entry = parsed(r.2) as? Obj
            entry?["body"] = text
            if let entry { try FileIO.write(JSONSerialization.data(withJSONObject: entry), to: file) }
            return ["name": r.0, "profile": r.1, "file": String(file.path.dropFirst(box.home.path.count + 1)), "content": opt(entry), "now": now, "grants": LimitResets.read(try dec(Profile.self, r.1), home: box.home.path, now: now).count]
        }
        try check("limit_resets.json", groups)
    }

    // MARK: transcripts.json

    /// A transcript is a list of lines; `{"repeat": line, "times": n}` stands for n equal lines.
    func transcript(_ lines: [Any]) -> String {
        lines.map { l in ((l as? Obj).map { Array(repeating: $0["repeat"] as! String, count: $0["times"] as! Int).joined(separator: "\n") } ?? (l as! String)) + "\n" }.joined()
    }

    func testTranscripts() throws {
        let box = Sandbox(), projects = box.root.appendingPathComponent("projects")
        var groups: Groups = [:]
        func user(_ t: String, _ more: String = "") -> String { "{\"type\":\"user\",\"message\":{\"content\":\"\(t)\"}\(more)}" }
        let done = #"{"type":"assistant","timestamp":"2027-01-15T07:59:00.250Z","message":{"stop_reason":"end_turn","content":[{"type":"text","text":"Done."}]}}"#
        let tool = #"{"type":"assistant","message":{"stop_reason":"tool_use","content":[{"type":"tool_use","name":"Bash"}]}}"#
        let result = #"{"type":"user","timestamp":"2027-01-15T07:58:00Z","message":{"content":[{"type":"tool_result","content":"ok"}]}}"#
        let stopped = #"{"type":"user","message":{"content":[{"type":"text","text":"[Request interrupted by user for tool use]"}]}}"#
        let api = #"{"type":"assistant","isApiErrorMessage":true,"timestamp":"2027-01-15T07:57:00.000Z","message":{"stop_reason":"end_turn","content":[{"type":"text","text":"API Error"}]}}"#
        let quiet = #"{"type":"assistant","message":{"stop_reason":"stop_sequence","content":[{"type":"text","text":" No response requested.\n"}]}}"#
        let mark = #"{"type":"system","subtype":"stop_hook_summary","timestamp":"2027-01-15T07:59:30.000Z"}"#
        func side(_ s: String) -> String { "{\"isSidechain\":true," + s.dropFirst() }
        let long = "Please " + String(repeating: "\u{1F468}\u{200D}\u{1F469}\u{200D}\u{1F467} ", count: 60)
        let noise: Obj = ["repeat": #"{"type":"user","message":{"content":[{"type":"tool_result","content":"\#(String(repeating: "x", count: 960))"}]}}"#, "times": 600]
        let cases: [(String, [Any])] = [
            ("answered", [user("fix it"), done]), ("asked, no answer", [user("fix it"), done, user("and that")]), ("tool still to run", [user("fix it"), tool]), ("tool ran, no answer", [user("fix it"), tool, result]), ("answer, then the turn's end mark", [user("fix it"), tool, mark]),
            ("another system line does not decide", [user("fix it"), #"{"type":"system","subtype":"init"}"#]), ("interrupted", [user("fix it"), tool, stopped]), ("API error", [user("fix it"), api]), ("nothing asked after a resume", [user("fix it"), tool, quiet]),
            ("meta, summary and hidden lines do not decide", [user("fix it"), done, user("m", ",\"isMeta\":true"), user("s", ",\"isCompactSummary\":true"), user("h", ",\"isVisibleInTranscriptOnly\":true")]), ("slash command and injected text do not decide", [user("fix it"), done, user("/model opus"), user(" <task>x</task>")]),
            ("a subagent's lines do not decide", [user("fix it"), done, side(user("sub")), side(tool)]), ("starts with a subagent's line", [side(user("sub")), user("fix it")]), ("last line cut off", [user("fix it"), done, #"{"type":"user","message":{"con"#]), ("lines that are no objects", ["", "[1]", "x", user("fix it")]),
            ("only other lines", [#"{"type":"summary","timestamp":"2027-01-15T07:00:00Z"}"#]), ("empty", []), ("Windows line ends", [user("fix it") + "\r", done + "\r"]), ("isMeta as text is not true", [user("fix it"), done, user("m", ",\"isMeta\":\"true\"")]),
            ("title of the user wins", [user("fix it"), #"{"type":"ai-title","aiTitle":"Fix"}"#, #"{"type":"custom-title","customTitle":"mine \u05e9 \"x\" \\ y"}"#, #"{"type":"ai-title","aiTitle":"Fixing the \u00e9 bug"}"#]),
            ("only an automatic title, the last one", [user("fix it"), #"{"aiTitle":"One"}"#, #"{"aiTitle":"Two"}"#]), ("empty title", [user("fix it"), #"{"customTitle":"","aiTitle":"Two"}"#]), ("title with a space after the colon is not seen", [user("fix it"), #"{"customTitle": "x"}"#]),
            ("title further than 64 KB from the end", [#"{"customTitle":"far"}"#, user("fix it"), ["repeat": noise["repeat"]!, "times": 80] as Obj]), ("times and folders", [#"{"type":"summary","cwd":"/w/app","timestamp":"2027-01-15T06:00:00.500Z"}"#, #"{"type":"user","cwd":"/w/other","timestamp":"2027-01-15T06:01:00Z","message":{"content":"fix it"}}"#, #"{"type":"x"}"#]),
            ("time with an offset", [#"{"type":"user","timestamp":"2027-01-15T06:00:00+02:00","message":{"content":"go"}}"#]), ("time that is none", [#"{"type":"user","timestamp":"yesterday","message":{"content":"go"}}"#]),
            ("prompt in blocks", [#"{"type":"user","message":{"content":[{"type":"text","text":"look at"},{"type":"image"},{"type":"text","text":" this\n\tnow "}]}}"#]), ("long prompts are cut", [user(long), done]), ("exactly 100 characters", [user(String(repeating: "y", count: 100)), user(String(repeating: "z", count: 101))]),
            ("the last three prompts", [user("one"), done, user("two"), user("/clear"), user("<x>"), stopped, result, user("three\\n  lines"), done, user("four"), done, user("five", ",\"isMeta\":true")]),
            ("prompts further back than 512 KB", [user("one"), user("two"), user("three"), noise, done]), ("nothing but a slash command", [user("/init")])
        ]
        func show(_ url: URL) -> Obj {
            let t = Transcripts.lastTurn(url), s = Transcripts.summary(of: url)
            return ["finished": t.finished, "interrupted": t.interrupted, "at": opt(t.at), "title": opt(Transcripts.title(of: url)), "cwd": opt(Transcripts.cwd(of: url)), "first_prompt": opt(Transcripts.scan(url).prompt), "sidechain": Transcripts.scan(url).sidechain,
                    "summary": ["name": opt(s.name), "about": opt(s.about), "started": opt(s.started?.timeIntervalSince1970), "last_active": opt(s.lastActive?.timeIntervalSince1970), "recent": s.recent] as Obj]
        }
        groups["read"] = each(cases) { c in
            box.write(transcript(c.1), "projects/-w-app/s.jsonl")
            return ["name": c.0, "folder": "-w-app", "lines": c.1, "out": show(projects.appendingPathComponent("-w-app/s.jsonl"))]
        }
        groups["read"]!.append(["name": "no file", "folder": "-w-app", "lines": NSNull(), "out": show(projects.appendingPathComponent("-w-app/none.jsonl"))])

        let folders: [(String, String, [String])] = [
            ("first line with a folder of that name", "-w-app", ["/w/other", "/w/app"]), ("a parent of the first folder", "-w-app", ["/w/app/sub/deep"]), ("no match: the first one", "-w-gone", ["/w/app", "/w/other"]), ("dots and spaces become dashes", "-w-my-app-v1-2", ["/x", "/w/my app/v1.2"]),
            ("no folder at all", "-w-app", []), ("a folder that ends in ..", "-w", ["/w/app/.."]), ("not a path", "-w-app", ["app"])
        ]
        groups["cwd"] = each(folders) { c in
            let lines = c.2.map { "{\"type\":\"user\",\"cwd\":\"\($0)\"}" }
            box.write(transcript(lines), "projects/\(c.1)/f.jsonl")
            return ["name": c.0, "folder": c.1, "lines": lines, "out": opt(Transcripts.cwd(of: projects.appendingPathComponent("\(c.1)/f.jsonl")))]
        }
        let dirs = ["/w/my app/v1.2", "/", "", "C:\\Users\\Me\\my_app", "/w/caf\u{E9}", "/w/cafe\u{301}", "/w/\u{1F600}", "/a-b/c--d", "\\\\server\\share"]
        groups["dir_name"] = each(Array(dirs.enumerated())) { ["name": "\($0.offset)", "in": $0.element, "out": Transcripts.dirName(for: $0.element)] }

        let who: [(String, [String])] = [
            ("human", [#"{"type":"user","promptId":"p","origin":{"kind":"human"},"promptSource":"typed","message":{"content":"go"}}"#]), ("peer", [#"{"type":"user","promptId":"p","origin":{"kind":"peer"},"isMeta":true}"#]), ("task", [#"{"type":"user","promptId":"p","origin":{"kind":"task-notification"}}"#]),
            ("another kind", [#"{"type":"user","promptId":"p","origin":{"kind":"robot"}}"#]), ("cron: only a source", [#"{"type":"user","promptId":"p","promptSource":"system","isMeta":true}"#]), ("typed: only a source", [#"{"type":"user","promptId":"p","promptSource":"typed"}"#]),
            ("an older Claude Code: neither field", [#"{"type":"user","promptId":"p","message":{"content":"go"}}"#]), ("neither field, meta", [#"{"type":"user","promptId":"p","isMeta":true,"message":{"content":"go"}}"#]), ("only its tool results", [#"{"type":"user","promptId":"p","message":{"content":[{"type":"tool_result"}]}}"#]),
            ("prompt, then its tool results", [#"{"type":"user","promptId":"p","origin":{"kind":"peer"}}"#, #"{"type":"user","promptId":"p","message":{"content":[{"type":"tool_result"}]}}"#]), ("another prompt", [#"{"type":"user","promptId":"q","origin":{"kind":"human"}}"#]), ("not a user line", [#"{"type":"assistant","promptId":"p","origin":{"kind":"human"}}"#])
        ]
        groups["prompt_origin"] = each(who) { c in
            box.write(transcript(c.1), "projects/-w-app/o.jsonl")
            return ["name": c.0, "lines": c.1, "prompt_id": "p", "out": opt(Transcripts.promptOrigin(projects.appendingPathComponent("-w-app/o.jsonl"), promptId: "p").map { "\($0)" })]
        }

        // One set of transcripts, listed in several ways. `age`: seconds before `now`.
        try FileManager.default.removeItem(at: projects)
        let store: [(String, String, Double, String?)] = [("-w-app", "3f2a9c00-0000-4000-8000-000000000001", 30, "alpha"), ("-w-app", "3f2a0000-0000-4000-8000-000000000002", 20, nil), ("-w-app", "aaaa0000-0000-4000-8000-000000000003", 10, "alpha"), ("-w-other", "bbbb0000-0000-4000-8000-000000000004", 5, "beta"), ("-w-app", "cccc0000-0000-4000-8000-000000000005", 1, nil)]
        for s in store {
            // the last one is a subagent's
            let first = s.1.hasPrefix("cccc") ? side(user("sub")) : user("prompt \(s.1.prefix(4))")
            box.write(transcript([first] + (s.3.map { ["{\"customTitle\":\"\($0)\"}"] } ?? [])), "projects/\(s.0)/\(s.1).jsonl")
            try FileManager.default.setAttributes([.modificationDate: Date(timeIntervalSince1970: now - s.2)], ofItemAtPath: projects.appendingPathComponent("\(s.0)/\(s.1).jsonl").path)
        }
        box.write("x", "projects/-w-app/notes.txt")
        let files: [Obj] = store.map { ["folder": $0.0, "id": $0.1, "age": $0.2, "title": opt($0.3), "sidechain": $0.1.hasPrefix("cccc"), "prompt": "prompt \($0.1.prefix(4))"] }
        let lists: [(String, String, [String], Int, Bool)] = [("this folder", "/w/app", [], 10, false), ("one is live", "/w/app", [store[2].1], 10, false), ("two at most", "/w/app", [], 2, false), ("every folder", "/w/app", [], 10, true), ("unknown folder", "/w/none", [], 10, false)]
        groups["list"] = each(lists) { l in
            ["name": l.0, "files": files, "now": now, "cwd": l.1, "live": l.2, "limit": l.3, "all_folders": l.4,
             "out": Transcripts.list(cwd: l.1, projects: projects, live: Set(l.2), limit: l.3, allDirs: l.4).map { ["id": $0.id, "modified": $0.modified.timeIntervalSince1970, "first_prompt": $0.firstPrompt, "title": opt($0.title), "cwd": opt($0.cwd)] as Obj }]
        }
        let names: [(String, [String])] = [("alpha", []), ("alpha", [store[2].1]), ("beta", []), ("Alpha", []), ("3f2a9", []), ("3f2a", []), ("BBBB", []), ("bbb", []), ("bbbb0000-0000-4000-8000-000000000004", []), ("zzzz", [])]
        groups["resolve"] = each(names) { n in ["name": "\(n.0)\(n.1.isEmpty ? "" : ", one is live")", "files": files, "now": now, "in": n.0, "cwd": "/w/app", "live": n.1, "out": opt(Transcripts.resolve(name: n.0, cwd: "/w/app", projects: projects, live: Set(n.1)))] }
        try check("transcripts.json", groups)
    }

    // MARK: hooks.json, status_line.json

    /// One call of the engine: extra variables, the input (`in`: JSON, `raw`: text as it is) and the profile of an installed hook.
    struct Step { var env: [String: String] = [:], input: Obj?, raw: String?, installed: String? }

    /// Runs `steps` one after the other in one folder; every step tells its output and the files after it.
    func steps(_ name: String, _ files: [String: String], _ env: [String: String], _ list: [Step], _ run: (Data, HopperEnvironment, String?) -> Any) throws -> Obj {
        let box = Sandbox()
        put(files, box)
        let out: [Obj] = try list.map { s in
            let t0 = FileIO.now(), vars = env.merging(s.env) { $1 }
            let raw = try s.raw ?? String(decoding: JSONSerialization.data(withJSONObject: s.input ?? [:], options: .sortedKeys), as: UTF8.self).replacingOccurrences(of: "@ROOT@", with: box.root.path)
            let answer = run(Data(raw.utf8), box.env(vars), s.installed)
            var o: Obj = ["env": vars, "installed": opt(s.installed), "out": unroot(answer, box), "files": stateFiles(box, since: t0)]
            if let r = s.raw { o["raw"] = r } else { o["in"] = s.input ?? [:] }
            return o
        }
        return ["name": name, "files": files, "steps": out]
    }

    func testHooks() throws {
        let config = #"{"profiles":[{"name":"a","dir":"/p/a","exportConfigDir":true},{"name":"b","dir":"/p/b","exportConfigDir":true},{"name":"k","dir":"/p/k","exportConfigDir":true,"kind":"anthropic"}]}"#
        let vars = ["SESSIONHOPPER_SESSION_ID": "S", "SESSIONHOPPER_PROFILE": "a", "SESSIONHOPPER_LAUNCH": "L2"]
        let guarded = vars.merging(["SESSIONHOPPER_GUARD": "1"]) { $1 }
        let base = ["state/config.json": config, "state/sessions/S.launch": "L2"]
        func with(_ more: [String: String]) -> [String: String] { base.merging(more) { $1 } }
        func ev(_ name: String, _ more: Obj = [:], sid: String = "S", env: [String: String] = [:]) -> Step { Step(env: env, input: ["hook_event_name": name, "session_id": sid].merging(more) { $1 }) }
        func hook(_ name: String, _ files: [String: String], _ env: [String: String], _ list: [Step]) throws -> Obj {
            try steps(name, files, env, list) { input, env, installed in
                let out = HookHandler.handle(input: input, env: env, installedProfile: installed)
                return out == nil ? NSNull() : self.parsed(out)
            }
        }
        func pending(_ to: String, _ trigger: String = "confirm") -> String { "{\"to\":\"\(to)\",\"trigger\":\"\(trigger)\",\"source\":\"cli\"}" }
        func suggest(_ reason: String, to: String? = "b", detail: String? = nil, dismissed: Bool = false) throws -> String {
            var s = Suggestion(from: "a", to: to, percent: 90.5, reason: reason, detail: detail)
            s.dismissed = dismissed
            return try Self.text(enc(s))
        }
        let warm = config.dropLast() + #","warmup":{"enabled":true}}"#
        let wide = String(repeating: "word  ", count: 40)
        let monitors = #"[{"name":"m","command":"\"${CLAUDE_PLUGIN_ROOT}/bin/watch\" --all"}]"#
        var list: [Obj] = []
        list.append(try hook("a whole turn", with(["state/sessions/S.owed": "", "state/sessions/S.interrupted": ""]), vars, [ev("SessionStart", ["source": "startup"]), ev("UserPromptSubmit", ["prompt": "go"]), ev("PostToolUse"), ev("Stop", ["background_tasks": [Any]()]), ev("Notification")]))
        list.append(try hook("work in the background and schedules at a stop", base, vars, [
            ev("UserPromptSubmit"),
            ev("Stop", ["background_tasks": [["id": "1", "type": "shell", "status": "running", "description": "  build \n all  ", "command": "make"], ["id": "2", "type": "shell", "status": "completed", "command": "x"], ["id": "3", "status": "pending", "command": "sleep 9"], ["type": "subagent", "agent_type": "Explore"], ["id": "5", "type": "shell", "command": wide]] as [Obj],
                        "session_crons": [["schedule": "*/5 * * * *", "recurring": true, "prompt": "check\nit"], ["recurring": false, "prompt": wide], [:]] as [Obj]]),
            ev("Stop")]))
        list.append(try hook("a subagent's stop", with(["state/sessions/S.busy": "", "state/sessions/S.jobs": "old\n", "state/sessions/S.crons": "old\n"]), vars, [
            ev("SubagentStop", ["agent_id": "me"]), ev("SubagentStop", ["agent_id": "me", "background_tasks": [["id": "me", "type": "subagent"], ["id": "2", "type": "shell", "command": "make"]] as [Obj], "session_crons": [["schedule": "0 1 * * *", "prompt": "p"]] as [Obj]]),
            ev("SubagentStop", ["agent_id": "me", "background_tasks": [["id": "me", "type": "subagent"]] as [Obj], "session_crons": [Any]()])]))
        for (name, more) in [("limit, with words", ["error": "rate_limit", "error_details": "Opus weekly limit"]), ("limit, without", ["error": "rate_limit"]), ("login", ["error": "account_on_hold"]), ("something else", ["error": "server_error", "error_details": "x"]), ("no reason", [:])] as [(String, Obj)] {
            list.append(try hook("the turn failed: \(name)", with(["state/sessions/S.busy": ""]), vars, [ev("StopFailure", more)]))
        }
        list.append(try hook("clear starts another conversation", with(["state/sessions/S.guard": #"{"state":"armed","off":true,"note":"n","nudges":2,"relaunched":true,"since":5}"#]), guarded, [ev("SessionStart", ["source": "clear"], sid: "T"), ev("UserPromptSubmit", ["prompt": "old one"]), ev("UserPromptSubmit", ["prompt": "new one", "prompt_id": "p1"], sid: "T")]))
        list.append(try hook("a resume of another conversation is followed", base, vars, [ev("SessionStart", ["source": "resume"], sid: "T"), ev("SessionStart", ["source": "fork"], sid: "U")]))
        list.append(try hook("a conversation that is not ours", base, vars, [ev("UserPromptSubmit", sid: "X"), Step(input: ["hook_event_name": "UserPromptSubmit"])]))
        list.append(try hook("a hook of an earlier launch", base, vars, [ev("UserPromptSubmit", env: ["SESSIONHOPPER_LAUNCH": "L1"]), ev("SessionStart", env: ["SESSIONHOPPER_LAUNCH": "L1"])]))
        list.append(try hook("the guard and who asked", with(["state/sessions/S.wake": "text", "state/sessions/S.woke": "text"]), guarded, [ev("UserPromptSubmit", ["prompt": "[sessionhopper] go on", "prompt_id": "p0"]), ev("UserPromptSubmit", ["prompt": "fix it", "prompt_id": "p1"]),
            ev("UserPromptSubmit", ["prompt": "<task-notification>\n<summary>x", "prompt_id": "p2"]), ev("UserPromptSubmit", ["prompt": "sub", "prompt_id": "p3", "agent_id": "me"]), ev("UserPromptSubmit", ["prompt": "no id"])]))
        list.append(try hook("a move waits: the agent is told once", with(["state/sessions/S.pending": pending("b")]), vars, [ev("PostToolUse", ["agent_id": "me"]), ev("PostToolUse"), ev("PostToolUse"), ev("UserPromptSubmit")]))
        list.append(try hook("a move to any profile waits, told at the prompt", with(["state/sessions/S.pending": pending("-")]), vars, [ev("UserPromptSubmit")]))
        list.append(try hook("the session will be parked", with(["state/sessions/S.pending": pending("park", "park")]), vars, [ev("PostToolUse")]))
        list.append(try hook("the session will be parked, paused", with(["state/sessions/S.pending": pending("park", "paused")]), vars, [ev("PostToolUse")]))
        list.append(try hook("a suggestion is shown once", with(["state/sessions/S.suggest": suggest("threshold")]), vars, [ev("PostToolUse"), ev("PostToolUse")]))
        list.append(try hook("a suggestion the user put away", with(["state/sessions/S.suggest": suggest("threshold", dismissed: true)]), vars, [ev("PostToolUse")]))
        list.append(try hook("a suggestion file that does not decode", with(["state/sessions/S.suggest": #"{"from":"a","reason":"threshold"}"#]), vars, [ev("PostToolUse")]))
        list.append(try hook("what the agent is told at the start", with(["state/config.json": config.dropLast() + #","sessionRules":"  Be kind.\n"}"#]), guarded, [ev("SessionStart")]))
        list.append(try hook("no profile named: nothing is told", base, ["SESSIONHOPPER_SESSION_ID": "S"], [ev("SessionStart")]))
        list.append(try hook("warm-up learns from prompts", with(["state/config.json": String(warm)]), vars, [ev("UserPromptSubmit", ["prompt": "<task-notification>\n<summary>Stop hook feedback</summary>"]), ev("UserPromptSubmit", env: ["SESSIONHOPPER_PROFILE": "k"]), ev("UserPromptSubmit"), ev("UserPromptSubmit")]))
        list.append(try hook("a plugin's own monitor is not work", with(["home/plugins/cache/x/1.0/monitors/monitors.json": monitors]), vars, [
            ev("Stop", ["background_tasks": [["id": "1", "type": "monitor", "command": "\"@ROOT@/home/plugins/cache/x/1.0/bin/watch\" --all"]] as [Obj]]),
            ev("Stop", ["background_tasks": [["id": "2", "type": "monitor", "command": "\"@ROOT@/home/plugins/cache/x/1.0/bin/watch\" --one"], ["id": "3", "type": "shell", "command": "\"@ROOT@/home/plugins/cache/x/1.0/bin/watch\" --all"], ["id": "4", "type": "monitor", "command": "watch"]] as [Obj]])]))
        list.append(try hook("installed hook, not under us", base, [:], [Step(input: ["hook_event_name": "StopFailure", "session_id": "S", "cwd": "/w/app", "error": "rate_limit", "error_details": "weekly"], installed: "a"), Step(input: ["hook_event_name": "StopFailure", "error": "server_error"], installed: "a"),
            Step(input: ["hook_event_name": "Stop"], installed: "a"), ev("StopFailure", ["error": "rate_limit"])]))
        list.append(try hook("installed hook under us stays quiet", with(["state/sessions/S.busy": ""]), vars, [Step(input: ["hook_event_name": "StopFailure", "session_id": "S", "error": "rate_limit"], installed: "a")]))
        list.append(try hook("input that is none", base, vars, [Step(raw: ""), Step(raw: "not JSON"), Step(raw: "[]"), Step(input: ["session_id": "S"]), Step(input: ["hook_event_name": 5])]))
        var groups: Groups = ["hook": list]

        let texts: [(String, String, String?, Double?, String, String?)] = [("near a limit", "a", "b", 90.5, "threshold", nil), ("near a limit, no number, no target", "a", nil, nil, "threshold", nil), ("limit", "a", "b", 100, "limit", nil), ("limit with words", "a", nil, 100, "limit", "Opus weekly limit"),
                                                                            ("login", "a", "b", nil, "login", nil), ("paused", "a", "b", 100, "paused", nil), ("better", "a", "b", 10, "better", "pay per use"), ("better, no words", "a", "b", 10, "better", nil), ("better, no target", "a", nil, 10, "better", nil)]
        groups["suggestion_text"] = try each(texts) { t in let s = Suggestion(from: t.1, to: t.2, percent: t.3, reason: t.4, detail: t.5); return ["name": t.0, "suggestion": try enc(s), "out": HookHandler.suggestionText(s)] }
        try check("hooks.json", groups)
    }

    func testStatusLine() throws {
        var groups: Groups = [:]
        let config = #"{"profiles":[{"name":"a","dir":"@ROOT@/home/.claude-a","exportConfigDir":true}]}"#
        let vars = ["SESSIONHOPPER_PROFILE": "a"]
        func sample(_ five: Double?, week: Double? = nil, sid: String = "s") -> Obj {
            var r: Obj = [:]
            if let five { r["five_hour"] = ["used_percentage": five, "resets_at": 4_102_444_800] as Obj }
            if let week { r["seven_day"] = ["used_percentage": week, "resets_at": 4_102_444_800] as Obj }
            return ["session_id": sid, "model": ["id": "x"], "rate_limits": r]
        }
        func line(_ name: String, _ files: [String: String], _ env: [String: String], _ list: [Step], shell: Bool = false) throws -> Obj {
            var o = try steps(name, files.merging(["state/config.json": config]) { a, _ in a }, env, list) { StatusLineBridge.run(input: $0, env: $1, installedProfile: $2) }
            if shell { o["needs_shell"] = true }   // runs a command with /bin/sh
            return o
        }
        groups["run"] = [
            try line("no status line of their own", [:], vars, [Step(input: sample(12.5, week: 3)), Step(input: sample(12.5, week: 3)), Step(input: sample(4, sid: "t")), Step(input: sample(14, sid: "t"))]),
            try line("no limits yet", [:], vars, [Step(input: ["session_id": "s"]), Step(input: sample(nil))]), try line("no profile", [:], [:], [Step(input: sample(10))]), try line("installed", [:], [:], [Step(input: sample(10), installed: "a")]),
            try line("input that is none", [:], vars, [Step(raw: ""), Step(raw: "x")]),
            try line("their own, given at the launch", [:], vars.merging(["SESSIONHOPPER_USER_STATUSLINE": "printf 'mine '; cat"]) { $1 }, [Step(raw: "abc")], shell: true), try line("their own fails", [:], vars.merging(["SESSIONHOPPER_USER_STATUSLINE": "echo partly; exit 3"]) { $1 }, [Step(raw: "abc")], shell: true),
            try line("their own, kept by an installed one", ["state/profiles/a.statusline.json": #"{"type":"command","command":"echo kept"}"#], [:], [Step(input: sample(10), installed: "a"), Step(env: vars, input: sample(10), installed: "a")], shell: true)
        ]

        let ours = #"{"statusLine":{"type":"command","command":"'/x/sessionhopper' statusline --profile a"}}"#
        func theirs(_ s: String) -> String { "{\"statusLine\":{\"type\":\"command\",\"command\":\"\(s)\",\"padding\":1}}" }
        let mine = "home/.claude-a/settings.json", project = "work/.claude/settings.json", local = "work/.claude/settings.local.json", kept = "state/profiles/a.statusline.json"
        let found: [(String, [String: String])] = [("none", [:]), ("the profile's", [mine: theirs("p")]), ("the project's wins", [mine: theirs("p"), project: theirs("w")]), ("the local one wins", [mine: theirs("p"), project: theirs("w"), local: theirs("l")]), ("a file without one is passed over", [mine: theirs("p"), local: "{}"]),
                                                   ("ours is there: the kept one", [mine: ours, kept: #"{"command":"k"}"#]), ("ours is there, none kept", [mine: ours]), ("ours in the project hides the profile's", [project: ours, mine: theirs("p")]), ("wrong type", [mine: #"{"statusLine":"x"}"#])]
        groups["effective"] = each(found) { f in
            let box = Sandbox()
            put(f.1, box)
            let p = Profile(name: "a", dir: box.home.path + "/.claude-a", exportConfigDir: true)
            return ["name": f.0, "files": f.1, "cwd": "@ROOT@/work", "profile": ["name": "a", "dir": "@ROOT@/home/.claude-a", "exportConfigDir": true] as Obj, "out": opt(StatusLineBridge.effectiveUserStatusLine(cwd: box.root.path + "/work", profile: p, paths: box.env().paths))]
        }
        let commands: [(String?, String)] = [("'/x/sessionhopper' statusline", "statusline"), ("'/x/sessionhopper' hook --guard-wait", "hook"), ("'/x/sessionhopper' hook", "statusline"), ("sessionhopper-statusline", "statusline"), ("mine", "hook"), (nil, "hook")]
        groups["is_ours"] = each(commands) { ["name": "\($0.0 ?? "none"), \($0.1)", "command": opt($0.0), "kind": $0.1, "out": StatusLineBridge.isOurs($0.0, kind: $0.1)] }
        try check("status_line.json", groups)
    }

    // MARK: one_shot.json

    func show(_ f: OneShot.Failure) -> Obj {
        switch f {
        case .none: return ["is": "none"]
        case .limit(let until, let weekly): return ["is": "limit", "until": opt(until), "weekly": weekly]
        case .credits: return ["is": "credits"]
        case .login: return ["is": "login"]
        case .other: return ["is": "other"]
        }
    }

    /// What `claude` printed: its lines, its error text and its exit code.
    struct Output { var name: String, lines: [String], stderr = "", exit: Int32 = 0 }
    func attempt(_ o: Output) -> OneShot.Attempt {
        var a = OneShot.Attempt()
        for l in o.lines { a.read(line: l, now: now) }
        a.stderr = o.stderr
        a.exit = o.exit
        return a
    }
    func rate(_ status: String, five: Double? = 0.42, week: Double? = 0.1, in s: Double = 18_000, type: String? = nil, resets: Double? = nil, more: String = "") -> String {
        var w: [String] = []
        if let five { w.append("\"five_hour\":{\"utilization\":\(five),\"resetsAt\":\(Int(now + s))}") }
        if let week { w.append("\"seven_day\":{\"utilization\":\(week),\"resetsAt\":\(Int(now + 200_000))}") }
        return "{\"type\":\"rate_limit_event\",\"rate_limit_info\":{\"status\":\"\(status)\"\(type.map { ",\"rateLimitType\":\"\($0)\"" } ?? "")\(resets.map { ",\"resetsAt\":\(Int(now + $0))" } ?? "")\(more),\"unifiedWindows\":{\(w.joined(separator: ","))}}}"
    }
    let success = #"{"type":"result","subtype":"success","is_error":false,"result":"ok"}"#
    func failed(_ text: String) -> String { "{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":true,\"result\":\"\(text)\"}" }

    func testOneShot() throws {
        var groups: Groups = [:]
        let prepares: [(String, [String])] = [("only a prompt", ["go"]), ("print is there", ["--print", "go"]), ("json", ["-p", "go", "--output-format", "json"]), ("stream-json with an equals sign", ["--output-format=stream-json", "-p", "--verbose"]), ("unknown format", ["-p", "--output-format", "xml"]), ("nothing behind it", ["-p", "--output-format"]), ("twice: the last one", ["-p", "--output-format", "json", "--output-format=text"]), ("empty", [])]
        groups["prepare"] = each(prepares) { let r = OneShot.prepare($0.1); return ["name": $0.0, "args": $0.1, "out": r.args, "format": r.format.rawValue, "model": opt(OneShot.modelArg($0.1))] }
        let ids: [(String, [String])] = [("none", ["-p"]), ("session id", ["-p", "--session-id", "x"]), ("equals sign", ["--session-id=x"]), ("resume", ["--resume", "y"]), ("short", ["-r", "y"]), ("both: the session id", ["--resume", "y", "--session-id", "x"]), ("nothing behind it", ["--resume"]), ("model", ["--model=opus", "--model", "haiku"])]
        groups["session_id"] = each(ids) { ["name": $0.0, "args": $0.1, "out": opt(OneShot.sessionID($0.1)), "model": opt(OneShot.modelArg($0.1))] }
        let box = Sandbox(), projects = box.root.appendingPathComponent("projects")
        box.write("{}\n", "projects/-w/known.jsonl")
        let retries: [(String, [String])] = [("written", ["-p", "--session-id", "known", "go"]), ("written, equals sign", ["-p", "--session-id=known"]), ("not written", ["--session-id=new"]), ("resume stays", ["--resume", "known"]), ("nothing behind it", ["--session-id"])]
        groups["retry_args"] = each(retries) { ["name": $0.0, "written": ["known"], "args": $0.1, "out": OneShot.retryArgs($0.1, projects: projects)] }

        let call = #"{"type":"assistant","message":{"content":[{"type":"text","text":"x"},{"type":"tool_use","id":"t1","name":"RemoteTrigger","input":{"action":"create"}},{"type":"tool_use","id":"t2","name":"RemoteTrigger","input":{"action":"update","trigger_id":"trig_1"}},{"type":"tool_use","id":"t3","name":"Bash"}]}}"#
        let replies = [#"{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"t1","content":"HTTP 200\n{\"trigger\":{\"id\":\"trig_9\"}}\nCreated."}]}}"#, #"{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"t2","content":[{"type":"text","text":"HTTP 404"},{"type":"text","text":"\nnot found"}]},{"type":"tool_result","tool_use_id":"t9","content":"HTTP 500"}]}}"#]
        let outputs = [
            Output(name: "fine", lines: [rate("allowed"), success]), Output(name: "fine, near the limit", lines: [rate("allowed_warning", five: 0.91), success]), Output(name: "refused, 5 hours", lines: [rate("rejected", five: 1, type: "five_hour", resets: 900), failed("limit")]),
            Output(name: "refused, week", lines: [rate("rejected", type: "seven_day", resets: 90_000), failed("limit")]), Output(name: "refused, one model's week", lines: [rate("rejected", type: "seven_day_opus", resets: 90_000)]), Output(name: "refused, no type and no reset", lines: [rate("rejected")]),
            Output(name: "refused, but the run went on", lines: [rate("rejected", type: "five_hour"), rate("allowed"), success]), Output(name: "on extra usage", lines: [rate("allowed", more: ",\"isUsingOverage\":true"), success]), Output(name: "on extra usage, by its status", lines: [rate("rejected", type: "five_hour", more: ",\"overageStatus\":\"allowed_warning\"")]),
            Output(name: "extra usage allowed but not in use", lines: [rate("allowed", more: ",\"overageStatus\":\"allowed\""), success]), Output(name: "no windows in the event", lines: [rate("allowed", five: nil, week: nil), success]), Output(name: "lines that are none", lines: ["", "x", "[1]", #"{"type":5}"#, #"{"type":"rate_limit_event"}"#, success]),
            Output(name: "limit text, old form", lines: [failed("Claude AI usage limit reached|1800003600")]), Output(name: "limit text, old form in milliseconds", lines: [failed("limit reached|1800003600000")]), Output(name: "limit text with a time", lines: [failed("You've hit your limit \u{b7} resets 3:30am (UTC)")], exit: 1), Output(name: "weekly limit with a day", lines: [failed("Weekly limit reached \u{b7} resets Jan 20, 8pm (UTC)")]),
            Output(name: "limit in the error text", lines: [], stderr: "Error: rate limit, 7-day", exit: 1), Output(name: "out of credit", lines: [failed("Credit balance is too low")]), Output(name: "out of credit wins over a limit", lines: [failed("402: usage limit")]), Output(name: "not logged in", lines: [failed("Not logged in \u{b7} Please run /login")], exit: 1), Output(name: "401", lines: [], stderr: "HTTP 401", exit: 1),
            Output(name: "another error", lines: [failed("overloaded")], exit: 1), Output(name: "no answer at all", lines: []), Output(name: "good answer about a limit", lines: [#"{"type":"result","subtype":"success","is_error":false,"result":"the usage limit is 5"}"#]), Output(name: "good answer, bad exit", lines: [success], exit: 1),
            Output(name: "no is_error: the subtype says it", lines: [#"{"type":"result","subtype":"error_max_turns"}"#]), Output(name: "tool calls and their replies", lines: [call] + replies + [success]), Output(name: "a reply before its call", lines: [replies[0], call])
        ]
        groups["output"] = try each(outputs) { o in
            let a = attempt(o)
            return ["name": o.name, "lines": o.lines, "stderr": o.stderr, "exit": o.exit, "now": now,
                    "out": ["limits": try enc(a.limits), "rejected": opt(a.rejected.map { ["type": $0.type, "resets_at": opt($0.resetsAt)] as Obj }), "status": opt(a.status), "overage": a.overage, "result_text": opt(a.resultText), "has_result": a.resultLine != nil, "is_error": a.isError,
                            "remote": a.remote.map { ["id": $0.id, "action": $0.action, "trigger_id": opt($0.triggerID), "status": opt($0.status), "body": opt($0.body)] as Obj }, "failure": show(OneShot.classify(a, now: now))] as Obj]
        }
        let texts = ["resets 3:30am (UTC)", "resets 12am (UTC)", "resets 12pm (utc)", "resets 8am (UTC)", "resets 8:01 am (UTC)", "Resets Jan 15, 8am (UTC)", "resets Jan 14, 8:00am (UTC)", "resets Jan 14, 7:59am (UTC)", "resets Dec 31, 11pm (UTC)", "resets Feb 30, 1am (UTC)", "resets Foo 3, 1am (UTC)", "resets 3:30am (Asia/Tokyo)", "resets 13pm (UTC)",
                     "limit reached|1800003600", "limit reached|18000", "limit reached|1800003600123", "nothing"]
        groups["reset_epoch"] = each(texts) { ["name": $0, "now": now, "out": opt(OneShot.resetEpoch($0, now: now))] }

        let marks: [(String, Obj, Output, Obj?, String?)] = [
            ("5 hours", P("a"), outputs[2], L(50, week: 20), nil), ("week", P("a"), outputs[3], nil, nil), ("one model only", P("a"), outputs[4], L(50), "Opus"), ("one model only, the default model", P("a"), outputs[4], nil, nil), ("no reset known: an hour", P("a"), outputs[16], L(50, week: 20), nil),
            ("API key: a limit", G("k"), outputs[2], nil, nil), ("API key out of credit", G("k"), outputs[17], nil, nil), ("login marks nothing", P("a"), outputs[19], L(50), nil)
        ]
        groups["mark_full"] = try each(marks) { m in
            let b = Sandbox(), p = try dec(Profile.self, m.1)
            var files: [String: String] = [:]
            if let l = m.3 { files["state/profiles/\(p.name).limits.json"] = try Self.text(l) }
            put(files, b)
            let a = attempt(m.2)
            OneShot.markFull(p, OneShot.classify(a, now: now), attempt: a, paths: b.env().paths, now: now, model: m.4)
            return ["name": m.0, "profile": m.1, "files": files, "lines": m.2.lines, "stderr": m.2.stderr, "exit": m.2.exit, "model": opt(m.4), "now": now, "out": stateFiles(b, since: FileIO.now())]
        }
        try check("one_shot.json", groups)
    }

    // MARK: warmup.json, cloud_job.json

    var cal: Calendar { var c = Calendar(identifier: .gregorian); c.timeZone = NSTimeZone.default; return c }
    /// A local time in January 2027 (the 15th is a Friday), or in another month.
    func at(_ day: Int, _ hour: Int, _ minute: Int = 0, month: Int = 1) -> Double { cal.date(from: DateComponents(year: 2027, month: month, day: day, hour: hour, minute: minute))!.timeIntervalSince1970 }

    func show(_ l: Warmup.Learned) -> Obj {
        switch l {
        case .learning(let have): return ["is": "learning", "have": have]
        case .learned(let minute, let k, let m, let lo, let hi): return ["is": "learned", "minute": minute, "k": k, "m": m, "lo": lo, "hi": hi]
        case .off(let k, let m): return ["is": "off", "k": k, "m": m]
        }
    }
    func show(_ v: Warmup.Verdict) -> Obj {
        switch v {
        case .send(let t, let why): return ["do": "send", "trigger": t, "why": why]
        case .wait(let u, let why): return ["do": "wait", "until": u, "why": why]
        case .skip(let why): return ["do": "skip", "why": why]
        }
    }
    func show(_ e: WarmupEffective) -> Obj {
        ["enabled": e.enabled, "mode": e.mode, "time": opt(e.time), "days": opt(e.days?.sorted()), "lead": e.lead, "follow_resets": e.followResets, "max_per_day": e.maxPerDay, "dry_run": e.dryRun, "keep_awake": e.keepAwake, "delivery": e.delivery, "scheduled_time": opt(e.scheduledTime),
         "scheduled_days": opt(e.scheduledDays?.sorted()), "follow_resets_when_scheduled": e.followResetsWhenScheduled, "local": e.local, "cloud": e.cloud, "follows": e.follows]
    }
    /// Settings as in `config.json`, for a profile without its own.
    func effective(_ settings: Obj) throws -> WarmupEffective { try dec(HopperConfig.self, ["profiles": [P("a")], "warmup": settings] as Obj).warmup(for: Profile(name: "a", dir: "/p/a", exportConfigDir: true)) }

    func testWarmup() throws {
        var groups: Groups = [:]
        groups["minutes"] = each(["06:30", "6:5", "23:59", "24:00", "12:60", "0630", "", "a:b", "06:30:00", "-1:00", "+6:30", ":6:30", " 6:30"]) { ["name": "\"\($0)\"", "in": $0, "out": opt(Warmup.minutes($0)), "shown": opt(Warmup.minutes($0).map(Warmup.hhmm))] }
        groups["parse_days"] = each(["all", "sun,mon", "1,7", " Friday , 2", "sunday,sun", "0", "8", "", "xyz", "mon,,tue"]) { t in
            var days: [Int]?
            let why = refusal { days = try Warmup.parseDays(t) }
            return ["name": "\"\(t)\"", "in": t, "out": opt(days), "refused": why, "list": Warmup.dayList(days.map(Set.init))]
        }

        let settings: [(String, Obj, Obj?)] = [
            ("nothing set", [:], nil), ("on", ["enabled": true], nil), ("own wins, field by field", ["enabled": true, "mode": "fixed", "time": "07:00", "days": [2, 3], "leadMinutes": 60], ["time": "06:15", "enabled": false]), ("values out of range are pulled in", ["leadMinutes": 5, "maxPerDay": 99], nil), ("too long a lead, too few", ["leadMinutes": 500, "maxPerDay": 0], nil),
            ("fixed, no time", ["enabled": true, "mode": "fixed", "dryRun": true, "followResets": false], nil), ("smart with a time", ["enabled": true, "time": "07:00", "leadMinutes": 90], nil), ("a time that is none", ["time": "7"], nil), ("scheduled", ["enabled": true, "delivery": "scheduled", "scheduledTime": "05:00", "scheduledDays": [1, 7]], nil),
            ("scheduled, no resets", ["enabled": true, "delivery": "scheduled", "followResetsWhenScheduled": false], nil), ("both", ["enabled": true, "delivery": "both", "scheduledTime": "05:00", "days": [1, 2, 3, 4, 5, 6, 7]], nil)
        ]
        groups["effective"] = try each(settings) { s in
            let config: Obj = ["warmup": s.1, "profiles": [P("a", s.2.map { ["warmup": $0] } ?? [:]), G("k", s.2.map { ["warmup": $0] } ?? [:])]]
            let c = try dec(HopperConfig.self, config), e = c.warmup(for: c.profiles[0])
            return ["name": s.0, "config": config, "out": show(e), "summary": Warmup.summary(e), "api_key_enabled": c.warmup(for: c.profiles[1]).enabled, "on": c.warmupOn]
        }

        let fridays = [8, 1].map { at($0, 9) } + [at(25, 9, month: 12) - 365 * 86_400, at(18, 9, month: 12) - 365 * 86_400]
        let learns: [(String, [Double], Double?, Double)] = [
            ("nothing", [], nil, now), ("three Fridays", Array(fridays.prefix(3)), nil, now), ("four, the middle of two", [at(8, 8, 30), at(1, 9), fridays[2] + 600, fridays[3] + 1200], nil, now), ("half of the Fridays", [at(8, 9), fridays[3]], nil, now), ("one of four is a day off", [fridays[3]], nil, now),
            ("the first start of a day counts", [at(8, 11), at(8, 9, 10), at(1, 9), fridays[2]], nil, now), ("before 4 and after 14 do not count", [at(8, 3, 59), at(8, 14), at(1, 4), at(1, 13, 59)], fridays[3], now), ("today does not count", [at(15, 5)], nil, at(15, 12)), ("before 4 in the morning it is still yesterday", [at(14, 9), at(7, 9)], nil, at(15, 3, 59)),
            ("in the data since", [], at(1, 0), now), ("more than six weeks", (0..<9).map { at(8, 9, $0) - Double($0) * 7 * 86_400 }, nil, now), ("over the start of summer time", [at(12, 9, month: 3), at(5, 9, month: 3), at(19, 9, month: 3)], nil, at(26, 8, month: 3))
        ]
        groups["learn"] = each(learns) { l in
            let r = Warmup.learn(starts: l.1, since: l.2, now: l.3, cal: cal)
            return ["name": l.0, "starts": l.1, "since": opt(l.2), "now": l.3, "out": Dictionary(uniqueKeysWithValues: r.map { ("\($0.key)", show($0.value)) }), "described": Warmup.describe(r, fallback: nil), "described_with_time": Warmup.describe(r, fallback: 420)]
        }

        let friday: [Int: Warmup.Learned] = [6: .learned(minute: 540, k: 3, m: 4, lo: 530, hi: 550), 7: .off(k: 0, m: 4), 1: .learning(have: 2)]
        func learned(_ l: [Int: Warmup.Learned]) -> Obj { Dictionary(uniqueKeysWithValues: l.map { ("\($0.key)", show($0.value)) }) }
        let fixed: Obj = ["enabled": true, "mode": "fixed", "time": "07:00"], both: Obj = ["enabled": true, "mode": "fixed", "time": "07:00", "delivery": "both", "scheduledTime": "05:00", "scheduledDays": [6, 7]]
        let slots: [(String, Obj, [Int: Warmup.Learned], Double)] = [
            ("fixed, every day", fixed, [:], now), ("fixed, some days", fixed.merging(["days": [6]]) { $1 }, [:], now), ("fixed, no time", ["enabled": true, "mode": "fixed"], [:], now), ("smart", ["enabled": true], friday, now), ("smart, a time while learning", ["enabled": true, "time": "06:00"], friday, now), ("scheduled and local", both, [:], now),
            ("only scheduled", both.merging(["delivery": "scheduled"]) { $1 }, [:], now), ("the hour that is skipped in spring", fixed.merging(["time": "02:30"]) { $1 }, [:], at(13, 12, month: 3)), ("the hour that comes twice in autumn", fixed.merging(["time": "01:30"]) { $1 }, [:], at(6, 12, month: 11))
        ]
        groups["slots"] = try each(slots) { s in
            let r = Warmup.slots(try effective(s.1), learned: s.2, now: s.3, cal: cal)
            return ["name": s.0, "warmup": s.1, "learned": learned(s.2), "now": s.3, "local": r.local.map { ["send": $0.p, "start": $0.s] }, "cloud": r.cloud]
        }

        func sent(_ t: Double, _ trigger: String, _ result: String, resets: Double? = nil, checked: Bool? = nil) -> Obj { ["t": t, "trigger": trigger, "result": result, "resetsAt": opt(resets), "checked": opt(checked)].filter { !($0.value is NSNull) } }
        func state(_ more: Obj = [:]) -> Obj { ["sends": [Any](), "failures": 0, "mismatches": 0].merging(more) { $1 } }
        let windows: [(String, Obj?, Obj)] = [
            ("nothing known", nil, state()), ("open", L(10), state()), ("just past its reset", L(10, in: -59), state()), ("a minute past its reset", L(10, in: -60), state()), ("a session reported none", L(week: 5, session: "s"), state()), ("a session reported none, 5 h ago", L(week: 5, age: 18_060, session: "s"), state()), ("a refresh reported none", L(week: 5), state()), ("no reset time", L(10, in: nil), state()),
            ("our own send says open", nil, state(["sends": [sent(now - 60, "planned", "started", resets: now + 17_000)]])), ("our own send, longer than the sample", L(10), state(["sends": [sent(now - 60, "planned", "open", resets: now + 17_000)]])), ("only the last good send counts", nil, state(["sends": [sent(now - 60, "planned", "started", resets: now + 17_000), sent(now - 30, "manual", "started", resets: now - 100)]])), ("preview", nil, state(["previewUntil": now + 50]))
        ]
        groups["window_state"] = try each(windows) { w in
            let r = Warmup.windowState(try w.1.map { try dec(ProfileLimits.self, $0) }, state: try dec(WarmupState.Profile.self, w.2), now: now, slack: 60)
            let out: Obj
            switch r { case .closed: out = ["is": "closed"]; case .open(let u): out = ["is": "open", "until": u]; case .unknown(let u): out = ["is": "unknown", "until": u] }
            return ["name": w.0, "limits": opt(w.1), "state": w.2, "now": now, "slack": 60, "out": out]
        }

        // Friday; the plan is a send at 07:00 for a start at 09:00.
        struct F { var name: String, warmup: Obj, now: Double, gateway = false, learned: [Int: Warmup.Learned] = [:], change: (inout Warmup.Facts) -> Void = { _ in } }
        let plan = [
            F(name: "due", warmup: fixed, now: at(15, 7)), F(name: "a minute early", warmup: fixed, now: at(15, 6, 59)), F(name: "late, until an hour past the start", warmup: fixed, now: at(15, 9, 59)), F(name: "too late", warmup: fixed, now: at(15, 10)), F(name: "sent already", warmup: fixed, now: at(15, 7, 5)) { $0.state.sends = [.init(t: self.at(15, 7), trigger: "planned", result: "started")] },
            F(name: "sent, but it failed", warmup: fixed, now: at(15, 7, 5)) { $0.state.sends = [.init(t: self.at(15, 7), trigger: "planned", result: "failed")] }, F(name: "off", warmup: ["mode": "fixed", "time": "07:00"], now: at(15, 7)), F(name: "API-key profile", warmup: fixed, now: at(15, 7), gateway: true), F(name: "it paused itself", warmup: fixed, now: at(15, 7)) { $0.state.autoPaused = "a ping ran on extra usage" },
            F(name: "profile paused", warmup: fixed, now: at(15, 7)) { $0.paused = true }, F(name: "weekly limit", warmup: fixed, now: at(15, 7)) { $0.weekly = 97.4 }, F(name: "off for a while", warmup: fixed, now: at(15, 7)) { $0.state.disabledUntil = self.at(15, 12); $0.state.disabledWhy = "not logged in" }, F(name: "off for a while, no reason", warmup: fixed, now: at(15, 7)) { $0.state.disabledUntil = self.at(16, 12) },
            F(name: "window open, then the plan", warmup: fixed, now: at(15, 7)) { $0.window = .open(until: self.at(15, 7, 41)) }, F(name: "window open, nothing after it", warmup: fixed, now: at(15, 11)) { $0.window = .open(until: self.at(15, 13)) }, F(name: "window open, working", warmup: fixed, now: at(15, 11)) { $0.window = .open(until: self.at(15, 13)); $0.active = true },
            F(name: "window not known", warmup: fixed, now: at(15, 7)) { $0.window = .unknown(until: self.at(15, 8)) }, F(name: "a session on it is busy", warmup: fixed, now: at(15, 7)) { $0.busyHere = true }, F(name: "enough for a day", warmup: fixed.merging(["maxPerDay": 1]) { $1 }, now: at(15, 7)) { $0.state.sends = [.init(t: self.at(14, 8), trigger: "manual", result: "started")] },
            F(name: "a failed send without a reply does not count", warmup: fixed.merging(["maxPerDay": 1]) { $1 }, now: at(15, 7)) { $0.state.sends = [.init(t: self.at(14, 8), trigger: "manual", result: "failed")] }, F(name: "after a failure", warmup: fixed, now: at(15, 7)) { $0.state.backoffUntil = self.at(15, 7, 5) }, F(name: "no weekly sample yet", warmup: fixed, now: at(15, 7)) { $0.weekly = nil },
            F(name: "a window reset while working", warmup: fixed, now: at(15, 11)) { $0.active = true }, F(name: "a reset now would cover the plan", warmup: fixed, now: at(15, 2, 1)) { $0.active = true }, F(name: "a reset now ends just before the plan", warmup: fixed, now: at(15, 2)) { $0.active = true }, F(name: "resets not followed", warmup: fixed.merging(["followResets": false]) { $1 }, now: at(15, 11)) { $0.active = true },
            F(name: "unused mornings", warmup: fixed, now: at(15, 7)) { $0.vacation = true }, F(name: "smart, nothing planned", warmup: ["enabled": true], now: at(15, 7)), F(name: "smart, due", warmup: ["enabled": true, "leadMinutes": 45], now: at(15, 8, 15), learned: friday),
            F(name: "only scheduled: nothing sent here", warmup: both.merging(["delivery": "scheduled"]) { $1 }, now: at(15, 7)), F(name: "a reset now would cover the scheduled job", warmup: both.merging(["delivery": "scheduled"]) { $1 }, now: at(15, 1)) { $0.active = true }
        ]
        groups["decide"] = try each(plan) { p in
            let e = try effective(p.warmup)
            var f = Warmup.Facts(now: p.now)
            f.weekly = 10
            (f.local, f.cloud) = Warmup.slots(e, learned: p.learned, now: p.now, cal: cal)
            p.change(&f)
            let window: Obj
            switch f.window { case .closed: window = ["is": "closed"]; case .open(let u): window = ["is": "open", "until": u]; case .unknown(let u): window = ["is": "unknown", "until": u] }
            return ["name": p.name, "warmup": p.warmup, "gateway": p.gateway, "facts": ["now": f.now, "paused": f.paused, "weekly": opt(f.weekly), "park": f.park, "window": window, "busy_here": f.busyHere, "active": f.active, "state": try enc(f.state), "vacation": f.vacation,
                                                                                          "local": f.local.map { ["send": $0.p, "start": $0.s] }, "cloud": f.cloud] as Obj, "out": show(Warmup.decide(e, f, gateway: p.gateway))]
        }

        let two = [sent(at(13, 7), "planned", "started"), sent(at(14, 7), "planned", "open")]
        let vacations: [(String, [Obj], Double?)] = [("two unused mornings", two, at(12, 9)), ("never a prompt", two, nil), ("a prompt between them", two, at(13, 9)), ("one morning", [two[0]], nil), ("the same day", [sent(at(13, 7), "planned", "started"), sent(at(13, 8), "planned", "started")], nil), ("the second one failed", [two[0], sent(at(14, 7), "planned", "failed")], nil), ("sends by hand do not count", [two[0], sent(at(14, 7), "manual", "started")], nil)]
        groups["vacation"] = try each(vacations) { v in let s = state(["sends": v.1]); return ["name": v.0, "state": s, "last_prompt": opt(v.2), "out": Warmup.vacation(try dec(WarmupState.Profile.self, s), lastPrompt: v.2, cal: cal)] }
        let started = state(["sends": [sent(now - 900, "planned", "started", resets: now + 17_100)]])
        let checks: [(String, Obj, Obj?)] = [("the same window", started, L(5, in: 17_100, session: "s")), ("two minutes off is the same", started, L(5, in: 17_220, session: "s")), ("another window", started, L(5, in: 17_221, session: "s")), ("another window for the second time", started.merging(["mismatches": 1]) { $1 }, L(5, in: 9000, session: "s")), ("no session's sample", started, L(5, in: 9000)),
                                                ("too soon after the send", started, L(5, in: 9000, age: 301, session: "s")), ("no 5-hour window in it", started, L(week: 5, session: "s")), ("checked already", state(["sends": [sent(now - 900, "planned", "started", resets: now + 17_100, checked: true)]]), L(5, in: 9000, session: "s")), ("nothing sent", state(), L(5, session: "s")), ("no sample", started, nil)]
        groups["self_check"] = try each(checks) { c in
            var s = try dec(WarmupState.Profile.self, c.1)
            let why = Warmup.selfCheck(&s, sample: try c.2.map { try dec(ProfileLimits.self, $0) })
            return ["name": c.0, "state": c.1, "limits": opt(c.2), "out": opt(why), "state_after": try enc(s)]
        }

        let replies = [
            Output(name: "started", lines: [rate("allowed"), success]), Output(name: "started, at the early edge", lines: [rate("allowed", in: 16_200), success]), Output(name: "open already", lines: [rate("allowed", in: 16_199), success]), Output(name: "started, at the late edge", lines: [rate("allowed", in: 18_060), success]), Output(name: "later than a window can be", lines: [rate("allowed", in: 18_061), success]),
            Output(name: "extra usage", lines: [rate("allowed", more: ",\"isUsingOverage\":true"), success]), Output(name: "refused", lines: [rate("rejected", type: "seven_day")]), Output(name: "not logged in", lines: [failed("Not logged in")], exit: 1), Output(name: "no usage in it", lines: [success], exit: 3), Output(name: "no 5-hour window in it", lines: [rate("allowed", five: nil), success]),
            Output(name: "the run failed", lines: [rate("allowed"), failed("overloaded")], exit: 1), Output(name: "no answer", lines: [rate("allowed")], exit: 143)
        ]
        groups["verify"] = try each(replies) { o in
            let (rec, text) = Warmup.verify(attempt(o), rec: WarmupState.Send(t: now, trigger: "planned", result: "failed"), now: now)
            return ["name": o.name, "lines": o.lines, "exit": o.exit, "now": now, "out": try enc(rec), "text": text]
        }
        let job = at(15, 2)
        let scheds: [(String, [Double], Obj?)] = [("it began the window", [job], L(5, in: job + 18_000 - now)), ("ten minutes off is the same", [job], L(5, in: job + 18_600 - now)), ("another window", [job], L(5, in: job + 18_601 - now)), ("no sample", [job], nil), ("sample from before", [job], L(5, age: 7200)), ("no job in the last day", [job - 86_400], L(5)), ("not yet", [now + 60], L(5)), ("the last one counts", [at(14, 5), job], L(5, in: 60))]
        groups["scheduled_check"] = try each(scheds) { ["name": $0.0, "cloud": $0.1, "limits": opt($0.2), "now": now, "out": opt(Warmup.scheduledCheck(cloud: $0.1, sample: try $0.2.map { try dec(ProfileLimits.self, $0) }, now: now))] }

        // The whole answer from the files of the state folder, at 06:45 on Friday.
        let early = at(15, 6, 45), d = early - now
        let conf: Obj = ["warmup": fixed, "profiles": [P("a"), P("b", ["warmup": ["enabled": false, "cloudJobId": "trig_1", "scheduledTime": "05:00"] as Obj]), P("c", ["warmup": ["delivery": "both", "scheduledTime": "05:00"]]), G("k"), P("d", ["warmup": ["keepAwake": false]]), P("e", ["pausedUntil": now + 90_000])]]
        let files: [String: String] = try ["state/config.json": Self.text(conf), "state/profiles/a.limits.json": Self.text(L(5, week: 5, in: -100)), "state/profiles/c.limits.json": Self.text(L(5, week: 5, in: d + 900, age: -d)), "state/profiles/d.limits.json": Self.text(L(5, week: 5, in: -100)),
                                           "state/warmup.json": Self.text(["profiles": ["a": state(["sends": [sent(at(14, 7), "planned", "started", resets: at(14, 12))]])], "since": at(1, 0)] as Obj), "state/warmup-starts.jsonl": "{\"t\":\(Int(at(14, 9)))}\nx\n{\"t\":\(Int(at(7, 9)))}\n"]
        let box = Sandbox()
        put(files, box)
        let ctx = Warmup.Context.load(box.env(), now: early, cal: cal)
        groups["rows"] = [["name": "from files", "files": files, "now": early, "slack": box.env().resetSlack, "rows": try ctx.config.profiles.map { try enc(Warmup.row(ctx, $0)) }, "awake_until": opt(Warmup.awakeUntil(ctx)), "probed": Warmup.gateProbes(ctx.config.profiles, env: box.env(), now: early, cal: cal).map(\.name)]]
        try check("warmup.json", groups)
    }

    func testCloudJob() throws {
        var groups: Groups = [:]
        let crons: [(String, Int, [Int]?)] = [("every day", 390, nil), ("some days, sorted, once each", 5, [7, 1, 1]), ("no day", 0, [])]
        groups["cron"] = each(crons) { ["name": $0.0, "minutes": $0.1, "days": opt($0.2), "zone": "Europe/Rome", "out": CloudJob.cron(minutes: $0.1, days: $0.2, tz: "Europe/Rome")] }
        let p = Profile(name: "a", dir: "/p/a", exportConfigDir: true)
        // The id in the body is new each time.
        let body = CloudJob.createBody(cron: "0 6 * * *").replacingOccurrences(of: #""uuid":"[0-9a-f-]{36}""#, with: #""uuid":"@UUID@""#, options: .regularExpression)
        groups["texts"] = [["name": "body", "cron": "0 6 * * *", "out": parsed(body)], ["name": "create", "profile": "a", "body": "{}", "out": CloudJob.createPrompt(p, body: "{}")], ["name": "intro of off", "profile": "a", "out": CloudJob.intro(p, "off")], ["name": "address", "id": "trig_1", "out": CloudJob.url("trig_1")]]
        let jobs: [(String, Obj)] = [("wrapped", ["trigger": ["id": "trig_1", "name": "n", "cron_expression": "0 6 * * *", "enabled": true, "next_run_at": "2027-01-16T06:00:00Z"] as Obj]), ("bare", ["id": "trig_Ab9"]), ("id of another kind", ["id": "job_1"]), ("id with a sign", ["id": "trig_a-b"]), ("id and a new line", ["id": "trig_a\n"]), ("no id", ["name": "n"]), ("wrong types", ["id": "trig_1", "enabled": "yes", "name": 5])]
        groups["trigger"] = each(jobs) { j in ["name": j.0, "in": j.1, "out": opt(CloudJob.trigger(j.1).map { ["id": $0.id, "name": opt($0.name), "cron": opt($0.cron), "enabled": opt($0.enabled), "next_run_at": opt($0.nextRunAt)] as Obj })] }
        func call(_ action: String, _ id: String? = nil) -> OneShot.Attempt.RemoteCall { .init(id: "x", action: action, triggerID: id) }
        let calls: [(String, [OneShot.Attempt.RemoteCall])] = [("none", []), ("only the one asked for", [call("create"), call("create")]), ("others", [call("create"), call("delete", "trig_1"), call("")])]
        groups["unexpected"] = each(calls) { c in
            var a = OneShot.Attempt()
            a.remote = c.1
            return ["name": c.0, "calls": c.1.map { ["action": $0.action, "trigger_id": opt($0.triggerID)] as Obj }, "asked_for": "create", "profile": "a", "out": opt(CloudJob.unexpected(a) { $0.action == "create" }), "refused": refusal { try CloudJob.checkUnexpected(a, p) { $0.action == "create" } }]
        }
        groups["ok"] = each([199, 200, 299, 300, 404]) { var c = call("create"); c.status = $0; return ["name": "\($0)", "status": $0, "out": CloudJob.ok(c)] } + [["name": "no status", "status": NSNull(), "out": CloudJob.ok(call("create"))]]
        let whys = [Output(name: "its words", lines: [failed(" NO_ENVIRONMENT ")]), Output(name: "login", lines: [failed("Not logged in")]), Output(name: "error text", lines: [], stderr: "boom\n", exit: 1), Output(name: "nothing said", lines: [], exit: 9), Output(name: "300 characters at most", lines: [failed(String(repeating: "x", count: 301))])]
        groups["why"] = each(whys) { ["name": $0.name, "lines": $0.lines, "stderr": $0.stderr, "exit": $0.exit, "out": CloudJob.why(attempt($0))] }
        try check("cloud_job.json", groups)
    }

    // MARK: alerts.json

    func testAlerts() throws {
        var groups: Groups = [:]
        let rules: [(String, Obj, String, AlertKind)] = [("defaults: no room", [:], "a", .noRoom), ("defaults: moved", [:], "a", .switched), ("own rule", ["a": ["switch": ["mac": true, "ntfy": true]]], "a", .switched), ("every profile's rule", ["*": ["switch": ["mac": true, "activeOnly": false]]], "a", .switched), ("own over every, field by field", ["*": ["paid": ["mac": false, "ntfy": true]], "a": ["paid": ["mac": true]]], "a", .paid)]
        groups["effective"] = try each(rules) { r in let e = try dec(AlertSettings.self, ["rules": r.1]).effective(r.2, r.3); return ["name": r.0, "alerts": ["rules": r.1] as Obj, "profile": r.2, "kind": r.3.rawValue, "out": ["mac": e.mac, "ntfy": e.ntfy, "active_only": e.activeOnly] as Obj] }
        let sets: [(String, String, Obj)] = [("one profile", "b", ["mac": true]), ("every profile clears the same field", "*", ["mac": false]), ("two fields", "a", ["ntfy": false, "activeOnly": false])]
        let before: Obj = ["rules": ["a": ["switch": ["mac": true, "ntfy": true], "paid": ["mac": true]]]]
        groups["set"] = try each(sets) { s in
            var a = try dec(AlertSettings.self, before)
            a.set(s.1, .switched, mac: s.2["mac"] as? Bool, ntfy: s.2["ntfy"] as? Bool, activeOnly: s.2["activeOnly"] as? Bool)
            return ["name": s.0, "alerts": before, "profile": s.1, "kind": "switch", "set": s.2, "out": try enc(a)]
        }
        let topics = ["https://ntfy.sh/abc", "https://ntfy.example.com:8080/base/abc", "https://ntfy.sh", "https://ntfy.sh/", "https://ntfy.sh/a.b", "ntfy.sh/abc", " https://ntfy.sh/abc?x=1#y ", "https://ntfy.sh//abc/"]
        groups["topic_url"] = each(topics) { let r = Alerts.splitTopicURL($0); return ["name": $0, "server": opt(r?.0.absoluteString), "topic": opt(r?.1)] }
        groups["valid_topic"] = each(["abc_D-9", "", "a b", "a.b", "\u{E9}", String(repeating: "x", count: 64), String(repeating: "x", count: 65)]) { ["name": "\"\($0)\"", "in": $0, "out": Alerts.validTopic($0)] }

        // What the engine tells, one call after the other at `now` + `after`: an event, or a new usage sample of a profile.
        struct Tell { var after: Double = 0, event: Obj?, usage: String?, limits: [String: Obj] = [:] }
        let on: Obj = ["mac": true], all: Obj = ["*": ["switch": on, "no-room": on, "usage-warning": on, "usage-critical": on, "paid": on, "warmup": on, "guard": on, "memory": on]]
        func moved(_ trigger: String, from: String = "a", to: String = "b", source: String = "engine", type: String = "switch") -> Obj { ["v": 1, "ts": "2027-01-15T03:00:00-05:00", "type": type, "session": "S", "from": from, "to": to, "trigger": trigger, "source": source] }
        func other(_ type: String, _ more: Obj = [:]) -> Obj { ["v": 1, "ts": "2027-01-15T03:00:00-05:00", "type": type].merging(more) { $1 } }
        let record = #"{"session":"S","resume":"S","pid":@PID@,"child":1,"profile":"a","cwd":"/w/app","started":"2027-01-15T03:00:00-05:00"}"#
        let tells: [(String, Obj, [String: String], [Tell])] = [
            ("moves off a full profile, then quiet", all, [:], [Tell(event: moved("limit_stop"), limits: ["a": L(100)]), Tell(after: 7199, event: moved("limit_stop")), Tell(after: 7201, event: moved("auto"))]),
            ("why it moved", all, [:], [Tell(event: moved("login_stop")), Tell(event: moved("paused", from: "b", to: "a")), Tell(after: 3601, event: moved("auto"), limits: ["a": L(90.5, in: 90_000)]), Tell(after: 3601, event: moved("limit", from: "b", to: "a", type: "run"))]),
            ("moves the user asked for are no news", all, [:], [Tell(event: moved("confirm")), Tell(event: moved("auto", source: "cli")), Tell(event: moved("auto", to: "a")), Tell(event: moved("now", source: "menu"))]),
            ("onto an API key: money, also when asked for", all, [:], [Tell(event: moved("confirm", to: "k", source: "cli")), Tell(after: 599, event: moved("auto", to: "k")), Tell(after: 601, event: moved("auto", from: "b", to: "k"))]),
            ("extra usage", all, [:], [Tell(event: other("extra", ["from": "a", "to": "a"]), limits: ["a": L(100)]), Tell(after: 60, event: other("extra", ["from": "a"])), Tell(after: 60, event: other("extra", ["from": "b"]))]),
            ("no room", all, [:], [Tell(event: other("park", ["from": "a", "detail": "waiting for a reset"]), limits: ["a": L(98), "b": L(99, in: 3600)]), Tell(after: 3599, event: other("park", ["from": "b"])), Tell(after: 3601, event: other("park"))]),
            ("stuck and memory", all, [:], [Tell(event: other("guard_giveup", ["session": "S", "cwd": "/w/app", "from": "a"])), Tell(event: other("guard_giveup", ["session": "S"])), Tell(event: other("memory", ["session": "S", "cwd": "/w/app", "from": "a", "detail": "7.8 GB"])), Tell(event: other("memory"))]),
            ("other events tell nothing", all, [:], [Tell(event: other("limit", ["from": "a"])), Tell(event: other("queued", ["from": "a", "to": "b"]))]),
            ("usage passes the thresholds, a session runs there", all, ["state/sessions/S.json": record], [Tell(usage: "a", limits: ["a": L(84.9)]), Tell(usage: "a", limits: ["a": L(85)]), Tell(usage: "a", limits: ["a": L(90)]), Tell(usage: "a", limits: ["a": L(97, in: 7260)]), Tell(usage: "a", limits: ["a": L(97, in: 7400)])]),
            ("a critical one also covers the warning", all, ["state/sessions/S.json": record], [Tell(usage: "a", limits: ["a": L(99, week: 86)]), Tell(usage: "a")]), ("usage without a reset time: quiet for an hour", all, ["state/sessions/S.json": record], [Tell(usage: "a", limits: ["a": L(90, in: nil)]), Tell(after: 3599, usage: "a"), Tell(after: 3601, usage: "a")]),
            ("usage, no session there", all, [:], [Tell(usage: "a", limits: ["a": L(99)])]), ("usage, no session needed", ["a": ["usage-critical": ["mac": true, "activeOnly": false]]], [:], [Tell(usage: "a", limits: ["a": L(99)])]), ("usage of an API key", all, [:], [Tell(usage: "k", limits: ["k": L(99)]), Tell(usage: "gone")]),
            ("only the defaults", [:], ["state/sessions/S.json": record], [Tell(event: moved("limit_stop")), Tell(event: moved("auto", to: "k")), Tell(event: other("park")), Tell(usage: "a", limits: ["a": L(99)])]), ("switched off", ["*": ["no-room": ["mac": false]]], [:], [Tell(event: other("park"))])
        ]
        groups["tell"] = try each(tells) { t in
            let box = Sandbox()
            let config: Obj = ["profiles": [P("a", ["label": "Main"]), P("b"), G("k")], "alerts": ["rules": t.1] as Obj]
            let files = try t.2.merging(["state/config.json": Self.text(config)]) { a, _ in a }
            put(files, box)
            var count = 0
            let calls: [Obj] = try t.3.map { c in
                let t0 = FileIO.now()
                for (p, l) in c.limits { try FileIO.write(Self.text(l), to: box.env().paths.limits(p)) }
                if let e = c.event { Alerts.event(try dec(HopperEvent.self, e), env: box.env(), now: now + c.after) } else { Alerts.usage(c.usage!, env: box.env(), now: now + c.after) }
                let after = stateFiles(box, since: t0), alerts = after["state/alerts.jsonl"] as? [Any] ?? []
                defer { count = alerts.count }
                return ["now": now + c.after, "event": opt(c.event), "usage": opt(c.usage), "limits": c.limits, "new_alerts": Array(alerts.dropFirst(count)), "memory": opt(after["state/alerts-memory.json"])]
            }
            return ["name": t.0, "files": files, "calls": calls]
        }
        try check("alerts.json", groups)
    }

    // MARK: snapshot.json

    func testSnapshot() throws {
        var groups: Groups = [:]
        func session(_ id: String, on p: String, _ more: Obj = [:]) -> Obj { ["record": ["session": id, "resume": id, "pid": 1, "child": 2, "profile": p, "cwd": "/w", "started": "t"] as Obj, "busy": false, "held": false].merging(more) { $1 } }
        func ask(_ from: String, _ to: String?, _ reason: String, _ percent: Double?, dismissed: Bool = false) -> Obj { ["from": from, "to": opt(to), "reason": reason, "percent": opt(percent), "dismissed": dismissed].filter { !($0.value is NSNull) } }
        let move: Obj = ["to": "b", "trigger": "confirm", "source": "cli"]
        let snapshots: [(String, Obj)] = [
            ("nothing", ["sessions": [Any](), "limits": Obj()]),
            ("one question per profile, reason and target", ["sessions": [session("1", on: "a", ["suggestion": ask("a", "b", "threshold", 90)]), session("2", on: "a", ["suggestion": ask("a", "b", "threshold", 95)]), session("3", on: "a", ["suggestion": ask("a", nil, "limit", nil)]), session("4", on: "b", ["suggestion": ask("b", "a", "threshold", 88)]),
                                                                          session("5", on: "a", ["suggestion": ask("a", "b", "threshold", 99, dismissed: true)]), session("6", on: "a", ["suggestion": ask("a", "b", "threshold", 99), "pending": move])], "limits": ["a": L(95), "b": L(88, week: 91), "c": L(99)]]),
            ("the fullest profile has no sample", ["sessions": [session("1", on: "x")], "limits": ["a": L(95)]])
        ]
        groups["questions"] = try each(snapshots) { s in
            let input: Obj = ["config": ["profiles": [P("a"), P("b")]], "events": [Any](), "now": now].merging(s.1) { $1 }
            let snap = try dec(HopperSnapshot.self, input)
            return ["name": s.0, "snapshot": input, "worst_live_percent": opt(snap.worstLivePercent), "needs_attention": snap.needsAttention.map(\.id),
                    "groups": try snap.attentionGroups.map { ["id": $0.id, "suggestion": try enc($0.suggestion), "sessions": $0.sessions.map(\.id)] as Obj }, "on_a": snap.sessions(on: "a").map(\.id)]
        }

        let b = ask("a", "b", "threshold", 90), c = ask("a", "c", "threshold", 90)
        let plans: [(String, Obj?, Obj?)] = [("nothing, nothing", nil, nil), ("a new one", nil, b), ("the same", b, ask("a", "b", "threshold", 95)), ("the same, put away", ask("a", "b", "threshold", 90, dismissed: true), b), ("another target", b, c), ("another target, put away", ask("a", "b", "threshold", 90, dismissed: true), c), ("another reason", b, ask("a", "b", "better", 90)),
                                             ("no longer", b, nil), ("a limit's own stays", ask("a", "b", "limit", 100), nil), ("a login's own stays", ask("a", nil, "login", nil), c), ("put away without a target covers all", ask("a", nil, "threshold", nil, dismissed: true), c), ("put away without a target, no longer", ask("a", nil, "threshold", nil, dismissed: true), nil)]
        groups["suggestion_plan"] = try each(plans) { p in
            let out: Obj
            switch Suggestion.plan(old: try p.1.map { try dec(Suggestion.self, $0) }, new: try p.2.map { try dec(Suggestion.self, $0) }) { case .keep: out = ["do": "keep"]; case .remove: out = ["do": "remove"]; case .write(let s): out = ["do": "write", "suggestion": try enc(s)] }
            return ["name": p.0, "old": opt(p.1), "new": opt(p.2), "out": out]
        }

        // `status --json`, read from files.
        let box = Sandbox()
        func rec(_ id: String, _ pid: String, _ started: String, resume: String? = nil) -> String { "{\"session\":\"\(id)\",\"resume\":\"\(resume ?? id)\",\"pid\":\(pid),\"child\":1,\"profile\":\"a\",\"cwd\":\"/w/app\",\"started\":\"\(started)\"}" }
        let files: [String: String] = try [
            "state/config.json": #"{"profiles":[{"name":"a","dir":"@ROOT@/home/.claude-a","exportConfigDir":true},{"name":"b","dir":"@ROOT@/home/.claude","exportConfigDir":false},{"name":"k","dir":"@ROOT@/home/.claude-k","exportConfigDir":true,"kind":"anthropic"}]}"#,
            "home/.claude-a/.claude.json": #"{"oauthAccount":{"emailAddress":"a@example.com"}}"#, "home/.claude.json": #"{"oauthAccount":{"emailAddress":"b@example.com"}}"#, "home/.claude-k/.claude.json": #"{"oauthAccount":{"emailAddress":"k@example.com"}}"#,
            "home/.claude-a/projects/-w-app/late.jsonl": "{\"customTitle\":\"After clear\"}\n", "state/profiles/a.limits.json": Self.text(L(50)), "state/profiles/b.signed-out": "", "state/profiles/k.signed-out": "",
            "state/events.jsonl": (1...7).map { "{\"v\":1,\"ts\":\"2027-01-15T03:00:0\($0)-05:00\",\"type\":\"switch\",\"later\":1}\n" }.joined() + "{\"v\":1\n",
            "state/sessions/one.json": rec("one", "@PID@", "2027-01-15T02:00:00-05:00"), "state/sessions/one.current": "late", "state/sessions/one.busy": "", "state/sessions/one.pending": #"{"to":"-","trigger":"auto","source":"engine"}"#, "state/sessions/one.jobs": "x\n",
            "state/sessions/two.json": rec("two", "@PID@", "2027-01-15T01:00:00-05:00", resume: "other"), "state/sessions/two.hold": "", "state/sessions/two.jobs": "x\n", "state/sessions/two.waiting": "1800003600.0", "state/sessions/two.stalled": "1799999000.5 did not come up", "state/sessions/two.guard": #"{"state":"armed","off":false,"nudges":1,"relaunched":false,"since":5}"#,
            "state/sessions/three.json": rec("three", "@PID@", "2027-01-15T01:30:00-05:00"), "state/sessions/three.pending": #"{"to":"b","trigger":"confirm","source":"menu"}"#, "state/sessions/three.jobs": "x\n", "state/sessions/three.suggest": #"{"from":"a","to":"b","percent":90,"reason":"threshold","dismissed":false}"#,
            "state/sessions/dead.json": rec("dead", "0", "2027-01-15T00:00:00-05:00"), "state/sessions/bad.json": "{"
        ]
        let t0 = FileIO.now()
        put(files, box)
        groups["load"] = [["name": "from files", "files": files, "events": 5, "out": unroot(settled(try enc(HopperSnapshot.load(box.env().paths, home: box.home)), since: t0), box)]]
        try check("snapshot.json", groups)
    }
}
#endif
