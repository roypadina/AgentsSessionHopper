using System.Text.Json;
using System.Text.Json.Serialization;

namespace SessionHopper.App;

/// <summary>What the tray icon tells about usage.</summary>
public enum TrayMode { Fullest, EachActive, Chosen, Off }

/// <summary>
/// The choices that only the app knows (Swift: UserDefaults), in <c>app.json</c> in the state folder. Only the one running app reads and
/// writes it. Never changed in place: <see cref="AppModel.ChangeSettings"/>.
/// </summary>
public sealed record AppSettings
{
    /// <summary>Ask with a pop-up when a session should move. The engine's own alerts come anyway.</summary>
    public bool NotificationsEnabled { get; init; } = true;
    public TrayMode TrayMode { get; init; } = TrayMode.Fullest;
    /// <summary>Names of the profiles for <see cref="App.TrayMode.Chosen"/>.</summary>
    public IReadOnlyList<string> TrayProfiles { get; init; } = [];
    /// <summary>"Ctrl+Alt+H", or "" for none.</summary>
    public string Shortcut { get; init; } = "";
    public bool ShowSpend { get; init; }
    /// <summary>In a group of alerts every row is open, instead of one after a click.</summary>
    public bool GroupAlwaysExpanded { get; init; }
    public bool DidShowWelcome { get; init; }
    /// <summary>Where the Settings window stood, in the words of the window system; "" for its usual place.</summary>
    public string SettingsPlace { get; init; } = "";

    internal static string File(StatePaths paths) => Path.Combine(paths.Root, "app.json");

    internal static AppSettings Load(StatePaths paths)
    {
        if (FileIO.Read(File(paths)) is not { Length: > 0 } data) return new();
        try { return JsonSerializer.Deserialize(data, AppSettingsJson.Default.AppSettings) ?? new(); }
        catch (JsonException) { return new(); }
    }

    internal void Save(StatePaths paths) => FileIO.Write(JsonSerializer.SerializeToUtf8Bytes(this, AppSettingsJson.Default.AppSettings), File(paths));
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true, UseStringEnumConverter = true,
    RespectNullableAnnotations = true)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class AppSettingsJson : JsonSerializerContext;
