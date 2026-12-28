using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using SessionHopper.Platform;

namespace SessionHopper;

[JsonConverter(typeof(AlertKindJson))]
public enum AlertKind { Switched, NoRoom, UsageWarning, UsageCritical, Paid, Warmup, GuardStuck, Memory }

internal sealed class AlertKindJson : CoreJsonEnum<AlertKind>
{
    internal override string RawValue(AlertKind value) => value switch
    {
        AlertKind.Switched => "switch",
        AlertKind.NoRoom => "no-room",
        AlertKind.UsageWarning => "usage-warning",
        AlertKind.UsageCritical => "usage-critical",
        AlertKind.Paid => "paid",
        AlertKind.Warmup => "warmup",
        AlertKind.GuardStuck => "guard",
        AlertKind.Memory => "memory",
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };
}

public static partial class AlertKindExtensions
{
    extension(AlertKind kind)
    {
        public string Label => kind switch
        {
            AlertKind.Switched => "Moved to another profile",
            AlertKind.NoRoom => "No profile has room",
            AlertKind.UsageWarning => "Usage warning",
            AlertKind.UsageCritical => "Usage critical",
            AlertKind.Paid => "Paid usage started",
            AlertKind.Warmup => "Warm-up",
            AlertKind.GuardStuck => "Session may be stuck",
            AlertKind.Memory => "High memory use",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        public static AlertKind[] Kinds(bool? gateway) => gateway == true ? [AlertKind.Paid] : Enum.GetValues<AlertKind>();
        internal int Priority => kind is AlertKind.UsageWarning or AlertKind.Warmup ? 3 : 4;
    }
}

public sealed record AlertRule
{
    [JsonPropertyName("mac")]
    public bool? Mac { get; set; }
    public bool? Ntfy { get; set; }
    public bool? ActiveOnly { get; set; }

    public AlertRule(bool? mac = null, bool? ntfy = null, bool? activeOnly = null)
    {
        Mac = mac;
        Ntfy = ntfy;
        ActiveOnly = activeOnly;
    }
}

public sealed record AlertSettings
{
    public string? NtfyServer { get; set; }
    // Kept for config compatibility. Delivery gets the topic from the secret store.
    public string? NtfyTopic { get; set; }
    /// <summary>The server the stored access token belongs to; it is sent to no other. null: to <see cref="NtfyServer"/>, wherever that is.</summary>
    public string? NtfyTokenServer { get; set; }
    /// <summary>The token goes to the server that is set now.</summary>
    [JsonIgnore]
    public bool NtfyTokenFits => NtfyTokenServer is null || NtfyTokenServer == NtfyServer;
    [JsonRequired]
    public Dictionary<string, Dictionary<string, AlertRule>> Rules { get; set; } = new(StringComparer.Ordinal);
    public const string EveryProfile = "*";

    [JsonIgnore]
    public bool NtfyOn => !string.IsNullOrEmpty(NtfyServer) && !string.IsNullOrEmpty(NtfyTopic);

    public sealed record Effective(bool Mac, bool Ntfy, bool ActiveOnly);

    public Effective GetEffective(string profile, AlertKind kind)
    {
        var key = new AlertKindJson().RawValue(kind);
        var own = Rules.GetValueOrDefault(profile)?.GetValueOrDefault(key);
        var any = Rules.GetValueOrDefault(EveryProfile)?.GetValueOrDefault(key);
        return new Effective(own?.Mac ?? any?.Mac ?? (kind is AlertKind.NoRoom or AlertKind.Paid or AlertKind.GuardStuck or AlertKind.Memory),
            own?.Ntfy ?? any?.Ntfy ?? false, own?.ActiveOnly ?? any?.ActiveOnly ?? true);
    }

