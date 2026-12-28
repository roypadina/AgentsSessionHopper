using System.Collections;

namespace SessionHopper.Tests.Bench;

/// <summary>
/// The environment of everything the bench starts. A real Claude Code in it cannot reach an account, the network, the user's own Claude
/// folders, or its updater. <see cref="Win32.Start"/> refuses to start anything without it.
/// </summary>
internal static class SafeEnvironment
{
    private static readonly string[] switches =
    [
        "DISABLE_UPDATES", "DISABLE_AUTOUPDATER", "CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC", "DISABLE_TELEMETRY", "DISABLE_ERROR_REPORTING",
        "CLAUDE_CODE_DISABLE_OFFICIAL_MARKETPLACE_AUTOINSTALL",
    ];

    /// <summary>What Windows itself and programs like Git Bash need. Everything else of the user stays outside.</summary>
    private static readonly string[] kept =
    [
        "SystemRoot", "SystemDrive", "windir", "ComSpec", "PATHEXT", "PATH", "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE", "OS", "ProgramData",
        "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "CommonProgramFiles", "PSModulePath", "DOTNET_ROOT", "USERNAME", "COMPUTERNAME",
    ];

    /// <summary>
    /// For the test folder <paramref name="root"/>, whose <c>home</c> is the user folder. <paramref name="profile"/>: the config folder, or
    /// null for the default one, where the variable is not set.
    /// </summary>
    public static Dictionary<string, string> Make(string root, string api, string? profile = null, string token = "fake-token")
    {
        var home = Path.Combine(root, "home");
        var e = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry v in Environment.GetEnvironmentVariables())
            if (kept.Contains((string)v.Key, StringComparer.OrdinalIgnoreCase)) e[(string)v.Key] = (string)v.Value!;
        // Our own programs by name, as the engine does it for its sessions.
        e["PATH"] = AppContext.BaseDirectory.TrimEnd('\\') + ";" + e.GetValueOrDefault("PATH");
        e["BENCH_ROOT"] = root;
        e["USERPROFILE"] = home;
        e["HOMEDRIVE"] = Path.GetPathRoot(home)!.TrimEnd('\\');
        e["HOMEPATH"] = home[Path.GetPathRoot(home)!.TrimEnd('\\').Length..];
        e["APPDATA"] = Path.Combine(home, "AppData", "Roaming");
        e["LOCALAPPDATA"] = Path.Combine(home, "AppData", "Local");
        e["TEMP"] = e["TMP"] = Path.Combine(root, "tmp");
        foreach (var s in switches) e[s] = "1";
        e["ANTHROPIC_BASE_URL"] = api;
        e["ANTHROPIC_AUTH_TOKEN"] = token;
        // Whatever asks for an outside address all the same is refused by the fake API, which writes the address down.
        e["HTTPS_PROXY"] = e["HTTP_PROXY"] = api;
        e["NO_PROXY"] = "127.0.0.1,localhost";
        if (profile != null) e["CLAUDE_CONFIG_DIR"] = profile;
        return e;
    }

    /// <summary>Throws unless <paramref name="env"/> is as safe as <see cref="Make"/> made it. Whoever changes it is checked again.</summary>
    public static void Check(IReadOnlyDictionary<string, string> env)
    {
        string Value(string name) => env.FirstOrDefault(v => v.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value ?? "";
        void Must(bool ok, string why) { if (!ok) throw new InvalidOperationException("not started, the environment is not safe: " + why); }

        var root = Value("BENCH_ROOT");
        Must(root.Length > 3 && Path.IsPathFullyQualified(root) && File.Exists(Path.Combine(root, TestFolder.Marker)), "no test folder");
        bool Inside(string p) => Path.IsPathFullyQualified(p) && Path.GetFullPath(p).StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        Must(Inside(Value("USERPROFILE")), "USERPROFILE is not a test folder");
        var profile = Value("CLAUDE_CONFIG_DIR");
        Must(profile == "" || Inside(profile), "CLAUDE_CONFIG_DIR is not a test folder");
        var settings = Path.Combine(profile == "" ? Path.Combine(Value("USERPROFILE"), ".claude") : profile, "settings.json");
        Must(File.Exists(settings) && File.ReadAllText(settings).Contains("\"disableDeepLinkRegistration\":\"disable\""),
             "without that setting Claude Code writes its link handler into the registry");
        foreach (var s in switches) Must(Value(s) == "1", s + " is not 1");
        foreach (var a in new[] { "ANTHROPIC_BASE_URL", "HTTPS_PROXY", "HTTP_PROXY" })
            Must(Value(a).StartsWith("http://127.0.0.1:", StringComparison.Ordinal), a + " is not the fake API");
        Must(Value("NO_PROXY") == "127.0.0.1,localhost", "NO_PROXY");
        foreach (var t in new[] { "ANTHROPIC_AUTH_TOKEN", "CLAUDE_CODE_OAUTH_TOKEN", "ANTHROPIC_API_KEY" })
            Must(Value(t) == "" || Value(t).StartsWith("fake-", StringComparison.Ordinal), t + " is not a fake one");
    }
}
