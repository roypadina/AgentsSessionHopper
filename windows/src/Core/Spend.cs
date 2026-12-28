using System.Globalization;
using System.Text.Json.Nodes;
using SessionHopper.Platform;

namespace SessionHopper;

public static class Spend
{
    public const double PollInterval = 15 * 60;
    public const string AdminService = "agents-session-hopper-anthropic-admin";
    public const string AdminAccount = "admin";

    // A secret of its own next to the profiles' keys, so its name can never be a profile's.
    private static string Secrets(StatePaths paths) => Path.Combine(paths.Root, "secrets");

    /// <summary>The stored Admin key, or null, also when it cannot be read.</summary>
    public static string? AdminKey(StatePaths paths)
    {
        try { return Os.Files.ReadSecret(Secrets(paths), AdminService)?.Trim() is { Length: > 0 } key ? key : null; }
        catch (Exception e) when (FileIO.IsFileError(e)) { return null; }
    }

    public static void StoreAdminKey(string key, StatePaths paths)
    {
        var k = key.Trim();
        if (!k.StartsWith("sk-ant-admin", StringComparison.Ordinal) || k.Length > 512 || !k.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new HopperException("that is not an Anthropic Admin key (it starts with sk-ant-admin)");
        Os.Files.StoreSecret(Secrets(paths), AdminService, k);
    }

    public static void DeleteAdminKey(StatePaths paths) => FileIO.Try(() => Os.Files.DeleteSecret(Secrets(paths), AdminService));

    public sealed record Line(string Amount, string Period);

    public static Line AnthropicLine(double usd) => new(UsdText(usd), "last 30 days");
    public static Line OpenRouterLine(double day, double month) => new(UsdText(month), $"this month · {UsdText(day)} today");
    public static string UsdText(double usd) => usd.ToString("C2", CultureInfo.GetCultureInfo("en-US"));

    public static string? KeyID(string key, IReadOnlyList<(string Id, string? Hint)> keys)
    {
        string? match = null;
        var length = new StringInfo(key).LengthInTextElements;
        foreach (var (id, hint) in keys)
        {
            var dots = hint?.IndexOf("...", StringComparison.Ordinal) ?? -1;
            if (hint is null || dots <= 0 || dots + 3 == hint.Length || length <= new StringInfo(hint).LengthInTextElements - 3
                || !key.StartsWith(hint[..dots], StringComparison.Ordinal) || !key.EndsWith(hint[(dots + 3)..], StringComparison.Ordinal))
                continue;
            if (match is not null) return null;
            match = id;
        }
        return match;
    }

    public static DateTimeOffset WindowStart(DateTimeOffset now) => DayStart(now).AddDays(-30);

    public static DateTimeOffset Split(DateTimeOffset? refreshedAt, DateTimeOffset windowStart, DateTimeOffset now)
    {
        if (refreshedAt is not { } refresh) return windowStart;
        var at = (refresh < now ? refresh : now).UtcDateTime;
        var hour = new DateTimeOffset(at.Year, at.Month, at.Day, at.Hour, 0, 0, TimeSpan.Zero);
        var yesterday = DayStart(now).AddDays(-1);
        var split = hour < yesterday ? hour : yesterday;
        return split < windowStart ? windowStart : split;
    }

    internal static DateTimeOffset DayStart(DateTimeOffset now) => new(now.UtcDateTime.Date, TimeSpan.Zero);

    public sealed record Page(List<(string? Key, double Usd)> Rows, bool HasMore, string? Next, DateTimeOffset? RefreshedAt);

    public static Page DecodeCost(byte[] data)
    {
        var root = Object(data, "cost report");
        var rows = new List<(string?, double)>();
        foreach (var row in Objects(FileIO.Arr(root, "data")))
        {
            var cost = FileIO.Obj(row, "cost");
            const NumberStyles amountStyle = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent;
            var cents = double.TryParse(FileIO.Str(cost, "amount"), amountStyle, CultureInfo.InvariantCulture, out var value)
                ? value : Number(cost, "amount");
            if (cents is double n) rows.Add((FileIO.Str(FileIO.Obj(row, "group"), "api_key_id"), n / 100));
        }
        return new Page(rows, HasMore(root), FileIO.Str(root, "next_page"),
            FileIO.Str(root, "data_refreshed_at") is { } refresh ? ParseDate(refresh) : null);
    }

    public static Page DecodeUsage(byte[] data)
    {
        var root = Object(data, "usage report");
        var rows = new List<(string?, double)>();
        foreach (var bucket in Objects(FileIO.Arr(root, "data")))
        {
            foreach (var row in Objects(FileIO.Arr(bucket, "results")))
            {
                var cache = FileIO.Obj(row, "cache_creation");
                var tokens = new AnthropicPricing.Tokens(Number(row, "uncached_input_tokens") ?? 0, Number(row, "output_tokens") ?? 0,
                    Number(row, "cache_read_input_tokens") ?? 0, Number(cache, "ephemeral_5m_input_tokens") ?? 0,
                    Number(cache, "ephemeral_1h_input_tokens") ?? 0);
                rows.Add((FileIO.Str(row, "api_key_id"),
                    AnthropicPricing.Usd(tokens, FileIO.Str(row, "model") ?? "", FileIO.Str(row, "speed") == "fast")));
            }
        }
        return new Page(rows, HasMore(root), FileIO.Str(root, "next_page"), null);
    }

    public static (List<(string Id, string? Hint)> Keys, bool HasMore, string? Next) DecodeKeys(byte[] data)
    {
        var root = Object(data, "api_keys");
        var keys = new List<(string, string?)>();
        foreach (var row in Objects(FileIO.Arr(root, "data")))
            if (FileIO.Str(row, "id") is { } id) keys.Add((id, FileIO.Str(row, "partial_key_hint")));
        return (keys, HasMore(root), FileIO.Str(root, "last_id"));
    }

    public static (double Day, double Month) DecodeOpenRouterKey(byte[] data)
    {
        var usage = FileIO.Obj(Object(data, "OpenRouter key"), "data");
        if (Number(usage, "usage_daily") is not double day || Number(usage, "usage_monthly") is not double month)
            throw new HopperException("OpenRouter key: no usage in the reply");
        return (day, month);
    }

    private static JsonObject Object(byte[] data, string what) =>
        FileIO.JsonObject(data) ?? throw new HopperException($"{what}: not a JSON object");

    public static string Iso(DateTimeOffset date) => date.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    internal static DateTimeOffset? ParseDate(string text)
    {
        string[] formats = ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "yyyy-MM-dd'T'HH:mm:ssK"];
        if (text.Length < 20 || text[19..].IndexOfAny(['Z', '+', '-']) < 0) return null;
        return DateTimeOffset.TryParseExact(text, formats, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var date)
            ? date : null;
    }

