using System.Net;

namespace SessionHopper.App;

/// <param name="Lines">Per profile the amount and its period.</param>
/// <param name="Keep">Profiles that failed for a passing reason (offline, rate limit, server error): they keep their last number. Any other failure drops it.</param>
/// <param name="Errors">Why a profile has no new number, for Settings.</param>
public sealed record SpendResult(Dictionary<string, Spend.Line> Lines, HashSet<string> Keep, List<string> Errors);

/// <summary>The opt-in spend requests (Settings, General, API-Key Spend). Decoding and pricing live in <see cref="Spend"/>.</summary>
internal static class SpendFetch
{
    private const int MaxPages = 10;

    /// <summary>Beginning of errors worth riding out with the last number.</summary>
    private const string Transient = "try again later";

    internal static SpendResult Run(IReadOnlyList<Profile> profiles, HopperEnvironment env, DateTimeOffset now, HttpMessageHandler? handler = null)
    {
        // Keys go only to the hosts named here: a redirect is refused, never followed with the key in its header.
        using var client = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ActivityHeadersPropagator = null })
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
        var result = new SpendResult(new(StringComparer.Ordinal), new(StringComparer.Ordinal), []);
        void Failed(IEnumerable<Profile> who, string what, Exception e)
        {
            // An HTTP exception's own text can hold the address or a header, so it is not shown.
            var offline = e is HttpRequestException or OperationCanceledException;
            var why = offline ? "no answer from the server" : e.Message;
            result.Errors.Add($"{what}: {why}");
            if (offline || why.StartsWith(Transient, StringComparison.Ordinal)) result.Keep.UnionWith(who.Select(p => p.Name));
        }

        var anthropic = profiles.Where(p => p.Kind == Gateway.Anthropic).ToList();
        if (anthropic.Count > 0)
        {
            if (Spend.AdminKey(env.Paths) is { } admin)
            {
                try
                {
                    var (perKey, keys) = AnthropicSpend(client, admin, now);
                    foreach (var p in anthropic)
                    {
                        if (KeyOf(p, env) is not { } key) result.Errors.Add($"{p.DisplayName}: no key stored");
                        else if (Spend.KeyID(key, keys) is not { } id) result.Errors.Add($"{p.DisplayName}: key not found in this Admin key's organization");
                        else result.Lines[p.Name] = Spend.AnthropicLine(perKey.GetValueOrDefault(id));
                    }
                }
                catch (Exception e) when (IsExpected(e)) { Failed(anthropic, "Anthropic", e); }
            }
            else result.Errors.Add("Anthropic API profiles need an Admin key");
        }
        // An OpenRouter profile pointed at another host (hand-edited baseURL): its key never goes to openrouter.ai.
        foreach (var p in profiles.Where(p => p.Kind == Gateway.OpenRouter && p.BaseURL is null))
        {
            try
            {
                var (day, month) = Spend.DecodeOpenRouterKey(Get(client, Gateway.OpenRouterURL + "/v1/key", [], [("Authorization", "Bearer " + Gateway.Key(p, env))]));
                result.Lines[p.Name] = Spend.OpenRouterLine(day, month);
            }
            catch (Exception e) when (IsExpected(e)) { Failed([p], p.DisplayName, e); }
        }
        return result;
    }

    private static bool IsExpected(Exception e) => e is HttpRequestException or OperationCanceledException || FileIO.IsFileError(e);

    private static string? KeyOf(Profile profile, HopperEnvironment env)
    {
        try { return Gateway.Key(profile, env); }
        catch (Exception e) when (FileIO.IsFileError(e)) { return null; }
    }

    /// <summary>Organization-wide spend per key id over the last 30 days, and the key list (id and masked hint) to match against.</summary>
    private static (Dictionary<string, double> PerKey, List<(string Id, string? Hint)> Keys) AnthropicSpend(HttpClient client, string admin, DateTimeOffset now)
    {
        var start = Spend.WindowStart(now);
        byte[] Call(string path, List<(string, string)> query, string? page, string pageName = "page", bool beta = false)
        {
            List<(string, string)> headers = [("x-api-key", admin), ("anthropic-version", "2026-10-21")];
            if (beta) headers.Add(("anthropic-beta", "analytics-usage-cost-2026-08-24"));
            return Get(client, Gateway.AnthropicURL + "/v1/organizations/" + path, page is null ? query : [.. query, (pageName, page)], headers);
        }

        // First where the cost report's complete data ends (one small request), then the actual cost before it, then an estimate after it.
        var probe = Spend.DecodeCost(Call("analytics/cost", [("starting_at", Spend.Iso(start)), ("limit", "1")], null, beta: true));
        var split = Spend.Split(probe.RefreshedAt, start, now);
        var total = new Dictionary<string, double>(StringComparer.Ordinal);
        void Add(Spend.Page page)
        {
            foreach (var (key, usd) in page.Rows)
                if (key is not null) total[key] = total.GetValueOrDefault(key) + usd;
        }
        if (split > start)
            Pages(page =>
            {
                var p = Spend.DecodeCost(Call("analytics/cost",
                    [("starting_at", Spend.Iso(start)), ("ending_at", Spend.Iso(split)), ("group_by[]", "api_key_id"), ("limit", "1000")], page, beta: true));
                Add(p);
                return p.HasMore ? p.Next : null;
            });
        Pages(page =>
        {
            var p = Spend.DecodeUsage(Call("usage_report/messages",
                [("starting_at", Spend.Iso(split)), ("bucket_width", "1h"), ("group_by[]", "api_key_id"), ("group_by[]", "model"), ("group_by[]", "speed"), ("limit", "168")], page));
            Add(p);
            return p.HasMore ? p.Next : null;
        });
        var keys = new List<(string, string?)>();
        Pages(after =>
        {
            var p = Spend.DecodeKeys(Call("api_keys", [("limit", "1000")], after, "after_id"));
            keys.AddRange(p.Keys);
            return p.HasMore ? p.Next : null;
        });
        return (total, keys);
    }

    /// <summary>Calls <paramref name="fetch"/> with null, then with each next-page token it returns, until it returns null.</summary>
    private static void Pages(Func<string?, string?> fetch)
    {
        string? token = null;
        for (var i = 0; i < MaxPages; i++)
        {
            token = fetch(token);
            if (token is null) return;
        }
        throw new HopperException("too many pages");
    }

    private static byte[] Get(HttpClient client, string url, List<(string Name, string Value)> query, List<(string Name, string Value)> headers)
    {
        if (query.Count > 0) url += "?" + string.Join('&', query.Select(q => $"{Uri.EscapeDataString(q.Name)}={Uri.EscapeDataString(q.Value)}"));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("User-Agent", "agents-session-hopper");
        using var response = client.Send(request, HttpCompletionOption.ResponseContentRead);
        var status = (int)response.StatusCode;
        switch (response.StatusCode)
        {
            case var _ when response.IsSuccessStatusCode:
                using (var content = new MemoryStream())
                {
                    response.Content.ReadAsStream().CopyTo(content);
                    return content.ToArray();
                }
            case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden: throw new HopperException($"key rejected (HTTP {status})");
            case HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError: throw new HopperException($"{Transient} (HTTP {status})");
            default: throw new HopperException($"HTTP {status}");
        }
    }
}