    public void Set(string profile, AlertKind kind, bool? mac = null, bool? ntfy = null, bool? activeOnly = null)
    {
        var key = new AlertKindJson().RawValue(kind);
        var rules = new Dictionary<string, Dictionary<string, AlertRule>>(Rules, StringComparer.Ordinal);
        if (profile == EveryProfile)
        {
            foreach (var (name, entries) in Rules)
            {
                if (name == profile || !entries.TryGetValue(key, out var rule)) continue;
                rules[name] = new(entries, StringComparer.Ordinal)
                {
                    [key] = new AlertRule(mac.HasValue ? null : rule.Mac, ntfy.HasValue ? null : rule.Ntfy,
                        activeOnly.HasValue ? null : rule.ActiveOnly)
                };
            }
        }
        var own = rules.TryGetValue(profile, out var existing) ? new(existing, StringComparer.Ordinal)
            : new Dictionary<string, AlertRule>(StringComparer.Ordinal);
        var old = own.GetValueOrDefault(key);
        own[key] = new AlertRule(mac ?? old?.Mac, ntfy ?? old?.Ntfy, activeOnly ?? old?.ActiveOnly);
        rules[profile] = own;
        Rules = rules;
    }
}

public sealed partial record AlertRecord
{
    [JsonRequired]
    public string Id { get; set; }
    [JsonRequired]
    public string Ts { get; set; }
    [JsonRequired]
    public string Kind { get; set; }
    [JsonRequired]
    public string Profile { get; set; }
    [JsonRequired]
    public string Title { get; set; }
    [JsonRequired]
    public string Body { get; set; }
    [JsonRequired, JsonPropertyName("mac")]
    public bool Mac { get; set; }
    [JsonRequired]
    public bool Ntfy { get; set; }
    public string? To { get; set; }

    [JsonConstructor]
    public AlertRecord(string id, string ts, string kind, string profile, string title, string body, bool mac, bool ntfy, string? to = null)
    {
        Id = id;
        Ts = ts;
        Kind = kind;
        Profile = profile;
        Title = title;
        Body = body;
        Mac = mac;
        Ntfy = ntfy;
        To = to;
    }
}

public static class Alerts
{
    internal const double WindowTolerance = 120;
    internal const double Cooldown = 3600;
    internal const double PaidQuiet = 600;

    internal sealed record Memory
    {
        public double? Until { get; set; }
        public double? Window { get; set; }
    }

    public static void Event(HopperEvent e, HopperEnvironment env, double? now = null)
    {
        var at = now ?? FileIO.Now();
        if (HopperConfig.Known(env.Paths) is not { } config) return;
        switch (e.Type)
        {
            case "switch":
            case "run":
            {
                if (e.From is not { } from || e.To is not { } to || from == to) return;
                if (config.Profile(to)?.IsGateway == true)
                {
                    // One alert per move onto a key, even when the user asked for it.
                    Fire(AlertKind.Paid, to, $"paid|{to}", config, env, at, true,
                        $"{config.Display(from)} → {config.Display(to)} (pay per use)",
                        $"A session now runs on {config.Display(to)}, billed per token. More moves there stay quiet for {(int)(PaidQuiet / 60)} minutes.",
                        old => (old?.Until ?? 0) > at ? null : new Memory { Until = at + PaidQuiet });
                    return;
                }
                if (e.Source is "menu" or "cli" or "notification" || e.Trigger is "confirm" or "now") return;
                var limits = LimitStore.Read(from, env.Paths);
                var (until, text) = QuietUntil(BlockedUntil(limits, config.Suggest(from), at), at);
                var why = e.Trigger switch
                {
                    "limit_stop" or "limit" => "hit its usage limit",
                    "login_stop" or "login" => "could not run (login expired or account blocked)",
                    "paused" => "is paused",
                    _ => "is near its usage limit" + (limits?.Percent(at) is double pct ? $" ({Rounded(pct)}%)" : "")
                };
                Fire(AlertKind.Switched, from, $"switch|{from}", config, env, at, true,
                    $"{config.Display(from)} → {config.Display(to)}",
                    $"{config.Display(from)} {why}. Sessions continue on {config.Display(to)}. More moves off {config.Display(from)} stay quiet {text}.",
                    old => (old?.Until ?? 0) > at ? null : new Memory { Until = until }, to);
                break;
            }
            case "extra":
            {
                if (e.From is not { } profile) return;
                var (until, text) = QuietUntil(BlockedUntil(LimitStore.Read(profile, env.Paths), config.Hard(profile), at), at);
                Fire(AlertKind.Paid, profile, $"paid|{profile}", config, env, at, true,
                    $"{config.Display(profile)} is on extra usage",
                    $"{config.Display(profile)} passed its plan limit and a session goes on with the account's paid extra usage (allowed in Settings → Extra Usage). More of these stay quiet {text}.",
                    old => (old?.Until ?? 0) > at ? null : new Memory { Until = until });
                break;
            }
            case "guard_giveup":
            {
                var folder = e.Cwd is { } cwd ? FolderName(cwd) : "a session";
                Fire(AlertKind.GuardStuck, e.From ?? AlertSettings.EveryProfile, $"guard|{e.Session}", config, env, at, true,
                    $"{folder} may be stuck",
                    $"The idle guard checked this session {IdleGuard.MaxNudges} times and got no answer. It stops checking until you send a new request.",
                    _ => new Memory { Until = at });
                break;
            }
            case "memory":
            {
                var folder = e.Cwd is { } cwd ? FolderName(cwd) : "A session";
                var resume = e.Session is { } session ? " " + session : "";
                Fire(AlertKind.Memory, e.From ?? AlertSettings.EveryProfile, $"memory|{e.Session}", config, env, at, true,
                    $"{folder}: high memory use",
                    $"This session's sessionhopper process holds {e.Detail ?? "a lot of memory"}; a healthy one stays under 50 MB. Restart the session to free it (/exit, or Ctrl-C while it waits for a reset, then sessionhopper --resume{resume}) and please report it ({Words.ReportABug}). See all sessions: sessionhopper doctor.",
                    _ => new Memory { Until = at });
                break;
            }
            case "park":
            {
                var firstReset = config.Profiles.Where(p => !p.IsGateway)
                    .Min(p => BlockedUntil(LimitStore.Read(p.Name, env.Paths), config.Hard(p.Name), at));
                var (until, text) = QuietUntil(firstReset, at);
                var body = e.Detail is { } detail ? $"A session is {detail}." : "A session stopped: every profile is full.";
                Fire(AlertKind.NoRoom, e.From ?? AlertSettings.EveryProfile, "no-room", config, env, at, true,
                    "No profile has room", $"{body} More of these stay quiet {text}.",
                    old => (old?.Until ?? 0) > at ? null : new Memory { Until = until });
                break;
            }
        }
    }

