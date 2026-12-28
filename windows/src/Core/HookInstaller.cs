using System.Text.Json.Nodes;
using SessionHopper.Platform;

namespace SessionHopper;

public static class HookInstaller
{
    internal static string SettingsURL(Profile profile) => Os.Files.Resolve(Path.Combine(profile.Dir, "settings.json"));

    public static string HookCommand(string selfPath, string profile) =>
        $"{FileIO.ShellQuote(selfPath)} hook --profile {ProfileArgument(profile, FileIO.ShellQuote)}";

    public static string StatusLineCommand(string selfPath, string profile) =>
        $"{FileIO.ShellQuote(selfPath)} statusline --profile {ProfileArgument(profile, FileIO.ShellQuote)}";

    public static bool IsInstalled(Profile profile) =>
        IsOurs(FileIO.Obj(FileIO.JsonObject(FileIO.Read(SettingsURL(profile))), "statusLine"), "statusline");

    /// <summary>Anything of ours is in its settings: also the hook alone, after the user chose another status line.</summary>
    public static bool HasTraces(Profile profile)
    {
        if (IsInstalled(profile)) return true;
        var data = FileIO.Read(SettingsURL(profile));
        // Nobody can take them out of a broken file, and that has to be said.
        if (FileIO.JsonObject(data) is not { } settings) return data is not null && System.Text.Encoding.UTF8.GetString(data).Contains("sessionhopper", StringComparison.OrdinalIgnoreCase);
        var groups = FileIO.Arr(FileIO.Obj(settings, "hooks"), "StopFailure");
        return groups is not null && WithoutOurs(groups).ToJsonString() != groups.ToJsonString();
    }

    public static List<string> Install(Profile profile, HopperEnvironment env)
    {
        var (obj, did, path) = Load(profile, env);
        var hooks = FileIO.Obj(obj, "hooks") ?? new JsonObject();
        var groups = WithoutOurs(FileIO.Arr(hooks, "StopFailure"));
        var hook = new JsonObject { ["type"] = "command", ["timeout"] = 10 };
        if (OperatingSystem.IsWindows())
        {
            hook["command"] = env.SelfPath;
            hook["args"] = new JsonArray("hook", "--profile", profile.Name);
        }
        else hook["command"] = HookCommand(env.SelfPath, profile.Name);
        groups.Add((JsonNode)new JsonObject { ["hooks"] = new JsonArray(hook) });
        hooks["StopFailure"] = groups;
        if (hooks.Parent is null) obj["hooks"] = hooks;
        did.Add("StopFailure hook set");

        var command = StatusLineCommand(env.SelfPath, profile.Name);
        if (OperatingSystem.IsWindows())
        {
            var (shell, _) = Os.Processes.UserShell("", env.Vars);
            command = WindowsStatusLineCommand(env.SelfPath, profile.Name, shell);
        }

        var existing = FileIO.Obj(obj, "statusLine");
        if (!IsOurs(existing, "statusline"))
        {
            if (existing is not null)
            {
                FileIO.Write(FileIO.Sorted(existing), env.Paths.SavedStatusLine(profile.Name));
                did.Add("your status line is kept and still shown");
            }
            else FileIO.Remove(env.Paths.SavedStatusLine(profile.Name));
        }
        var ours = new JsonObject { ["type"] = "command", ["command"] = command };
        foreach (var key in new[] { "padding", "refreshInterval", "hideVimModeIndicator" })
            if (existing?.TryGetPropertyValue(key, out var value) == true) ours[key] = value?.DeepClone();
        obj["statusLine"] = ours;
        did.Add("status line set");
        Save(obj, path);
        return did;
    }

    public static List<string> Uninstall(Profile profile, HopperEnvironment env)
    {
        var (obj, did, path) = Load(profile, env);
        did.AddRange(TakeOut(obj, profile, env.Paths));
        Save(obj, path);
        FileIO.Remove(env.Paths.SavedStatusLine(profile.Name));
        return did;
    }

    /// <summary>The settings of <paramref name="profile"/> for another one: as they would be without us.</summary>
    internal static byte[] WithoutOurs(byte[] settings, Profile profile, StatePaths? paths)
    {
        if (!HasTraces(profile) || FileIO.JsonObject(settings) is not { } obj) return settings;
        TakeOut(obj, profile, paths);
        return System.Text.Encoding.UTF8.GetBytes(Text(obj));
    }

