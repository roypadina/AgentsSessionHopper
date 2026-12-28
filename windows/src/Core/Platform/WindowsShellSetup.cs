using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace SessionHopper.Platform;

/// <summary>A registry value as it is stored: its kind and its bytes, so that it can be put back exactly.</summary>
internal sealed record RawValue(int Kind, byte[] Data)
{
    internal const int Text = 1, ExpandingText = 2;

    internal static RawValue Of(string text, int kind) => new(kind, Encoding.Unicode.GetBytes(text + '\0'));

    internal string String => Kind is Text or ExpandingText ? Encoding.Unicode.GetString(Data).Split('\0')[0]
        : throw new HopperException("your PATH is stored in a form we do not know, so it is left alone");

    internal string Expanded => Kind == ExpandingText ? Environment.ExpandEnvironmentVariables(String) : String;

    internal static bool Same(RawValue? a, RawValue? b) => a is null ? b is null : b is not null && a.Kind == b.Kind && a.Data.AsSpan().SequenceEqual(b.Data);
}

/// <summary>One PowerShell on this PC. <paramref name="Profiles"/>: every profile file it reads, the user's own one for this program first.</summary>
internal sealed record PowerShellFacts(string Name, string[] Profiles, string Policy)
{
    /// <summary>A profile on a network share counts as downloaded.</summary>
    internal bool ReadsProfile => Profiles.Length > 0
        && (Policy is "Unrestricted" or "Bypass" || (Policy == "RemoteSigned" && !Profiles[0].StartsWith(@"\\", StringComparison.Ordinal)));
}

/// <summary>Everything the setup reads and changes. The real ones come from <see cref="Real"/>; a test brings its own.</summary>
internal sealed record ShellPlaces
{
    /// <summary>Our command line, <c>sessionhopper.exe</c>.</summary>
    internal required string Program { get; init; }
    internal required string StateDir { get; init; }
    /// <summary>The user's PATH variable, null when there is none.</summary>
    internal required Func<RawValue?> ReadPath { get; init; }
    internal required Action<RawValue?> WritePath { get; init; }
    /// <summary>The PATH of the whole PC, variables filled in.</summary>
    internal required string MachinePath { get; init; }
    internal required string PathExt { get; init; }
    internal required IReadOnlyList<PowerShellFacts> PowerShells { get; init; }
    /// <summary>The home folder Git Bash uses, null when it is not installed.</summary>
    internal required string? BashHome { get; init; }
    /// <summary>Tells running programs that PATH changed.</summary>
    internal Action Announce { get; init; } = () => { };
    /// <summary>Why nothing may be changed, or null.</summary>
    internal string? Refused { get; init; }

    internal string Shim => WindowsShellSetup.ShimPath(Program);
    internal string ShimDir => Path.GetDirectoryName(Shim)!;
    internal string Record => Path.Combine(StateDir, "shell-setup.json");

    [SupportedOSPlatform("windows")]
    internal static ShellPlaces Real(HopperEnvironment env)
    {
        const string machine = @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment";
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var places = OnRegistry(Registry.CurrentUser, "Environment", Registry.LocalMachine, machine) with
        {
            Program = WindowsShellSetup.ProgramOf(env.SelfPath),
            StateDir = env.Paths.Root,
            PathExt = env.Vars.GetValueOrDefault("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD",
            Announce = WindowsShellSetup.AnnounceChange,
            // Set by tests: their home is a test folder, and PATH and the profiles are still the real ones.
            Refused = Os.Files.Same(env.Home, userProfile) ? null : "SESSIONHOPPER_HOME names another home folder, so the terminals of this user are left alone",
        };
        var bash = Os.Processes.UserShell("", env.Vars).Exe;
        var home = env.Vars.GetValueOrDefault("HOME");
        return places with
        {
            PowerShells = WindowsShellSetup.AskPowerShells(string.Join(';', places.MachinePath, places.ReadPath()?.Expanded), env.Vars),
            BashHome = !Path.GetFileName(bash).Equals("bash.exe", StringComparison.OrdinalIgnoreCase) ? null
                : home is not null && Path.IsPathFullyQualified(home) && Directory.Exists(home) ? home : env.Home,
        };
    }

    [SupportedOSPlatform("windows")]
    internal static ShellPlaces OnRegistry(RegistryKey user, string userKey, RegistryKey machine, string machineKey) => new()
    {
        ReadPath = () => WindowsShellSetup.ReadValue(user, userKey, "Path"),
        WritePath = value => WindowsShellSetup.WriteValue(user, userKey, "Path", value),
        MachinePath = WindowsShellSetup.ReadValue(machine, machineKey, "Path")?.Expanded ?? "",
        Program = "", StateDir = "", PathExt = "", PowerShells = [], BashHome = null,
    };
}

/// <summary>
/// Makes a new terminal's <c>claude</c> start AgentsSessionHopper, and puts everything back. Every place is written down before it is
/// changed: what was there, byte for byte, and what we put there.
/// </summary>
internal static unsafe partial class WindowsShellSetup
{
    private const string Cmd = "Command Prompt", Bash = "Git Bash", Us = "AgentsSessionHopper";

