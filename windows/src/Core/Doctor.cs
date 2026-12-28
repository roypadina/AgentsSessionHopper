using System.Globalization;
using SessionHopper.Platform;

namespace SessionHopper;

public static class Doctor
{
    public enum Level { Ok, Info, Warn, Fail }

    public sealed record Check(Level Level, string Message);

    internal static Check? Memory(IReadOnlyList<(SessionRecord Session, ulong Bytes)> sizes, Func<string, string> tilde, double limitMB = Footprint.LimitMB)
    {
        if (sizes.Count == 0) return null;
        var top = sizes.Max(s => s.Bytes);
        var heavy = sizes.Where(s => s.Bytes >= limitMB * 1_048_576).OrderByDescending(s => s.Bytes).ToList();
        if (heavy.Count == 0)
            return new Check(Level.Ok, FormattableString.Invariant($"memory: {sizes.Count} supervised session(s), the largest sessionhopper process holds {Footprint.Text(top)}"));
        var rows = string.Concat(heavy.Select(s => FormattableString.Invariant($"\n        {Footprint.Text(s.Bytes)}  {tilde(s.Session.Cwd)}  sessionhopper --resume {s.Session.Resume}  (pid {s.Session.Pid})")));
        var total = heavy.Aggregate(0UL, (sum, s) => sum + s.Bytes);
        return new Check(Level.Warn,
            FormattableString.Invariant($"memory: {heavy.Count} of {sizes.Count} supervised session(s) hold {Footprint.Text(total)} in their sessionhopper process (a healthy one stays under 50 MB). ")
            + "Before 1.31.0 it leaked for as long as a session ran, and a running session keeps the version it started with. Restart each to free it: end the session (/exit in Claude Code), then its command below." + rows);
    }

    public static List<Check> Run(HopperEnvironment env) => Run(env, Setup.NewShellFinds);

