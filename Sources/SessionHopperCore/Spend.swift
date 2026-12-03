import Foundation

/// Spend of API-key profiles, decoded and priced here; the app does the (opt-in) requests.
/// - Anthropic API: last 30 days per Console key, read with an org Admin key (`sk-ant-admin…`). Before the split
///   (yesterday's UTC midnight, or the cost report's `data_refreshed_at` when earlier) the actual cost from
///   `GET /v1/organizations/analytics/cost`; from the split on an estimate, hourly tokens from
///   `GET /v1/organizations/usage_report/messages` priced with `AnthropicPricing`. The cost report fills recent
///   hours late even behind its refresh mark, so only whole days that ended over 24 h ago count as actual.
///   The profile's key is found in `GET /v1/organizations/api_keys` by its masked hint.
/// - OpenRouter: `GET /api/v1/key` with the profile's own key: spend today and this month (UTC).
public enum Spend {
    /// Usage buckets land hourly, ~30 min late: polling more often only spends rate limit.
    public static let pollInterval: Double = 15 * 60
    /// The Admin key's Keychain item (its own service, so it can never collide with a profile name).
    public static let adminService = "agents-session-hopper-anthropic-admin"
    public static let adminAccount = "admin"

    #if os(macOS)
    /// The stored Admin key, or nil. Read through `security`, like profile keys.
    public static func adminKey() -> String? {
        let r = Shell.run("/usr/bin/security", ["find-generic-password", "-s", adminService, "-a", adminAccount, "-w"], timeout: 10)
        let k = r.stdout.trimmingCharacters(in: .whitespacesAndNewlines)
        return r.status == 0 && !k.isEmpty ? k : nil
    }

    /// Stores the Admin key (never on a command line: `security -i` reads stdin).
    public static func storeAdminKey(_ key: String) throws {
        let k = key.trimmingCharacters(in: .whitespacesAndNewlines)
        guard k.hasPrefix("sk-ant-admin"), k.count <= 512, k.allSatisfy({ $0.isASCII && ($0.isLetter || $0.isNumber || "-_".contains($0)) }) else {
            throw HopperError("that is not an Anthropic Admin key (it starts with sk-ant-admin)")
        }
        let r = Shell.run("/usr/bin/security", ["-i"], stdin: Data("add-generic-password -U -s \(adminService) -a \(adminAccount) -w \(k)\n".utf8), timeout: 15)
        guard r.status == 0 else { throw HopperError("could not write the Keychain item (security exit \(r.status))") }
    }

    public static func deleteAdminKey() {
        _ = Shell.run("/usr/bin/security", ["delete-generic-password", "-s", adminService, "-a", adminAccount], timeout: 15)
    }
    #endif

    /// A gateway row's amount (trailing, where Claude rows show their usage) and the period it covers (caption).
    public struct Line: Equatable, Sendable {
        public let amount: String
        public let period: String
    }
    public static func anthropicLine(_ usd: Double) -> Line { Line(amount: usdText(usd), period: "last 30 days") }
    public static func openRouterLine(day: Double, month: Double) -> Line { Line(amount: usdText(month), period: "this month · \(usdText(day)) today") }

    public static func usdText(_ usd: Double) -> String {
        let f = NumberFormatter()
        f.numberStyle = .currency
        f.currencyCode = "USD"
        f.locale = Locale(identifier: "en_US")
        return f.string(from: NSNumber(value: usd)) ?? String(format: "$%.2f", usd)
    }

    /// The Console key id whose masked hint ("sk-ant-api03-abc...wxyz") fits `key`; nil unless exactly one does.
    public static func keyID(for key: String, in keys: [(id: String, hint: String?)]) -> String? {
        let hits = keys.filter { k in
            guard let hint = k.hint, let dots = hint.range(of: "...") else { return false }
            let head = hint[..<dots.lowerBound], tail = hint[dots.upperBound...]
            return !head.isEmpty && !tail.isEmpty && key.count > hint.count - 3 && key.hasPrefix(head) && key.hasSuffix(tail)
        }
        return hits.count == 1 ? hits[0].id : nil
    }

