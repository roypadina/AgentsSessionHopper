using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace SessionHopper;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, RespectNullableAnnotations = true,
    GenerationMode = JsonSourceGenerationMode.Metadata,
    Converters =
    [
        typeof(CoreJsonList<Profile>), typeof(CoreJsonList<AlertRecord>), typeof(CoreJsonList<WarmupState.Send>),
        typeof(CoreJsonList<Warmup.Row>), typeof(CoreJsonList<SessionRecord>), typeof(CoreJsonList<LiveSession>),
        typeof(CoreJsonList<HopperEvent>), typeof(CoreJsonList<string>),
        typeof(CoreJsonDictionary<string>), typeof(CoreJsonDictionary<AlertRule>),
        typeof(CoreJsonDictionary<Dictionary<string, AlertRule>>), typeof(CoreJsonDictionary<Alerts.Memory>),
        typeof(CoreJsonDictionary<ProfileLimits>), typeof(CoreJsonDictionary<ProfileSample>),
        typeof(CoreJsonDictionary<WarmupState.Profile>),
    ])]
[JsonSerializable(typeof(HopperConfig))]
[JsonSerializable(typeof(Profile))]
[JsonSerializable(typeof(AlertStyle))]
[JsonSerializable(typeof(AlertKind))]
[JsonSerializable(typeof(AlertRule))]
[JsonSerializable(typeof(AlertSettings))]
[JsonSerializable(typeof(AlertRecord))]
[JsonSerializable(typeof(Alerts.Memory))]
[JsonSerializable(typeof(WarmupSettings))]
[JsonSerializable(typeof(WarmupState))]
[JsonSerializable(typeof(WarmupState.Send))]
[JsonSerializable(typeof(WarmupState.Profile), TypeInfoPropertyName = "WarmupProfile")]
[JsonSerializable(typeof(Warmup.Row))]
[JsonSerializable(typeof(LimitWindow))]
[JsonSerializable(typeof(ProfileLimits))]
[JsonSerializable(typeof(SessionRecord))]
[JsonSerializable(typeof(PendingMove))]
[JsonSerializable(typeof(Suggestion))]
[JsonSerializable(typeof(LiveSession))]
[JsonSerializable(typeof(GuardState))]
[JsonSerializable(typeof(GuardState.Phase))]
[JsonSerializable(typeof(GuardState.Candidate))]
[JsonSerializable(typeof(HopperEvent))]
[JsonSerializable(typeof(ProfileSample))]
[JsonSerializable(typeof(HopperSnapshot))]
[JsonSerializable(typeof(List<Profile>))]
[JsonSerializable(typeof(List<AlertRecord>))]
[JsonSerializable(typeof(List<WarmupState.Send>))]
[JsonSerializable(typeof(List<Warmup.Row>))]
[JsonSerializable(typeof(List<SessionRecord>))]
[JsonSerializable(typeof(List<LiveSession>))]
[JsonSerializable(typeof(List<HopperEvent>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(List<int>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<string, double>))]
[JsonSerializable(typeof(Dictionary<string, AlertRule>))]
[JsonSerializable(typeof(Dictionary<string, Dictionary<string, AlertRule>>))]
[JsonSerializable(typeof(Dictionary<string, Alerts.Memory>))]
[JsonSerializable(typeof(Dictionary<string, ProfileLimits>))]
[JsonSerializable(typeof(Dictionary<string, ProfileSample>))]
[JsonSerializable(typeof(Dictionary<string, WarmupState.Profile>))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(JsonArray))]
[JsonSerializable(typeof(JsonNode))]
internal sealed partial class CoreJson : JsonSerializerContext
{
    internal static CoreJson Compact => Formats.Compact;
    internal static CoreJson Pretty => Formats.Pretty;

    private static class Formats
    {
        internal static CoreJson Compact { get; } = Create(indented: false);
        internal static CoreJson Pretty { get; } = Create(indented: true);
    }

    private static CoreJson Create(bool indented) => new(new JsonSerializerOptions(Default.Options)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = indented,
    });

    internal JsonTypeInfo<T> TypeInfo<T>() => (JsonTypeInfo<T>?)GetTypeInfo(typeof(T))
        ?? throw new NotSupportedException($"No JSON metadata for {typeof(T)}.");
}

// Swift's custom decoders default particular fields on null and, for four config fields, on a type mismatch.
internal static class CoreJsonDefaults
{
    internal abstract class Field<T> : JsonConverter<T>
    {
        protected abstract T Fallback { get; }
        protected virtual bool Tolerant => false;
        public override bool HandleNull => true;