    public static void Usage(string profile, HopperEnvironment env, double? now = null)
    {
        var at = now ?? FileIO.Now();
        if (HopperConfig.Known(env.Paths) is not { } config || config.Profile(profile) is not { IsGateway: false } || LimitStore.Read(profile, env.Paths) is not { } limits) return;
        var active = Sessions.Live(env.Paths).Any(s => s.Record.Profile == profile);
        (string Short, string Name, LimitWindow? Window)[] windows = [("5h", "5-hour", limits.FiveHour), ("7d", "weekly", limits.SevenDay)];
        (AlertKind Kind, double Threshold)[] thresholds = [(AlertKind.UsageCritical, config.Hard(profile)), (AlertKind.UsageWarning, config.Suggest(profile))];
        foreach (var (kind, threshold) in thresholds)
        {
            foreach (var (shortName, name, window) in windows)
            {
                if (window is null || !window.IsLive(at) || window.UsedPercentage < threshold) continue;
                var reset = window.ResetsAt;
                bool Seen(Memory? m) => reset is double time
                    ? m?.Window is double previous && Math.Abs(previous - time) < WindowTolerance
                    : (m?.Until ?? 0) > at;

                // A critical alert for this window already said more than the warning would.
                var criticalKey = $"usage-critical|{profile}|{shortName}";
                if (kind == AlertKind.UsageWarning && Seen(ReadMemory(env.Paths).GetValueOrDefault(criticalKey))) continue;
                var key = $"{new AlertKindJson().RawValue(kind)}|{profile}|{shortName}";
                Fire(kind, profile, key, config, env, at, active,
                    $"{config.Display(profile)}: {Rounded(window.UsedPercentage)}% of its {name} limit",
                    StartsAgain(reset, at),
                    old => Seen(old) ? null : reset.HasValue ? new Memory { Window = reset } : new Memory { Until = at + Cooldown });
            }
        }
    }

    /// <summary>A usage alert's second line (its title says which account, which window and how full).</summary>
    internal static string StartsAgain(double? reset, double now)
    {
        if (reset is not double at) return "When it starts again is not known.";
        var minutes = (int)Math.Round((at - now) / 60, MidpointRounding.AwayFromZero);
        static string Count(int n, string unit) => $"{n} {unit}{(n == 1 ? "" : "s")}";
        static int Whole(double n) => (int)Math.Round(n, MidpointRounding.AwayFromZero);
        var wait = minutes <= 0 ? "" : minutes < 60 ? $", in {Count(minutes, "minute")}"
            : minutes < 48 * 60 ? $", in about {Count(Whole(minutes / 60.0), "hour")}"
            : $", in about {Count(Whole(minutes / 1440.0), "day")}";
        return $"Starts again at {ProfileLimits.Clock(at, now)}{wait}.";
    }