    // MARK: Anthropic window

    public static func windowStart(now: Date) -> Date { dayStart(now).addingTimeInterval(-30 * 86400) }

    /// Yesterday's UTC midnight, or the refresh mark (rounded down to the hour) when earlier, kept inside the window;
    /// no mark (nothing landed yet) means the whole window is estimated.
    public static func split(refreshedAt: Date?, windowStart: Date, now: Date) -> Date {
        guard let refreshedAt else { return windowStart }
        let hour = Date(timeIntervalSince1970: (min(refreshedAt, now).timeIntervalSince1970 / 3600).rounded(.down) * 3600)
        return max(min(hour, dayStart(now).addingTimeInterval(-86400)), windowStart)
    }

    static func dayStart(_ now: Date) -> Date {
        var c = Calendar(identifier: .gregorian)
        c.timeZone = TimeZone(identifier: "UTC")!
        return c.startOfDay(for: now)
    }

    // MARK: Decoding (Anthropic Admin API)

    public struct Page { public var rows: [(key: String?, usd: Double)]; public var hasMore: Bool; public var next: String?; public var refreshedAt: Date? }

    /// Cost report: `cost.amount` is a decimal string in cents; empty `data` with `data_refreshed_at: null` = nothing landed yet.
    public static func decodeCost(_ data: Data) throws -> Page {
        let root = try object(data, "cost report")
        let rows = (root["data"] as? [[String: Any]] ?? []).compactMap { row -> (key: String?, usd: Double)? in
            guard let cost = row["cost"] as? [String: Any],
                  let cents = (cost["amount"] as? String).flatMap(Double.init) ?? (cost["amount"] as? NSNumber)?.doubleValue else { return nil }
            return ((row["group"] as? [String: Any])?["api_key_id"] as? String, cents / 100)
        }
        return Page(rows: rows, hasMore: root["has_more"] as? Bool ?? false, next: root["next_page"] as? String,
                    refreshedAt: (root["data_refreshed_at"] as? String).flatMap(parseDate))
    }

    /// Usage report: `data[]` hourly buckets, each with `results[]` token counts per api_key_id/model/speed, priced here.
    public static func decodeUsage(_ data: Data) throws -> Page {
        let root = try object(data, "usage report")
        var rows: [(key: String?, usd: Double)] = []
        for bucket in root["data"] as? [[String: Any]] ?? [] {
            for r in bucket["results"] as? [[String: Any]] ?? [] {
                func n(_ v: Any?) -> Double { (v as? NSNumber)?.doubleValue ?? 0 }
                let cache = r["cache_creation"] as? [String: Any] ?? [:]
                let t = AnthropicPricing.Tokens(input: n(r["uncached_input_tokens"]), output: n(r["output_tokens"]),
                                                cacheRead: n(r["cache_read_input_tokens"]),
                                                cacheWrite5m: n(cache["ephemeral_5m_input_tokens"]),
                                                cacheWrite1h: n(cache["ephemeral_1h_input_tokens"]))
                rows.append((r["api_key_id"] as? String,
                             AnthropicPricing.usd(t, model: r["model"] as? String ?? "", fast: (r["speed"] as? String) == "fast")))
            }
        }
        return Page(rows: rows, hasMore: root["has_more"] as? Bool ?? false, next: root["next_page"] as? String, refreshedAt: nil)
    }

    /// Console keys: id and masked hint; `next` = `last_id` for `after_id` paging.
    public static func decodeKeys(_ data: Data) throws -> (keys: [(id: String, hint: String?)], hasMore: Bool, next: String?) {
        let root = try object(data, "api_keys")
        let keys = (root["data"] as? [[String: Any]] ?? []).compactMap { k -> (id: String, hint: String?)? in
            (k["id"] as? String).map { ($0, k["partial_key_hint"] as? String) }
        }
        return (keys, root["has_more"] as? Bool ?? false, root["last_id"] as? String)
    }

