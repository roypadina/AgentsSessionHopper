using System.Diagnostics;
using System.Globalization;
using System.Text;
using SessionHopper.Platform;

namespace SessionHopper;

public static class Profiles
{
    /// <summary>
    /// <c>~/.claude</c> and <c>~/.claude-*</c> / <c>~/.claudeN</c> directories that look like Claude Code profiles.
    /// Read-only: lists directory names, opens nothing inside them.
    /// </summary>
    public static List<Profile> Discover(string home)
    {
        List<string> names;
        try { names = [.. Directory.EnumerateFileSystemEntries(home).Select(p => Path.GetFileName(p))]; }
        catch (Exception e) when (FileIO.IsFileError(e)) { return []; }
        // A profile has at least one of these (what Claude Code writes into CLAUDE_CONFIG_DIR);
        // plain `.claude-something` tool folders don't. Backup/scratch copies of a profile do, so skip them by name.
        string[] markers = ["settings.json", "projects", ".claude.json"], copies = ["backup", "swap", "bak", "tmp"];
        return
        [
            .. names.Where(n => n == ".claude" || n.StartsWith(".claude-", StringComparison.Ordinal)
                    || (n.StartsWith(".claude", StringComparison.Ordinal) && n[7..].All(char.IsNumber)))
                .OrderBy(n => n == ".claude" ? "" : n, StringComparer.Ordinal)
                .Where(n => Directory.Exists(Path.Combine(home, n)))
                .Where(n => n == ".claude" || (!copies.Any(n.ToLowerInvariant().Contains) && markers.Any(m => Path.Exists(Path.Combine(home, n, m)))))
                .Select(n => new Profile(Name(n), Path.Combine(home, n), n != ".claude")),
        ];
    }

    /// <summary>The discovered ones that are not in the list. The same folder may be written differently there.</summary>
    public static List<Profile> FindNew(string home, HopperConfig config) => Discover(home).FindAll(p => !config.Profiles.Exists(known => SamePath(known.Dir, p.Dir)));

    /// <summary><c>.claude</c> → default, <c>.claude-work</c> → work, <c>.claude3</c> → claude3.</summary>
    public static string Name(string entry)
    {
        if (entry == ".claude") return "default";
        return entry.StartsWith(".claude-", StringComparison.Ordinal) ? entry[8..] : entry[1..];
    }

    /// <summary>
    /// The login email Claude Code keeps in <c>.claude.json</c> (<c>oauthAccount.emailAddress</c>); not a credential.
    /// Claude Code reads <c>&lt;CLAUDE_CONFIG_DIR&gt;/.claude.json</c>, or <c>~/.claude.json</c> when the variable is unset.
    /// Null: gateway profile, no file, or no such field.
    /// </summary>
    public static string? Email(Profile profile, string home)
    {
        if (profile.IsGateway) return null;
        var file = Path.Combine(profile.Dir, ".claude.json");
        string[] files = profile.ExportConfigDir ? [file] : [Path.Combine(home, ".claude.json"), file];
        foreach (var f in files)
        {
            byte[]? data;
            try { data = FileIO.Read(f); }
            catch (Exception e) when (FileIO.IsFileError(e)) { continue; }
            if (FileIO.Str(FileIO.Obj(FileIO.JsonObject(data), "oauthAccount"), "emailAddress") is { Length: > 0 } email) return email;
        }
        return null;
    }

    public static bool IsValidName(string name)
    {
        var chars = StringInfo.ParseCombiningCharacters(name);
        return chars.Length is > 0 and <= 32 && !IsReserved(name) && chars.All(at =>
            Rune.TryGetRuneAt(name, at, out var c) && (Rune.IsLetter(c) || Rune.IsNumber(c) || c.Value is '-' or '_'));
    }

