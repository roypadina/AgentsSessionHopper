using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SessionHopper;

public sealed record Profile
{
    [JsonRequired]
    public string Name { get; set; }
    [JsonRequired]
    public string Dir { get; set; }
    [JsonRequired]
    public bool ExportConfigDir { get; set; }
    public string? Kind { get; set; }
    public string? KeyFile { get; set; }
    public Dictionary<string, string>? Models { get; set; }
    [JsonPropertyName("baseURL")]
    public string? BaseURL { get; set; }
    public string? Resets { get; set; }
    [JsonConverter(typeof(ProfilePriorityJson))]
    public int? Priority { get; set; }
    public string? Label { get; set; }
    public bool? McpShare { get; set; }
    public double? SuggestThreshold { get; set; }
    public double? HardThreshold { get; set; }
    public double? WeeklyBlockThreshold { get; set; }
    public double? PausedUntil { get; set; }
    public bool? SharePlugins { get; set; }
    public bool? ExtraUsage { get; set; }
    [JsonConverter(typeof(ProfilePriorityJson))]
    public int? ExtraPriority { get; set; }
    public WarmupSettings? Warmup { get; set; }

    public const double PausedForever = 253_402_300_799;

    [JsonIgnore]
    public string Id => Name;

    public bool IsPaused(double now) => (PausedUntil ?? 0) > now;
    public static double? PauseEnd(string spec, ProfileLimits? limits, double now)
    {
        if (spec == "forever") return PausedForever;
        if (spec is "5h-reset" or "weekly-reset")
        {
            var reset = (spec == "5h-reset" ? limits?.FiveHour : limits?.SevenDay)?.ResetsAt;
            return reset > now ? reset : null;
        }
        if (spec.Length < 2) return null;
        var multiplier = spec[^1] switch { 'm' => 60, 'h' => 3600, 'd' => 86400, _ => 0 };
        if (multiplier == 0 || ParseNumber(spec[..^1]) is not double amount || !double.IsFinite(amount) || amount <= 0)
            return null;
        return now + amount * multiplier;
    }

    internal static double? ParseNumber(string? text)
    {
        const NumberStyles style = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent;
        if (double.TryParse(text, style, CultureInfo.InvariantCulture, out var value)) return value;
        if (text is null) return null;
        if (text.Equals("inf", StringComparison.OrdinalIgnoreCase) || text.Equals("+inf", StringComparison.OrdinalIgnoreCase))
            return double.PositiveInfinity;
        if (text.Equals("-inf", StringComparison.OrdinalIgnoreCase)) return double.NegativeInfinity;
        return null;
    }

    [JsonIgnore]
    public string DisplayName => string.IsNullOrEmpty(Label) ? Name : Label;

    [JsonIgnore]
    public bool IsGateway => Gateway.Kinds.Contains(Kind ?? "", StringComparer.Ordinal);

    public Profile(string name, string dir, bool exportConfigDir, string? kind = null, string? keyFile = null,
        Dictionary<string, string>? models = null, string? baseURL = null, string? resets = null, int? priority = null,
        string? label = null, bool? mcpShare = null)
    {
        Name = name;
        Dir = dir;
        ExportConfigDir = exportConfigDir;
        Kind = kind;
        KeyFile = keyFile;
        Models = models;
        BaseURL = baseURL;
        Resets = resets;
        Priority = priority;
        Label = label;
        McpShare = mcpShare;
    }
}

internal sealed class ProfilePriorityJson : JsonConverter<int?>
{
    public override int? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;
        // Codable accepts a JSON number with a decimal point or exponent if it is still an integer.
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetDecimal(out var value) &&
            value == decimal.Truncate(value) && value is >= int.MinValue and <= int.MaxValue)
            return (int)value;
        throw new JsonException("Expected an integer priority.");
    }

    public override void Write(Utf8JsonWriter writer, int? value, JsonSerializerOptions options)
    {
        if (value is int priority) writer.WriteNumberValue(priority);
        else writer.WriteNullValue();
    }
}