    internal static void Warmup(string profile, string title, string body, HopperEnvironment env, double now) =>
        Fire(AlertKind.Warmup, profile, $"warmup|{profile}", HopperConfig.Known(env.Paths) ?? new(), env, now, true, title, body,
            _ => new Memory { Until = now });

    internal static (double At, string Text) QuietUntil(double? blocked, double now) => blocked is double at
        ? (at, $"until {ProfileLimits.ResetAt(at, now)}")
        : (now + Cooldown, $"until {ProfileLimits.Clock(now + Cooldown, now)}");

    internal static double? BlockedUntil(ProfileLimits? limits, double threshold, double now) =>
        new[] { limits?.FiveHour, limits?.SevenDay }
            .Where(w => w is not null && w.IsLive(now) && w.UsedPercentage >= threshold)
            .Max(w => w!.ResetsAt);

    internal static void Fire(AlertKind kind, string profile, string key, HopperConfig config, HopperEnvironment env, double now,
        bool active, string title, string body, Func<Memory?, Memory?> decide, string? to = null)
    {
        var rule = config.Alerts.GetEffective(profile, kind);
        if (!active && rule.ActiveOnly || !rule.Mac && !rule.Ntfy) return;
        var ntfy = rule.Ntfy && config.Alerts.NtfyOn;
        if (!rule.Mac && !ntfy) return;
        var record = Locked(env.Paths, () =>
        {
            var memory = ReadMemory(env.Paths);
            if (decide(memory.GetValueOrDefault(key)) is not { } next) return null;
            memory[key] = next;
            FileIO.Try(() => FileIO.Encode(memory, env.Paths.AlertMemory));
            var r = new AlertRecord(EventID(now), FileIO.IsoNow(), new AlertKindJson().RawValue(kind), profile, title, body, rule.Mac, ntfy, to);
            Append(r, env.Paths);
            return r;
        });
        if (record?.Ntfy == true) DeliverDetached(record, env);
    }

    public static AlertRecord Test(HopperEnvironment env)
    {
        var config = HopperConfig.Load(env.Paths);
        var record = new AlertRecord(EventID(FileIO.Now()), FileIO.IsoNow(), "test", AlertSettings.EveryProfile,
            "AgentsSessionHopper test alert", "Alerts reach you here.", true, config.Alerts.NtfyOn);
        return Locked(env.Paths, () =>
        {
            Append(record, env.Paths);
            return record;
        });
    }

    internal static Dictionary<string, Memory> ReadMemory(StatePaths paths) => FileIO.Decode<Dictionary<string, Memory>>(paths.AlertMemory) ?? new(StringComparer.Ordinal);

    internal static void Append(AlertRecord record, StatePaths paths)
    {
        var json = JsonSerializer.SerializeToNode(record, CoreJson.Compact.AlertRecord)!;
        FileIO.AppendLine(FileIO.Sorted(json), paths.Alerts);
    }

    public static List<AlertRecord> Read(StatePaths paths, int last = 200)
    {
        var records = new List<AlertRecord>();
        if (FileIO.ReadLog(paths.Alerts) is not { } text) return records;
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(last))
        {
            try
            {
                if (JsonSerializer.Deserialize(line, CoreJson.Compact.AlertRecord) is { } record) records.Add(record);
            }
            catch (JsonException) { }
        }
        return records;
    }

    internal static string EventID(double now)
    {
        var time = DateTimeOffset.UnixEpoch.AddSeconds(now).ToLocalTime();
        return FormattableString.Invariant($"{time:yyyyMMdd-HHmmss}-{Random.Shared.Next(0x10000):x4}");
    }

    internal static T Locked<T>(StatePaths paths, Func<T> body, string @lock = ".alerts.lock")
    {
        IDisposable? held = null;
        // shortcut: with a lock that can't be opened it decides unlocked; a duplicate alert is the worst case.
        try { Os.Files.MakePrivateFolder(paths.Root); held = Os.Files.Lock(Path.Combine(paths.Root, @lock)); } catch (Exception e) when (FileIO.IsFileError(e)) { }
        using (held) return body();
    }

    public static readonly Profile TokenEntry = new(".ntfy", "", false);

    /// <summary>Stores the token for the server that is set now.</summary>
    public static string StoreToken(string token, HopperEnvironment env)
    {
        var place = Gateway.StoreKey(token, TokenEntry, env);
        var config = HopperConfig.Load(env.Paths);
        config.Alerts.NtfyTokenServer = config.Alerts.NtfyServer;
        config.Save(env.Paths);
        return place;
    }

