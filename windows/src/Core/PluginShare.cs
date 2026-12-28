using System.Text.Json.Nodes;
using SessionHopper.Platform;

namespace SessionHopper;

public static class PluginShare
{
    public const string EnvVar = "CLAUDE_CODE_PLUGIN_CACHE_DIR";

    public static Profile? Base(HopperConfig config)
    {
        var claude = config.Profiles.Where(p => !p.IsGateway).ToList();
        foreach (var p in claude.Where(p => p.SharePlugins == true))
        {
            var root = FileIO.Str(FileIO.Obj(Settings(p), "env"), EnvVar);
            if (claude.Find(b => b.Name != p.Name && Path.Combine(b.Dir, "plugins") == root) is { } original)
                return original;
        }
        return claude.FirstOrDefault();
    }

    public static string? Root(HopperConfig config) => Base(config) is { } profile ? Path.Combine(profile.Dir, "plugins") : null;

    internal static string SettingsURL(Profile profile) => HookInstaller.SettingsURL(profile);

    public static List<Profile> Sharing(HopperConfig config)
    {
        var name = Base(config)?.Name;
        return config.Profiles.FindAll(p => p.SharePlugins == true && !p.IsGateway && p.Name != name);
    }

    internal delegate void Change(ref JsonObject settings);

    internal static void EditSettings(Profile profile, Change change) => EditSettings(profile, change, null, out _);

    private static bool EditSettings(Profile profile, Change change, string? backupsDir, out string? backup)
    {
        var path = SettingsURL(profile);
        var data = FileIO.Read(path);
        var obj = data is null ? new JsonObject() : FileIO.JsonObject(data)
            ?? throw new HopperException($"{path} is not a JSON object; left alone");
        var before = (JsonObject)obj.DeepClone();
        change(ref obj);
        backup = null;
        if (Same(before, obj)) return false;
        if (data is not null && backupsDir is not null) backup = HookInstaller.BackupSettings(data, profile, backupsDir);
        HookInstaller.WriteSettings(obj, path);
        return true;
    }

    internal static bool Same(JsonNode? a, JsonNode? b) => JsonNode.DeepEquals(a, b);

    public static string? Set(bool on, string name, ref HopperConfig config, string? backupsDir = null)
    {
        var i = config.Profiles.FindIndex(p => p.Name == name);
        if (i < 0) throw new HopperException($"no profile named {name}");
        var profile = config.Profiles[i];
        if (profile.IsGateway) throw new HopperException($"{name} runs on an API key; plugins are shared between Claude profiles");
        var @base = Base(config) ?? throw new HopperException("no Claude profile to share from");
        if (name == @base.Name) throw new HopperException($"{name} is the base profile: the others share its plugins");
        var root = on ? Path.Combine(@base.Dir, "plugins") : null;
        EditSettings(profile, (ref JsonObject settings) =>
        {
            var env = FileIO.Obj(settings, "env") ?? new JsonObject();
            if (on) env[EnvVar] = root;
            else env.Remove(EnvVar);
            if (env.Count == 0) settings.Remove("env");
            else if (env.Parent is null) settings["env"] = env;
        }, backupsDir, out var backup);
        var profiles = config.Profiles.ToList();
        profiles[i] = profile with { SharePlugins = on ? true : null };
        config = config with { Profiles = profiles };
        return backup;
    }

    internal static JsonObject Settings(Profile profile) => FileIO.JsonObject(FileIO.Read(SettingsURL(profile))) ?? new();

    internal static HashSet<string> Installed(string root) => new(PluginEntries(root).Select(p => p.Key), StringComparer.Ordinal);

    public static List<string> Sync(HopperConfig config) => Sync(config, null);