    // MARK: Our program in a folder for PATH

    /// <summary>A folder of its own next to the program: only <c>claude</c> and <c>sessionhopper</c> may come into PATH with it.</summary>
    internal static string ShimPath(string program) => Path.Combine(Path.GetDirectoryName(program)!, "shim", "claude.exe");

    /// <summary>The same program under its own name. Only the name <c>claude</c> makes it act as Claude Code.</summary>
    internal static string CommandPath(string program) => Path.Combine(Path.GetDirectoryName(program)!, "shim", "sessionhopper.exe");

    /// <summary><c>sessionhopper.exe</c>, also when we were started as one of the two in <c>shim</c>.</summary>
    internal static string ProgramOf(string self)
    {
        if (Path.GetDirectoryName(self) is not { } folder || !Path.GetFileName(folder).Equals("shim", StringComparison.OrdinalIgnoreCase)) return self;
        var program = Path.Combine(Path.GetDirectoryName(folder)!, "sessionhopper.exe");
        return File.Exists(program) ? program : self;
    }

    /// <summary>
    /// Puts our program there under both names: second names of the same file, or copies where the drive has no such names.
    /// An older one makes room, also while sessions still run from it. False: both were there already.
    /// </summary>
    internal static bool PlaceShims(string program)
    {
        var folder = Path.GetDirectoryName(ShimPath(program))!;
        if (!Directory.Exists(folder)) Os.Files.MakePrivateFolder(folder);
        foreach (var old in OldShims(folder)) FileIO.Remove(old);
        var missing = MissingShims(program);
        foreach (var shim in missing)
        {
            // A copy cannot be deleted while a session runs from it, only renamed. The renamed ones go the next time.
            try { Os.Files.Remove(shim); }
            catch (Exception e) when (FileIO.IsFileError(e)) { Os.Files.Take(shim, Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(shim)}.old-{Guid.NewGuid():N}")); }
            if (!OperatingSystem.IsWindows() || !CreateHardLink(shim, program, 0)) File.Copy(program, shim);
        }
        return missing.Count > 0;
    }

    private static List<string> MissingShims(string program) => [.. new[] { ShimPath(program), CommandPath(program) }.Where(shim => !IsCurrent(shim, program))];

    /// <summary>The same file, or a copy of it.</summary>
    private static bool IsCurrent(string shim, string program)
    {
        if (!File.Exists(shim)) return false;
        if (Os.Files.Same(shim, program)) return true;
        FileInfo a = new(shim), b = new(program);
        return a.Length == b.Length && a.LastWriteTimeUtc == b.LastWriteTimeUtc;
    }

    private static List<string> OldShims(string folder) => [.. Directory.EnumerateFiles(folder, "*.old-*")];

    // MARK: PATH

    internal static bool IsFolder(string entry, string folder) => Plain(entry).Equals(Plain(folder), StringComparison.OrdinalIgnoreCase);

    private static string Plain(string entry) => Environment.ExpandEnvironmentVariables(entry.Trim().Trim('"')).Replace('/', '\\').TrimEnd('\\');

    /// <summary><paramref name="folder"/> first and only once; the rest stays as it is, letter for letter.</summary>
    internal static string WithFirst(string path, string folder)
    {
        var rest = Without(path, folder);
        return rest.Length == 0 ? folder : folder + ";" + rest;
    }

    internal static string Without(string path, string folder) => string.Join(';', path.Split(';').Where(e => !IsFolder(e, folder)));

    private static IEnumerable<string> Folders(string path) => path.Split(';').Select(e => e.Trim().Trim('"')).Where(Path.IsPathFullyQualified);

    // MARK: What a new terminal finds

    /// <summary>A <c>claude</c> of the user's own: an alias or a function in a file their shell reads.</summary>
    private sealed record Own(string File, int Line);

    /// <param name="OnPath">What PATH leads to.</param>
    /// <param name="Marked">Our line is in the shell's own file.</param>
    private sealed record Finds(string Shell, string? OnPath, Own? Own, bool Marked);

    /// <summary>
    /// Windows gives a new terminal the PATH of the whole PC first, then the user's.
    /// <paramref name="shim"/>: our program, found there also when the file is not made yet.
    /// </summary>
    private static string? Lookup(string shell, ShellPlaces p, string userPath, string? shim)
    {
        var folders = Folders(p.MachinePath).Concat(Folders(userPath));
        var endings = p.PathExt.Split(';', StringSplitOptions.RemoveEmptyEntries).AsEnumerable();
        // Git for Windows puts the user's own `bin` in front (`/etc/profile.d/env.sh`), and bash knows no PATHEXT.
        if (shell == Bash) (folders, endings) = (folders.Prepend(Path.Combine(p.BashHome!, "bin")), ["", ".exe"]);
        else if (shell != Cmd) endings = endings.Prepend(".ps1");
        return folders.SelectMany(f => endings.Select(e => Path.Combine(f, "claude" + e.ToLowerInvariant())))
            .FirstOrDefault(f => (shim is not null && IsFolder(f, shim)) || File.Exists(f));
    }

    private static List<Finds> Look(ShellPlaces p, string userPath, string? shim)
    {
        var all = new List<Finds> { new(Cmd, Lookup(Cmd, p, userPath, shim), null, false) };
        foreach (var ps in p.PowerShells)
        {
            var read = ps.ReadsProfile ? ps.Profiles : [];
            all.Add(new(ps.Name, Lookup(ps.Name, p, userPath, shim), read.Select(f => FindOwn(f, PowerShellClaude())).FirstOrDefault(o => o is not null), read.Any(HasMark)));
        }
        if (p.BashHome is { } home)
        {
            var files = BashFiles.Select(f => Path.Combine(home, f)).ToList();
            all.Add(new(Bash, Lookup(Bash, p, userPath, shim), files.Select(f => FindOwn(f, null)).FirstOrDefault(o => o is not null), files.Any(HasMark)));
        }
        return all;
    }

    private static bool Ours(Finds f, ShellPlaces p) => f.Own is null && (f.Marked || (f.OnPath is { } path && IsFolder(path, p.Shim)));

    private static string Say(Finds f, ShellPlaces p) => f.Own is { } own ? $"your own claude ({own.File}, line {own.Line})" : Ours(f, p) ? p.Shim : f.OnPath ?? "nothing";

    internal static List<(string Shell, string Path)> NewShellFinds(ShellPlaces p) =>
        [.. Look(p, p.ReadPath()?.Expanded ?? "", null).Select(f => (f.Shell, Say(f, p)))];

    // MARK: The shells' own files

    private static readonly string[] BashFiles = [".bashrc", ".bash_profile", ".bash_login", ".profile", ".bash_aliases"];

    [GeneratedRegex(@"^\s*(function\s+(\w+:)?claude(?![\w-])|filter\s+(\w+:)?claude(?![\w-])|(set-alias|new-alias|sal|nal)\s+(-name\s+)?['""]?claude(?![\w-]))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PowerShellClaude();

    private static Own? FindOwn(string file, Regex? powershell)
    {
        if (Os.Files.Read(file) is not { } data) return null;
        var lines = UserText.Decode(data).Chars.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].Contains(Setup.Marker, StringComparison.Ordinal)) continue;
            if (powershell?.IsMatch(lines[i]) ?? Setup.ForeignClaude(lines[i]) is not null)
                return new Own(file, i + 1);
        }
        return null;
    }