    /// <summary>Names of devices: Windows opens the device, not a file, whatever folder and ending follow.</summary>
    private static bool IsReserved(string name)
    {
        var n = name.ToLowerInvariant();
        return n is "con" or "prn" or "aux" or "nul"
            || (n.Length == 4 && (n.StartsWith("com", StringComparison.Ordinal) || n.StartsWith("lpt", StringComparison.Ordinal)) && "0123456789¹²³".Contains(n[3]));
    }

    /// <summary>
    /// The profile that already has <paramref name="name"/>, letter case aside: the files we keep per profile would be the same ones.
    /// </summary>
    public static string? NameClash(string name, HopperConfig config) =>
        config.Profiles.Find(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))?.Name;

    /// <summary>The transcript store every profile must share for a session to move between them.</summary>
    public static string ProjectsDir(HopperConfig config, string home) =>
        Os.Files.Resolve(Path.Combine(config.Profiles.FirstOrDefault()?.Dir ?? Path.Combine(home, ".claude"), "projects"));

    /// <summary>Where Claude Code saves the conversations of <paramref name="profile"/>.</summary>
    internal static string Projects(Profile profile, string home) =>
        Os.Files.Resolve(Path.Combine(profile.ExportConfigDir ? profile.Dir : Path.Combine(home, ".claude"), "projects"));

    /// <summary>
    /// Items shared with the base profile when "share my setup" is on. <c>settings.json</c> is copied instead:
    /// Claude Code rewrites it by temp file + rename, which would replace a symlink.
    /// <c>tasks</c> (<c>todos</c> before Claude Code moved task lists there) and <c>file-history</c> carry a session's task list
    /// and /rewind checkpoints across a move.
    /// <c>sessions</c> is Claude Code's live-session registry: one list lets sessions on every account find each other
    /// (<c>@name</c>, <c>/peers</c>, SendMessage). Undocumented Claude Code behaviour; <c>doctor</c> shows whether it is on.
    /// </summary>
    public static readonly string[] SharedSetup = ["CLAUDE.md", "agents", "commands", "skills", "todos", "tasks", "file-history", "sessions"];

    /// <summary>
    /// Creates a new profile directory next to <paramref name="base"/>. Never overwrites anything that exists.
    /// <c>projects/</c> is always linked to the base's (required for hand-off). Returns what it did.
    /// </summary>
    /// <param name="paths">Where the user's own status line is kept while ours is installed in the base profile; the new one gets it back.</param>
    public static List<string> Create(string name, string dir, Profile? @base, string home, bool shareSetup, StatePaths? paths = null)
    {
        if (IsReserved(name)) throw new HopperException($"'{name}' is a name Windows keeps for itself; choose another one");
        if (!IsValidName(name)) throw new HopperException("profile names use letters, digits, - and _ (max 32)");
        var did = new List<string>();
        dir = Path.GetFullPath(dir);
        if (!Directory.Exists(dir))
        {
            // Claude Code protects the sign-in it keeps here with nothing but the folder's rights.
            Directory.CreateDirectory(Path.GetDirectoryName(dir)!);
            Os.Files.MakePrivateFolder(dir);
        }
        var baseDir = Path.GetFullPath(@base?.Dir ?? Path.Combine(home, ".claude"));
        if (SamePath(baseDir, dir)) return [$"{dir} is the base profile; nothing to link"];

        var projects = Path.Combine(baseDir, "projects");
        Directory.CreateDirectory(projects);
        did.Add(Link(Path.Combine(dir, "projects"), Os.Files.Resolve(projects), @base?.Name ?? "default"));
        if (shareSetup)
        {
            foreach (var item in SharedSetup.Where(i => Path.Exists(Path.Combine(baseDir, i))))
                did.Add(Link(Path.Combine(dir, item), Os.Files.Resolve(Path.Combine(baseDir, item)), @base?.Name ?? "default"));
            var settings = Path.Combine(dir, "settings.json");
            if (!Path.Exists(settings) && FileIO.Read(Path.Combine(baseDir, "settings.json")) is { } copy)
            {
                // Our hooks in it name the base profile: they would report the new one's usage as the base's.
                FileIO.Write(@base is null ? copy : HookInstaller.WithoutOurs(copy, @base, paths), settings);
                did.Add("copied settings.json");
            }
        }
        return did;
    }

    private static string Link(string at, string target, string baseName)
    {
        var item = Path.GetFileName(at);
        if (IsShared(at, target)) return $"{item}: already linked";
        if (Os.Files.LinkTarget(at) is not null) return $"{item}: links elsewhere, left alone";
        if (Path.Exists(at)) return $"{item}: exists, left alone";
        try
        {
            var finished = Setup.FinishShare(at, target, baseName);
            LinkItem(at, target);
            return finished ?? $"linked {item}";
        }
        catch (Exception e) when (FileIO.IsFileError(e)) { return $"{item}: could not link ({e.Message})"; }
    }

    /// <summary><paramref name="at"/> already stands for <paramref name="target"/>: a link to it, or a file with nothing but its import line.</summary>
    internal static bool IsShared(string at, string target)
    {
        if (Os.Files.LinkTarget(at) is { } dest) return SamePath(dest, target);
        return File.Exists(at) && FileIO.ReadString(at)?.Trim() is ['@', .. var path] && !path.Contains('\n') && Os.Files.Same(path, target);
    }

    /// <summary>
    /// Links <paramref name="at"/> to <paramref name="target"/>. Windows links folders without special rights, files not:
    /// <c>CLAUDE.md</c> is then a file with Claude Code's own import line.
    /// </summary>
    internal static void LinkItem(string at, string target)
    {
        if (Os.Processes is WindowsProcesses && File.Exists(target)) FileIO.Write(ImportLine(target), at);
        else Os.Files.LinkFolder(at, target);
    }

    internal static string ImportLine(string target) => "@" + target.Replace('\\', '/') + "\n";

    internal static bool SamePath(string a, string b) =>
        Os.Files.Same(a, b) || HopperEnvironment.VariableComparer.Equals(Path.TrimEndingDirectorySeparator(Os.Files.Resolve(a)), Path.TrimEndingDirectorySeparator(Os.Files.Resolve(b)));

    // `McpShare.envVar` in Swift. McpShare is left out here, a session of another version may still have left the variable behind.
    private const string McpStoreVar = "CLAUDE_SECURESTORAGE_CONFIG_DIR";

    /// <summary>Environment for running the unmodified <c>claude</c> under <paramref name="profile"/>.</summary>
    public static Dictionary<string, string> Environment(Profile profile, IReadOnlyDictionary<string, string> @base)
    {
        var env = new Dictionary<string, string>(@base, HopperEnvironment.VariableComparer);
        if (profile.ExportConfigDir) env["CLAUDE_CONFIG_DIR"] = profile.Dir;
        else env.Remove("CLAUDE_CONFIG_DIR");
        // Recent Claude Code (seen from 2.1.339) stops a resumed conversation started on another `/login` account at a
        // "This session belongs to another account" dialog; moving across accounts is our whole job.
        env["CLAUDE_CODE_DISABLE_ACCOUNT_DIALOG"] = "1";
        // Inherited from a session on the shared MCP store: each profile's logins live in its own folder, and only
        // an opted-in token profile gets the store back (`McpShare.apply`). `claude auth login` must never write there.
        if (env.Remove(McpStoreVar))
        {
            env.Remove("DISABLE_LOGIN_COMMAND");
            env.Remove("DISABLE_LOGOUT_COMMAND");
        }
        return env;
    }

    /// <summary>
    /// What the user runs to log a profile in. Login always happens in Anthropic's own flow. On Windows each shell sets a variable for
    /// one command in its own way (PowerShell not at all), so it is our command there, which runs the same flow.
    /// </summary>
    public static string LoginCommand(Profile profile, Func<string, string> tilde)
    {
        if (!profile.ExportConfigDir) return "claude auth login";
        return Os.Processes is WindowsProcesses ? $"sessionhopper login {profile.Name}" : $"CLAUDE_CONFIG_DIR={tilde(profile.Dir)} claude auth login";
    }
}

