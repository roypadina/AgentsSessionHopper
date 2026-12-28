using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SessionHopper.Platform;

namespace SessionHopper;

/// <summary>Swift's <c>FileIO</c> on top of <see cref="IFiles"/>, plus readers for loose JSON that answer null on a wrong type.</summary>
internal static class FileIO
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    internal static bool Exists(string path) => Os.Files.Exists(path);
    internal static byte[]? Read(string path) => Os.Files.Read(path);

    /// <summary>Null when there is no such file or it is not UTF-8.</summary>
    internal static string? ReadString(string path)
    {
        if (Read(path) is not { } data) return null;
        try { return Utf8.GetString(data); }
        catch (DecoderFallbackException) { return null; }
    }

    /// <summary>A log of lines, null when there is none. A letter cut in half (disk full, power gone) spoils its own line, not the whole log.</summary>
    internal static string? ReadLog(string path) => Read(path) is { } data ? Encoding.UTF8.GetString(data) : null;

    internal static void Write(byte[] data, string path) => Os.Files.Replace(path, data);
    internal static void Write(string text, string path) => Write(Encoding.UTF8.GetBytes(text), path);

    // Swift says `try?` for these two: a flag that cannot be set or removed must not stop a hook or the supervisor.
    internal static void Touch(string path) { try { Write([], path); } catch (Exception e) when (IsFileError(e)) { } }
    internal static void Remove(string path) { try { Os.Files.Remove(path); } catch (Exception e) when (IsFileError(e)) { } }

    /// <summary>For the places where Swift says <c>try?</c> on a write.</summary>
    internal static bool Try(Action write) { try { write(); return true; } catch (Exception e) when (IsFileError(e)) { return false; } }

    /// <summary>For the places where Swift says <c>try?</c> on a read, and one that is busy may count as "not known".</summary>
    internal static T? Try<T>(Func<T?> read) { try { return read(); } catch (Exception e) when (IsFileError(e)) { return default; } }

    internal static bool IsFileError(Exception e) => e is IOException or UnauthorizedAccessException or HopperException;

    /// <summary>A file with something in it.</summary>
    internal static bool HasContent(string path) => Os.Files.Size(path) > 0;
    internal static double? Modified(string path) => Os.Files.Modified(path);

    internal static JsonObject? JsonObject(byte[]? data)
    {
        if (data is null || data.Length == 0) return null;
        try
        {
            data = Utf8Json(data);
            try { return JsonNode.Parse(data, documentOptions: new() { AllowDuplicateProperties = false }) as JsonObject; }
            catch (JsonException)
            {
                using var document = JsonDocument.Parse(data);
                return LastKeys(document.RootElement) as JsonObject;
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or DecoderFallbackException) { return null; }
    }

    /// <summary>
    /// .NET throws for a key that is there twice, and only when the object is used. Claude Code takes the last one, and a file of its own that
    /// we write back must go on meaning the same (Swift takes the first).
    /// </summary>
    private static JsonNode? LastKeys(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var obj = new JsonObject();
                foreach (var property in element.EnumerateObject()) obj[property.Name] = LastKeys(property.Value);
                return obj;
            case JsonValueKind.Array:
                return new JsonArray([.. element.EnumerateArray().Select(LastKeys)]);
            default:
                return JsonValue.Create(element.Clone());
        }
    }

    /// <summary>JSON as PowerShell 5.1 and Notepad may have saved it: with a mark in front, or in UTF-16.</summary>
    internal static byte[] Utf8Json(byte[] data)
    {
        if (data is [0xEF, 0xBB, 0xBF, ..]) return data[3..];
        // JSON starts with an ASCII character, so a zero byte tells UTF-16 without a mark.
        bool little = data is [0xFF, 0xFE, ..] or [not 0, 0, ..], big = data is [0xFE, 0xFF, ..] or [0, not 0, ..];
        if (!little && !big) return data;
        return Encoding.UTF8.GetBytes(new UnicodeEncoding(big, byteOrderMark: false, throwOnInvalidBytes: true).GetString(data).TrimStart('\uFEFF'));
    }

    internal static JsonObject? JsonObject(string? text) => JsonObject(text is null ? null : Encoding.UTF8.GetBytes(text));

    internal static T? Decode<T>(string path)
    {
        if (Read(path) is not { Length: > 0 } data) return default;
        try { return JsonSerializer.Deserialize(Utf8Json(data), CoreJson.Compact.TypeInfo<T>()); }
        catch (Exception e) when (e is JsonException or InvalidOperationException or DecoderFallbackException) { return default; }
    }

    internal static void Encode<T>(T value, string path) => Write(JsonSerializer.SerializeToUtf8Bytes(value, CoreJson.Pretty.TypeInfo<T>()), path);

    /// <summary>One line at the end of a log that several processes write.</summary>
    internal static void AppendLine(string line, string path)
    {
        try { Os.Files.Append(path, Encoding.UTF8.GetBytes(line + "\n")); }
        catch (Exception e) when (IsFileError(e)) { }
    }

    /// <summary>Single-quoted for a POSIX shell (Git Bash, <c>/bin/sh</c>).</summary>
    internal static string ShellQuote(string text) => "'" + text.Replace("'", "'\\''") + "'";

    internal static bool IsAlive(int pid, long? started = null) => pid > 0 && Os.Processes.IsAlive(pid, started);

    internal static double Now() => (DateTimeOffset.UtcNow - DateTimeOffset.UnixEpoch).TotalSeconds;

    /// <summary>"2026-12-27T23:15:04+02:00", and "Z" at offset zero, as Swift's ISO8601DateFormatter writes it.</summary>
    internal static string IsoNow()
    {
        var now = DateTimeOffset.Now;
        return now.ToString(now.Offset == TimeSpan.Zero ? "yyyy-MM-dd'T'HH:mm:ss'Z'" : "yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
    }

    /// <summary>Compact JSON with the keys in order, at every depth.</summary>
    internal static string Sorted(JsonNode value) => Order(value)!.ToJsonString(CoreJson.Compact.Options);

    private static JsonNode? Order(JsonNode? node) => node switch
    {
        JsonObject o => new JsonObject(o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, Order(p.Value)))),
        JsonArray a => new JsonArray([.. a.Select(Order)]),
        _ => node?.DeepClone(),
    };

    internal static string? Str(JsonObject? obj, string key) => Kind(obj, key) == JsonValueKind.String ? Text(obj![key]!) : null;
    internal static double? Num(JsonObject? obj, string key) =>
        Kind(obj, key) == JsonValueKind.Number && double.TryParse(obj![key]!.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : null;
    internal static bool? Bool(JsonObject? obj, string key) => Kind(obj, key) switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null };
    internal static JsonObject? Obj(JsonObject? obj, string key) => Node(obj, key) as JsonObject;
    internal static JsonArray? Arr(JsonObject? obj, string key) => Node(obj, key) as JsonArray;

    private static JsonNode? Node(JsonObject? obj, string key) => obj is not null && obj.TryGetPropertyValue(key, out var n) ? n : null;
    private static JsonValueKind Kind(JsonObject? obj, string key) => Node(obj, key)?.GetValueKind() ?? JsonValueKind.Undefined;

    /// <summary>Half a surrogate pair in the text makes .NET throw.</summary>
    private static string? Text(JsonNode node)
    {
        try { return node.GetValue<string>(); }
        catch (InvalidOperationException) { return null; }
    }
}