    private static bool HasMark(string file) => Os.Files.Read(file) is { } data && MarkedLine().IsMatch(UserText.Decode(data).Chars);

    /// <summary>A whole line that ends with our mark, with its line end.</summary>
    [GeneratedRegex(@"[^\n]*# AgentsSessionHopper[ \t\r]*(\n|\z)", RegexOptions.CultureInvariant)]
    private static partial Regex MarkedLine();

    /// <summary>
    /// The file Git Bash reads that also reaches a shell inside a shell: <c>.bashrc</c> when the login file loads it, or when there is no
    /// login file (Git for Windows then makes one that does). Else the login file; without any file a new <c>.bash_profile</c>.
    /// </summary>
    internal static string BashFile(string home)
    {
        var rc = Path.Combine(home, ".bashrc");
        var login = new[] { ".bash_profile", ".bash_login", ".profile" }.Select(f => Path.Combine(home, f)).FirstOrDefault(File.Exists);
        if (File.Exists(rc) && (login is null || UserText.Decode(Os.Files.Read(login) ?? []).Chars.Contains("bashrc", StringComparison.Ordinal))) return rc;
        return login ?? Path.Combine(home, ".bash_profile");
    }

    /// <summary>
    /// An alias to the program, not a function: PowerShell takes <c>--</c> out of a function's arguments (<c>claude mcp add x -- cmd</c>) and
    /// a function has to pass piped input on by hand. ASCII only: Windows PowerShell and PowerShell 7 read a file without a mark differently.
    /// </summary>
    internal static string PowerShellLine(string shim)
    {
        // Typographic quotes end a quoted text in PowerShell too, so they count as "not ASCII" here.
        var path = shim.All(char.IsAscii) ? $"'{shim.Replace("'", "''")}'"
            : $"([regex]::Unescape('{string.Concat(shim.Select(c => c == '\\' ? @"\\" : c == '\'' ? "''" : char.IsAscii(c) ? c.ToString() : $"\\u{(int)c:x4}"))}'))";
        return $"if (!(Test-Path Alias:claude) -and !(Test-Path Function:claude)) {{ Set-Alias claude {path} }}  {Setup.Marker}";
    }