/// <summary>
/// Finding and asking the user's own <c>claude</c>. An app gets the PATH of its start, which can be older than the user's
/// terminals or short, so the usual install locations are tried too.
/// </summary>
public static class Claude
{
    public static string? Locate(HopperEnvironment env)
    {
        string[] extra = Os.Processes is WindowsProcesses
            ? [Path.Combine(env.Home, ".local", "bin"), Path.Combine(env.Vars.GetValueOrDefault("APPDATA") ?? Path.Combine(env.Home, "AppData", "Roaming"), "npm")]
            : [$"{env.Home}/.local/bin", $"{env.Home}/.claude/local", "/opt/homebrew/bin", "/usr/local/bin"];
        var path = string.Join(Path.PathSeparator, [env.Vars.GetValueOrDefault("PATH") ?? "", .. extra]);
        return Os.Processes.Which(env.ClaudeBin, path, file => IsOurs(file, env));
    }

    /// <summary>Our own program under any name. Taken for <c>claude</c> it would start itself without end.</summary>
    internal static bool IsOurs(string file, HopperEnvironment env)
    {
        var program = WindowsShellSetup.ProgramOf(env.SelfPath);
        string[] ours = [program, env.SelfPath, WindowsShellSetup.ShimPath(program), WindowsShellSetup.CommandPath(program)];
        return ours.Any(o => Os.Files.Same(file, o));
    }

