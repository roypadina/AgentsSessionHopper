using System.Text;
using System.Text.Json.Nodes;

namespace SessionHopper.Tests.Bench;

/// <summary>The small programs around a session: its hooks, its status line, a tool that runs, an MCP server, and the test's own supervisors.</summary>
internal static class Helper
{
    public static int Run(string mode, string[] args)
    {
        // Our texts go through pipes to a test that reads UTF-8.
        Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
        return mode switch
        {
            "hook" => Hook(),
            "statusline" => StatusLine(),
            "sleep" => Sleep(args[0], double.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture)),
            "waiter" => Waiter(),
            "blocker" => Blocker(args[0], double.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture)),
            "mcp" => Mcp(),
            "super" => new Supervisor(args[0]).Run(),
            "panel" => new PanelWrapper(args[0]).Run(),
            "append" => Append(args[0], args[1], int.Parse(args[2])),
            _ => throw new ArgumentException("no such mode: " + mode),
        };
    }

    private static string? Env(string name) => Environment.GetEnvironmentVariable(name);

    /// <summary>Writes down what Claude Code told a hook, and in whose launch.</summary>
    private static int Hook()
    {
        var input = JsonNode.Parse(Console.In.ReadToEnd()) as JsonObject ?? [];
        var parent = Win32.Facts(Win32.Facts(Environment.ProcessId).Parent).Name;
        Journal.Write("bench-hooks.log", input["hook_event_name"]?.ToString() ?? "", ("launch", Env("BENCH_LAUNCH")), ("session", input["session_id"]?.ToString()),
                      ("source", input["source"]?.ToString()), ("reason", input["reason"]?.ToString()), ("error", input["error"]?.ToString()), ("parent", parent),
                      ("input", input.DeepClone()));
        return 0;
    }

    private static int StatusLine()
    {
        var input = JsonNode.Parse(Console.In.ReadToEnd()) as JsonObject ?? [];
        Journal.Write("status.log", "statusline", ("launch", Env("BENCH_LAUNCH")), ("input", input));
        Console.WriteLine("BENCH-STATUS-LINE");
        return 0;
    }

    /// <summary>
    /// A tool that takes long. Says where it hangs in the process tree, which console it has and what events reach it; it does not end on them,
    /// so that the test sees who ends it.
    /// </summary>
    private static int Sleep(string name, double seconds)
    {
        Win32.CtrlHandler keep = type => { Journal.Write("tools.log", "event", ("name", name), ("type", type)); return type < Win32.CtrlClose; };
        Win32.SetConsoleCtrlHandler(keep, true);
        var chain = new List<string>();
        for (var p = Environment.ProcessId; chain.Count < 6 && Win32.Facts(p) is { Name: not "" } f; p = f.Parent) chain.Add(f.Name);
        Journal.Write("tools.log", "start", ("name", name), ("pid", Environment.ProcessId), ("chain", string.Join(" < ", chain)), ("console", Win32.OnThisConsole()));
        Console.WriteLine("tool " + name + " runs");
        Thread.Sleep(TimeSpan.FromSeconds(seconds));
        Journal.Write("tools.log", "done", ("name", name));
        GC.KeepAlive(keep);
        return 0;
    }

    /// <summary>Exit code 2 from a hook with <c>asyncRewake</c> starts a new turn with what it wrote to its error stream.</summary>
    private static int Waiter()
    {
        Win32.CtrlHandler keep = type => { Journal.Write("tools.log", "event", ("name", "waiter"), ("type", type)); return false; };
        Win32.SetConsoleCtrlHandler(keep, true);
        Console.In.ReadToEnd();
        Journal.Write("tools.log", "start", ("name", "waiter"), ("pid", Environment.ProcessId), ("launch", Env("BENCH_LAUNCH")), ("console", Win32.OnThisConsole()));
        var wake = Path.Combine(Journal.Root, "wake");
        while (Win32.Replace(wake, wake + ".taken") != 0) Thread.Sleep(50);
        Console.Error.WriteLine("WOKEN-BY-THE-WAITER");
        GC.KeepAlive(keep);
        return 2;
    }

    /// <summary>
    /// A Stop hook of the user that takes <paramref name="seconds"/>, as one that runs the tests does. While the file <c>block</c> is there it
    /// uses it up and sends Claude Code on, by exit code 2 or as <c>json</c>: the turn goes on without a new prompt.
    /// </summary>
    private static int Blocker(string how, double seconds)
    {
        Console.In.ReadToEnd();
        Journal.Write("tools.log", "blocker", ("launch", Env("BENCH_LAUNCH")));
        Thread.Sleep(TimeSpan.FromSeconds(seconds));
        var block = Path.Combine(Journal.Root, "block");
        if (!File.Exists(block)) return 0;
        File.Delete(block);
        if (how == "json") { Console.WriteLine("""{"decision":"block","reason":"GO-ON-SAID-THE-HOOK"}"""); return 0; }
        Console.Error.WriteLine("GO-ON-SAID-THE-HOOK");
        return 2;
    }

    /// <summary>An MCP server with one tool. It stays when its input is closed: shows who cleans up.</summary>
    private static int Mcp()
    {
        Journal.Write("tools.log", "mcp", ("pid", Environment.ProcessId), ("launch", Env("BENCH_LAUNCH")));
        while (Console.In.ReadLine() is { } line)
        {
            if (JsonNode.Parse(line) is not JsonObject { } q || q["id"] is not { } id) continue;
            JsonObject result = q["method"]?.ToString() switch
            {
                "initialize" => new()
                {
                    ["protocolVersion"] = q["params"]?["protocolVersion"]?.DeepClone(), ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = "bench", ["version"] = "1" },
                },
                "tools/list" => new() { ["tools"] = new JsonArray(new JsonObject { ["name"] = "noop", ["description"] = "x", ["inputSchema"] = new JsonObject { ["type"] = "object" } }) },
                _ => [],
            };
            Console.WriteLine(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result }.ToJsonString());
        }
        Thread.Sleep(Timeout.Infinite);
        return 0;
    }

    /// <summary>One of several writers: <paramref name="count"/> numbered lines of uneven length, as fast as it can.</summary>
    private static int Append(string file, string who, int count)
    {
        for (var i = 0; i < count; i++) Win32.Append(file, Encoding.UTF8.GetBytes($"{who} {i} {new string('x', i % 700)}.\n"));
        return 0;
    }
}
