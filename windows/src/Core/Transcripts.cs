using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SessionHopper.Platform;

namespace SessionHopper;

public static class Transcripts
{
    public sealed record Info(string Id, DateTimeOffset Modified, string FirstPrompt, string? Cwd, string? Title);

    public static string DirName(string cwd)
    {
        var name = new StringBuilder(cwd.Length);
        var characters = StringInfo.GetTextElementEnumerator(cwd);
        while (characters.MoveNext())
        {
            var character = characters.GetTextElement();
            name.Append(character.Length == 1 && (char.IsAsciiLetterOrDigit(character[0]) || character[0] == '-')
                ? character[0] : '-');
        }
        return name.ToString();
    }

    public static string? Find(string id, string projects)
    {
        foreach (var folder in Entries(projects, folders: true))
        {
            var path = Path.Combine(folder, $"{id}.jsonl");
            if (Os.Files.Exists(path)) return path;
        }
        return null;
    }

    public static List<Info> List(string cwd, string projects, IReadOnlySet<string> live, int limit, bool allDirs = false)
    {
        // Claude Code follows links before it names the folder. As typed too: a drive letter may stand for a network path.
        string[] folderNames = [DirName(cwd), DirName(Os.Files.Resolve(cwd))];
        var files = Entries(projects, folders: true)
            .Where(folder => allDirs || folderNames.Contains(Path.GetFileName(folder), StringComparer.OrdinalIgnoreCase))
            .SelectMany(folder => Entries(folder))
            .Where(path => Path.GetExtension(path) == ".jsonl" && !live.Contains(Path.GetFileNameWithoutExtension(path)))
            .Select(path => (Path: path, Modified: Modified(path)))
            .OrderByDescending(file => file.Modified);
        var result = new List<Info>();
        foreach (var (path, modified) in files)
        {
            if (result.Count >= limit) break;
            var head = Scan(path);
            if (!head.Sidechain && head.Prompt is { } prompt)
                result.Add(new Info(Path.GetFileNameWithoutExtension(path), modified, prompt, head.Cwd, Title(path)));
        }
        return result;
    }

    public static string? Resolve(string name, string cwd, string projects, IReadOnlySet<string> live)
    {
        foreach (var all in new[] { false, true })
            if (List(cwd, projects, live, int.MaxValue, all).Find(info => info.Title == name) is { } match)
                return match.Id;
        return IdPrefix(name, projects);
    }

