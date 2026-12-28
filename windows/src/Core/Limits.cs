using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using SessionHopper.Platform;

namespace SessionHopper;

public sealed record LimitWindow
{
    [JsonRequired, JsonPropertyName("used_percentage")]
    public double UsedPercentage { get; set; }
    [JsonPropertyName("resets_at")]
    public double? ResetsAt { get; set; }

    public LimitWindow(double usedPercentage, double? resetsAt)
    {
        UsedPercentage = usedPercentage;
        ResetsAt = resetsAt;
    }

    public bool IsLive(double now) => ResetsAt is not double reset || reset > now;
    internal bool IsSameWindow(LimitWindow other) =>
        ResetsAt is not double reset || other.ResetsAt is not double otherReset || Math.Abs(reset - otherReset) <= 60;

    /// <summary>A time after the year 9999 is in another unit, like milliseconds, and .NET throws when it is shown.</summary>
    internal static double? KnownReset(double? at) => at is >= 0 and <= Profile.PausedForever ? at : null;

    internal static LimitWindow? FromJson(JsonNode? value)
    {
        if (value is not JsonObject window) return null;
        return FoundationNumber(window, "used_percentage") is double percent
            ? new LimitWindow(percent, KnownReset(FoundationNumber(window, "resets_at")))
            : null;
    }

    // JSONSerialization bridges booleans to NSNumber in these loose-JSON reads.
    internal static double? FoundationNumber(JsonObject? obj, string key) =>
        FileIO.Num(obj, key) ?? (FileIO.Bool(obj, key) is bool value ? value ? 1 : 0 : null);
}

public sealed record ProfileLimits
{
    [JsonPropertyName("five_hour")]
    public LimitWindow? FiveHour { get; set; }
    [JsonPropertyName("seven_day")]
    public LimitWindow? SevenDay { get; set; }
    [JsonPropertyName("spend_limit")]
    public LimitWindow? SpendLimit { get; set; }
    [JsonRequired, JsonPropertyName("sampled_at")]
    public double SampledAt { get; set; }
    public string? Session { get; set; }

    public ProfileLimits(LimitWindow? fiveHour, LimitWindow? sevenDay, double sampledAt,
        LimitWindow? spendLimit = null, string? session = null)
    {
        FiveHour = fiveHour;
        SevenDay = sevenDay;
        SpendLimit = spendLimit;
        SampledAt = sampledAt;
        Session = session;
    }

    public static ProfileLimits? FromStatusLine(JsonObject json, double now)
    {
        if (FileIO.Obj(json, "rate_limits") is not { } rateLimits) return null;
        var five = LimitWindow.FromJson(FileIO.Obj(rateLimits, "five_hour"));
        var week = LimitWindow.FromJson(FileIO.Obj(rateLimits, "seven_day"));
        var spend = LimitWindow.FromJson(FileIO.Obj(rateLimits, "spend_limit"));
        return five is null && week is null && spend is null
            ? null
            : new ProfileLimits(five, week, now, spend, FileIO.Str(json, "session_id"));
    }

    internal ProfileLimits? Merged(ProfileLimits? stored, ProfileLimits? last, double now)
    {
        LimitWindow? Take(LimitWindow? report, LimitWindow? old, LimitWindow? previous)
        {
            if (report is null || !report.IsLive(now) || report == previous) return null;
            // Use the lower number only when this session saw usage fall, as after a manual reset.
            if (old is not null && old.IsLive(now) && report.IsSameWindow(old) && report.UsedPercentage < old.UsedPercentage &&
                (previous is null || !previous.IsSameWindow(report) || !(report.UsedPercentage < previous.UsedPercentage)))
                return null;
            return report;
        }

        var five = Take(FiveHour, stored?.FiveHour, last?.FiveHour);
        var week = Take(SevenDay, stored?.SevenDay, last?.SevenDay);
        // Spend caps can change at any time and their reset times may be guesses.
        var spend = SpendLimit != last?.SpendLimit ? SpendLimit : null;
        if (five is null && week is null && spend is null) return null;
        var original = stored ?? this;
        return original with
        {
            FiveHour = five ?? original.FiveHour,
            SevenDay = week ?? original.SevenDay,
            SpendLimit = spend ?? original.SpendLimit,
            SampledAt = SampledAt,
            Session = Session,
        };
    }