    internal static string BashLine(string shim)
    {
        // Quoted twice: once for the alias, once for the command it stands for.
        var command = Regex.Replace(FileIO.ShellQuote(shim.Replace('\\', '/')), @"[\\$`""]", @"\$0");
        return $"alias claude &>/dev/null || declare -F claude >/dev/null || alias claude=\"{command}\"  {Setup.Marker}";
    }

    /// <summary>
    /// A user's text file, in units that lose nothing: one char per byte, or the UTF-16 units as they are.
    /// PowerShell's older editors save profiles as UTF-16.
    /// </summary>
    internal readonly record struct UserText(string Chars, int Order)
    {
        private const int Bytes = 0, Little = 1, Big = 2;

        internal static UserText Decode(byte[] data)
        {
            var order = data.Length % 2 != 0 ? Bytes : data is [0xFF, 0xFE, ..] ? Little : data is [0xFE, 0xFF, ..] ? Big : Bytes;
            if (order == Bytes) return new(Encoding.Latin1.GetString(data), Bytes);
            var units = MemoryMarshal.Cast<byte, char>(data).ToArray();
            if (order == Big) BinaryPrimitives.ReverseEndianness(MemoryMarshal.Cast<char, ushort>(units), MemoryMarshal.Cast<char, ushort>(units.AsSpan()));
            return new(new string(units), order);
        }

        internal byte[] Encode()
        {
            if (Order == Bytes) return Encoding.Latin1.GetBytes(Chars);
            var units = Chars.ToCharArray();
            if (Order == Big) BinaryPrimitives.ReverseEndianness(MemoryMarshal.Cast<char, ushort>(units), MemoryMarshal.Cast<char, ushort>(units.AsSpan()));
            return MemoryMarshal.AsBytes(units.AsSpan()).ToArray();
        }

        internal UserText With(string line, string newLine)
        {
            var end = Chars.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : Chars.Contains('\n') ? "\n" : newLine;
            var units = Order == Bytes ? Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(line)) : line;
            // The mark at the start of a UTF-16 file is not a line.
            var open = Chars.TrimStart('\uFEFF').Length > 0 && !Chars.EndsWith('\n');
            return this with { Chars = Chars + (open ? end : "") + units + end };
        }

        internal UserText WithoutMarked() => this with { Chars = MarkedLine().Replace(Chars, "") };
    }

    // MARK: The changes

    /// <summary>One file of a shell. Null bytes: it was not there. <paramref name="Before"/> never holds a line of ours, also when an old one was found.</summary>
    private sealed record FileChange(string Path, byte[]? Seen, byte[]? Before, byte[] After, List<string> MadeFolders);

    private sealed record PathChange(string Folder, RawValue? Seen, RawValue? Before, RawValue After);

    /// <param name="Path">Null: PATH stays.</param>
    /// <param name="Shims">Our files that have to be made.</param>
    private sealed record Changes(PathChange? Path, List<(string Shell, FileChange Change)> Files, List<string> Shims, bool ShimFolder, List<Finds> Now, List<Finds> Then)
    {
        internal bool None => Path is null && Files.Count == 0 && Shims.Count == 0;
    }

    private static Changes Work(ShellPlaces p)
    {
        var seen = p.ReadPath();
        var old = seen?.String ?? "";
        var kind = seen?.Kind ?? RawValue.ExpandingText;
        var path = WithFirst(old, p.ShimDir);
        PathChange? change = null;
        if (path != old)
        {
            var clean = Without(old, p.ShimDir);
            change = new(p.ShimDir, seen, clean == old ? seen : clean.Length == 0 ? null : RawValue.Of(clean, kind), RawValue.Of(path, kind));
        }
        var now = Look(p, seen?.Expanded ?? "", null);
        var then = Look(p, RawValue.Of(path, kind).Expanded, p.Shim);

        var files = new List<(string, FileChange)>();
        for (var i = 0; i < then.Count; i++)
        {
            var f = then[i];
            // Only where PATH cannot win, and never over a `claude` the user made.
            if (f.Shell == Cmd || f.Own is not null || (f.OnPath is { } found && IsFolder(found, p.Shim))) continue;
            var ps = p.PowerShells.FirstOrDefault(s => s.Name == f.Shell);
            if (ps is { ReadsProfile: false }) continue;
            var file = ps?.Profiles[0] ?? BashFile(p.BashHome!);
            if (WithLine(file, ps is null ? BashLine(p.Shim) : PowerShellLine(p.Shim), ps is null ? "\n" : "\r\n") is { } edit) files.Add((f.Shell, edit));
            then[i] = f with { Marked = true };
        }
        return new(change, files, MissingShims(p.Program), !Directory.Exists(p.ShimDir), now, then);
    }