    private static IEnumerable<JsonObject> Objects(JsonArray? array) =>
        array is not null && array.All(node => node is JsonObject) ? array.Cast<JsonObject>() : [];

    // Foundation's NSNumber also accepts JSON booleans.
    private static double? Number(JsonObject? obj, string key) =>
        FileIO.Num(obj, key) ?? (FileIO.Bool(obj, key) is bool flag ? (flag ? 1 : 0) : null);

    private static bool HasMore(JsonObject root) => FileIO.Bool(root, "has_more") ?? (FileIO.Num(root, "has_more") == 1);
}

public static class AnthropicPricing
{
    public sealed record Tokens
    {
        internal double Input { get; set; }
        internal double Output { get; set; }
        internal double CacheRead { get; set; }
        internal double CacheWrite5m { get; set; }
        internal double CacheWrite1h { get; set; }

        internal Tokens(double input, double output, double cacheRead, double cacheWrite5m, double cacheWrite1h)
        {
            Input = input;
            Output = output;
            CacheRead = cacheRead;
            CacheWrite5m = cacheWrite5m;
            CacheWrite1h = cacheWrite1h;
        }
    }

    internal sealed record Rate(double Input, double Output, double CacheRead);

    // Longest prefix first so a specific model rate wins.
    internal static readonly (string Prefix, Rate Rate)[] Rates =
    [
        ("claude-fable-5-2", new(8, 40, 0.20)),
        ("claude-mythos-5-2", new(8, 40, 0.20)),
        ("claude-fable-5-1", new(10, 50, 0.25)),
        ("claude-mythos-5-1", new(10, 50, 0.25)),
        ("claude-fable-5", new(10, 50, 1.00)),
        ("claude-mythos-5", new(10, 50, 1.00)),
        ("claude-opus-5-5", new(4, 20, 0.20)),
        ("claude-opus-", new(5, 25, 0.50)),
        ("claude-sonnet-5-5", new(2, 10, 0.10)),
        ("claude-sonnet-5", new(2, 10, 0.20)),
        ("claude-sonnet-4", new(3, 15, 0.30)),
        ("claude-haiku-5-5", new(0.10, 0.50, 0.01)),
        ("claude-haiku-4", new(1, 5, 0.10)),
    ];

    internal static readonly Rate Fallback = new(5, 25, 0.50);

    public static double Usd(Tokens tokens, string model, bool fast)
    {
        var rate = Rates.FirstOrDefault(r => model.StartsWith(r.Prefix, StringComparison.Ordinal)).Rate ?? Fallback;
        var perMillion = tokens.Input * rate.Input + tokens.Output * rate.Output + tokens.CacheRead * rate.CacheRead
            + tokens.CacheWrite5m * rate.Input * 1.25 + tokens.CacheWrite1h * rate.Input * 2;
        return perMillion / 1_000_000 * (fast ? 2 : 1);
    }
}
