using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SessionHopper.FakeApi;

/// <summary>One request. <paramref name="Main"/>: a turn of the conversation, not a title or another side call.</summary>
public sealed record Request(DateTime At, string Method, string Path, string? Model, int Messages, int Tools, bool Main, string Body);

/// <summary>
/// The Messages API, as far as Claude Code needs it. What it answers is written in the prompt, so that several sessions can share one server:
/// <c>[[slow 40]]</c> starts an answer and ends it after 40 s; <c>[[bash &lt;command&gt;]]</c> and <c>[[background &lt;command&gt;]]</c> ask for that
/// command first; <c>[[big 500]]</c> answers with 500 KB; <c>[[limit]]</c> and <c>[[auth]]</c> fail. Anything else: <c>ANSWER-n</c>.
/// <see cref="PerToken"/> makes every turn of one account fail, whatever the prompt says.
/// </summary>
public sealed class Server : IDisposable
{
    private readonly TcpListener listener;
    private readonly string? log;
    private readonly object gate = new();
    private readonly List<Request> requests = [];
    private int answers;

    /// <summary>Fake sign-in token -> <c>limit</c> or <c>auth</c>.</summary>
    public ConcurrentDictionary<string, string> PerToken { get; } = new();

    /// <summary>Outside addresses somebody wanted through this server as a proxy. They are refused.</summary>
    public ConcurrentQueue<string> Refused { get; } = new();

    /// <summary>What the answers say about the account: percent used, and when it starts again.</summary>
    public double FiveHour { get; set; } = 42;
    public double SevenDay { get; set; } = 17;
    public long ResetsAt { get; set; } = DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds();

    /// <summary>A tool this request is answered with, and its input. Null: an ordinary answer.</summary>
    public Func<Request, (string Name, JsonObject Input)?>? Tool { get; set; }

    public int Port { get; }
    public string Url => $"http://127.0.0.1:{Port}";

    public Server(int port = 0, string? log = null)
    {
        this.log = log;
        listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start(100);
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        new Thread(Accept) { IsBackground = true }.Start();
    }

    public IReadOnlyList<Request> Requests { get { lock (gate) return [.. requests]; } }

    /// <summary>The turns so far, oldest first.</summary>
    public IReadOnlyList<Request> Turns => [.. Requests.Where(r => r.Main)];

    public void Dispose() => listener.Dispose();