    internal static List<Check> Run(HopperEnvironment env, Func<IReadOnlyList<(string Shell, string Path)>> newShellFinds)
    {
        var checks = new List<Check>();
        void Add(Level level, string message) => checks.Add(new Check(level, message));

        if (Claude.Locate(env) is { } claude)
        {
            var version = Shell.Run(claude, ["--version"], timeout: 10).Stdout.Trim();
            if (version.Length == 0)
                Add(Level.Warn, $"claude: {env.Tilde(claude)} (no version output)");
            else if (AtLeast(version, MinClaude) == false)
                Add(Level.Warn, $"claude: {env.Tilde(claude)} {version}: {MinClaude} or newer needed. Older versions don't report background work at turn end, so a move can cut it off. Update: claude update");
            else
                Add(Level.Ok, $"claude: {env.Tilde(claude)} {version}");
        }
        else Add(Level.Fail, "claude not found on PATH. Install Claude Code first.");

        if (env.StaleClaudeBin is { } bad)
        {
            var from = StaleCarrier(bad, Ancestors()) is { } carrier
                ? FormattableString.Invariant($" Inherited from {carrier.Name} (pid {carrier.Pid}): restart it so new terminals stop getting it.") : "";
            Add(Level.Warn, $"SESSIONHOPPER_CLAUDE_BIN={bad} is missing, so sessions use the normal claude. Unset it or restart the app that set it.{from}");
        }
        var loose = Unsupervised(Os.Processes.All());
        if (loose.Count > 0)
            Add(Level.Warn, FormattableString.Invariant($"{loose.Count} claude session(s) running without sessionhopper (pid {string.Join(", ", loose.Select(pid => pid.ToString(CultureInfo.InvariantCulture)))}): they won't move. Restart each once: /exit, then `sessionhopper -c` in its folder (or `sessionhopper --resume <id>`)"));

        var sizes = new List<(SessionRecord, ulong)>();
        foreach (var session in Sessions.Live(env.Paths))
            if (Footprint.Bytes(session.Record.Pid) is ulong bytes) sizes.Add((session.Record, bytes));
        if (Memory(sizes, env.Tilde) is { } memory) checks.Add(memory);

        var probe = Path.Combine(env.Paths.Root, ".doctor-probe");
        if (FileIO.Try(() => FileIO.Write("ok", probe)))
        {
            FileIO.Remove(probe);
            Add(Level.Ok, $"state dir writable: {env.Tilde(env.Paths.Root)}");
        }
        else Add(Level.Fail, $"cannot write the state dir {env.Tilde(env.Paths.Root)}");
        if (AccessWarning(env.Paths.Root, env.Tilde(env.Paths.Root)) is { } stateAccess) checks.Add(stateAccess);

        HopperConfig config;
        try { config = HopperConfig.Load(env.Paths); }
        catch (Exception e) when (FileIO.IsFileError(e))
        {
            Add(Level.Fail, e.Message);
            return checks;
        }
        if (config.Profiles.Count == 0)
        {
            var found = Profiles.Discover(env.Home);
            Add(Level.Warn, FormattableString.Invariant($"no profiles configured. Found {found.Count} on disk: run `sessionhopper profiles import`"));
            return checks;
        }
        Add(Level.Info, FormattableString.Invariant($"thresholds: suggest {(int)config.SuggestThreshold}%, park {(int)config.HardThreshold}% ({OnOff(config.ParkBeforePaid)}), move without asking: {OnOff(config.AutoMove)}{(config.MoveNowAtHard ? ", at once past park" : "")}"));

        var now = FileIO.Now();
        var claudePath = Claude.Locate(env);
        var subs = config.Profiles.FindAll(p => !p.IsGateway);
        if (env.Vars.GetValueOrDefault("CLAUDE_CODE_OAUTH_TOKEN") is { Length: > 0 } && subs.Count > 1)
            Add(Level.Info, $"CLAUDE_CODE_OAUTH_TOKEN is set: it is used for {subs[0].Name} only. The other Claude profiles use their own stored token (sessionhopper profiles key <name>) or their own login.");
        foreach (var p in config.Profiles)
        {
            var tag = $"{p.Name} ({env.Tilde(p.Dir)})";
            if (!FileIO.Exists(p.Dir))
            {
                Add(Level.Fail, $"{tag}: directory missing");
                continue;
            }
            if (p.IsGateway)
            {
                try
                {
                    _ = Gateway.Key(p, env);
                    Add(Level.Ok, $"{tag}: {p.Kind} key found ({Gateway.KeySource(p, env)})");
                }
                catch (Exception e) when (FileIO.IsFileError(e)) { Add(Level.Fail, $"{tag}: {e.Message}"); }
            }
            else
            {
                var credentials = Path.Combine(p.Dir, ".credentials.json");
                if (AccessWarning(credentials, env.Tilde(credentials)) is { } credentialsAccess) checks.Add(credentialsAccess);
                if (claudePath is not null)
                {
                    var authEnv = Claude.AuthEnvironment(p, env);
                    var status = Shell.Run(claudePath, ["auth", "status"], timeout: 15, env: authEnv).Status;
                    var via = StoredToken(p, env) ? " (its stored token)"
                        : authEnv.ContainsKey("CLAUDE_CODE_OAUTH_TOKEN") ? " (CLAUDE_CODE_OAUTH_TOKEN of this environment)" : "";
                    var why = via.Length != 0 ? $"not logged in: {via[2..^1]} was rejected (expired or revoked?)"
                        : $"not logged in here (no login in its folder, no stored token{(Gateway.OwnsEnvToken(p, env) ? ", CLAUDE_CODE_OAUTH_TOKEN not set in this environment" : "")})";
                    Add(status == 0 ? Level.Ok : Level.Warn, status == 0 ? $"{tag}: logged in{via}"
                        : $"{tag}: {why}. Run: {Profiles.LoginCommand(p, env.Tilde)}, or store a setup-token: sessionhopper profiles key {p.Name} < tokenfile");
                }
            }

            if (LimitStore.Read(p.Name, env.Paths) is { } limits)
            {
                var age = (int)((now - limits.SampledAt) / 60);
                var percent = limits.Percent(now) is double pct
                    ? Math.Round(pct, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture) + "%" : "reset since";
                Add(Level.Info, FormattableString.Invariant($"{p.Name}: last usage sample {age} min ago, {percent}"));
            }
            else if (p.IsGateway)
                Add(Level.Info, $"{p.Name}: pay per use, no usage windows; it counts as full only after an out-of-credit error, until its next {p.Resets ?? "daily"} reset");
            else
                Add(Level.Warn, $"{p.Name}: no usage sample yet, so it counts as having room until a session on it reports (comes with the first status-line update)");

            if (HookInstaller.IsInstalled(p))
            {
                Add(Level.Info, $"{p.Name}: hooks installed (sessions started without sessionhopper report usage too)");
                if (StatusLineWarning(p, Setup.StatusLineFits(p, env)) is { } statusLine) checks.Add(statusLine);
            }
        }
        if (config.WarmupOn)
        {
            var context = Warmup.Context.Load(env, now);
            foreach (var p in config.Profiles.Where(p => config.WarmupFor(p).Enabled))
            {
                var row = Warmup.MakeRow(context, p);
                var paused = context.State.Profiles.GetValueOrDefault(p.Name)?.AutoPaused is not null;
                var schedule = row.Scheduled is { } scheduled ? $"; {scheduled}" : "";
                Add(paused ? Level.Warn : Level.Info, $"{p.Name}: warm-up {config.WarmupFor(p).Delivery}, {(row.Verdict == "send" ? "due now: " : "")}{row.Why}{schedule}");
            }
        }

        var sharing = PluginShare.Sharing(config);
        if (sharing.Count > 0)
        {
            var problems = PluginShare.Problems(config);
            Add(problems.Count == 0 ? Level.Ok : Level.Warn,
                $"plugins: {string.Join(", ", sharing.Select(p => p.Name))} use {PluginShare.Base(config)?.Name}'s plugins"
                + (problems.Count == 0 ? "" : ": " + string.Join("; ", problems)));
        }

        var keys = new[] { "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN" }
            .Where(k => env.Vars.GetValueOrDefault(k) is { Length: > 0 }).ToList();
        if (keys.Count > 0)
            Add(Level.Warn, $"{string.Join(", ", keys)} set in this environment: sessions use it on every profile instead of the profile's login, report no usage limits, and hand-offs never trigger. Unset it to use your Claude logins");

        var @base = config.Profiles[0];
        var firstProjects = Path.Combine(@base.Dir, "projects");
        if (config.Profiles.Skip(1).All(p => SameFolder(Path.Combine(p.Dir, "projects"), firstProjects)))
            Add(Level.Ok, "all profiles share one projects/ directory: sessions can move between them");
        else
        {
            var baseProjects = Profiles.ProjectsDir(config, env.Home);
            var apart = config.Profiles.Where(p => !SameFolder(Path.Combine(p.Dir, "projects"), baseProjects)).Select(p => p.Name);
            Add(Level.Warn, $"projects/ not shared by: {string.Join(", ", apart)}. Sessions cannot move to or from them. Move their projects/ contents into {env.Tilde(baseProjects)}, then replace the folder with a link to it.");
        }

        var used = new[] { "todos", "tasks", "file-history" }.Where(item => FileIO.Exists(Path.Combine(@base.Dir, item))).ToList();
        foreach (var p in config.Profiles.Skip(1))
        {
            var apart = NotShared(used, p.Dir, @base.Dir);
            if (apart.Count > 0)
                Add(Level.Info, $"{p.Name}: {string.Join(", ", apart)} not shared with {@base.Name}, so task lists and /rewind stay behind on a move. Share: sessionhopper profiles share {p.Name}");
            if (!p.IsGateway && p.Dir != @base.Dir && ClaudeMdWarning(p, @base) is { } markdown) checks.Add(markdown);
        }
        var others = config.Profiles.Skip(1).Where(p => !p.IsGateway && p.Dir != @base.Dir).ToList();
        if (others.Count > 0)
        {
            var off = others.Where(p => NotShared(["sessions"], p.Dir, @base.Dir).Count > 0)
                .Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
            Add(off.Count == 0 ? Level.Ok : Level.Info, $"cross-account messaging (sessions/ shared with {@base.Name}): "
                + string.Join(", ", others.Select(p => $"{p.Name} {OnOff(!off.Contains(p.Name))}"))
                + (off.Count == 0 ? "" : ". Turn on: sessionhopper profiles share <name> (with no claude running on it)"));
        }
        if (Os.Processes is not WindowsProcesses)
        {
            var shell = Setup.GetShellKind(env.Vars);
            var shellName = shell.ToString().ToLowerInvariant();
            Add(Level.Info, Setup.ShellInstalled(shell, env.Home, env.Vars)
                ? $"{shellName}: `claude` runs through sessionhopper"
                : $"{shellName}: no AgentsSessionHopper alias, so plain `claude` is supervised only if your own setup routes it. Start sessions with `sessionhopper`, or run: sessionhopper shell install");
        }
        // On Windows PATH does it for every shell, so what each one really starts is the answer there.
        checks.AddRange(NewShellChecks(env, newShellFinds()));

        if (config.SuggestThreshold >= config.HardThreshold) Add(Level.Fail, "suggest threshold must be below the park threshold");
        var own = config.Profiles.Where(p => p.SuggestThreshold.HasValue || p.HardThreshold.HasValue)
            .Select(p => FormattableString.Invariant($"{p.Name} suggest {(int)config.Suggest(p.Name)}%, park {(int)config.Hard(p.Name)}%")).ToList();
        if (own.Count > 0) Add(Level.Info, "own thresholds: " + string.Join("; ", own));
        return checks;
    }