    private List<(string Name, LimitWindow Window)> Windows
    {
        get
        {
            var windows = new List<(string, LimitWindow)>(3);
            if (FiveHour is { } five) windows.Add(("5h", five));
            if (SevenDay is { } week) windows.Add(("7d", week));
            if (SpendLimit is { } spend) windows.Add(("spend", spend));
            return windows;
        }
    }

    public (string Name, LimitWindow Window)? Blocking(double now)
    {
        (string Name, LimitWindow Window)? fullest = null;
        foreach (var window in Windows)
        {
            // Swift keeps the first window when usage is equal.
            if (window.Window.IsLive(now) && (fullest is null || window.Window.UsedPercentage > fullest.Value.Window.UsedPercentage))
                fullest = window;
        }
        return fullest;
    }

    public double? Percent(double now) => Blocking(now)?.Window.UsedPercentage;

    public double? FreeAt(double limit, double now)
    {
        double? latest = null;
        foreach (var (_, window) in Windows)
        {
            if (!window.IsLive(now) || !(window.UsedPercentage >= limit)) continue;
            if (window.ResetsAt is not double reset) return null;
            if (latest is null || reset > latest) latest = reset;
        }
        return latest ?? now;
    }

    internal static readonly Dictionary<string, double> WindowLength = new(StringComparer.Ordinal)
    {
        ["5h"] = 5 * 3600,
        ["7d"] = 7 * 86400,
    };

    public double? Reaches(double limit, double now)
    {
        double? At(string name, LimitWindow window)
        {
            if (!window.IsLive(now) || window.ResetsAt is not double reset || !WindowLength.TryGetValue(name, out var length))
                return null;
            if (window.UsedPercentage >= limit) return SampledAt;
            var elapsed = SampledAt - (reset - length);
            if (!(elapsed >= 600 && window.UsedPercentage > 0)) return null;
            var at = SampledAt + (limit - window.UsedPercentage) * elapsed / window.UsedPercentage;
            return at < reset ? at : null;
        }

        return Windows.Select(window => At(window.Name, window.Window)).Min();
    }

    public const double StaleAfter = 600;

    public string Note(double now) => Note(now, TimeZoneInfo.Local);

    internal string Note(double now, TimeZoneInfo zone)
    {
        var parts = new List<string>();
        if (Blocking(now) is { } blocking)
        {
            if (blocking.Window.ResetsAt is double reset) parts.Add(ResetAt(reset, now, zone));
        }
        else parts.Add("reset since last seen");
        if (now - SampledAt >= StaleAfter) parts.Add($"sampled {Age(now - SampledAt)} ago");
        return string.Join(" · ", parts);
    }

    public static string Label(ProfileLimits? limits, double now) => Label(limits, now, TimeZoneInfo.Local);

    internal static string Label(ProfileLimits? limits, double now, TimeZoneInfo zone)
    {
        if (limits is null) return "unknown";
        var percent = limits.Blocking(now) is { } blocking
            ? FormattableString.Invariant($"{blocking.Name} {Math.Round(blocking.Window.UsedPercentage, MidpointRounding.AwayFromZero)}%")
            : null;
        return string.Join(" · ", new[] { percent, limits.Note(now, zone) }.Where(part => !string.IsNullOrEmpty(part)));
    }

    public static string Clock(double epoch, double? now = null) => Clock(epoch, now ?? FileIO.Now(), TimeZoneInfo.Local);

