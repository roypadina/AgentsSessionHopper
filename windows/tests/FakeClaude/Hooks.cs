using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SessionHopper.FakeClaude;

/// <summary>Several processes write these files at once.</summary>
internal static class Shared
{
    public static void Add(string path, string text)
    {
        for (var tries = 0; ; tries++)
        {
            // Nobody else may write meanwhile, so the end of the file stays the end.
            try
            {
                using var f = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read | FileShare.Delete);
                f.Write(Encoding.UTF8.GetBytes(text));
                return;
            }
            catch (IOException) when (tries < 200) { Thread.Sleep(10); }
        }
    }
}

/// <summary>Runs the commands the settings name, as Claude Code does.</summary>
internal sealed class Hooks(string[] args, Func<string, string> file, Func<(string Sid, string S8, int N)> who, Func<string> transcript)
{
    private readonly JsonObject settings = Settings(args);
    private readonly List<Process> waiters = [];
    private int waiterCount, sequence;

    /// <summary>What the waiting hooks that ended with code 2 said.</summary>
    public ConcurrentQueue<string> Woken { get; } = new();

    /// <summary>Text in any language as it is, as Claude Code writes it.</summary>
    public static string Plain(JsonNode node)
    {
        using var bytes = new MemoryStream();
        using (var w = new Utf8JsonWriter(bytes, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping })) node.WriteTo(w);
        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    /// <summary><c>--settings</c>: a file or the JSON itself. Of several, Claude Code reads only one.</summary>
    private static JsonObject Settings(string[] args)
    {
        string? value = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--settings" && i + 1 < args.Length) value = args[i + 1];
            else if (args[i].StartsWith("--settings=", StringComparison.Ordinal)) value = args[i]["--settings=".Length..];
        }
        if (value == null) return [];
        return (JsonObject)JsonNode.Parse(value.TrimStart().StartsWith('{') ? value : File.ReadAllText(value))!;
    }

    public void Emit(string name, JsonObject more, string? journal = null)
    {
        var (sid, s8, n) = who();
        Shared.Add(file("hooks.log"), $"{s8} {n} {journal ?? name}\n");
        var input = new JsonObject { ["session_id"] = sid, ["transcript_path"] = transcript(), ["cwd"] = Environment.CurrentDirectory, ["hook_event_name"] = name };
        foreach (var (k, v) in more) input[k] = v?.DeepClone();
        var subject = (more["tool_name"] ?? more["source"] ?? more["error"] ?? more["reason"])?.ToString() ?? "";
        var text = Plain(input);
        foreach (var group in settings["hooks"]?[name] as JsonArray ?? [])
        {
            var matcher = group!["matcher"]?.ToString();
            if (matcher is { Length: > 0 } and not "*" && !Regex.IsMatch(subject, $"^(?:{matcher})\\z")) continue;
            foreach (var hook in group["hooks"]!.AsArray().OfType<JsonObject>().Where(h => h["type"]?.ToString() == "command"))
            {
                var seconds = hook["timeout"] is { } t ? (double)t : 60;
                // A subagent's stop starts no waiter.
                if ((bool?)hook["asyncRewake"] == true) { if (!more.ContainsKey("agent_id")) Wait(hook, text, seconds); continue; }
                using var p = Start(hook, text);
                if ((bool?)hook["async"] == true) continue;
                var error = p.StandardError.ReadToEndAsync();
                var output = p.StandardOutput.ReadToEndAsync();
                if (!p.WaitForExit(TimeSpan.FromSeconds(seconds))) { p.Kill(true); Shared.Add(file("hook-timeout"), name + "\n"); continue; }
                Save(s8, n, journal ?? name, output.Result);
                if (name != "SessionStart") Shared.Add(file("hook-out"), output.Result);
                if (error.Result != "") Shared.Add(file("hook-err"), $"{name}: {error.Result}\n");
            }
        }
    }

    private void Save(string s8, int n, string name, string output)
    {
        Directory.CreateDirectory(file("hook-out.d"));
        // A file name cannot hold the colon of "sub:Stop" on Windows.
        File.WriteAllText(Path.Combine(file("hook-out.d"), $"{s8}-{n}-{Interlocked.Increment(ref sequence):0000}-{name.Replace(':', '_')}-{Guid.NewGuid().ToString("N")[..6]}"), output);
    }

    public void StatusLine(double percent, long resets)
    {
        if (settings["statusLine"]?["command"]?.ToString() is not { } command) return;
        var input = new JsonObject
        {
            ["session_id"] = who().Sid, ["cwd"] = Environment.CurrentDirectory,
            ["rate_limits"] = new JsonObject { ["five_hour"] = new JsonObject { ["used_percentage"] = percent, ["resets_at"] = resets } },
        };
        using var p = Start(new JsonObject { ["command"] = command }, Plain(input));
        var error = p.StandardError.ReadToEndAsync();
        Shared.Add(file("statusline-out"), p.StandardOutput.ReadToEnd());
        p.WaitForExit();
        if (error.Result != "") Shared.Add(file("hook-err"), $"statusline: {error.Result}\n");
    }

    /// <summary>A hook with <c>args</c> is a program and its arguments; without, a line for the shell.</summary>
    private static Process Start(JsonObject hook, string input)
    {
        var command = hook["command"]!.ToString();
        var i = new ProcessStartInfo { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        i.StandardInputEncoding = i.StandardOutputEncoding = i.StandardErrorEncoding = new UTF8Encoding(false);
        if (hook["args"] is JsonArray a)
        {
            i.FileName = command;
            foreach (var x in a) i.ArgumentList.Add(x!.ToString());
        }
        else
        {
            var bash = !OperatingSystem.IsWindows() ? "/bin/sh"
                : new[] { Fake.Env("CLAUDE_CODE_GIT_BASH_PATH"), Path.Combine(Fake.Env("ProgramFiles") ?? "", "Git", "bin", "bash.exe") }.FirstOrDefault(File.Exists);
            i.FileName = bash ?? "powershell.exe";
            foreach (var x in bash != null ? new[] { "-c", command } : ["-NoProfile", "-Command", command]) i.ArgumentList.Add(x);
        }
        var p = Process.Start(i)!;
        // A program that does not care for its input may be gone already.
        try { p.StandardInput.Write(input); p.StandardInput.Close(); } catch (IOException) { }
        return p;
    }

    /// <summary>Claude Code starts one per Stop and SessionStart and leaves the older ones running.</summary>
    private void Wait(JsonObject hook, string input, double seconds)
    {
        var (_, s8, n) = who();
        var tag = $"{s8}-{n}-{++waiterCount}";
        File.WriteAllText(file("wk-" + s8 + "-" + n), waiterCount + "\n");
        File.WriteAllText(file("wkin-" + tag), input);
        var p = Start(hook, input);
        File.WriteAllText(file("wkpid-" + tag), p.Id + "\n");
        lock (waiters) waiters.Add(p);
        new Thread(() =>
        {
            var error = p.StandardError.ReadToEndAsync();
            _ = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(TimeSpan.FromSeconds(seconds))) p.Kill(true);
            p.WaitForExit();
            File.WriteAllText(file("wkerr-" + tag), error.Result);
            File.WriteAllText(file("wkexit-" + tag), p.ExitCode + "\n");
            if (p.ExitCode == 2) Woken.Enqueue(error.Result);
        }) { IsBackground = true }.Start();
    }

    /// <summary>On Windows there is no asking: Claude Code's hooks are ended.</summary>
    public void EndWaiters()
    {
        lock (waiters)
            foreach (var p in waiters)
                try { if (!p.HasExited) p.Kill(true); } catch (InvalidOperationException) { }
    }
}
