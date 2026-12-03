import Foundation
import SessionHopperCore

/// The opt-in spend requests (Settings → General → API-Key Spend). Decoding and pricing live in `Spend`.
enum SpendFetch {
    private static let maxPages = 10

    /// Profile name → row text, for every Anthropic API and OpenRouter profile whose spend could be read.
    /// `keep`: profiles that failed for a passing reason (offline, rate limit, server error), which keep their last
    /// number; any other failure (no or rejected key, key not found) drops it. `errors` says why, for Settings.
    static func run(_ profiles: [Profile], env: HopperEnvironment, now: Date = Date()) async -> (texts: [String: Spend.Line], usd: [String: Double], keep: Set<String>, errors: [String]) {
        var texts: [String: Spend.Line] = [:], usd: [String: Double] = [:], keep: Set<String> = [], errors: [String] = []
        func failed(_ ps: [Profile], _ what: String, _ error: Error) {
            errors.append("\(what): " + ((error as? HopperError)?.description ?? error.localizedDescription))
            if error is URLError || (error as? HopperError)?.description.hasPrefix(transient) == true { keep.formUnion(ps.map(\.name)) }
        }
        let anthropic = profiles.filter { $0.kind == Gateway.anthropic }
        if !anthropic.isEmpty {
            if let admin = Spend.adminKey() {
                do {
                    let (perKey, keys) = try await anthropicSpend(admin: admin, now: now)
                    for p in anthropic {
                        guard let key = try? Gateway.key(p, env: env) else { errors.append("\(p.displayName): no key stored"); continue }
                        guard let id = Spend.keyID(for: key, in: keys) else { errors.append("\(p.displayName): key not found in this Admin key's organization"); continue }
                        texts[p.name] = Spend.anthropicLine(perKey[id] ?? 0)
                        usd[p.name] = perKey[id] ?? 0
                    }
                } catch { failed(anthropic, "Anthropic", error) }
            } else {
                errors.append("Anthropic API profiles need an Admin key")
            }
        }
        // An OpenRouter profile pointed at another host (hand-edited baseURL): its key never goes to openrouter.ai.
        for p in profiles where p.kind == Gateway.openRouter && p.baseURL == nil {
            do {
                let key = try Gateway.key(p, env: env)
                let u = try Spend.decodeOpenRouterKey(try await get(URL(string: Gateway.openRouterURL + "/v1/key")!, query: [],
                                                                    headers: ["Authorization": "Bearer \(key)"]))
                texts[p.name] = Spend.openRouterLine(day: u.day, month: u.month)
                usd[p.name] = u.month
            } catch { failed([p], p.displayName, error) }
        }
        return (texts, usd, keep, errors)
    }

    /// Prefix of errors worth riding out with the last number.
    private static let transient = "try again later"

    /// Org-wide spend per key id over the last 30 days, and the key list (id + masked hint) to match against.
    private static func anthropicSpend(admin: String, now: Date) async throws -> ([String: Double], [(id: String, hint: String?)]) {
        let start = Spend.windowStart(now: now)
        func call(_ path: String, _ query: [(String, String)], beta: Bool = false) async throws -> Data {
            var h = ["x-api-key": admin, "anthropic-version": "2026-10-21"]
            if beta { h["anthropic-beta"] = "analytics-usage-cost-2026-08-24" }
            return try await get(URL(string: "https://api.anthropic.com/v1/organizations/" + path)!, query: query, headers: h)
        }
        // 1. Where the cost report's complete data ends (one small request), 2. actual cost before it, 3. estimate after.
        let probe = try Spend.decodeCost(try await call("analytics/cost", [("starting_at", Spend.iso(start)), ("limit", "1")], beta: true))
        let split = Spend.split(refreshedAt: probe.refreshedAt, windowStart: start, now: now)
        var total: [String: Double] = [:]
        func add(_ rows: [(key: String?, usd: Double)]) { for r in rows { if let k = r.key { total[k, default: 0] += r.usd } } }
        if split > start {
            try await pages { page in
                let p = try Spend.decodeCost(try await call("analytics/cost", [("starting_at", Spend.iso(start)), ("ending_at", Spend.iso(split)),
                                                                                ("group_by[]", "api_key_id"), ("limit", "1000")] + (page.map { [("page", $0)] } ?? []), beta: true))
                add(p.rows); return p.hasMore ? p.next : nil
            }
        }
        try await pages { page in
            let p = try Spend.decodeUsage(try await call("usage_report/messages", [("starting_at", Spend.iso(split)), ("bucket_width", "1h"),
                                                                                    ("group_by[]", "api_key_id"), ("group_by[]", "model"), ("group_by[]", "speed"),
                                                                                    ("limit", "168")] + (page.map { [("page", $0)] } ?? [])))
            add(p.rows); return p.hasMore ? p.next : nil
        }
        var keys: [(id: String, hint: String?)] = []
        try await pages { after in
            let p = try Spend.decodeKeys(try await call("api_keys", [("limit", "1000")] + (after.map { [("after_id", $0)] } ?? [])))
            keys += p.keys; return p.hasMore ? p.next : nil
        }
        return (total, keys)
    }

    /// Calls `fetch` with nil, then with each next-page token it returns, until it returns nil.
    private static func pages(_ fetch: (String?) async throws -> String?) async throws {
        var token: String?
        for _ in 0..<maxPages {
            guard let next = try await fetch(token) else { return }
            token = next
        }
        throw HopperError("too many pages")
    }

    /// Keys go only to the hosts named here: a redirect is refused, never followed with the key header.
    private final class NoRedirects: NSObject, URLSessionTaskDelegate {
        func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                        newRequest request: URLRequest) async -> URLRequest? { nil }
    }
    private static let session = URLSession(configuration: .ephemeral, delegate: NoRedirects(), delegateQueue: nil)

    private static func get(_ url: URL, query: [(String, String)], headers: [String: String]) async throws -> Data {
        var comps = URLComponents(url: url, resolvingAgainstBaseURL: false)!
        if !query.isEmpty { comps.queryItems = query.map { URLQueryItem(name: $0.0, value: $0.1) } }
        var request = URLRequest(url: comps.url!, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: 15)
        for (k, v) in headers { request.setValue(v, forHTTPHeaderField: k) }
        request.setValue("application/json", forHTTPHeaderField: "Accept")
        request.setValue("agents-session-hopper", forHTTPHeaderField: "User-Agent")
        let (data, response) = try await session.data(for: request)
        let status = (response as? HTTPURLResponse)?.statusCode ?? 0
        switch status {
        case 200..<300: return data
        case 401, 403: throw HopperError("key rejected (HTTP \(status))")
        case 429, 500...599: throw HopperError("\(transient) (HTTP \(status))")
        default: throw HopperError("HTTP \(status)")
        }
    }
}