    /// <summary>
    /// <c>claude auth status</c> exits 0 when logged in (https://code.claude.com/docs/en/cli-reference).
    /// Claude Code checks its own login; we only read the exit code. Null = claude not found or too slow to tell.
    /// </summary>
    public static bool? IsLoggedIn(Profile profile, HopperEnvironment env)
    {
        // A gateway profile needs no Claude login, only its API key.
        if (profile.IsGateway) return HasKey(profile, env);
        if (Locate(env) is not { } claude) return null;
        var r = Shell.Run(claude, ["auth", "status"], timeout: 15, env: AuthEnvironment(profile, env));
        // 1 = "not logged in"; anything else (our timeout 124, a claude that would not start, a signal) tells nothing.
        if (r.Status is not (0 or 1)) return null;
        // A profile that runs on the caller's `CLAUDE_CODE_OAUTH_TOKEN` reads differently in callers without it (the
        // menu-bar app, the panel): its "not logged in" stays this caller's answer, never the shared mark.
        if (r.Status == 0 || HasKey(profile, env) || !Gateway.OwnsEnvToken(profile, env))
            LoginStore.Record(profile.Name, loggedIn: r.Status == 0, env.Paths);
        return r.Status == 0;
    }

    private static bool HasKey(Profile profile, HopperEnvironment env)
    {
        try { return Gateway.Key(profile, env) is not null; }
        catch (Exception e) when (FileIO.IsFileError(e)) { return false; }
    }

    /// <summary>Asks for all of them at the same time: one answer takes 650 ms on Windows.</summary>
    private static bool?[] AreLoggedIn(IReadOnlyList<Profile> profiles, HopperEnvironment env)
    {
        var answers = new bool?[profiles.Count];
        var threads = profiles.Select((p, i) => new Thread(() =>
        {
            // An error on a thread of its own would end the whole program.
            try { answers[i] = IsLoggedIn(p, env); }
            catch (Exception e) when (FileIO.IsFileError(e)) { }
        }) { IsBackground = true }).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
        return answers;
    }

    /// <summary>Checks <paramref name="profiles"/> again (Claude ones), refreshing their <c>LoginStore</c> marks.</summary>
    public static void Recheck(IReadOnlyList<Profile> profiles, HopperEnvironment env) =>
        AreLoggedIn([.. profiles.Where(p => !p.IsGateway)], env);