    /// <summary>Null: the line is there already. A file that is a link (dotfiles) is changed where it really is.</summary>
    private static FileChange? WithLine(string file, string line, string newLine)
    {
        var real = File.Exists(file) ? Os.Files.Resolve(file) : file;
        var seen = Os.Files.Read(real);
        var text = UserText.Decode(seen ?? []);
        var clean = text.WithoutMarked();
        var next = clean.With(line, newLine).Encode();
        if (seen is not null && MarkedLine().Matches(text.Chars) is [{ } only] && only.Value.TrimEnd() == text.With(line, newLine).Chars[text.Chars.Length..].Trim()) return null;
        var made = new List<string>();
        for (var dir = Path.GetDirectoryName(real); dir is not null && !Directory.Exists(dir); dir = Path.GetDirectoryName(dir)) made.Add(dir);
        return new(real, seen, seen is null || (clean.Chars.Length == 0 && text.Chars.Length > 0) ? null : clean.Encode(), next, made);
    }

    // MARK: Plan

    internal static ShellPlan Plan(ShellPlaces p)
    {
        var w = Work(p);
        var changes = new List<string>();
        foreach (var shim in w.Shims)
            changes.Add(shim == p.Shim ? $"Makes {shim}. It is {Us} itself under the name claude."
                : $"Makes {shim}, the same program under its own name, so that you can type sessionhopper in every new terminal.");
        if (w.Path is not null)
        {
            var blocked = w.Then.TrueForAll(f => f.OnPath is null || !IsFolder(f.OnPath, p.Shim));
            changes.Add($"Puts the folder {p.ShimDir} first in your own PATH. The PATH of the whole PC stays as it is."
                + (blocked ? $" On this PC that alone does not change what claude starts: {Path.GetDirectoryName(w.Then[0].OnPath ?? w.Then[^1].OnPath)} is in the PATH of the whole PC, and Windows looks there first." : ""));
        }
        foreach (var (shell, file) in w.Files)
            changes.Add($"Adds one line to {file.Path}, the file {shell} reads when it starts. The line ends with \"{Setup.Marker}\"."
                + (file.Seen is null ? " The file does not exist yet and is made." : " The rest of the file stays as it is."));

        var shells = w.Now.Zip(w.Then, (now, then) => new ShellFind(now.Shell, Say(now, p), Say(then, p), Ours(then, p), Sentence(now, then, p))).ToList();
        var notes = new List<string>();
        if (changes.Count > 0)
        {
            notes.Add("Terminals you open afterwards see the change. Open ones and running sessions stay as they are.");
            notes.Add("Turning it off puts all of this back exactly as it was before.");
        }
        return new(Os.Files.Exists(p.Record) || w.None, changes, shells, notes);
    }

    private static string Sentence(Finds now, Finds then, ShellPlaces p)
    {
        string Name(string? path) => path is null ? "nothing" : IsFolder(path, p.Shim) ? Us : path;
        if (then.Own is { } own)
        {
            string before = Name(now.OnPath), after = Name(then.OnPath);
            return $"{then.Shell}: claude is something you defined yourself there ({own.File}, line {own.Line}). It stays as it is. "
                + (after == before ? $"The claude it calls is still {after}." : $"The claude it calls is {before} now and {after} afterwards.")
                + (after == Us ? "" : $" To use {Us} there, let it call \"{p.Shim.Replace('\\', '/')}\".");
        }
        if (Ours(then, p)) return Ours(now, p) ? $"{then.Shell}: claude starts {Us}." : $"{then.Shell}: claude starts {Name(now.OnPath)} now and {Us} afterwards.";
        var text = $"{then.Shell}: claude still starts {Name(then.OnPath)}, because that folder is in the PATH of the whole PC, which Windows searches before yours. ";
        if (p.PowerShells.FirstOrDefault(s => s.Name == then.Shell) is not { } ps) return text + $"{then.Shell} has no start file of its own where this could be changed. Type sessionhopper there instead.";
        return text + (ps.Profiles.Length == 0 ? "It did not tell us where its profile file is, so nothing is written there."
            : $"Its rule for scripts ({ps.Policy}) keeps it from reading its profile file, so nothing is written there.");
    }

    // MARK: On