    internal static string? IdPrefix(string prefix, string projects)
    {
        var p = prefix.ToLowerInvariant();
        if (p.Length < 4 || !p.All(c => char.IsAsciiHexDigit(c) || c is >= '０' and <= '９'
            or >= 'ａ' and <= 'ｆ' or '-')) return null;
        var hits = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in Entries(projects, folders: true).SelectMany(folder => Entries(folder)))
        {
            var name = Path.GetFileName(path);
            if (name.EndsWith(".jsonl", StringComparison.Ordinal) && name.StartsWith(p, StringComparison.Ordinal))
                hits.Add(Path.GetFileNameWithoutExtension(path));
        }
        return hits.Count == 1 ? hits.First() : null;
    }

    internal static string? CachedTitle(string id, string projects)
    {
        lock (TitleLock)
        {
            var cached = TitleCache.GetValueOrDefault(id);
            var url = cached.Url ?? Find(id, projects);
            if (url is null) return null;
            var modified = Modified(url);
            if (cached.Url is not null && cached.Mtime == modified) return cached.Title;
            var title = Title(url);
            TitleCache[id] = (url, modified, title);
            return title;
        }
    }

    private static Lock TitleLock { get; } = new();
    private static Dictionary<string, (string Url, DateTimeOffset Mtime, string? Title)> TitleCache { get; } = new(StringComparer.Ordinal);
    private static Regex TitlePattern { get; } = new("""
        "(customTitle|aiTitle)":"((?:[^"\\]|\\.)*)"
        """, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static string? Title(string url)
    {
        var found = Titles(url);
        return found.GetValueOrDefault("customTitle") ?? found.GetValueOrDefault("aiTitle");
    }

    internal static Dictionary<string, string> Titles(string url)
    {
        var data = ReadWindow(url, 65_536, tail: true);
        // A title string can be complete before its JSON record is.
        var end = data.Span.LastIndexOf((byte)'\n') + 1;
        if (end < data.Length && FileIO.JsonObject(data[end..].ToArray()) is not null) end = data.Length;
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match match in TitlePattern.Matches(Encoding.UTF8.GetString(data.Span[..end])))
        {
            try
            {
                using var json = JsonDocument.Parse("\"" + match.Groups[2].Value + "\"");
                if (json.RootElement.GetString() is { } title) found[match.Groups[1].Value] = title;
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { }
        }
        return found;
    }

    public static string? ResumeFolder(string id, string projects, string cwd, bool matchOnly = false)
    {
        if (Find(id, projects) is not { } transcript) return null;
        var folder = Path.GetFileName(Path.GetDirectoryName(transcript));
        if (SameFolderName(folder, DirName(cwd)) || Cwd(transcript) is not { } dir
            || SameFolderName(NormalizePath(dir), NormalizePath(cwd))
            || (matchOnly && !SameFolderName(DirName(dir), folder))
            || !Directory.Exists(dir)) return null;
        return dir;
    }

    public static string? Cwd(string url)
    {
        var launchDir = Path.GetFileName(Path.GetDirectoryName(url));
        string? first = null;
        foreach (var record in Records(ReadHead(url)))
        {
            if (FileIO.Str(record, "cwd") is not { } cwd) continue;
            if (SameFolderName(DirName(cwd), launchDir)) return cwd;
            first ??= cwd;
        }
        // A recorded cwd can follow a cd into a subfolder. Keep its slash spelling when climbing back.
        for (var path = first; !string.IsNullOrEmpty(path);)
        {
            var parent = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(parent)) break;
            if (path.Contains('/') && !path.Contains('\\')) parent = parent.Replace('\\', '/');
            if (SameFolderName(DirName(parent), launchDir)) return parent;
            path = parent;
        }
        return first;
    }

    public static bool TurnFinished(string? url) => LastTurn(url).Finished;

    public static (bool Finished, bool Interrupted, double? At) LastTurn(string? url)
    {
        if (url is null) return (true, false, null);
        (bool, bool, double?)? hooksDone = null;
        foreach (var record in Records(ReadWindow(url, 524_288, tail: true), reverse: true))
        {
            if (FileIO.Bool(record, "isSidechain") == true) continue;
            var at = Seconds(IsoDate(FileIO.Str(record, "timestamp")));
            var type = FileIO.Str(record, "type");
            // A Stop hook of the user sent Claude Code on: its words come just before the summary, and the turn runs without a new prompt.
            if (type == "user" && IsMeta(record) && Text(record).StartsWith("Stop hook feedback:", StringComparison.Ordinal)) return (false, false, at);
            if (hooksDone is { } done && type is ("user" or "assistant")) return done;
            switch (type)
            {
                case "system":
                    if (FileIO.Str(record, "subtype") == "turn_duration") return (true, false, at);
                    if (FileIO.Str(record, "subtype") == "stop_hook_summary") hooksDone ??= (true, false, at);
                    break;
                case "assistant":
                    if (FileIO.Bool(record, "isApiErrorMessage") == true) return (false, false, at);
                    // Claude Code writes this reply on resume once it has handled the cut-off turn.
                    return (FileIO.Str(FileIO.Obj(record, "message"), "stop_reason") == "end_turn"
                        || Text(record).Trim() == "No response requested.", false, at);
                case "user":
                    if (IsMeta(record)) continue;
                    var text = Text(record).Trim();
                    if (text.StartsWith('<') || text.StartsWith('/')) continue;
                    var interrupt = text.StartsWith("[Request interrupted by user", StringComparison.Ordinal);
                    return (interrupt, interrupt, at);
            }
        }
        return hooksDone ?? (true, false, null);
    }

    /// <summary>
    /// When the reply was written that ends the turn, while the user's own Stop hooks may still run and send Claude Code on. Once all of them
    /// have answered Claude Code writes a summary. Null: nothing to wait for. Not <c>Sure</c>: the record does not name its Claude Code, so
    /// the summary may never come.
    /// </summary>
    internal static (double At, bool Sure)? StopHooksSince(string? url)
    {
        if (url is null) return null;
        foreach (var record in Records(ReadWindow(url, 524_288, tail: true), reverse: true))
        {
            if (FileIO.Bool(record, "isSidechain") == true) continue;
            switch (FileIO.Str(record, "type"))
            {
                case "system" when FileIO.Str(record, "subtype") is "turn_duration" or "stop_hook_summary":
                case "user":
                    return null;
                case "assistant":
                    return FileIO.Str(FileIO.Obj(record, "message"), "stop_reason") == "end_turn" && Seconds(IsoDate(FileIO.Str(record, "timestamp"))) is { } at
                        ? (at, FileIO.Str(record, "version") is not null) : null;
            }
        }
        return null;
    }

    public enum PromptOrigin { Human, Peer, TaskNotification, System, Other }

    public static PromptOrigin? GetPromptOrigin(string? url, string promptId)
    {
        if (url is null) return null;
        var bare = false;
        foreach (var record in Records(ReadWindow(url, 524_288, tail: true), reverse: true))
        {
            if (FileIO.Str(record, "type") != "user" || FileIO.Str(record, "promptId") != promptId) continue;
            var kind = FileIO.Str(FileIO.Obj(record, "origin"), "kind");
            if (kind is null && !record.ContainsKey("promptSource"))
            {
                var blocks = Objects(FileIO.Arr(FileIO.Obj(record, "message"), "content"));
                if (FileIO.Bool(record, "isMeta") != true
                    && blocks?.All(block => FileIO.Str(block, "type") == "tool_result") != true) bare = true;
                continue;
            }
            return kind switch
            {
                "human" => PromptOrigin.Human,
                "peer" => PromptOrigin.Peer,
                "task-notification" => PromptOrigin.TaskNotification,
                null => FileIO.Str(record, "promptSource") == "system" ? PromptOrigin.System : PromptOrigin.Human,
                _ => PromptOrigin.Other,
            };
        }
        return bare ? PromptOrigin.Human : null;
    }

    internal static string Text(JsonObject record)
    {
        var message = FileIO.Obj(record, "message");
        if (FileIO.Str(message, "content") is { } text) return text;
        var blocks = Objects(FileIO.Arr(message, "content"));
        return blocks is null ? "" : string.Join(' ', blocks.Select(block => FileIO.Str(block, "text")).OfType<string>());
    }

    internal static (string? Prompt, string? Cwd, bool Sidechain, DateTimeOffset? Started) Scan(string url)
    {
        string? cwd = null;
        DateTimeOffset? started = null;
        foreach (var record in Records(ReadHead(url)))
        {
            if (FileIO.Bool(record, "isSidechain") == true) return (null, cwd, true, started);
            cwd ??= FileIO.Str(record, "cwd");
            started ??= IsoDate(FileIO.Str(record, "timestamp"));
            if (FileIO.Str(record, "type") != "user") continue;
            var text = Text(record).Trim();
            if (text.Length > 0 && !text.StartsWith('<')) return (CollapseWhitespace(text), cwd, false, started);
        }
        return (null, cwd, false, started);
    }

    private static DateTimeOffset? IsoDate(string? text) =>
        DateTimeOffset.TryParseExact(text, "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var value) ? value : null;

    public sealed record Summary
    {
        public string? Name { get; set; }
        public string? About { get; set; }
        public DateTimeOffset? Started { get; set; }
        public DateTimeOffset? LastActive { get; set; }
        public List<string> Recent { get; set; } = [];
    }

    public static Summary Summarize(string url)
    {
        var head = Scan(url);
        var titles = Titles(url);
        var custom = titles.GetValueOrDefault("customTitle");
        var automatic = titles.GetValueOrDefault("aiTitle");
        var about = custom is null ? head.Prompt : automatic ?? head.Prompt;
        if (about is not null) about = ShortPrompt(about);
        return new Summary
        {
            Name = custom ?? automatic,
            About = about,
            Started = head.Started,
            LastActive = LastTimestamp(url),
            Recent = LastPrompts(url, count: 3).FindAll(prompt => prompt != about),
        };
    }

    internal static List<string> LastPrompts(string url, int count)
    {
        var output = new List<string>();
        using var file = Open(url);
        if (file is null) return output;
        var length = file.Length;
        // Tool output can fill megabytes after the last prompt.
        foreach (var window in new[] { 524_288, 4_194_304, 33_554_432 })
        {
            output.Clear();
            CollectPrompts(ReadWindow(file, length, window, tail: true), count, output);
            if (output.Count == count || length <= window) break;
        }
        output.Reverse();
        return output;
    }

    private static void CollectPrompts(ReadOnlyMemory<byte> data, int count, List<string> output)
    {
        foreach (var record in Records(data, reverse: true))
        {
            if (output.Count >= count) break;
            if (FileIO.Str(record, "type") != "user" || FileIO.Bool(record, "isSidechain") == true || IsMeta(record)) continue;
            var text = CollapseWhitespace(Text(record));
            if (text.Length == 0 || text.StartsWith('<') || text.StartsWith('/')
                || text.StartsWith("[Request interrupted by user", StringComparison.Ordinal)) continue;
            output.Add(ShortPrompt(text));
        }
    }

    internal static DateTimeOffset? LastTimestamp(string url)
    {
        foreach (var record in Records(ReadWindow(url, 262_144, tail: true), reverse: true))
            if (IsoDate(FileIO.Str(record, "timestamp")) is { } time) return time;
        return null;
    }

    public static HashSet<string> LiveIDs(HopperConfig config, StatePaths paths)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var session in Sessions.Live(paths))
        {
            ids.Add(session.Record.Session);
            ids.Add(session.Record.Resume);
        }
        foreach (var file in config.Profiles.SelectMany(Registry))
        {
            if (Path.GetExtension(file) != ".json") continue;
            var record = FileIO.JsonObject(Os.Files.Read(file));
            // Claude Code's procStart uses its own clock and format.
            if (FileIO.Num(record, "pid") is > 0 and <= int.MaxValue and var pid
                && FileIO.Str(record, "sessionId") is { } id && FileIO.IsAlive((int)pid) && !IsReused((int)pid, FileIO.Num(record, "startedAt") / 1000))
                ids.Add(id);
        }
        return ids;
    }

    /// <summary>A profile on a drive that is locked or not there: the others still count.</summary>
    private static string[] Registry(Profile profile)
    {
        try { return Entries(Path.Combine(profile.Dir, "sessions")); }
        catch (Exception e) when (FileIO.IsFileError(e)) { return []; }
    }

    /// <summary>The program under <paramref name="pid"/> started after the session did (seconds since 1970): the id was given out again.</summary>
    private static bool IsReused(int pid, double? sessionStarted) => Os.Processes.StartedAt(pid) > sessionStarted + 5;

    private static string[] Entries(string dir, bool folders = false)
    {
        try { return folders ? Directory.GetDirectories(dir) : Directory.GetFileSystemEntries(dir); }
        catch (DirectoryNotFoundException) { return []; }
    }

    private static DateTimeOffset Modified(string path) => Os.Files.Modified(path) is { } time
        ? DateTimeOffset.UnixEpoch.AddSeconds(time) : DateTimeOffset.MinValue;

    private static bool SameFolderName(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static string NormalizePath(string path) =>
        Path.TrimEndingDirectorySeparator(path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar));

    private static bool IsMeta(JsonObject record) => FileIO.Bool(record, "isMeta") == true
        || FileIO.Bool(record, "isCompactSummary") == true || FileIO.Bool(record, "isVisibleInTranscriptOnly") == true;

    internal static JsonObject[]? Objects(JsonArray? array) => array is not null && array.All(node => node is JsonObject)
        ? [.. array.Cast<JsonObject>()] : null;

    /// <summary>For the terminal: a title, a prompt or a folder may hold characters it obeys (clear the screen, write the clipboard).</summary>
    internal static string Printable(string text) => string.Concat(text.Select(c => char.IsControl(c) ? ' ' : c));

    internal static string CollapseWhitespace(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string ShortPrompt(string text)
    {
        var characters = new StringInfo(text);
        return characters.LengthInTextElements > 100 ? characters.SubstringByTextElements(0, 99) + "…" : text;
    }

    private static double? Seconds(DateTimeOffset? date) => (date - DateTimeOffset.UnixEpoch)?.TotalSeconds;

    private static FileStream? Open(string path)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            catch (IOException) when (elapsed.Elapsed < TimeSpan.FromSeconds(2)) { Thread.Sleep(25); }
        }
    }

    /// <summary>The first megabyte, and on to the end of a line it cuts: a first message with a picture in it is one long line.</summary>
    private static ReadOnlyMemory<byte> ReadHead(string path)
    {
        const int window = 1024 * 1024, longest = 32 * window;
        using var file = Open(path);
        if (file is null) return default;
        for (var size = window; ; size *= 2)
        {
            var data = ReadWindow(file, file.Length, size, tail: false);
            if (data.Length < size || size == longest || data.Span[(window - 1)..].Contains((byte)'\n')) return data;
        }
    }

    private static ReadOnlyMemory<byte> ReadWindow(string path, int count, bool tail)
    {
        using var file = Open(path);
        return file is null ? default : ReadWindow(file, file.Length, count, tail);
    }

    private static ReadOnlyMemory<byte> ReadWindow(FileStream file, long length, int count, bool tail)
    {
        var start = tail ? Math.Max(0, length - count) : 0;
        // A window can start in the middle of a line even when the remaining bytes look like an entire record.
        file.Seek(Math.Max(0, start - 1), SeekOrigin.Begin);
        var partial = start > 0 && file.ReadByte() != '\n';
        var data = new byte[(int)Math.Min(length, count)];
        var read = file.ReadAtLeast(data, data.Length, throwOnEndOfStream: false);
        var offset = partial ? data.AsSpan(0, read).IndexOf((byte)'\n') + 1 : 0;
        return partial && offset == 0 ? default : data.AsMemory(offset, read - offset);
    }

    private static IEnumerable<JsonObject> Records(ReadOnlyMemory<byte> data, bool reverse = false)
    {
        while (!data.IsEmpty)
        {
            var index = reverse ? data.Span.LastIndexOf((byte)'\n') : data.Span.IndexOf((byte)'\n');
            var line = index < 0 ? data : reverse ? data[(index + 1)..] : data[..index];
            if (!line.IsEmpty && FileIO.JsonObject(line.ToArray()) is { } record) yield return record;
            data = index < 0 ? default : reverse ? data[..index] : data[(index + 1)..];
        }
    }
}

public static class Picker
{
    public static int? Choose(int count, Func<int, string> row, Func<string?> read, Action<string> write, int page = 10)
    {
        var shown = 0;
        while (true)
        {
            var end = shown + Math.Min(page, count - shown);
            var width = end.ToString(CultureInfo.InvariantCulture).Length;
            for (var index = shown; index < end; index++)
                write((index + 1).ToString(CultureInfo.InvariantCulture).PadLeft(width) + $". {row(index)}\n");
            shown = end;
            var more = shown < count;
            write(more ? "Resume which? number, m for more, Enter to cancel: " : "Resume which? number, Enter to cancel: ");
            var line = read()?.Trim();
            if (line == "m" && more) continue;
            return int.TryParse(line, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var pick)
                && pick > 0 && pick <= shown ? pick - 1 : null;
        }
    }
}