        public override T Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Null) return Fallback;
            var info = (JsonTypeInfo<T>)options.GetTypeInfo(type);
            if (!Tolerant) return JsonSerializer.Deserialize(ref reader, info)!;

            // Consume the entire field even if decoding a nested value fails.
            using var json = JsonDocument.ParseValue(ref reader);
            try { return json.RootElement.Deserialize(info)!; }
            catch (JsonException) { return Fallback; }
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, value, (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T)));
    }

    internal sealed class EmptyProfiles : Field<List<Profile>>
    {
        protected override List<Profile> Fallback => [];
    }

    internal sealed class SuggestThreshold : Field<double>
    {
        protected override double Fallback => 85;
    }

    internal sealed class HardThreshold : Field<double>
    {
        protected override double Fallback => 97;
    }

    internal sealed class False : Field<bool>
    {
        protected override bool Fallback => false;
    }

    internal sealed class True : Field<bool>
    {
        protected override bool Fallback => true;
    }

    internal sealed class GatewayUse : Field<string>
    {
        protected override string Fallback => "last";
    }

    internal sealed class EmptyAlerts : Field<AlertSettings>
    {
        protected override AlertSettings Fallback => new();
    }

    internal sealed class EmptyWarmup : Field<WarmupSettings>
    {
        protected override WarmupSettings Fallback => new();
    }

    internal class EmptyNames : Field<Dictionary<string, string>>
    {
        protected override Dictionary<string, string> Fallback => new(StringComparer.Ordinal);
    }

    internal sealed class EmptyStrings : Field<List<string>>
    {
        protected override List<string> Fallback => [];
    }

    internal sealed class AlertStyles : EmptyNames
    {
        protected override bool Tolerant => true;
    }

    internal sealed class IdleGuard : Field<bool>
    {
        protected override bool Fallback => true;
        protected override bool Tolerant => true;
    }

    internal sealed class GuardIdleMinutes : Field<double>
    {
        protected override double Fallback => 20;
        protected override bool Tolerant => true;
    }

    internal sealed class WeeklyBlockThreshold : Field<double>
    {
        protected override double Fallback => 100;
        protected override bool Tolerant => true;
    }
}

// Nullable-annotation enforcement in System.Text.Json does not cover collection elements.
internal sealed class CoreJsonList<T> : JsonConverter<List<T>> where T : class
{
    public override List<T> Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartArray) throw new JsonException("Expected an array.");

        var info = (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T));
        var result = new List<T>();
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray) return result;
            result.Add(JsonSerializer.Deserialize(ref reader, info) ?? throw new JsonException("Unexpected null array element."));
        }
        throw new JsonException("Incomplete array.");
    }

    public override void Write(Utf8JsonWriter writer, List<T> value, JsonSerializerOptions options)
    {
        var info = (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T));
        writer.WriteStartArray();
        foreach (var item in value)
            JsonSerializer.Serialize(writer, item ?? throw new JsonException("Unexpected null array element."), info);
        writer.WriteEndArray();
    }
}

internal sealed class CoreJsonDictionary<T> : JsonConverter<Dictionary<string, T>> where T : class
{
    public override Dictionary<string, T> Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject) throw new JsonException("Expected an object.");

        var info = (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T));
        var result = new Dictionary<string, T>(StringComparer.Ordinal);
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) return result;
            if (reader.TokenType != JsonTokenType.PropertyName) break;
            var key = reader.GetString()!;
            if (!reader.Read()) break;
            result[key] = JsonSerializer.Deserialize(ref reader, info) ?? throw new JsonException("Unexpected null object value.");
        }
        throw new JsonException("Incomplete object.");
    }

    public override void Write(Utf8JsonWriter writer, Dictionary<string, T> value, JsonSerializerOptions options)
    {
        var info = (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T));
        writer.WriteStartObject();
        foreach (var (key, item) in value)
        {
            writer.WritePropertyName(key);
            JsonSerializer.Serialize(writer, item ?? throw new JsonException("Unexpected null object value."), info);
        }
        writer.WriteEndObject();
    }
}

// Codable raw-value enums accept exact strings.
internal abstract class CoreJsonEnum<T> : JsonConverter<T> where T : struct, Enum
{
    internal abstract string RawValue(T value);

    internal T? Parse(string? rawValue)
    {
        foreach (var value in Enum.GetValues<T>())
            if (RawValue(value) == rawValue) return value;
        return null;
    }

    public override T Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
        (reader.TokenType == JsonTokenType.String ? Parse(reader.GetString()) : null)
        ?? throw new JsonException($"Invalid {typeof(T).Name}.");

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
        writer.WriteStringValue(RawValue(value));
}