    internal static List<string> Install(ShellPlaces p)
    {
        if (p.Refused is { } why) throw new HopperException(why);
        using var held = Os.Files.Lock(Path.Combine(p.StateDir, ".shell-setup.lock"));
        var w = Work(p);
        if (w.None) return ["Already set up; nothing changed.", .. Results(p)];
        var record = ReadRecord(p);
        if (record is not null)
        {
            // What was there before the first time is the truth. So first back to that, then on again.
            var (_, left) = Undo(p, record);
            if (left is not null) throw new HopperException(left);
            w = Work(p);
        }
        var plan = new Record(w.Path, [.. w.Files.Select(f => f.Change)], w.Shims, w.Shims.Count > 0 && w.ShimFolder);
        // Nothing is touched before this is on the disk.
        try { FileIO.Write(plan.Json(), p.Record); }
        catch (Exception e) when (FileIO.IsFileError(e)) { throw new HopperException($"could not write down how your setup is now ({e.Message}), so nothing was changed"); }
        try
        {
            if (w.Shims.Count > 0) PlaceShims(p.Program);
            foreach (var file in plan.Files)
            {
                if (!SameBytes(Os.Files.Read(file.Path), file.Seen)) throw new HopperException($"{file.Path} was changed just now by somebody else; try again");
                WriteUserFile(file.Path, file.After);
            }
            if (plan.Path is { } path)
            {
                if (!RawValue.Same(p.ReadPath(), path.Seen)) throw new HopperException("your PATH was changed just now by somebody else; try again");
                p.WritePath(path.After);
                p.Announce();
            }
        }
        catch (Exception e) when (FileIO.IsFileError(e))
        {
            var (_, left) = Undo(p, plan);
            throw new HopperException($"{e.Message}. " + (left ?? "Everything is back as it was."));
        }
        return Results(p);
    }

    /// <summary>What was reached, looked up anew.</summary>
    private static List<string> Results(ShellPlaces p)
    {
        var found = Look(p, p.ReadPath()?.Expanded ?? "", null);
        return [.. found.Select(f => Sentence(f, f, p)), "Open a new terminal window to use it."];
    }

    // MARK: Off

    internal static List<string> Remove(ShellPlaces p)
    {
        if (p.Refused is { } why) throw new HopperException(why);
        using var held = Os.Files.Lock(Path.Combine(p.StateDir, ".shell-setup.lock"));
        var record = ReadRecord(p);
        if (record is null && !HasTraces(p)) return ["Nothing to remove: the setup is not on."];
        var (said, left) = Undo(p, record ?? Traces(p));
        if (left is not null) throw new HopperException(left);
        return record is not null ? said : ["The note of how it was before is gone, so only what is ours was taken out: the folder in your PATH and the marked lines."];
    }

    /// <summary>
    /// Takes every change back. A place that still holds what we wrote gets its old content, one that changed since loses only what is
    /// ours. <c>Left</c>: what did not work; the record then keeps just that, so the next try finishes it.
    /// </summary>
    private static (List<string> Said, string? Left) Undo(ShellPlaces p, Record record)
    {
        List<string> said = [], left = [];
        var open = record;
        void Try(string what, Action undo, Func<Record, Record> done)
        {
            try { undo(); open = done(open); }
            catch (Exception e) when (FileIO.IsFileError(e)) { left.Add($"{what} could not be put back: {e.Message}"); }
        }

        if (record.Path is { } path)
            Try("Your PATH", () =>
            {
                var now = p.ReadPath();
                if (RawValue.Same(now, path.Before)) return;
                if (RawValue.Same(now, path.After)) p.WritePath(path.Before);
                else if (now is not null)
                {
                    var clean = Without(now.String, path.Folder);
                    var there = clean != now.String;
                    if (there) p.WritePath(clean.Length == 0 && path.Before is null ? null : RawValue.Of(clean, now.Kind));
                    said.Add("Your PATH was changed since. " + (there ? "Only our folder was taken out; the rest is as you have it now." : "Our folder was not in it any more, so it stays as it is."));
                }
                else said.Add("Your PATH was removed since. It was left that way.");
                p.Announce();
            }, r => r with { Path = null });

        foreach (var file in record.Files)
            Try(file.Path, () =>
            {
                var now = Os.Files.Read(file.Path);
                if (SameBytes(now, file.After)) Put(file, file.Before);
                else if (now is not null && !SameBytes(now, file.Before))
                {
                    var clean = UserText.Decode(now).WithoutMarked();
                    var rest = clean.Encode();
                    var there = !SameBytes(rest, now);
                    if (there) Put(file, file.Before is null && clean.Chars.Trim('\uFEFF').Length == 0 ? null : rest);
                    said.Add($"{file.Path} was changed since. " + (there ? "Only our line was taken out; the rest is as you have it now." : "Our line was not in it any more, so it stays as it is."));
                }
                else if (now is null && file.Before is not null) said.Add($"{file.Path} was removed since. It was left that way.");
                RemoveFolders(file.MadeFolders);
            }, r => r with { Files = [.. r.Files.Where(f => f.Path != file.Path)] });

        foreach (var shim in record.Shims) Try(shim, () => Os.Files.Remove(shim), r => r with { Shims = [.. r.Shims.Where(s => s != shim)] });
        if (record.Shims.Count > 0 && open.Shims.Count == 0 && Path.GetDirectoryName(record.Shims[0]) is { } folder && Directory.Exists(folder))
        {
            // Kept in the record until the folder is done too.
            open = open with { Shims = record.Shims };
            Try(folder, () =>
            {
                foreach (var old in OldShims(folder)) Os.Files.Remove(old);
                if (record.ShimFolder) RemoveFolders([folder]);
            }, r => r with { Shims = [] });
        }

        if (left.Count > 0)
        {
            FileIO.Try(() => FileIO.Write(open.Json(), p.Record));
            return (said, string.Join(" ", left) + " Close the program that uses it and turn it off again; the rest is back.");
        }
        Os.Files.Remove(p.Record);
        if (said.Count == 0) said.Add("Everything is back exactly as it was before.");
        return (said, null);
    }