public sealed partial record HopperConfig
{
    [JsonConverter(typeof(CoreJsonDefaults.EmptyProfiles))]
    public List<Profile> Profiles { get; set; } = [];
    [JsonConverter(typeof(CoreJsonDefaults.SuggestThreshold))]
    public double SuggestThreshold { get; set; } = 85;
    [JsonConverter(typeof(CoreJsonDefaults.HardThreshold))]
    public double HardThreshold { get; set; } = 97;
    [JsonConverter(typeof(CoreJsonDefaults.False))]
    public bool AutoMove { get; set; }
    [JsonConverter(typeof(CoreJsonDefaults.True))]
    public bool ParkBeforePaid { get; set; } = true;
    [JsonConverter(typeof(CoreJsonDefaults.False))]
    public bool MoveNowAtHard { get; set; }
    [JsonConverter(typeof(CoreJsonDefaults.True))]
    public bool WaitForReset { get; set; } = true;
    public string? ContinuePrompt { get; set; }
    [JsonConverter(typeof(CoreJsonDefaults.GatewayUse))]
    public string GatewayUse { get; set; } = "last";
    public static readonly string[] GatewayUses = ["last", "order", "manual"];
    public string? OnSwitch { get; set; }
    public string? OnWake { get; set; }
    public string? McpStore { get; set; }
    [JsonConverter(typeof(CoreJsonDefaults.EmptyAlerts))]
    public AlertSettings Alerts { get; set; } = new();
    public string? SessionRules { get; set; }
    [JsonConverter(typeof(CoreJsonDefaults.EmptyWarmup))]
    public WarmupSettings Warmup { get; set; } = new();

    // These keys were added with per-key fallback even when the JSON has the wrong type.
    [JsonConverter(typeof(CoreJsonDefaults.AlertStyles))]
    public Dictionary<string, string> AlertStyles { get; set; } = new(StringComparer.Ordinal);
    [JsonConverter(typeof(CoreJsonDefaults.IdleGuard))]
    public bool IdleGuard { get; set; } = true;
    [JsonConverter(typeof(CoreJsonDefaults.GuardIdleMinutes))]
    public double GuardIdleMinutes { get; set; } = 20;
    [JsonConverter(typeof(CoreJsonDefaults.WeeklyBlockThreshold))]
    public double WeeklyBlockThreshold { get; set; } = 100;

    public const double MinGuardIdleMinutes = 2;
    public const double MaxGuardIdleMinutes = 240;

    /// <summary>What this process read last, per file. The bytes: callers change the config they get.</summary>
    private static readonly ConcurrentDictionary<string, byte[]> LastRead = new(StringComparer.Ordinal);

    /// <summary>
    /// No file, or an empty one: the defaults. One that is there and cannot be decoded is an error: read as empty, as Swift does, the next change
    /// would write over all profiles and settings.
    /// </summary>
    public static HopperConfig Load(StatePaths paths)
    {
        var data = FileIO.Read(paths.Config) ?? [];
        try
        {
            var config = Decode(data);
            LastRead[paths.Config] = data;
            return config;
        }
        catch (Exception e) when (IsUndecodable(e))
        {
            var where = e is JsonException { Path: { Length: > 1 } path } ? $" (at {path.TrimStart('$', '.')})"
                : e.Message.Split("properties including: ") is [_, var names] ? $" ({names.TrimEnd('.')} is missing)"
                : e is JsonException { Path: null, LineNumber: { } line } ? FormattableString.Invariant($" (line {line + 1})") : "";
            throw new HopperException($"{paths.Config} cannot be read{where}. Correct it, or rename it to start with new settings; until then no setting is saved.");
        }
    }

    /// <summary>
    /// For what must go on whatever the file is like: a running session, its hooks, its status line. When it cannot be read now, what this
    /// process read last; null when it never could, and then the caller does nothing. <paramref name="tell"/> gets the problem.
    /// </summary>
    internal static HopperConfig? Known(StatePaths paths, Action<string>? tell = null)
    {
        try { return Load(paths); }
        catch (Exception e) when (FileIO.IsFileError(e))
        {
            tell?.Invoke(e.Message);
            return LastRead.TryGetValue(paths.Config, out var data) ? Decode(data) : null;
        }
    }

    internal static bool IsUndecodable(Exception e) => e is JsonException or InvalidOperationException or DecoderFallbackException;