    internal static List<string> NotShared(IReadOnlyList<string> items, string dir, string @base) =>
        items.Where(item => !SameFolder(Path.Combine(dir, item), Path.Combine(@base, item))).ToList();

    public const string MinClaude = "2.1.145";

    internal static bool? AtLeast(string version, string min)
    {
        static long[]? Parts(string text)
        {
            var head = text.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            var parts = head?.Split('.', StringSplitOptions.RemoveEmptyEntries);
            if (parts is not { Length: >= 3 }) return null;
            var numbers = new long[parts.Length];
            for (var i = 0; i < parts.Length; i++)
                if (!long.TryParse(parts[i], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out numbers[i])) return null;
            return numbers;
        }
        if (Parts(version) is not { } v || Parts(min) is not { } m) return null;
        for (var i = 0; i < Math.Min(v.Length, m.Length); i++)
            if (v[i] != m[i]) return v[i] > m[i];
        return v.Length >= m.Length;
    }

    internal static List<int> Unsupervised(string ps)
    {
        var facts = new List<ProcessFact>();
        foreach (var line in ps.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == 3 && int.TryParse(fields[0], CultureInfo.InvariantCulture, out var pid)
                && int.TryParse(fields[1], CultureInfo.InvariantCulture, out var parent))
                facts.Add(new ProcessFact(pid, parent, fields[2]));
        }
        return Unsupervised(facts);
    }

    internal static List<int> Unsupervised(IReadOnlyList<ProcessFact> facts)
    {
        var procs = new Dictionary<int, ProcessFact>();
        foreach (var process in facts) procs[process.Pid] = process;
        var subcommands = new HashSet<string>(["mcp", "plugin", "plugins", "auth", "update", "doctor", "install", "setup-token"], StringComparer.Ordinal);
        var flags = new HashSet<string>(["-p", "--print", "--version", "-v", "--help", "-h"], StringComparer.Ordinal);
        var result = new List<int>();
        foreach (var p in procs.Values)
        {
            var (exe, args) = CommandParts(p.Command);
            if (!Setup.IsClaudeProgram(exe) || args.FirstOrDefault() is { } first && subcommands.Contains(first) || args.Any(flags.Contains)) continue;
            var up = p.Parent;
            var supervised = false;
            for (var seen = 0; up > 1 && seen < 64 && procs.TryGetValue(up, out var parent); seen++)
            {
                var above = CommandParts(parent.Command).Exe;
                if (parent.Command.Contains("sessionhopper", StringComparison.OrdinalIgnoreCase) || Setup.IsShim(above) || Setup.IsClaudeProgram(above))
                {
                    supervised = true;
                    break;
                }
                up = parent.Parent;
            }
            if (!supervised) result.Add(p.Pid);
        }
        result.Sort();
        return result;
    }

    public sealed record Proc(int Pid, string Name, List<string> Environ);

    public static Proc? StaleCarrier(string value, IReadOnlyList<Proc> chain) =>
        chain.TakeWhile(p => p.Environ.Contains($"SESSIONHOPPER_CLAUDE_BIN={value}", StringComparer.Ordinal)).LastOrDefault();

    // Windows and macOS do not expose ancestors' environments through the platform interface.
    internal static List<Proc> Ancestors() => [];

    internal static Check? AccessWarning(string path, string display) => Os.Files.OthersWithAccess(path) is { Count: > 0 } others
        ? new Check(Level.Warn, $"others can read or change {display} ({string.Join(", ", others)})") : null;

    internal static Check? ClaudeMdWarning(Profile profile, Profile @base)
    {
        var path = Path.Combine(profile.Dir, "CLAUDE.md");
        if (Os.Files.LinkTarget(path) is not null || FileIO.ReadString(path) is not { } text) return null;
        return ClaudeMdWarning(profile, @base, text);
    }

    internal static Check? ClaudeMdWarning(Profile profile, Profile @base, string text)
    {
        var lines = text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length < 2) return null;
        var imported = Path.Combine(@base.Dir, "CLAUDE.md");
        foreach (var line in lines.Where(l => l.StartsWith('@')))
        {
            var target = line[1..].Trim('"', '\'');
            if (target.Length == 0) continue;
            try
            {
                var full = Path.GetFullPath(target, Path.GetFullPath(profile.Dir));
                if (HopperEnvironment.VariableComparer.Equals(full, Path.GetFullPath(imported)))
                    return new Check(Level.Warn, $"{profile.Name}: CLAUDE.md holds more than the import line for {@base.Name}'s CLAUDE.md");
            }
            catch (ArgumentException) { }
        }
        return null;
    }

    internal static Check? StatusLineWarning(Profile profile, bool? fits) => fits == false
        ? new Check(Level.Warn, $"{profile.Name}: the installed status line does not fit Claude Code's shell. Run: sessionhopper install-hooks --profile {profile.Name}")
        : null;

    internal static IEnumerable<Check> NewShellChecks(HopperEnvironment env, IReadOnlyList<(string Shell, string Path)> found) =>
        found.Select(result => new Check(Level.Info, $"{result.Shell}: a new terminal starts {env.Tilde(result.Path)}"));

    private static bool SameFolder(string one, string other)
    {
        if (HopperEnvironment.VariableComparer.Equals(Path.GetFullPath(one), Path.GetFullPath(other))) return true;
        return Os.Files.Same(one, other);
    }

    private static bool StoredToken(Profile profile, HopperEnvironment env)
    {
        try { return Gateway.Key(profile, env) is not null; }
        catch (Exception e) when (FileIO.IsFileError(e)) { return false; }
    }

    private static string OnOff(bool enabled) => enabled ? "on" : "off";

    private static (string Exe, string[] Args) CommandParts(string command)
    {
        command = command.TrimStart();
        // When the command line is hidden, All returns the unquoted image path.
        var image = Path.GetFileName(command.Replace('\\', '/'));
        if (image.Equals("claude.exe", StringComparison.OrdinalIgnoreCase)
            || image.Equals("claude.cmd", StringComparison.OrdinalIgnoreCase)) return (command, []);
        var quoted = command.StartsWith('"');
        var end = quoted ? command.IndexOf('"', 1) : command.IndexOf(' ');
        if (end < 0) return (command.Trim('"'), []);
        var exe = command[(quoted ? 1 : 0)..end];
        var args = command[(end + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(arg => arg.Trim('"')).ToArray();
        return (exe, args);
    }
}
