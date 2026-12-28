using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using SessionHopper.Platform;

namespace SessionHopper;

/// <summary>
/// The pieces of a full setup beyond profiles: shared history for existing profiles, the <c>claude</c> of the user's terminals,
/// the shim for tools, and the Claude skill per profile. Each one shows what it will do, changes
/// only what it names, and never deletes: replaced folders and files are moved to a backup next to them.
/// </summary>
public static partial class Setup
{
    // MARK: Sharing history and setup with the base profile

    /// <summary>
    /// Claude Code's own registry of running sessions (<c>&lt;dir&gt;/sessions/&lt;pid&gt;.json</c>, best effort):
    /// moving a folder a live <c>claude</c> writes to would split its transcript. A shared (linked) registry lists
    /// every profile's sessions, so there a pid counts only if <paramref name="configDir"/> says it runs in this profile's folder;
    /// one whose folder can't be read still counts.
    /// On Windows every running <c>claude</c> counts as well, unless our own session records place it on another profile.
    /// </summary>
    public static List<int> LivePIDs(Profile profile, Func<int, string?>? configDir = null) => LivePIDs(profile, configDir ?? ConfigDir, Running());

    private static IReadOnlyList<ProcessFact>? Running() => Os.Processes is WindowsProcesses ? Os.Processes.All() : null;

    internal static List<int> LivePIDs(Profile profile, Func<int, string?> configDir, IReadOnlyList<ProcessFact>? running)
    {
        var dir = Path.Combine(profile.Dir, "sessions");
        var shared = Os.Files.LinkTarget(dir) is not null;
        bool Elsewhere(int pid) => configDir(pid) is { } d && !Profiles.SamePath(d, profile.Dir);

        // Resolved: listing a linked folder through its link finds nothing.
        var real = Os.Files.Resolve(dir);
        var pids = new List<int>();
        foreach (var f in Directory.Exists(real) ? Directory.EnumerateFiles(real, "*.json") : [])
        {
            if (FileIO.Num(FileIO.JsonObject(FileIO.Read(f)), "pid") is not (> 0 and < int.MaxValue and var number)) continue;
            var pid = (int)number;
            if (!FileIO.IsAlive(pid) || (shared && Elsewhere(pid))) continue;
            // Windows gives ids out again quickly: another program with the id of an ended session is not that session.
            if (running?.FirstOrDefault(p => p.Pid == pid) is { Pid: > 0 } fact && !fact.Command.Contains("claude", StringComparison.OrdinalIgnoreCase)) continue;
            pids.Add(pid);
        }
        pids.AddRange((running ?? []).Where(IsClaudeCode).Select(p => p.Pid).Where(pid => !pids.Contains(pid) && !Elsewhere(pid)));
        return pids;
    }