    private static List<string> TakeOut(JsonObject obj, Profile profile, StatePaths? paths)
    {
        var did = new List<string>();
        if (FileIO.Obj(obj, "hooks") is { } hooks)
        {
            var groups = WithoutOurs(FileIO.Arr(hooks, "StopFailure"));
            if (groups.Count == 0) hooks.Remove("StopFailure");
            else hooks["StopFailure"] = groups;
            if (hooks.Count == 0) obj.Remove("hooks");
            did.Add("StopFailure hook removed");
        }
        if (IsOurs(FileIO.Obj(obj, "statusLine"), "statusline"))
        {
            var saved = paths is { } p ? FileIO.JsonObject(FileIO.Read(p.SavedStatusLine(profile.Name))) : null;
            if (saved is null) obj.Remove("statusLine");
            else obj["statusLine"] = saved;
            did.Add(saved is null ? "status line removed" : "your status line restored");
        }
        return did;
    }

    private static (JsonObject Object, List<string> Lines, string Path) Load(Profile profile, HopperEnvironment env)
    {
        if (!FileIO.Exists(profile.Dir)) throw new HopperException($"profile dir {profile.Dir} does not exist");
        var path = SettingsURL(profile);
        if (FileIO.Read(path) is not { Length: > 0 } data) return (new(), [], path);
        var obj = FileIO.JsonObject(data) ?? throw new HopperException($"{path} is not a JSON object; fix it first, nothing was changed");
        var backup = BackupSettings(data, profile, env.Paths.BackupsDir);
        return (obj, [$"backup: {env.Tilde(backup)}"], path);
    }

    private static void Save(JsonObject obj, string path) => WriteSettings(obj, path);

    private static JsonArray WithoutOurs(JsonArray? value)
    {
        if (value is null) return new();
        var groups = (JsonArray)value.DeepClone();
        for (var i = groups.Count - 1; i >= 0; i--)
        {
            if (FileIO.Arr(groups[i] as JsonObject, "hooks") is not { } hooks) continue;
            var count = hooks.Count;
            for (var j = count - 1; j >= 0; j--)
                if (IsOurs(hooks[j] as JsonObject, "hook")) hooks.RemoveAt(j);
            if (count > 0 && hooks.Count == 0) groups.RemoveAt(i);
        }
        return groups;
    }

    internal static bool IsOurs(JsonObject? value, string kind)
    {
        if (FileIO.Str(value, "command") is not { } command) return false;
        if (FileIO.Arr(value, "args") is { Count: > 0 } args
            && args[0] is JsonValue arg && arg.TryGetValue<string>(out var verb) && verb == kind)
        {
            var exe = Path.GetFileNameWithoutExtension(command.Replace('\\', '/'));
            if (exe.Equals("sessionhopper", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return command.Contains("sessionhopper", StringComparison.Ordinal)
            && command.Contains(" " + kind, StringComparison.Ordinal);
    }

    internal static string WindowsStatusLineCommand(string selfPath, string profile, string shell)
    {
        var name = Path.GetFileNameWithoutExtension(shell.Replace('\\', '/'));
        if (name.Equals("bash", StringComparison.OrdinalIgnoreCase))
            return StatusLineCommand(selfPath.Replace('\\', '/'), profile);
        static string Quote(string text) => $"'{text.Replace("'", "''")}'";
        return $"& {Quote(selfPath)} statusline --profile {ProfileArgument(profile, Quote)}";
    }

    internal static void WriteSettings(JsonObject obj, string path) => FileIO.Write(Text(obj), path);

    private static string Text(JsonObject obj) => JsonNode.Parse(FileIO.Sorted(obj))!.ToJsonString(CoreJson.Pretty.Options) + "\n";

    internal static string BackupSettings(byte[] data, Profile profile, string dir)
    {
        // Concurrent edits in the same second must keep both snapshots.
        var name = FormattableString.Invariant($"{profile.Name}-settings-{(long)FileIO.Now()}-{Guid.NewGuid():N}.json");
        var path = Path.Combine(dir, name);
        FileIO.Write(data, path);
        return path;
    }

    private static string ProfileArgument(string profile, Func<string, string> quote) =>
        profile.Length > 0 && profile.All(c => char.IsLetterOrDigit(c) || c is '-' or '_') ? profile : quote(profile);
}
