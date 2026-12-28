using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace SessionHopper;

public static class LimitResets
{
    public sealed record Grant(string Label, int Left, double? ExpiresAt, bool UsableNow);

    public static string File(string dir, string? home = null)
    {
        home ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Gateway.Expand(dir, home))));
        return Path.Combine(home, "Library", "Caches", "com.roy.agentsmonitor", $"{name}.usage.json");
    }

    public const double MaxAge = 3600;

    public static List<Grant> Read(Profile profile, string home, double? now = null)
    {
        if (profile.IsGateway) return [];
        try
        {
            var entry = FileIO.JsonObject(FileIO.Read(File(profile.Dir, home)));
            if (FileIO.Str(entry, "body") is not { } body || LimitWindow.FoundationNumber(entry, "fetched_at") is not double fetched ||
                !((now ?? FileIO.Now()) - fetched < MaxAge)) return [];
            return Parse(Encoding.UTF8.GetBytes(body));
        }
        catch (Exception e) when (FileIO.IsFileError(e) || e is ArgumentException) { return []; }
    }

    public static List<Grant> Parse(byte[] body)
    {
        var root = FileIO.JsonObject(body);
        var grants = FileIO.Arr(FileIO.Obj(root, "cedar_ember"), "grants");
        if (grants is null || grants.Any(grant => grant is not JsonObject)) return [];

        // The default ISO8601DateFormatter reads seconds without a fractional part.
        string[] formats = ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:sszzz"];
        var parsed = new List<Grant>();
        foreach (var item in grants)
        {
            var grant = (JsonObject)item!;
            try { _ = grant.Count; }
            catch (ArgumentException) { return []; }
            if (LimitWindow.FoundationNumber(grant, "resets_left") is not double number || (int)number <= 0) continue;
            var expiry = FileIO.Str(grant, "ends_at");
            double? expiresAt = DateTimeOffset.TryParseExact(expiry, formats, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var end) ? (end - DateTimeOffset.UnixEpoch).TotalSeconds : null;
            // NSNumber bridges to Bool only at zero and one.
            var usable = LimitWindow.FoundationNumber(grant, "usable_now") == 1 &&
                LimitWindow.FoundationNumber(grant, "paused") != 1;
            parsed.Add(new Grant(FileIO.Str(grant, "label") ?? "Limit reset", (int)number, expiresAt, usable));
        }
        return parsed.OrderBy(grant => grant.ExpiresAt ?? double.PositiveInfinity).ToList();
    }

    public const string HintText = "Run /limit-reset in Claude Code on this profile";

    public static string? Hint(IReadOnlyList<Grant> grants, double now) =>
        grants.Any(grant => grant.UsableNow && (grant.ExpiresAt ?? double.PositiveInfinity) > now) ? HintText : null;

    public static string? Summary(IReadOnlyList<Grant> grants, double now) => Summary(grants, now, TimeZoneInfo.Local);

    internal static string? Summary(IReadOnlyList<Grant> grants, double now, TimeZoneInfo zone)
    {
        var live = grants.Where(grant => (grant.ExpiresAt ?? double.PositiveInfinity) > now).ToList();
        var count = live.Sum(grant => (long)grant.Left);
        if (count <= 0) return null;
        var text = count == 1 ? "1 limit reset" : FormattableString.Invariant($"{count} limit resets");
        if (live[0].ExpiresAt is double expiry)
        {
            var culture = CultureInfo.CurrentCulture;
            var format = culture.DateTimeFormat.MonthDayPattern.Replace("MMMM", "MMM", StringComparison.Ordinal);
            text += " · use by " + TimeZoneInfo.ConvertTime(DateTimeOffset.UnixEpoch.AddSeconds(expiry), zone).ToString(format, culture);
        }
        if (!live.Exists(grant => grant.UsableNow)) text += " · not usable now";
        return text;
    }
}