    private static bool IsClaudeCode(ProcessFact p)
    {
        var command = p.Command.TrimStart();
        if (command.StartsWith('"')) return IsClaudeProgram(command[1..].Split('"')[0]);
        // Without quotes a path with a space ends at its ".exe".
        return IsClaudeProgram(command.Split(' ')[0])
            || (command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase) is >= 0 and var end && IsClaudeProgram(command[..(end + 4)]));
    }

    /// <summary>Claude Code itself: not our own program of that name, and not the Claude desktop app, which has it too on Windows.</summary>
    internal static bool IsClaudeProgram(string exe)
    {
        var path = exe.Replace('\\', '/');
        var name = Path.GetFileName(path);
        return (name == "claude" || name.Equals("claude.exe", StringComparison.OrdinalIgnoreCase) || name.Equals("claude.cmd", StringComparison.OrdinalIgnoreCase)
                || path.Contains("/claude/versions/", StringComparison.Ordinal))
            && !IsShim(path) && !path.Contains("/AnthropicClaude/", StringComparison.OrdinalIgnoreCase) && !path.Contains("/WindowsApps/Claude_", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsShim(string exe) => exe.Replace('\\', '/').EndsWith("/shim/claude.exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The config folder a running <c>claude</c> uses. On Windows from our own session records, for it and what it started: another
    /// process's environment can hold tokens, so nobody reads it. Null: not known.
    /// </summary>
    public static string? ConfigDir(int pid)
    {
        if (Os.Processes is not WindowsProcesses)
            return ConfigDir(Shell.Run("/bin/ps", ["eww", "-o", "command=", "-p", pid.ToString(CultureInfo.InvariantCulture)], timeout: 5).Stdout);
        var paths = HopperEnvironment.Current().Paths;
        return Placed(pid, Sessions.Live(paths).Select(s => s.Record), HopperConfig.Load(paths), Os.Processes.All(), Os.Processes.StartTime);
    }

    internal static string? Placed(int pid, IEnumerable<SessionRecord> records, HopperConfig config, IReadOnlyList<ProcessFact> running, Func<int, long?> startTime)
    {
        var profiles = records.GroupBy(r => r.Child).ToDictionary(g => g.Key, g => g.First().Profile);
        for (var steps = 0; steps < 64; steps++)
        {
            if (profiles.TryGetValue(pid, out var name)) return config.Profile(name)?.Dir;
            if (running.FirstOrDefault(p => p.Pid == pid) is not { Parent: > 0 } fact) return null;
            // A parent that started later only got the id of the real one.
            if (startTime(fact.Parent) is not { } parent || startTime(pid) is not { } child || parent > child) return null;
            pid = fact.Parent;
        }
        return null;
    }

    /// <summary>
    /// <c>ps eww</c> output → its <c>CLAUDE_CONFIG_DIR</c> (up to the next <c> NAME=</c>, so a path may hold spaces), <c>~/.claude</c> when
    /// unset. Null when <c>ps</c> showed no environment (macOS hides it for system binaries and other users' processes).
    /// </summary>
    internal static string? ConfigDir(string ps, string? home = null)
    {
        if (!ps.Contains(" PATH=", StringComparison.Ordinal)) return null;
        // The environment follows the arguments, so the last match is the real one.
        return ConfigDirVariable().Matches(ps).LastOrDefault()?.Groups[1].Value
            ?? Path.Combine(home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
    }

    [GeneratedRegex(@"(?:^| )CLAUDE_CONFIG_DIR=(.*?)(?= [A-Za-z_][A-Za-z0-9_]*=|\n|\z)", RegexOptions.CultureInvariant)]
    private static partial Regex ConfigDirVariable();

    /// <summary>
    /// Links <c>projects/</c> (always) and <paramref name="items"/> of <paramref name="profile"/> to the base profile's. A missing item is linked;
    /// an empty folder is replaced by the link; a folder with content is moved to <c>&lt;item&gt;.ash-backup-&lt;time&gt;</c>,
    /// its files copied into the base (on a clash the newer file wins; the base's older copy goes into the
    /// backup too), then linked. <paramref name="dryRun"/> only reports. Refuses while <c>claude</c> runs on that profile.
    /// <c>sessions</c> (the live-session registry) is not merged: with no <c>claude</c> running there, its entries are of ended sessions.
    /// A step that fails puts its item back.
    /// When a kill or a power cut ended it between the move and the link, the backup is all that shows it: as long as the item is not linked,
    /// every backup of it is merged (again, which changes nothing for what is there already) before the link is made.
    /// </summary>
    public static List<string> Share(Profile profile, Profile @base, bool dryRun, IReadOnlyList<string>? items = null, DateTimeOffset? now = null, Func<int, string?>? configDir = null) =>
        Share(profile, @base, dryRun, items, now, configDir ?? ConfigDir, dryRun ? null : Running());

    internal static List<string> Share(Profile profile, Profile @base, bool dryRun, IReadOnlyList<string>? items, DateTimeOffset? now, Func<int, string?> configDir, IReadOnlyList<ProcessFact>? running)
    {
        string dir = Path.GetFullPath(profile.Dir), baseDir = Path.GetFullPath(@base.Dir);
        if (Profiles.SamePath(dir, baseDir)) return [$"{profile.Name} is the base profile; nothing to share"];
        var live = dryRun ? [] : LivePIDs(profile, configDir, running);
        if (live.Count > 0)
        {
            var pids = string.Join(", ", live);
            throw new HopperException(running is not null && live.TrueForAll(pid => configDir(pid) is null)
                ? $"claude is running (pid {pids}), and it may be using {profile.Name}. Quit it first, then share."
                : $"claude is running on {profile.Name} (pid {pids}). Quit those sessions first, then share.");
        }
        var stamp = (now ?? DateTimeOffset.Now).LocalDateTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var did = new List<string>();
        foreach (var item in (items ?? Profiles.SharedSetup).Where(i => i != "projects").Prepend("projects"))
        {
            string at = Path.Combine(dir, item), src = Path.Combine(baseDir, item);
            if (!Path.Exists(src))
            {
                if (item is not ("projects" or "todos" or "tasks" or "file-history" or "sessions")) continue;  // folders Claude Code creates on first use
                if (!dryRun) Directory.CreateDirectory(src);
            }
            var target = Os.Files.Resolve(src);
            if (Profiles.IsShared(at, target)) { did.Add($"{item}: already shared"); continue; }
            if (Os.Files.LinkTarget(at) is not null) { did.Add($"{item}: links elsewhere, left alone"); continue; }

            string? backup = null;
            var left = Backups(at, target);
            var (isDir, merged) = (Directory.Exists(at), false);
            var empty = isDir && Directory.EnumerateFileSystemEntries(at).All(e => Path.GetFileName(e) == ".DS_Store");
            if (left.Count > 0 && (empty || !isDir)) did.Add(Finished(item, left, @base.Name));
            else if (empty) did.Add($"{item}: empty folder replaced by a link");
            else if (isDir || File.Exists(at))
            {
                backup = Path.Combine(dir, $"{item}.ash-backup-{stamp}");
                merged = isDir && item != "sessions";
                did.Add($"{item}: moved to {Path.GetFileName(backup)}" + (merged ? $", its files{(left.Count > 0 ? $" and those left in {Names(left)}" : "")} merged into {@base.Name}" : isDir ? "" : $"; {@base.Name}'s copy is used"));
            }
            else did.Add($"{item}: linked");
            if (dryRun) continue;

            var moved = false;
            try
            {
                if (empty)
                {
                    FileIO.Remove(Path.Combine(at, ".DS_Store"));
                    Directory.Delete(at);
                }
                else if (backup is not null)
                {
                    Directory.Move(at, backup);
                    moved = true;
                    if (merged) left.Add(backup);
                }
                foreach (var from in left) Merge(from, target, @base.Name);
                Profiles.LinkItem(at, target);
            }
            catch (Exception e) when (FileIO.IsFileError(e))
            {
                did.RemoveAt(did.Count - 1);
                var state = PutBack(at, empty, moved ? backup : null, ReplacedIn + @base.Name, @base.Name);
                left.Remove(backup ?? "");
                if (left.Count > 0) state = (moved ? state + " " : "") + $"The files of an earlier share that did not finish are still in {Names(left)}; share again when this is solved.";
                throw new HopperException($"{item}: {e.Message.TrimEnd('.')}. {state}" + (did.Count == 0 ? "" : $" Done before that: {string.Join("; ", did)}."));
            }
        }
        return did;
    }

    private const string ReplacedIn = ".replaced-in-";

    /// <summary>Folders that <see cref="Share"/> moved away and merges, oldest first. What <see cref="PutBack"/> kept of the base's is not among them.</summary>
    private static List<string> Backups(string at, string target)
    {
        var (dir, item) = (Path.GetDirectoryName(at)!, Path.GetFileName(at));
        return item == "sessions" || !Directory.Exists(target) || !Directory.Exists(dir) ? []
            : [.. Directory.GetDirectories(dir, item + ".ash-backup-*").Where(d => !Path.GetFileName(d).Contains(ReplacedIn, StringComparison.Ordinal)).Order(StringComparer.Ordinal)];
    }

    private static string Names(List<string> backups) => string.Join(", ", backups.Select(Path.GetFileName));
    private static string Finished(string item, List<string> backups, string baseName) =>
        $"{item}: an earlier share did not finish; the files in {Names(backups)} merged into {baseName}, then linked";

    /// <summary>For a missing <paramref name="at"/> that is about to be linked: finishes a share that was cut off. Null: there was none.</summary>
    internal static string? FinishShare(string at, string target, string baseName)
    {
        var left = Backups(at, target);
        foreach (var from in left) Merge(from, target, baseName);
        return left.Count == 0 ? null : Finished(Path.GetFileName(at), left, baseName);
    }

    /// <summary>Copies already in the base stay there: a session on it may have opened them, and they are the newer ones.</summary>
    private static string PutBack(string at, bool empty, string? backup, string replaced, string baseName)
    {
        try
        {
            if (Os.Files.LinkTarget(at) is not null) Os.Files.Remove(at);
            if (empty) Directory.CreateDirectory(at);
            if (backup is null) return "Nothing was changed there.";
            var note = "";
            if (Directory.Exists(Path.Combine(backup, replaced)))
            {
                Directory.Move(Path.Combine(backup, replaced), backup + replaced);
                note = $" Older files of {baseName} that newer ones replaced are in {Path.GetFileName(backup + replaced)}.";
            }
            Directory.Move(backup, at);
            return "It was put back as it was." + note;
        }
        catch (Exception e) when (FileIO.IsFileError(e))
        {
            return backup is null ? $"It could not be put back ({e.Message})." : $"It could not be put back ({e.Message}); everything is in {backup}.";
        }
    }

    /// <summary>
    /// Copies every file under <paramref name="from"/> into <paramref name="into"/>. On a clash the newer file wins, and of a conversation never
    /// a shorter one; a replaced file is kept in <paramref name="from"/> under <see cref="ReplacedIn"/> (same relative path). Never deletes.
    /// Can be cut off at any point and done again.
    /// </summary>
    private static void Merge(string from, string into, string baseName)
    {
        // Links are left out: a linked folder is not this profile's own.
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        foreach (var file in Directory.EnumerateFiles(from, "*", options).ToList())
        {
            var rel = Path.GetRelativePath(from, file);
            if (rel.StartsWith(ReplacedIn, StringComparison.Ordinal)) continue;
            string dest = Path.Combine(into, rel), part = dest + ".ash-copy";
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            if (File.Exists(dest) && !Wins(file, dest))
            {
                FileIO.Remove(part);
                continue;
            }
            try
            {
                // Under another name until it is whole and on the disk: half a copy with today's date would win over the real one.
                File.Copy(file, part, overwrite: true);
                try
                {
                    using var copy = new FileStream(part, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    copy.Flush(flushToDisk: true);
                }
                catch (UnauthorizedAccessException) { }  // a read-only file
                if (File.Exists(dest))
                {
                    var keep = Path.Combine(from, ReplacedIn + baseName, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(keep)!);
                    for (var n = 2; File.Exists(keep); n++) keep = Path.Combine(from, ReplacedIn + baseName, $"{rel}.{n}");
                    File.Move(dest, keep);
                }
                if (!Os.Files.Take(part, dest)) throw new IOException($"cannot copy {file}: {part} is gone");
            }
            catch
            {
                FileIO.Remove(part);
                throw;
            }
        }
    }

    private static bool Wins(string file, string dest)
    {
        var newer = Os.Files.Modified(file) > Os.Files.Modified(dest);
        if (Path.GetExtension(file) != ".jsonl") return newer;
        // Conversations only grow. One that is the beginning of the other is the older one, whatever the dates say.
        long mine = new FileInfo(file).Length, theirs = new FileInfo(dest).Length;
        return mine >= theirs && (newer || (mine > theirs && StartsWith(file, dest)));
    }

    private static bool StartsWith(string file, string beginning)
    {
        using FileStream a = Open(file), b = Open(beginning);
        byte[] x = new byte[81920], y = new byte[81920];
        for (int n; (n = b.ReadAtLeast(y, y.Length, throwOnEndOfStream: false)) > 0;)
            if (a.ReadAtLeast(x.AsSpan(0, n), n, throwOnEndOfStream: false) < n || !x.AsSpan(0, n).SequenceEqual(y.AsSpan(0, n))) return false;
        return true;

        static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    }

    // MARK: The `claude` alias in the user's shell (Mac and Linux: the parity run)

    public enum ShellKind { Zsh, Bash, Fish, Tcsh }

    public const string Marker = "# AgentsSessionHopper";

    public static ShellKind GetShellKind(IReadOnlyDictionary<string, string> vars) => Path.GetFileName(vars.GetValueOrDefault("SHELL") ?? "/bin/zsh") switch
    {
        "bash" => ShellKind.Bash,
        "fish" => ShellKind.Fish,
        "tcsh" or "csh" => ShellKind.Tcsh,
        _ => ShellKind.Zsh,
    };

    /// <summary>The file the alias goes in. fish gets a file of its own in <c>conf.d</c> (no edit to the user's config).</summary>
    public static string RcFile(ShellKind kind, string home, IReadOnlyDictionary<string, string> vars)
    {
        string First(string[] names, string fallback) => names.Select(n => Path.Combine(home, n)).FirstOrDefault(File.Exists) ?? Path.Combine(home, fallback);
        return kind switch
        {
            ShellKind.Zsh => Path.Combine(vars.GetValueOrDefault("ZDOTDIR") ?? home, ".zshrc"),
            ShellKind.Bash => First([".bash_profile", ".bashrc"], ".bash_profile"),  // macOS terminals start login shells
            ShellKind.Fish => Path.Combine(home, ".config", "fish", "conf.d", "sessionhopper.fish"),
            _ => First([".tcshrc", ".cshrc"], ".cshrc"),  // tcsh reads .tcshrc, else .cshrc
        };
    }

    public static string AliasLine(ShellKind kind, string cli)
    {
        var q = FileIO.ShellQuote(cli);
        return (kind is ShellKind.Zsh or ShellKind.Bash ? $"alias claude=\"{q} shim\"" : $"alias claude \"{q} shim\"") + $"  {Marker}";
    }

    /// <summary>An existing <c>claude</c> alias or function the user wrote (ours is marked) would clash.</summary>
    public static string? ForeignClaude(string text) => text.Split('\n').FirstOrDefault(line =>
        line.Trim() is var t && !t.StartsWith('#') && !t.Contains(Marker, StringComparison.Ordinal) && Foreign().IsMatch(t));

    [GeneratedRegex(@"^(alias\s+claude[\s=]|claude\s*\(\)|function\s+claude\b)", RegexOptions.CultureInvariant)]
    private static partial Regex Foreign();

    public static bool ShellInstalled(ShellKind kind, string home, IReadOnlyDictionary<string, string> vars) =>
        FileIO.ReadString(Os.Files.Resolve(RcFile(kind, home, vars)))?.Contains(Marker, StringComparison.Ordinal) ?? false;

    /// <summary>Adds the one marked alias line (after a backup). A symlinked rc file (dotfiles) is edited at its target.</summary>
    public static string InstallShell(ShellKind kind, string cli, string home, IReadOnlyDictionary<string, string> vars, bool force = false)
    {
        var rc = Os.Files.Resolve(RcFile(kind, home, vars));
        var text = FileIO.ReadString(rc) ?? "";
        if (text.Contains(Marker, StringComparison.Ordinal)) return $"already in {rc}";
        if (!force && ForeignClaude(text) is { } clash)
            throw new HopperException($"{rc} already defines claude ({clash.Trim()}). Remove it, or add the line yourself: {AliasLine(kind, cli)}");
        if (File.Exists(rc)) File.Copy(rc, rc + ".ash-backup", overwrite: true);
        FileIO.Write(text + (text.Length == 0 || text.EndsWith('\n') ? "" : "\n") + AliasLine(kind, cli) + "\n", rc);
        return $"added to {rc} (open a new terminal tab)";
    }

    /// <summary>Removes exactly the marked lines.</summary>
    public static string RemoveShell(ShellKind kind, string home, IReadOnlyDictionary<string, string> vars)
    {
        var rc = Os.Files.Resolve(RcFile(kind, home, vars));
        if (FileIO.ReadString(rc) is not { } text || !text.Contains(Marker, StringComparison.Ordinal)) return $"nothing to remove in {rc}";
        var kept = string.Join('\n', text.Split('\n').Where(l => !l.Contains(Marker, StringComparison.Ordinal)));
        if (kind == ShellKind.Fish && string.IsNullOrWhiteSpace(kept)) Os.Files.Remove(rc);
        else FileIO.Write(kept, rc);
        return $"removed from {rc}";
    }

    // MARK: The `claude` of every terminal on Windows

    /// <summary>What <see cref="InstallShell(HopperEnvironment)"/> would change, in sentences. Changes nothing. Asks each PowerShell, so it takes about a second.</summary>
    public static ShellPlan PlanShell(HopperEnvironment env) => WindowsShellSetup.Plan(Places(env));

    /// <summary>Turns it on, after writing down how everything was. Answers what each shell starts now. Throws when nothing, or not everything, could be done; then all is back.</summary>
    public static List<string> InstallShell(HopperEnvironment env) => WindowsShellSetup.Install(Places(env));

    /// <summary>False with SESSIONHOPPER_HOME on another folder: then the setup was never on, and this user's terminals are left alone.</summary>
    public static bool ShellIsOurs(HopperEnvironment env) => Places(env).Refused is null;

    /// <summary>Puts everything back.</summary>
    public static List<string> RemoveShell(HopperEnvironment env) => WindowsShellSetup.Remove(Places(env));

    private static ShellPlaces Places(HopperEnvironment env) =>
        OperatingSystem.IsWindows() ? ShellPlaces.Real(env) : throw new HopperException("this is the setup for Windows");

    // MARK: The shim link for tools that take one Claude binary path

    public static string ShimLink(string home) => Path.Combine(home, ".local", "bin", "sessionhopper-shim");

    /// <summary>The path for such a tool: on Windows the same file the terminals use.</summary>
    public static string ShimLink(HopperEnvironment env) =>
        Os.Processes is WindowsProcesses ? WindowsShellSetup.ShimPath(WindowsShellSetup.ProgramOf(env.SelfPath)) : ShimLink(env.Home);

    public static string LinkShim(string cli, string home)
    {
        if (Os.Processes is WindowsProcesses)
        {
            var program = WindowsShellSetup.ProgramOf(cli);
            var made = WindowsShellSetup.PlaceShims(program);
            return $"{(made ? "made" : "already there:")} {WindowsShellSetup.ShimPath(program)}. Use it as the Claude binary path in JetBrains or another tool.";
        }
        var link = ShimLink(home);
        if (Os.Files.LinkTarget(link) is { } dest)
        {
            if (dest == cli) return $"already linked: {link}";
            Os.Files.Remove(link);
        }
        else if (Path.Exists(link)) throw new HopperException($"{link} exists and is not a link; left alone");
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        Os.Files.LinkFolder(link, cli);
        return $"linked {link}. Use it as the Claude binary path in cmux or JetBrains.";
    }

    // MARK: The Claude skill (plugin) in every profile

    public static string Marketplace => "roypadina/padina-claude-code-plugins";
    public static string Plugin => "agents-session-hopper@padina";

    /// <summary>Installed per <c>claude plugin list --json</c> (documented CLI). Null = claude not found or the list failed.</summary>
    public static bool? PluginInstalled(Profile profile, HopperEnvironment env)
    {
        if (Claude.Locate(env) is not { } claude) return null;
        var r = Shell.Run(claude, ["plugin", "list", "--json"], timeout: 30, env: Profiles.Environment(profile, env.Vars));
        return r.Status == 0 ? r.Stdout.Contains($"\"{Plugin}\"", StringComparison.Ordinal) : null;
    }

    /// <summary>
    /// Runs the unmodified <c>claude plugin marketplace add</c> + <c>claude plugin install</c> for this profile.
    /// The download is done by <c>claude</c>, not by AgentsSessionHopper.
    /// </summary>
    public static string InstallPlugin(Profile profile, HopperEnvironment env)
    {
        if (Claude.Locate(env) is not { } claude) throw new HopperException("claude not found");
        var e = Profiles.Environment(profile, env.Vars);
        var add = RunBoth(claude, ["plugin", "marketplace", "add", Marketplace], e);
        if (add.Status != 0 && !add.Text.Contains("already", StringComparison.OrdinalIgnoreCase))
            throw new HopperException($"{profile.Name}: marketplace add failed: {Start(add.Text)}");
        var inst = RunBoth(claude, ["plugin", "install", Plugin, "--scope", "user"], e);
        if (inst.Status != 0) throw new HopperException($"{profile.Name}: plugin install failed: {Start(inst.Text)}");
        return $"{profile.Name}: {Plugin} installed";

        static string Start(string text) => text.Trim() is { Length: > 300 } t ? t[..300] : text.Trim();
    }

    /// <summary>Output and errors together: <c>Shell</c> keeps stdout only, and the reason a step failed is on stderr.</summary>
    private static (int Status, string Text) RunBoth(string exe, IReadOnlyList<string> args, IReadOnlyDictionary<string, string> env)
    {
        IHiddenChild child;
        try { child = Os.Processes.StartHidden(exe, args, env, null); }
        catch (HopperException e) { return (127, e.Message); }
        using (child)
        {
            child.Input.Dispose();
            var text = new MemoryStream();
            var readers = new[] { child.Output, child.Error }.Select(s => new Thread(() =>
            {
                var buffer = new byte[4096];
                try { for (int n; (n = s.Read(buffer)) > 0;) lock (text) text.Write(buffer, 0, n); }
                catch (Exception e) when (e is IOException or ObjectDisposedException) { }
            }) { IsBackground = true }).ToList();
            readers.ForEach(t => t.Start());
            var status = child.Wait(TimeSpan.FromSeconds(120));
            if (status is null) child.Kill();
            readers.ForEach(t => t.Join(TimeSpan.FromSeconds(5)));
            lock (text) return (status ?? 124, Encoding.UTF8.GetString(text.ToArray()));
        }
    }

    // MARK: For `doctor`

    /// <summary>
    /// Whether the status line <c>install-hooks</c> wrote runs in the shell Claude Code uses now: a quoted path alone is a program in bash
    /// and only a text in PowerShell, which needs <c>&amp;</c> in front. Null: none of ours.
    /// </summary>
    public static bool? StatusLineFits(Profile profile, HopperEnvironment env)
    {
        if (!HookInstaller.IsInstalled(profile)) return null;
        var command = FileIO.Str(FileIO.Obj(FileIO.JsonObject(FileIO.Read(HookInstaller.SettingsURL(profile))), "statusLine"), "command");
        return command is null ? null : FitsShell(command, Os.Processes.UserShell("", env.Vars).Exe);
    }

    internal static bool FitsShell(string command, string shell)
    {
        var c = command.TrimStart();
        var posix = Path.GetFileNameWithoutExtension(shell.Replace('\\', '/')) is "bash" or "sh";
        return posix ? c.StartsWith('\'') || (!c.StartsWith('&') && !c.Contains('\\')) : !c.StartsWith('\'') && !c.StartsWith('"');
    }

    /// <summary>Which <c>claude</c> a new terminal starts, per shell on this PC.</summary>
    public static List<(string Shell, string Path)> NewShellFinds() =>
        OperatingSystem.IsWindows() ? WindowsShellSetup.NewShellFinds(ShellPlaces.Real(HopperEnvironment.Current())) : [];
}

/// <summary>What turning the wrapper on would change. Everything in it is a sentence for the user or a path.</summary>
/// <param name="On">It is on. <paramref name="Changes"/> then says what is missing, for example for a shell installed since.</param>
/// <param name="Changes">One sentence per place, empty when there is nothing to do.</param>
/// <param name="Notes">What to know before pressing the button.</param>
public sealed record ShellPlan(bool On, List<string> Changes, List<ShellFind> Shells, List<string> Notes);

/// <param name="Before">What <c>claude</c> starts in a new terminal now: a path, the user's own definition, or "nothing".</param>
/// <param name="After">The same with the wrapper on.</param>
/// <param name="Wrapped">Afterwards it is AgentsSessionHopper.</param>
/// <param name="Sentence">Both in words, with the reason when it cannot be changed.</param>
public sealed record ShellFind(string Shell, string Before, string After, bool Wrapped, string Sentence);