    private static void Put(FileChange file, byte[]? content)
    {
        if (content is null) Os.Files.Remove(file.Path);
        else WriteUserFile(file.Path, content);
    }

    /// <summary>Only empty ones go: somebody may have put something there since.</summary>
    private static void RemoveFolders(IEnumerable<string> innermostFirst)
    {
        foreach (var dir in innermostFirst)
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
    }

    /// <summary>In one step, and an existing file keeps its rights, attributes and dates: it is the user's, not ours.</summary>
    private static void WriteUserFile(string path, byte[] data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = $"{path}.ash-{Environment.ProcessId}.tmp";
        try
        {
            File.WriteAllBytes(temp, data);
            if (!File.Exists(path)) File.Move(temp, path);
            else if (OperatingSystem.IsWindows()) WindowsFiles.WithItsRights(path, () => File.Replace(temp, path, null));
            else File.Replace(temp, path, null);
        }
        finally { FileIO.Remove(temp); }
    }

    private static bool SameBytes(byte[]? a, byte[]? b) => a is null ? b is null : b is not null && a.AsSpan().SequenceEqual(b);

    // MARK: The record

    private sealed record Record(PathChange? Path, List<FileChange> Files, List<string> Shims, bool ShimFolder)
    {
        internal string Json()
        {
            static JsonNode? Bytes(byte[]? data) => data is null ? null : JsonValue.Create(Convert.ToBase64String(data));
            static JsonNode? Value(RawValue? v) => v is null ? null : new JsonObject { ["kind"] = v.Kind, ["bytes"] = Bytes(v.Data), ["text"] = v.String };
            var o = new JsonObject { ["version"] = 1 };
            // "before": null means it was not there. "text" is for people only.
            if (Path is { } p) o["path"] = new JsonObject { ["folder"] = p.Folder, ["before"] = Value(p.Before), ["after"] = Value(p.After) };
            o["files"] = new JsonArray([.. Files.Select(f => new JsonObject
            {
                ["path"] = f.Path, ["before"] = Bytes(f.Before), ["after"] = Bytes(f.After),
                ["madeFolders"] = new JsonArray([.. f.MadeFolders.Select(d => JsonValue.Create(d))]),
            })]);
            o["programs"] = new JsonObject { ["paths"] = new JsonArray([.. Shims.Select(s => JsonValue.Create(s))]), ["madeFolder"] = ShimFolder };
            return o.ToJsonString(CoreJson.Pretty.Options);
        }

        internal static Record? Parse(JsonObject o)
        {
            static byte[]? Bytes(JsonObject o, string key) => FileIO.Str(o, key) is { } s ? Convert.FromBase64String(s) : null;
            static RawValue? Value(JsonObject? o, string key) =>
                FileIO.Obj(o, key) is { } v && FileIO.Num(v, "kind") is { } kind && Bytes(v, "bytes") is { } data ? new((int)kind, data) : null;
            try
            {
                var path = FileIO.Obj(o, "path");
                var shims = FileIO.Obj(o, "programs");
                return new(
                    path is null ? null : new(FileIO.Str(path, "folder")!, null, Value(path, "before"), Value(path, "after")!),
                    [.. FileIO.Arr(o, "files")!.OfType<JsonObject>().Select(f => new FileChange(FileIO.Str(f, "path")!, null, Bytes(f, "before"), Bytes(f, "after")!,
                        [.. FileIO.Arr(f, "madeFolders")!.Select(d => d!.GetValue<string>())]))],
                    [.. FileIO.Arr(shims, "paths")!.Select(s => s!.GetValue<string>())], FileIO.Bool(shims, "madeFolder") ?? false);
            }
            catch (Exception e) when (e is FormatException or InvalidOperationException or ArgumentNullException or NullReferenceException) { return null; }
        }
    }

    /// <summary>Null when there is none, or none that can be used.</summary>
    private static Record? ReadRecord(ShellPlaces p)
    {
        try { return FileIO.JsonObject(FileIO.Read(p.Record)) is { } o ? Record.Parse(o) : null; }
        catch (Exception e) when (FileIO.IsFileError(e)) { throw new HopperException($"could not read how your setup was before ({e.Message}), so nothing was changed"); }
    }

    /// <summary>Without a record (its folder was deleted) only what is plainly ours can be found and taken out.</summary>
    private static Record Traces(ShellPlaces p) => new(
        new(p.ShimDir, null, null, new(0, [])),
        [.. OwnFiles(p).Where(HasMark).Select(f => new FileChange(Os.Files.Resolve(f), null, null, [], []))],
        [p.Shim, CommandPath(p.Program)], true);

