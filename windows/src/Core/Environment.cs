using System.Collections;
using System.Globalization;
using SessionHopper.Platform;

namespace SessionHopper;

public sealed record HopperEnvironment
{
    public string Home { get; set; }
    public StatePaths Paths { get; set; }
    public string ClaudeBin { get; set; }
    public string? StaleClaudeBin { get; set; }
    public string SelfPath { get; set; }
    public double KillGrace { get; set; }
    public double PollInterval { get; set; }
    public double ResetSlack { get; set; }

    private Dictionary<string, string> vars = new(VariableComparer);
    public Dictionary<string, string> Vars
    {
        get => vars;
        set => vars = new(value, VariableComparer);
    }

    internal static StringComparer VariableComparer =>
        Os.Processes is WindowsProcesses ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public HopperEnvironment(string home, string stateDir, string selfPath, string claudeBin = "claude",
        double killGrace = 10, double pollInterval = 0.25, double resetSlack = 60,
        IReadOnlyDictionary<string, string>? vars = null)
    {
        Home = home;
        Paths = new(stateDir);
        ClaudeBin = claudeBin;
        SelfPath = selfPath;
        KillGrace = killGrace;
        PollInterval = pollInterval;
        ResetSlack = resetSlack;
        if (vars is not null) this.vars = new(vars, VariableComparer);
    }

    // The hook and status line must name the binary behind a shim so the shim does not dispatch them as Claude commands.
    // On Windows a shim is a second name of the program or a copy of it, no link: its folder tells what it is.
    internal static string RealSelf(string path)
    {
        var executable = Path.GetFullPath(path);
        for (var depth = 0; depth < 8; depth++)
        {
            var name = Path.GetFileName(executable);
            if (Os.Processes is WindowsProcesses) name = Path.GetFileNameWithoutExtension(name);
            if (!name.EndsWith("-shim", StringComparison.Ordinal)) break;
            var target = Os.Files.LinkTarget(executable);
            if (target is null) break;
            executable = Path.GetFullPath(target, Path.GetDirectoryName(executable)!);
        }
        return WindowsShellSetup.ProgramOf(executable);
    }

    public static HopperEnvironment Current(string? selfPath = null)
    {
        var variables = new Dictionary<string, string>(VariableComparer);
        foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables())
            variables[(string)variable.Key] = (string)variable.Value!;

        var home = variables.GetValueOrDefault("SESSIONHOPPER_HOME")
            ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var state = variables.GetValueOrDefault("SESSIONHOPPER_STATE_DIR") ?? DefaultStateDir();
        var (bin, stale) = ClaudeOverride(variables);

        double Seconds(string key, double fallback) =>
            double.TryParse(variables.GetValueOrDefault(key), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                ? value : fallback;

        return new HopperEnvironment(Path.GetFullPath(home), Path.GetFullPath(state),
            RealSelf(selfPath ?? Environment.ProcessPath ?? Environment.GetCommandLineArgs()[0]), bin,
            Seconds("SESSIONHOPPER_KILL_GRACE", 10), Seconds("SESSIONHOPPER_POLL", 0.25),
            Seconds("SESSIONHOPPER_RESET_SLACK", 60), variables) { StaleClaudeBin = stale };
    }

    public static (string Bin, string? Stale) ClaudeOverride(IReadOnlyDictionary<string, string> vars)
    {
        var value = vars.GetValueOrDefault("SESSIONHOPPER_CLAUDE_BIN");
        if (string.IsNullOrEmpty(value)) return ("claude", null);
        var isPath = value.Contains(Path.DirectorySeparatorChar) || value.Contains(Path.AltDirectorySeparatorChar)
            || Path.IsPathRooted(value);
        return isPath && Os.Processes.Which(value, null) is null ? ("claude", value) : (value, null);
    }

    public static string DefaultStateDir()
    {
        if (Os.Processes is WindowsProcesses)
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentsSessionHopper");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        // The Swift parity run uses the macOS app's layout of the test state folder.
        if (OperatingSystem.IsMacOS())
            return Path.Combine(home, "Library", "Application Support", "AgentsSessionHopper");

        var state = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        return Path.Combine(string.IsNullOrEmpty(state) ? Path.Combine(home, ".local", "state") : state, "agents-session-hopper");
    }