    internal static void DeliverDetached(AlertRecord record, HopperEnvironment env) =>
        Os.Processes.StartDetached(env.SelfPath, ["alerts", "deliver", record.Id], env.Vars);

    public static readonly Profile FallbackEntry = new(".ntfy-fallback", "", false);
    public static int? SendNtfy(AlertRecord record, HopperEnvironment env)
    {
        var settings = HopperConfig.Load(env.Paths).Alerts;
        if (!settings.NtfyOn || !HttpServer(settings.NtfyServer, out var server)) return null;
        var host = Environment.MachineName.Split('.', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "host";
        var payload = NtfyPayload(record, host, env.Tilde(Path.Combine(env.Paths.Root, "ntfy.log")));
        var token = settings.NtfyTokenFits ? Secret(TokenEntry, env) : null;
        var status = Post(payload, settings.NtfyServer!, settings.NtfyTopic!, token);
        Log(record, "primary", status, env);
        if (status is not (>= 200 and < 300) && Secret(FallbackEntry, env) is { } fallback
            && SplitTopicURL(fallback) is { } target && HttpServer(target.Server, out var fallbackServer))
        {
            // A fallback on another origin must never receive the primary server's token.
            var sameOrigin = server.Scheme == fallbackServer.Scheme && server.IdnHost == fallbackServer.IdnHost && server.Port == fallbackServer.Port;
            var fallbackStatus = Post(payload, target.Server, target.Topic, sameOrigin ? token : null);
            Log(record, "fallback", fallbackStatus, env);
        }
        return status;
    }

    internal static JsonObject NtfyPayload(AlertRecord record, string host, string logPath)
    {
        var kindJson = new AlertKindJson();
        var priority = 3;
        foreach (var kind in Enum.GetValues<AlertKind>())
        {
            if (kindJson.RawValue(kind) != record.Kind) continue;
            priority = kind.Priority;
            break;
        }
        return new JsonObject
        {
            ["title"] = record.Title,
            ["priority"] = priority,
            ["tags"] = new JsonArray("agents-session-hopper", record.Kind),
            ["message"] = $"{record.Body}\n\nsender: agents-session-hopper@{host}\nflow: {record.Kind}\nevent: {record.Id}\nlog: {logPath}"
        };
    }

    public static (string Server, string Topic)? SplitTopicURL(string text)
    {
        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host)) return null;
        var segments = Uri.UnescapeDataString(uri.AbsolutePath).Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || !ValidTopic(segments[^1])) return null;
        var path = string.Join("/", segments[..^1].Select(Uri.EscapeDataString));
        var authority = uri.GetLeftPart(UriPartial.Authority);
        return (path.Length == 0 ? authority : authority + "/" + path, segments[^1]);
    }

    internal static int? Post(JsonObject payload, string server, string topic, string? token)
    {
        if (!HttpServer(server, out var uri) || !ValidTopic(topic)) return null;
        var body = (JsonObject)payload.DeepClone();
        body["topic"] = topic;
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, ActivityHeadersPropagator = null };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = new StringContent(body.ToJsonString(CoreJson.Compact.Options), Encoding.UTF8)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        try
        {
            if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = client.Send(request, deadline.Token);
            return (int)response.StatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or FormatException or ArgumentException)
        {
            // HTTP exceptions can contain the request URL or header values.
            return null;
        }
    }

    internal static void Log(AlertRecord record, string topic, int? status, HopperEnvironment env) =>
        FileIO.AppendLine($"{FileIO.IsoNow()} ntfy event={record.Id} topic={topic} http={status?.ToString(CultureInfo.InvariantCulture) ?? "error"}",
            Path.Combine(env.Paths.Root, "ntfy.log"));

    public static bool ValidTopic(string topic) =>
        topic.Length is > 0 and <= 64 && topic.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static bool HttpServer(string? text, [NotNullWhen(true)] out Uri? uri) =>
        Uri.TryCreate(text, UriKind.Absolute, out uri) && uri.Scheme is "http" or "https"
        && uri.Host.Length != 0 && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;

    /// <summary>Not stored, or not readable: the post goes out without it, as on the Mac.</summary>
    private static string? Secret(Profile entry, HopperEnvironment env)
    {
        try { return Gateway.Key(entry, env); }
        catch (Exception e) when (FileIO.IsFileError(e)) { return null; }
    }

    private static string Rounded(double number) => Math.Round(number, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture);

    private static string FolderName(string path)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(path);
        return Path.GetFileName(trimmed) is { Length: > 0 } name ? name : trimmed;
    }
}
