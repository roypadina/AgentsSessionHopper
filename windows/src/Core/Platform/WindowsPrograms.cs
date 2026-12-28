using System.Runtime.Versioning;
using System.Text.RegularExpressions;

namespace SessionHopper.Platform;

/// <summary>Finding programs, and the shell for the user's own commands.</summary>
[SupportedOSPlatform("windows")]
internal static partial class WindowsPrograms
{
    internal static string? Which(string name, string? path, Func<string, bool>? skip = null)
    {
        if (name.Length == 0) return null;
        if (Path.IsPathRooted(name) || name.Contains('\\') || name.Contains('/')) return Find(Path.GetFullPath(name), skip);
        foreach (var entry in (path ?? Environment.SystemDirectory).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dir = entry.Trim('"');
            // "." and the like name the current folder, where anybody's project may have put a claude.exe.
            if (Path.IsPathFullyQualified(dir) && Find(Path.Combine(dir, name), skip) is { } found) return found;
        }
        return null;
    }

    /// <summary>What <paramref name="file"/> stands for in its folder: itself, or with the first extension of PATHEXT that is there.</summary>
    private static string? Find(string file, Func<string, bool>? skip)
    {
        var extensions = (Environment.GetEnvironmentVariable("PATHEXT") is { Length: > 0 } list ? list : ".COM;.EXE;.BAT;.CMD")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        // A name with an extension that starts nothing ("claude", "claude.ps1", "node-20.1") is not a program by itself.
        IEnumerable<string> names = extensions.Select(e => file + e);
        if (extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)) names = names.Prepend(file);
        foreach (var candidate in names)
        {
            if (!File.Exists(candidate) || skip?.Invoke(candidate) == true) continue;
            if (Startable(candidate) is { } program && (program == candidate || skip?.Invoke(program) != true)) return program;
        }
        return null;
    }

    /// <summary>
    /// The .exe behind a file. A batch file is never started itself: cmd.exe would read our arguments as commands.
    /// </summary>
    private static string? Startable(string file)
    {
        var extension = Path.GetExtension(file).ToLowerInvariant();
        if (extension is ".exe" or ".com") return file;
        if (extension is not (".cmd" or ".bat")) return null;
        var dir = Path.GetDirectoryName(file)!;
        if (Path.GetFileNameWithoutExtension(file).Equals("claude", StringComparison.OrdinalIgnoreCase))
        {
            var npm = Path.Combine(dir, "node_modules", "@anthropic-ai", "claude-code", "bin", "claude.exe");
            if (File.Exists(npm)) return npm;
        }
        string text;
        try { text = File.ReadAllText(file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        if (HandsOver().Match(text) is not { Success: true } match) return null;
        var target = Path.GetFullPath(Path.Combine(dir, match.Groups[1].Value));
        return File.Exists(target) ? target : null;
    }

    /// <summary>
    /// The line of npm's, pnpm's and similar files that passes everything on to an .exe beside them: <c>"%dp0%\…\x.exe" %*</c>. One that runs
    /// a script with node names node.exe without that end, and does not match.
    /// </summary>
    [GeneratedRegex("""
        "%(?:~dp0|dp0%)\\?([^"%\r\n]+\.exe)"[ \t]+%\*
        """, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HandsOver();

    internal static (string Exe, string[] Args) UserShell(string command, IReadOnlyDictionary<string, string> env)
    {
        // The dictionary may not know that names of variables have no case here.
        string? Var(string name) => env.FirstOrDefault(v => v.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;

        if (GitBash(Var) is { } bash) return (bash, ["-c", command]);
        var shell = Which("pwsh", Var("PATH")) ?? Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        return (shell, ["-NoProfile", "-NonInteractive", "-Command", command]);
    }

    /// <summary>Never found by the name bash.exe: that one in System32 or WindowsApps is Linux, with other files and another PATH.</summary>
    private static string? GitBash(Func<string, string?> var)
    {
        var places = new List<string?> { var("CLAUDE_CODE_GIT_BASH_PATH") };
        // git.exe is in cmd, bin or mingw64\bin of the installation.
        for (var dir = Path.GetDirectoryName(Which("git", var("PATH"))); dir != null && places.Count < 4; dir = Path.GetDirectoryName(dir))
            places.Add(Path.Combine(dir, "bin", "bash.exe"));
        foreach (var programs in new[] { "ProgramFiles", "ProgramFiles(x86)" })
            if (var(programs) is { Length: > 0 } dir) places.Add(Path.Combine(dir, "Git", "bin", "bash.exe"));
        return places.FirstOrDefault(p => !string.IsNullOrEmpty(p) && Path.IsPathFullyQualified(p) && File.Exists(p));
    }
}