    private static List<string> Sync(HopperConfig config, string? backupsDir)
    {
        if (Base(config) is not { } @base) return [];
        var profiles = Sharing(config);
        if (profiles.Count == 0) return [];
        var baseData = FileIO.Read(SettingsURL(@base));
        var baseSettings = FileIO.JsonObject(baseData);
        if (baseData is not null && baseSettings is null)
            return [$"{@base.Name}: settings.json is not a JSON object; plugin on/off lists not synced"];

        var have = Installed(Path.Combine(@base.Dir, "plugins"));
        var baseOn = FileIO.Obj(baseSettings, "enabledPlugins") ?? new JsonObject();
        var promoted = new List<string>();
        foreach (var p in profiles)
        {
            var own = FileIO.Obj(Settings(p), "enabledPlugins") ?? new JsonObject();
            foreach (var (key, _) in own)
            {
                if (!baseOn.ContainsKey(key) && FileIO.Bool(own, key) == true && have.Contains(key))
                {
                    baseOn[key] = true;
                    promoted.Add(key);
                }
            }
        }
        var lines = new List<string>();
        if (promoted.Count > 0 && FileIO.Try(() => EditSettings(@base, (ref JsonObject settings) =>
            settings["enabledPlugins"] = baseOn.DeepClone(), backupsDir, out _)))
        {
            lines.Add($"{@base.Name}: turned on {string.Join(", ", promoted.Order(StringComparer.Ordinal))} (installed and on in another profile)");
        }
        baseSettings = Settings(@base);
        var market = baseSettings["extraKnownMarketplaces"];
        foreach (var p in profiles)
        {
            try
            {
                List<string> changed = [];
                var written = EditSettings(p, (ref JsonObject settings) =>
                {
                    var own = FileIO.Obj(settings, "enabledPlugins") ?? new JsonObject();
                    changed = own.Select(kv => kv.Key).Union(baseOn.Select(kv => kv.Key), StringComparer.Ordinal)
                        .Where(key => !Same(own[key], baseOn[key])).Order(StringComparer.Ordinal).ToList();
                    settings["enabledPlugins"] = baseOn.DeepClone();
                    if (baseSettings.ContainsKey("extraKnownMarketplaces"))
                        settings["extraKnownMarketplaces"] = market?.DeepClone();
                    else settings.Remove("extraKnownMarketplaces");
                }, backupsDir, out _);
                if (written)
                    lines.Add($"{p.Name}: plugin on/off list now equals {@base.Name}'s"
                        + (changed.Count == 0 ? "" : $" (changed: {string.Join(", ", changed)})"));
            }
            catch (Exception e) when (FileIO.IsFileError(e)) { lines.Add($"{p.Name}: {e.Message}"); }
        }
        return lines;
    }

    public static List<string> Problems(HopperConfig config)
    {
        if (Base(config) is not { } @base) return [];
        var root = Path.Combine(@base.Dir, "plugins");
        var lines = new List<string>();
        var baseOn = FileIO.Obj(Settings(@base), "enabledPlugins") ?? new JsonObject();
        foreach (var p in Sharing(config))
        {
            var own = Settings(p);
            if (FileIO.Str(FileIO.Obj(own, "env"), EnvVar) != root)
                lines.Add($"{p.Name}: settings.json env {EnvVar} is not {root} (run: sessionhopper profiles share-plugins {p.Name})");
            if (!Same(baseOn, FileIO.Obj(own, "enabledPlugins") ?? new JsonObject()))
                lines.Add($"{p.Name}: its plugin on/off list differs from {@base.Name}'s (run: sessionhopper plugins sync)");
        }
        var prefix = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
        var outside = PluginEntries(root).SelectMany(p => (p.Value as JsonArray)?.OfType<JsonObject>() ?? [])
            .Select(p => FileIO.Str(p, "installPath")).Count(path => path is not null && !path.StartsWith(prefix, StringComparison.Ordinal));
        if (outside > 0) lines.Add(FormattableString.Invariant($"{outside} plugin install(s) recorded outside {root}"));
        return lines;
    }

    public static int Run(IReadOnlyList<string> args, HopperEnvironment env)
    {
        var config = HopperConfig.Load(env.Paths);
        if (Base(config) is not { } @base)
        {
            Console.Error.Write("no Claude profile to run plugin commands on\n");
            return 127;
        }
        if (Claude.Locate(env) is not { } claude)
        {
            Console.Error.Write("claude not found on PATH\n");
            return 127;
        }
        IDisposable? held = null;
        try { held = Os.Files.Lock(Path.Combine(@base.Dir, "plugins", ".sessionhopper.lock")); }
        catch (Exception e) when (FileIO.IsFileError(e)) { }
        using (held)
        {
            var status = Claude.RunInTerminal(claude, ["plugin", .. args], Profiles.Environment(@base, env.Vars));
            Sync(HopperConfig.Load(env.Paths), env.Paths.BackupsDir);
            return status;
        }
    }

    private static JsonObject PluginEntries(string root) =>
        FileIO.Obj(FileIO.JsonObject(FileIO.Read(Path.Combine(root, "installed_plugins.json"))), "plugins") ?? new();
}