    /// <summary>Throws what <see cref="IsUndecodable"/> knows.</summary>
    internal static HopperConfig Decode(byte[]? data)
    {
        if (data is not { Length: > 0 }) return new();
        // Codable permits trailing commas and uses the first value for duplicate keys.
        using var document = JsonDocument.Parse(FileIO.Utf8Json(data), new JsonDocumentOptions { AllowTrailingCommas = true });
        var normalized = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(normalized))
            WriteFirstKeys(document.RootElement, writer);
        return JsonSerializer.Deserialize(normalized.WrittenSpan, CoreJson.Compact.HopperConfig) ?? throw new JsonException("null");
    }

    private static void WriteFirstKeys(JsonElement element, Utf8JsonWriter writer)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                var keys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    if (!keys.Add(property.Name)) continue;
                    writer.WritePropertyName(property.Name);
                    WriteFirstKeys(property.Value, writer);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray()) WriteFirstKeys(item, writer);
                writer.WriteEndArray();
                break;
            default:
                // Leave string decoding to the typed decoder, including its per-key fallbacks.
                writer.WriteRawValue(element.GetRawText(), skipInputValidation: true);
                break;
        }
    }

    /// <summary>
    /// Answers a sentence for the user when a Claude profile was added under a name that still had a stored key or token, else null.
    /// <paramref name="imported"/>: the new ones are folders that were found, most likely the profile the key was stored for. It keeps it.
    /// </summary>
    public string? Save(StatePaths paths, bool imported = false)
    {
        // Nothing is saved over a file that cannot be read, whoever saves.
        var stored = Load(paths);
        if (!(SuggestThreshold > 0 && SuggestThreshold < HardThreshold && HardThreshold <= 100))
            throw new HopperException(FormattableString.Invariant(
                $"thresholds must satisfy 0 < suggest ({Math.Truncate(SuggestThreshold):0}) < hard ({Math.Truncate(HardThreshold):0}) <= 100"));
        foreach (var profile in Profiles)
        {
            if (profile.SuggestThreshold is null && profile.HardThreshold is null) continue;
            var suggest = Suggest(profile.Name);
            var hard = Hard(profile.Name);
            if (!(suggest > 0 && suggest < hard && hard <= 100))
                throw new HopperException(FormattableString.Invariant(
                    $"{profile.Name}: thresholds must satisfy 0 < suggest ({Math.Truncate(suggest):0}) < park ({Math.Truncate(hard):0}) <= 100"));
        }
        if (!GatewayUses.Contains(GatewayUse, StringComparer.Ordinal))
            throw new HopperException($"gateway use is one of: {string.Join(", ", GatewayUses)}");
        if (!double.IsFinite(GuardIdleMinutes) || GuardIdleMinutes < MinGuardIdleMinutes || GuardIdleMinutes > MaxGuardIdleMinutes)
            throw new HopperException(FormattableString.Invariant(
                $"guard idle minutes must be at least {MinGuardIdleMinutes} and at most {MaxGuardIdleMinutes}"));
        foreach (var threshold in Profiles.Select(profile => profile.WeeklyBlockThreshold).Prepend(WeeklyBlockThreshold))
        {
            if (threshold is double value && (!double.IsFinite(value) || value <= 0 || value > 100))
                throw new HopperException("weekly block threshold must be above 0 and at most 100 (100 = off)");
        }
        Warmup.Validate("warm-up");
        foreach (var profile in Profiles) profile.Warmup?.Validate(profile.Name);
        // Before the profile is in the list: no session must start on it with that token.
        var forgotten = imported ? null : Gateway.ForgetSecrets(Profiles.Where(p => !p.IsGateway
            && !stored.Profiles.Exists(old => !old.IsGateway && old.Name.Equals(p.Name, StringComparison.OrdinalIgnoreCase))), paths);
        // The stored ntfy token belongs to the server it was stored for, not to the one that is entered next.
        if (Alerts.NtfyTokenServer is null && stored.Alerts.NtfyServer is { } server && server != Alerts.NtfyServer) Alerts.NtfyTokenServer = server;
        if (Alerts.NtfyServer is null) Alerts.NtfyTokenServer = null;
        FileIO.Encode(this, paths.Config);
        return forgotten;
    }
    public Profile? Profile(string name) => Profiles.Find(profile => profile.Name == name);
    public double Suggest(string name) => Profile(name)?.SuggestThreshold ?? SuggestThreshold;
    public double Hard(string name) => Profile(name)?.HardThreshold ?? HardThreshold;
    public double? WeeklyBlock(string name)
    {
        var threshold = Profile(name)?.WeeklyBlockThreshold ?? WeeklyBlockThreshold;
        return threshold < 100 ? threshold : null;
    }
    public string Display(string name) => Profile(name)?.DisplayName ?? name;
    public bool LabelClashes(string label, string name) =>
        Profiles.Exists(profile => profile.Name != name &&
            (profile.Name.Equals(label, StringComparison.OrdinalIgnoreCase) ||
             profile.DisplayName.Equals(label, StringComparison.OrdinalIgnoreCase)));

    public List<Profile> Order(IReadOnlyList<string> prefer, bool only)
    {
        var ordered = new List<Profile>();
        foreach (var name in prefer)
        {
            var profile = Profile(name) ?? throw new HopperException(
                $"unknown profile '{name}' (known: {string.Join(", ", Profiles.Select(profile => profile.Name))})");
            ordered.Add(profile);
        }
        if (!only) ordered.AddRange(Profiles.Where(profile => !prefer.Contains(profile.Name, StringComparer.Ordinal)));
        return ordered;
    }
}