    public string? CurrentSessionID => Vars.GetValueOrDefault("SESSIONHOPPER_SESSION_ID") is { Length: > 0 } id ? id : null;

    public string Tilde(string path)
    {
        var home = Path.TrimEndingDirectorySeparator(Home.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar));
        var normalized = path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        var comparison = Os.Processes is WindowsProcesses ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(normalized, home, comparison)) return "~";
        var prefix = Path.EndsInDirectorySeparator(home) ? home : home + Path.DirectorySeparatorChar;
        return normalized.StartsWith(prefix, comparison) ? "~" + Path.DirectorySeparatorChar + normalized[prefix.Length..] : path;
    }
}

public readonly record struct StatePaths(string Root)
{
    public string Config => Path.Combine(Root, "config.json");
    public string Events => Path.Combine(Root, "events.jsonl");
    public string HoldAll => Path.Combine(Root, "hold-all");
    public string SessionsDir => Path.Combine(Root, "sessions");
    public string ProfilesDir => Path.Combine(Root, "profiles");
    public string Alerts => Path.Combine(Root, "alerts.jsonl");
    public string AlertMemory => Path.Combine(Root, "alerts-memory.json");
    public string BackupsDir => Path.Combine(Root, "backups");
    public string WarmupState => Path.Combine(Root, "warmup.json");
    public string WarmupStarts => Path.Combine(Root, "warmup-starts.jsonl");
    public string WarmupActivity => Path.Combine(Root, "activity");
    public string GuardLast => Path.Combine(Root, "guard-last");

    public string Limits(string profile) => Path.Combine(ProfilesDir, $"{profile}.limits.json");
    internal string SeenLimits(string profile) => Path.Combine(ProfilesDir, $"{profile}.seen.json");
    public string SavedStatusLine(string profile) => Path.Combine(ProfilesDir, $"{profile}.statusline.json");
    public SessionFiles Session(string id) => new(SessionsDir, id);
}

public readonly record struct SessionFiles(string Dir, string Id)
{
    private string F(string extension) => Path.Combine(Dir, $"{Id}.{extension}");

    public string Record => F("json");
    public string Busy => F("busy");
    public string Jobs => F("jobs");
    public string Pending => F("pending");
    public string Ctl => F("ctl");
    public string Taken => F("taken");
    public string Suggest => F("suggest");
    public string SuggestShown => F("suggest-shown");
    public string Warned => F("warned");
    public string Hold => F("hold");
    public string Killed => F("killed");
    public string Interrupted => F("interrupted");
    public string Limited => F("limited");
    public string LoginFailed => F("login-failed");
    public string Current => F("current");
    public string Crons => F("crons");
    public string Waiting => F("waiting");
    public string Owed => F("owed");
    public string Launch => F("launch");
    public string Started => F("started");
    public string Stalled => F("stalled");
    public string Settings => F("settings.json");
    public string Guard => F("guard");
    public string Wake => F("wake");
    public string Woke => F("woke");
    public string Waiter => F("waiter");
    /// <summary>The user ended Claude Code himself, and it is on its way out.</summary>
    public string Leaving => F("leaving");
    /// <summary>A queued move that is being taken back.</summary>
    public string Cancelled => F("cancelled");
    /// <summary>The lock of whoever runs this conversation (<see cref="Owner"/>).</summary>
    internal string Lock => F("lock");

    public string[] TurnFiles =>
        [Busy, Jobs, Pending, Ctl, Taken, Suggest, SuggestShown, Warned, Killed, Interrupted, Limited, LoginFailed,
            Crons, Waiting, Started, Stalled, Settings, Wake, Woke, Waiter, Leaving, Cancelled];

    public string Adopt => F("adopt");
    public string[] All => [.. TurnFiles, Record, Hold, Current, Owed, Launch, Guard, Adopt];
}