    /// <summary>The profiles marked "not logged in" get one more check before a pick: a login made outside sessionhopper counts at once.</summary>
    public static void RecheckSignedOut(IReadOnlyList<Profile> profiles, HopperEnvironment env) =>
        Recheck([.. profiles.Where(p => LoginStore.SignedOut(p.Name, env.Paths))], env);

    /// <summary><c>RecheckSignedOut</c> plus the profiles with no usage sample yet (a profile that never logged in has none).</summary>
    public static void RecheckUnknown(IReadOnlyList<Profile> profiles, HopperEnvironment env) =>
        Recheck([.. profiles.Where(p => LoginStore.SignedOut(p.Name, env.Paths) || LimitStore.Read(p.Name, env.Paths) is null)], env);

    /// <summary>
    /// The profiles the user named (<c>-P</c>, <c>--hold</c>) when every one of them is not logged in, else none: then the launch
    /// stops and says why (<c>NotLoggedIn</c>) instead of starting a Claude Code that only shows its login screen.
    /// </summary>
    public static List<Profile> AllNamedLoggedOut(IReadOnlyList<string> names, HopperConfig config, HopperEnvironment env)
    {
        // API-key profiles keep their own key check (a missing key skips to the next profile).
        List<Profile> named = [.. names.Select(config.Profile).OfType<Profile>().Where(p => !p.IsGateway)];
        return AreLoggedIn(named, env).All(answer => answer == false) ? named : [];
    }

    /// <summary>Why <paramref name="profile"/> cannot take a session: "work: not logged in (sessionhopper login work)", or its missing API key.</summary>
    public static string NotLoggedIn(Profile profile, HopperEnvironment env) => profile.IsGateway
        ? $"{profile.Name}: no API key ({Gateway.KeySource(profile, env)})"
        : $"{profile.Name}: not logged in (sessionhopper login {profile.Name})";

    /// <summary>What <c>claude</c> sees for <paramref name="profile"/>'s login: its folder plus the token rules of <c>Gateway.ApplyClaudeToken</c>.</summary>
    public static Dictionary<string, string> AuthEnvironment(Profile profile, HopperEnvironment env)
    {
        var e = Profiles.Environment(profile, env.Vars);
        Gateway.ApplyClaudeToken(ref e, profile, env);
        return e;
    }

    /// <summary>
    /// Runs an interactive <c>claude</c> command (<c>auth login</c>, <c>setup-token</c>) in this terminal and waits for it. It stays in
    /// our process group, which owns the terminal. Returns its exit code.
    /// </summary>
    public static int RunInTerminal(string exe, IReadOnlyList<string> args, IReadOnlyDictionary<string, string> env)
    {
        ITerminalChild child;
        try { child = Os.Processes.StartInTerminal(exe, args, env, supervised: false); }
        catch (HopperException) { return 127; }
        // Ctrl-C belongs to claude; we only wait for it.
        using var signals = Os.Processes.TakeSignals(() => { });
        return child.Reap(block: true) ?? 1;
    }

    /// <summary>
    /// Opens a terminal window that runs the unmodified <c>claude auth login</c> for <paramref name="profile"/>, through our own
    /// command line (Swift: a script file, <c>loginScript</c>).
    /// </summary>
    public static void OpenLogin(Profile profile, HopperEnvironment env)
    {
        try { Process.Start(LoginWindow(profile, env))?.Dispose(); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException) { throw new HopperException($"cannot start {env.SelfPath}: {e.Message}"); }
    }

    internal static ProcessStartInfo LoginWindow(Profile profile, HopperEnvironment env) =>
        new(WindowsShellSetup.ProgramOf(env.SelfPath), ["login", profile.Name]) { UseShellExecute = true, WorkingDirectory = env.Home };
}