    internal static string Clock(double epoch, double now, TimeZoneInfo zone)
    {
        var time = TimeZoneInfo.ConvertTime(DateTimeOffset.UnixEpoch.AddSeconds(epoch), zone);
        var today = TimeZoneInfo.ConvertTime(DateTimeOffset.UnixEpoch.AddSeconds(now), zone);
        return time.ToString(time.Date == today.Date ? "HH':'mm" : "ddd HH':'mm", CultureInfo.CurrentCulture);
    }

    public static string? Relative(double epoch, double now)
    {
        var minutes = Math.Round((epoch - now) / 60, MidpointRounding.AwayFromZero);
        if (minutes <= 0) return null;
        return minutes < 100
            ? FormattableString.Invariant($"{minutes}M")
            : FormattableString.Invariant($"~{Math.Round(minutes / 60, MidpointRounding.AwayFromZero)}H");
    }

    public static string ResetAt(double epoch, double? now = null) => ResetAt(epoch, now ?? FileIO.Now(), TimeZoneInfo.Local);

    internal static string ResetAt(double epoch, double now, TimeZoneInfo zone)
    {
        var relative = Relative(epoch, now);
        return $"reset at {Clock(epoch, now, zone)}" + (relative is null ? "" : $" ({relative})");
    }

    public static string Age(double seconds)
    {
        var minutes = Math.Truncate(seconds / 60) + 0.0;
        if (minutes < 90) return FormattableString.Invariant($"{minutes} min");
        return minutes < 48 * 60
            ? FormattableString.Invariant($"{Math.Truncate(minutes / 60)} h")
            : FormattableString.Invariant($"{Math.Truncate(minutes / 1440)} d");
    }
}

public static class ModelLimits
{
    internal static string Url(string profile, StatePaths paths) => Path.Combine(paths.ProfilesDir, $"{profile}.models.json");
    public static Dictionary<string, double> Read(string profile, StatePaths paths, double now)
    {
        var models = FileIO.Decode<Dictionary<string, double>>(Url(profile, paths));
        return models?.Where(pair => pair.Value > now).ToDictionary(StringComparer.Ordinal) ?? new(StringComparer.Ordinal);
    }

    public static void MarkFull(string profile, IReadOnlyList<string> keys, double until, StatePaths paths, double now)
    {
        var models = Read(profile, paths, now);
        foreach (var key in keys)
            if (key.Length != 0) models[key.ToLowerInvariant()] = until;
        FileIO.Try(() => FileIO.Encode(models, Url(profile, paths)));
    }

    public static bool IsFull(string profile, string model, StatePaths paths, double now) =>
        Read(profile, paths, now).ContainsKey(model.ToLowerInvariant());
    public const string DefaultModel = "default";
    internal static readonly HashSet<string> AccountWide = new(StringComparer.Ordinal)
    {
        "five_hour", "seven_day", "overage", "seven_day_overage_included",
    };
}

public static class LimitStore
{
    public static ProfileLimits? Read(string profile, StatePaths paths)
    {
        // A test can supply its own sample without replacing what sessions have reported.
        var mock = Environment.GetEnvironmentVariable("SESSIONHOPPER_MOCK_LIMITS");
        if (!string.IsNullOrEmpty(mock) && FileIO.Decode<ProfileLimits>(Path.Combine(mock, $"{profile}.limits.json")) is { } limits)
            return limits;
        return FileIO.Decode<ProfileLimits>(paths.Limits(profile));
    }

    public static void Write(ProfileLimits limits, string profile, StatePaths paths)
    {
        Locked(profile, paths, () => FileIO.Encode(limits, paths.Limits(profile)));
    }

    internal static void Update(string profile, StatePaths paths, Func<ProfileLimits?, ProfileLimits?> change)
    {
        Locked(profile, paths, () =>
        {
            if (change(Read(profile, paths)) is { } next) FileIO.Encode(next, paths.Limits(profile));
        });
    }