    // MARK: Decoding (OpenRouter)

    /// `GET /api/v1/key`: `data.usage_daily` / `usage_monthly`, USD, UTC day and month.
    public static func decodeOpenRouterKey(_ data: Data) throws -> (day: Double, month: Double) {
        guard let d = try object(data, "OpenRouter key")["data"] as? [String: Any],
              let day = (d["usage_daily"] as? NSNumber)?.doubleValue, let month = (d["usage_monthly"] as? NSNumber)?.doubleValue
        else { throw HopperError("OpenRouter key: no usage in the reply") }
        return (day, month)
    }

    private static func object(_ data: Data, _ what: String) throws -> [String: Any] {
        guard let root = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else { throw HopperError("\(what): not a JSON object") }
        return root
    }

    public static func iso(_ d: Date) -> String {
        let f = ISO8601DateFormatter()
        f.formatOptions = [.withInternetDateTime]
        return f.string(from: d)
    }

    static func parseDate(_ s: String) -> Date? {
        let f = ISO8601DateFormatter()
        f.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        if let d = f.date(from: s) { return d }
        f.formatOptions = [.withInternetDateTime]
        return f.date(from: s)
    }
}

/// List prices (USD per million tokens) for the recent hours the cost report doesn't have yet. Source: Anthropic's
/// model table, 2026-11 (same table as Agents Monitor). An estimate: discounts, credits and web-search fees are not
/// applied, and an unknown model is priced like Opus 4.x.
/// shortcut: Haiku 5.5's long-prompt rate (>100K: $0.50/$2.50) and Batch discounts are not applied; upgrade if those show up.
public enum AnthropicPricing {
    public struct Tokens { var input, output, cacheRead, cacheWrite5m, cacheWrite1h: Double }
    struct Rate { let input, output, cacheRead: Double }

    /// Longest prefix first: `claude-opus-5-5` before `claude-opus-`.
    static let rates: [(prefix: String, rate: Rate)] = [
        ("claude-fable-5-2", Rate(input: 8, output: 40, cacheRead: 0.20)),
        ("claude-mythos-5-2", Rate(input: 8, output: 40, cacheRead: 0.20)),
        ("claude-fable-5-1", Rate(input: 10, output: 50, cacheRead: 0.25)),
        ("claude-mythos-5-1", Rate(input: 10, output: 50, cacheRead: 0.25)),
        ("claude-fable-5", Rate(input: 10, output: 50, cacheRead: 1.00)),
        ("claude-mythos-5", Rate(input: 10, output: 50, cacheRead: 1.00)),
        ("claude-opus-5-5", Rate(input: 4, output: 20, cacheRead: 0.20)),
        ("claude-opus-", Rate(input: 5, output: 25, cacheRead: 0.50)),
        ("claude-sonnet-5-5", Rate(input: 2, output: 10, cacheRead: 0.10)),
        ("claude-sonnet-5", Rate(input: 2, output: 10, cacheRead: 0.20)),
        ("claude-sonnet-4", Rate(input: 3, output: 15, cacheRead: 0.30)),
        ("claude-haiku-5-5", Rate(input: 0.10, output: 0.50, cacheRead: 0.01)),
        ("claude-haiku-4", Rate(input: 1, output: 5, cacheRead: 0.10)),
    ]
    static let fallback = Rate(input: 5, output: 25, cacheRead: 0.50)

    /// Cache writes: 5-minute 1.25× input, 1-hour 2× input. Fast mode bills 2× on every token type.
    public static func usd(_ t: Tokens, model: String, fast: Bool) -> Double {
        let r = rates.first { model.hasPrefix($0.prefix) }?.rate ?? fallback
        let perM = t.input * r.input + t.output * r.output + t.cacheRead * r.cacheRead
            + t.cacheWrite5m * r.input * 1.25 + t.cacheWrite1h * r.input * 2
        return perM / 1_000_000 * (fast ? 2 : 1)
    }
}
