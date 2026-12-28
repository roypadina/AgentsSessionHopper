using System.Text;
using System.Text.Json.Nodes;

namespace SessionHopper.Tests.Bench;

/// <summary>What the helper processes tell the test: a JSON object per line in a file of the test folder.</summary>
internal static class Journal
{
    public static string Root => Environment.GetEnvironmentVariable("BENCH_ROOT") ?? throw new InvalidOperationException("BENCH_ROOT is not set");

    public static void Write(string file, string what, params (string Key, object? Value)[] more)
    {
        var o = new JsonObject { ["at"] = (DateTime.UtcNow - DateTime.UnixEpoch).TotalMilliseconds, ["what"] = what };
        foreach (var (k, v) in more)
            o[k] = v switch { null => null, bool b => b, int i => i, long l => l, uint u => u, JsonNode n => n, int[] a => new JsonArray([.. a.Select(p => (JsonNode)p)]), _ => v.ToString() };
        Win32.Append(Path.Combine(Root, file), Encoding.UTF8.GetBytes(o.ToJsonString() + "\n"));
    }

    /// <summary>A small file that was just written: a virus scanner may have it for a moment.</summary>
    public static string Text(string path)
    {
        for (var end = Environment.TickCount64 + 3000; ; Thread.Sleep(20))
            try { return File.ReadAllText(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && Environment.TickCount64 < end) { }
    }

    public static List<JsonObject> Read(string path)
    {
        if (!File.Exists(path)) return [];
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var text = new StreamReader(f).ReadToEnd();
        // The last line may still be on its way.
        return [.. text[..(text.LastIndexOf('\n') + 1)].Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => (JsonObject)JsonNode.Parse(l)!)];
    }
}