    internal static bool Report(ProfileLimits limits, string profile, StatePaths paths)
    {
        var stored = false;
        FileIO.Try(() => Update(profile, paths, old =>
        {
            var id = limits.Session ?? "";
            var file = paths.SeenLimits(profile);
            var previous = FileIO.Decode<Dictionary<string, ProfileLimits>>(file);
            var seen = previous?.Where(pair => limits.SampledAt - pair.Value.SampledAt < 86_400)
                .ToDictionary(StringComparer.Ordinal) ?? new(StringComparer.Ordinal);
            var last = seen.GetValueOrDefault(id);
            // A redraw repeating the same windows should leave both files alone.
            if (last?.FiveHour != limits.FiveHour || last?.SevenDay != limits.SevenDay || last?.SpendLimit != limits.SpendLimit)
            {
                seen[id] = limits;
                FileIO.Try(() => FileIO.Encode(seen, file));
            }
            var merged = limits.Merged(old, last, limits.SampledAt);
            stored = merged is not null;
            return merged;
        }));
        return stored;
    }

    private static void Locked(string profile, StatePaths paths, Action body) =>
        Alerts.Locked(paths, () => { body(); return true; }, $".limits-{profile}.lock");

    public static Dictionary<string, ProfileLimits> All(HopperConfig config, StatePaths paths)
    {
        var result = new Dictionary<string, ProfileLimits>(StringComparer.Ordinal);
        foreach (var profile in config.Profiles)
        {
            // A file somebody holds: usage unknown, as in Swift. It must not end a session or swallow a move.
            if (FileIO.Try(() => Read(profile.Name, paths)) is { } limits) result[profile.Name] = limits;
            else result.Remove(profile.Name);
        }
        return result;
    }
}

public static class ExtraStore
{
    internal static string Url(string profile, StatePaths paths) => Path.Combine(paths.ProfilesDir, $"{profile}.extra-spent");
    public static double? SpentUntil(string profile, StatePaths paths, double now)
    {
        var until = Profile.ParseNumber(FileIO.ReadString(Url(profile, paths))?.Trim());
        return until > now ? until : null;
    }

    public static void MarkSpent(string profile, double until, StatePaths paths)
    {
        var text = until switch
        {
            double.PositiveInfinity => "inf",
            double.NegativeInfinity => "-inf",
            _ when double.IsNaN(until) => "nan",
            _ => until.ToString("R", CultureInfo.InvariantCulture).ToLowerInvariant(),
        };
        if (double.IsFinite(until) && !text.Contains('.') && !text.Contains('e')) text += ".0";
        FileIO.Try(() => FileIO.Write(text, Url(profile, paths)));
    }
    public static void Clear(string profile, StatePaths paths) => FileIO.Remove(Url(profile, paths));
    public static Dictionary<string, double> All(HopperConfig config, StatePaths paths, double now)
    {
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var profile in config.Profiles)
        {
            if (FileIO.Try(() => SpentUntil(profile.Name, paths, now)) is double until) result[profile.Name] = until;
            else result.Remove(profile.Name);
        }
        return result;
    }
}

public static class LoginStore
{
    internal static string Url(string profile, StatePaths paths) => Path.Combine(paths.ProfilesDir, $"{profile}.signed-out");
    public static bool SignedOut(string profile, StatePaths paths) => FileIO.Exists(Url(profile, paths));
    internal static void Record(string profile, bool loggedIn, StatePaths paths)
    {
        if (loggedIn) FileIO.Remove(Url(profile, paths));
        else if (!SignedOut(profile, paths)) FileIO.Touch(Url(profile, paths));
    }

    public static HashSet<string> All(HopperConfig config, StatePaths paths) =>
        config.Profiles.Where(profile => !profile.IsGateway && SignedOut(profile.Name, paths))
            .Select(profile => profile.Name).ToHashSet(StringComparer.Ordinal);
}