    private void Accept()
    {
        while (true)
        {
            TcpClient c;
            try { c = listener.AcceptTcpClient(); }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or InvalidOperationException) { return; }
            new Thread(() =>
            {
                using (c)
                {
                    // The other side is often ended in the middle of an answer: that is what the tests are about.
                    try { Serve(c.GetStream()); }
                    catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException) { }
                }
            }) { IsBackground = true }.Start();
        }
    }

    // One request per connection: every answer says "Connection: close".
    private void Serve(Stream s)
    {
        var head = ReadHead(s);
        if (head.Count == 0) return;
        var first = head[0].Split(' ');
        var (method, path) = (first[0], first.Length > 1 ? first[1] : "");
        string? Header(string name) => head.Skip(1).Where(h => h.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase))
            .Select(h => h[(name.Length + 1)..].Trim()).FirstOrDefault();
        if (method == "CONNECT" || path.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            Refused.Enqueue(path);
            Send(s, "403 Forbidden", "text/plain", "no network in tests");
            return;
        }
        if (Header("Expect") != null) s.Write("HTTP/1.1 100 Continue\r\n\r\n"u8);
        var body = Encoding.UTF8.GetString(Header("Transfer-Encoding") is { } te && te.Contains("chunked", StringComparison.OrdinalIgnoreCase)
            ? ReadChunks(s) : ReadExact(s, int.TryParse(Header("Content-Length"), out var n) ? n : 0));
        var token = Header("Authorization")?.Split(' ').Last() ?? Header("x-api-key") ?? "";
        Answer(s, method, path, body, token);
    }

    private void Answer(Stream s, string method, string path, string body, string token)
    {
        JsonObject? j = null;
        try { j = body.Length == 0 ? null : JsonNode.Parse(body) as JsonObject; } catch (JsonException) { }
        var messages = j?["messages"] as JsonArray;
        var tools = (j?["tools"] as JsonArray)?.Count ?? 0;
        var isMessage = path.StartsWith("/v1/messages", StringComparison.Ordinal) && !path.Contains("count_tokens");
        var main = isMessage && tools > 3;
        var model = j?["model"]?.ToString();
        var request = new Request(DateTime.Now, method, path, model, messages?.Count ?? 0, tools, main, body);
        Note(request);

        if (path.Contains("count_tokens")) { Send(s, "200 OK", "application/json", """{"input_tokens":10}"""); return; }
        if (!isMessage) { Send(s, "200 OK", "application/json", """{"data":[]}"""); return; }

        var (kind, arg) = main ? Directive(messages) : ("", "");
        if (PerToken.TryGetValue(token, out var forced)) kind = forced;
        if (kind == "limit")
        {
            Send(s, "429 Too Many Requests", "application/json",
                 """{"type":"error","error":{"type":"rate_limit_error","message":"This request would exceed your account's rate limit. Please try again later."}}""",
                 Limits("rejected", 100) + "x-should-retry: false\r\nretry-after: 7200\r\n");
            return;
        }
        if (kind == "auth")
        {
            Send(s, "401 Unauthorized", "application/json",
                 """{"type":"error","error":{"type":"authentication_error","message":"OAuth token has expired. Please obtain a new token or refresh your existing token."}}""",
                 "x-should-retry: false\r\n");
            return;
        }

        var text = main ? "ANSWER-" + Interlocked.Increment(ref answers) : """{"title":"t"}""";
        if (kind == "big") text += "\n" + string.Concat(Enumerable.Repeat(new string('x', 1023) + "\n", int.Parse(arg))) + "END-OF-BIG";
        var message = new JsonObject
        {
            ["id"] = "msg_" + Guid.NewGuid().ToString("N"), ["type"] = "message", ["role"] = "assistant", ["model"] = model, ["content"] = new JsonArray(),
            ["stop_reason"] = null, ["stop_sequence"] = null, ["usage"] = new JsonObject { ["input_tokens"] = 10, ["output_tokens"] = 1 },
        };
        if (j?["stream"]?.GetValue<bool>() != true)
        {
            message["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text });
            message["stop_reason"] = "end_turn";
            Send(s, "200 OK", "application/json", message.ToJsonString(), Limits("allowed", FiveHour));
            return;
        }

        Write(s, $"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\nrequest-id: req_{Guid.NewGuid():N}\r\n{Limits("allowed", FiveHour)}\r\n");
        void Event(string type, JsonObject data)
        {
            data.Insert(0, "type", type);
            Write(s, $"event: {type}\ndata: {data.ToJsonString()}\n\n");
        }
        void Block(int index, JsonObject start, params JsonObject[] deltas)
        {
            Event("content_block_start", new JsonObject { ["index"] = index, ["content_block"] = start });
            foreach (var d in deltas) Event("content_block_delta", new JsonObject { ["index"] = index, ["delta"] = d });
        }

        Event("message_start", new JsonObject { ["message"] = message });
        var named = isMessage ? Tool?.Invoke(request) : null;
        var tool = named != null || kind is "bash" or "background";
        Block(0, new JsonObject { ["type"] = "text", ["text"] = "" }, [.. text.Chunk(16_000).Select(c => new JsonObject { ["type"] = "text_delta", ["text"] = new string(c) })]);
        if (kind == "slow") Thread.Sleep(TimeSpan.FromSeconds(double.Parse(arg, System.Globalization.CultureInfo.InvariantCulture)));
        Event("content_block_stop", new JsonObject { ["index"] = 0 });
        if (tool)
        {
            var input = named?.Input ?? new JsonObject { ["command"] = arg, ["description"] = "Test command", ["timeout"] = 600_000 };
            if (kind == "background") input["run_in_background"] = true;
            Block(1, new JsonObject { ["type"] = "tool_use", ["id"] = "toolu_" + Guid.NewGuid().ToString("N"), ["name"] = named?.Name ?? "Bash", ["input"] = new JsonObject() },
                  new JsonObject { ["type"] = "input_json_delta", ["partial_json"] = input.ToJsonString() });
            Event("content_block_stop", new JsonObject { ["index"] = 1 });
        }
        Event("message_delta", new JsonObject
        {
            ["delta"] = new JsonObject { ["stop_reason"] = tool ? "tool_use" : "end_turn", ["stop_sequence"] = null },
            ["usage"] = new JsonObject { ["output_tokens"] = 3 },
        });
        Event("message_stop", []);
    }

    /// <summary>
    /// The <c>[[...]]</c> in the newest thing the user said. Nothing once a tool has answered, or the turn would never end. Claude Code puts
    /// texts of its own around the prompt, so every text of the user's last message counts, except its reminders.
    /// </summary>
    private static (string Kind, string Arg) Directive(JsonArray? messages)
    {
        // A note of Claude Code's own ("system") may stand behind the prompt.
        var content = messages?.OfType<JsonObject>().LastOrDefault(m => m["role"]?.ToString() == "user")?["content"];
        var blocks = content is JsonArray a ? a.OfType<JsonObject>().ToList()
            : [new JsonObject { ["type"] = "text", ["text"] = content?.ToString() ?? "" }];
        if (blocks.Any(b => b["type"]?.ToString() == "tool_result")) return ("", "");
        foreach (var text in blocks.Select(b => b["text"]?.ToString() ?? "").Reverse())
        {
            if (text.StartsWith("<system-reminder>", StringComparison.Ordinal)) continue;
            var from = text.IndexOf("[[", StringComparison.Ordinal);
            var to = from < 0 ? -1 : text.IndexOf("]]", from, StringComparison.Ordinal);
            if (to < 0) continue;
            var parts = text[(from + 2)..to].Split(' ', 2);
            return (parts[0], parts.Length > 1 ? parts[1] : "");
        }
        return ("", "");
    }

    private string Limits(string status, double five)
    {
        static string Share(double percent) => (percent / 100).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var seven = DateTimeOffset.FromUnixTimeSeconds(ResetsAt).AddDays(3).ToUnixTimeSeconds();
        return $"anthropic-ratelimit-unified-status: {status}\r\nanthropic-ratelimit-unified-representative-claim: five_hour\r\n"
            + $"anthropic-ratelimit-unified-reset: {ResetsAt}\r\n"
            + $"anthropic-ratelimit-unified-5h-status: {status}\r\nanthropic-ratelimit-unified-5h-utilization: {Share(five)}\r\nanthropic-ratelimit-unified-5h-reset: {ResetsAt}\r\n"
            + $"anthropic-ratelimit-unified-7d-status: allowed\r\nanthropic-ratelimit-unified-7d-utilization: {Share(SevenDay)}\r\nanthropic-ratelimit-unified-7d-reset: {seven}\r\n"
            + "anthropic-ratelimit-unified-overage-status: rejected\r\nanthropic-ratelimit-unified-overage-disabled-reason: org_level_disabled\r\n";
    }

    /// <summary>The log never holds headers (the token is one) or texts.</summary>
    private void Note(Request r)
    {
        lock (gate)
        {
            requests.Add(r);
            if (log == null) return;
            var line = new JsonObject
            {
                ["at"] = r.At.ToString("HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture), ["method"] = r.Method, ["path"] = r.Path,
                ["model"] = r.Model, ["messages"] = r.Messages, ["tools"] = r.Tools, ["main"] = r.Main,
            };
            File.AppendAllText(log, line.ToJsonString() + "\n");
        }
    }

    private static void Send(Stream s, string status, string type, string body, string headers = "")
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        Write(s, $"HTTP/1.1 {status}\r\nContent-Type: {type}\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\nrequest-id: req_{Guid.NewGuid():N}\r\n{headers}\r\n");
        s.Write(bytes);
        s.Flush();
    }

    private static void Write(Stream s, string text)
    {
        s.Write(Encoding.UTF8.GetBytes(text));
        s.Flush();
    }

    private static List<string> ReadHead(Stream s)
    {
        var lines = new List<string>();
        while (ReadLine(s) is { Length: > 0 } line) lines.Add(line);
        return lines;
    }

    // Byte by byte: what follows the head belongs to the body.
    private static string? ReadLine(Stream s)
    {
        var line = new List<byte>();
        int b;
        while ((b = s.ReadByte()) >= 0)
        {
            if (b == '\n') return Encoding.Latin1.GetString([.. line]).TrimEnd('\r');
            line.Add((byte)b);
        }
        return line.Count == 0 ? null : Encoding.Latin1.GetString([.. line]);
    }

    private static byte[] ReadExact(Stream s, int n)
    {
        var b = new byte[n];
        s.ReadExactly(b);
        return b;
    }

    private static byte[] ReadChunks(Stream s)
    {
        using var all = new MemoryStream();
        while (ReadLine(s) is { } size)
        {
            var n = Convert.ToInt32(size.Split(';')[0].Trim(), 16);
            all.Write(ReadExact(s, n));
            ReadLine(s);
            if (n == 0) break;
        }
        return all.ToArray();
    }
}