    private static bool HasTraces(ShellPlaces p) =>
        p.ReadPath() is { } path && Without(path.String, p.ShimDir) != path.String || OwnFiles(p).Any(HasMark);

    private static IEnumerable<string> OwnFiles(ShellPlaces p) =>
        p.PowerShells.Where(s => s.Profiles.Length > 0).Select(s => s.Profiles[0]).Concat(p.BashHome is { } home ? BashFiles.Select(f => Path.Combine(home, f)) : []);

    // MARK: Windows

    /// <summary>Asks each PowerShell itself: the profile folder may be moved (OneDrive), and a rule for scripts can come from many places.</summary>
    internal static List<PowerShellFacts> AskPowerShells(string path, IReadOnlyDictionary<string, string> vars)
    {
        // Both would be ours, not a new terminal's: a rule given to this process only, and another PowerShell's modules.
        var env = new Dictionary<string, string>(vars, HopperEnvironment.VariableComparer);
        env.Remove("PSExecutionPolicyPreference");
        env.Remove("PSModulePath");
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        (string Name, string? Exe)[] known =
        [
            ("Windows PowerShell", Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe")),
            ("PowerShell 7", Os.Processes.Which("pwsh", path) ?? Path.Combine(programs, "PowerShell", "7", "pwsh.exe")),
        ];
        // Base64: the answer is then the same in every code page.
        const string ask = "$p=$PROFILE; [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes((@([string](Get-ExecutionPolicy),"
            + "$p.CurrentUserCurrentHost,$p.CurrentUserAllHosts,$p.AllUsersCurrentHost,$p.AllUsersAllHosts) -join [char]10)))";
        return [.. known.Where(k => k.Exe is not null && File.Exists(k.Exe)).AsParallel().AsOrdered().Select(k =>
        {
            var r = Shell.Run(k.Exe!, ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", ask], timeout: 20, env: env);
            try
            {
                var lines = Encoding.UTF8.GetString(Convert.FromBase64String(r.Stdout.Trim())).Split('\n');
                if (r.Status == 0 && lines.Length == 5) return new PowerShellFacts(k.Name, [.. lines.Skip(1).Where(l => l.Length > 0)], lines[0]);
            }
            catch (FormatException) { }
            return new PowerShellFacts(k.Name, [], "unknown");
        })];
    }

    [SupportedOSPlatform("windows")]
    internal static RawValue? ReadValue(RegistryKey root, string key, string name)
    {
        using var k = root.OpenSubKey(key) ?? throw new HopperException($"cannot read {root.Name}\\{key}");
        // Read as bytes: .NET's own call cuts the end of a text and forgets how it was stored.
        for (var size = 0; ;)
        {
            var data = new byte[size];
            int result, kind;
            fixed (byte* d = data) result = RegQueryValueEx(k.Handle, name, 0, out kind, d, ref size);
            if (result == 2) return null;
            if (result == 0 && size <= data.Length) return new(kind, data[..size]);
            if (result is not (0 or 234)) throw new HopperException($"cannot read {name} in {root.Name}\\{key}: {Marshal.GetPInvokeErrorMessage(result)}");
        }
    }

    [SupportedOSPlatform("windows")]
    internal static void WriteValue(RegistryKey root, string key, string name, RawValue? value)
    {
        using var k = root.OpenSubKey(key, writable: true) ?? throw new HopperException($"cannot change {root.Name}\\{key}");
        if (value is null) { k.DeleteValue(name, throwOnMissingValue: false); return; }
        int result;
        fixed (byte* d = value.Data) result = RegSetValueEx(k.Handle, name, 0, value.Kind, d, value.Data.Length);
        if (result != 0) throw new HopperException($"cannot change {name} in {root.Name}\\{key}: {Marshal.GetPInvokeErrorMessage(result)}");
    }

    /// <summary>The desktop and running terminals read the user's variables again. A window that hangs is not waited for.</summary>
    internal static void AnnounceChange()
    {
        if (OperatingSystem.IsWindows()) SendMessageTimeout(0xffff, 0x001A, 0, "Environment", 0x0002, 1000, out _);
    }

    [LibraryImport("advapi32.dll", EntryPoint = "RegQueryValueExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegQueryValueEx(SafeRegistryHandle key, string name, nint reserved, out int kind, byte* data, ref int size);

    [LibraryImport("advapi32.dll", EntryPoint = "RegSetValueExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegSetValueEx(SafeRegistryHandle key, string name, int reserved, int kind, byte* data, int size);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLink(string at, string existing, nint security);

    [LibraryImport("user32.dll", EntryPoint = "SendMessageTimeoutW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint SendMessageTimeout(nint window, uint message, nint w, string l, uint flags, uint timeout, out nint result);
}
