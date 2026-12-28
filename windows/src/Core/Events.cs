using System.Collections;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using SessionHopper.Platform;

namespace SessionHopper;

public sealed record HopperEvent
{
    [JsonRequired]
    public int V { get; set; } = 1;
    [JsonRequired]
    public string Ts { get; set; }
    [JsonRequired]
    public string Type { get; set; }
    public string? Session { get; set; }
    public string? Cwd { get; set; }
    public string? From { get; set; }
    public string? To { get; set; }
    public string? Trigger { get; set; }
    public string? Source { get; set; }
    public string? Detail { get; set; }
    public Dictionary<string, ProfileSample>? Profiles { get; set; }

    [JsonIgnore]
    public string Id => Ts + Type + (Session ?? "");

    public HopperEvent(string type, string? session = null, string? cwd = null, string? from = null, string? to = null,
        string? trigger = null, string? source = null, string? detail = null, Dictionary<string, ProfileSample>? profiles = null,
        string? ts = null)
        : this(1, ts ?? FileIO.IsoNow(), type, session, cwd, from, to, trigger, source, detail, profiles) { }

    [JsonConstructor]
    internal HopperEvent(int v, string ts, string type, string? session, string? cwd, string? from, string? to,
        string? trigger, string? source, string? detail, Dictionary<string, ProfileSample>? profiles)
    {
        V = v;
        Ts = ts;
        Type = type;
        Session = session;
        Cwd = cwd;
        From = from;
        To = to;
        Trigger = trigger;
        Source = source;
        Detail = detail;
        Profiles = profiles;
    }
}

public sealed record ProfileSample
{
    [JsonRequired]
    public string Dir { get; set; }
    [JsonPropertyName("five_hour")]
    public double? FiveHour { get; set; }
    [JsonPropertyName("seven_day")]
    public double? SevenDay { get; set; }
    [JsonPropertyName("sampled_at")]
    public double? SampledAt { get; set; }

    public ProfileSample(string dir, double? fiveHour = null, double? sevenDay = null, double? sampledAt = null)
    {
        Dir = dir;
        FiveHour = fiveHour;
        SevenDay = sevenDay;
        SampledAt = sampledAt;
    }
}

public static class EventLog
{
    public static void Append(HopperEvent @event, StatePaths paths)
    {
        string line;
        try
        {
            line = FileIO.Sorted(JsonSerializer.SerializeToNode(@event, CoreJson.Compact.HopperEvent)!);
        }
        catch (Exception e) when (e is ArgumentException or JsonException)
        {
            return;
        }
        Alerts.Locked(paths, () => { FileIO.AppendLine(line, paths.Events); return true; }, ".events.lock");
        Notify(@event, paths);
    }

    public static string? LastServed(string? session, StatePaths paths)
    {
        var runs = Read(paths, last: 500).FindAll(e => e.Type == "run" && e.Trigger != "error" && e.To is not null);
        return (session is null ? null : runs.FindLast(e => e.Session == session))?.To ?? runs.LastOrDefault()?.To;
    }

    public static bool IsSwitch(HopperEvent e) => e.Type is "switch" or "limit" or "park" || (e.Type == "run" && e.From is not null);

    internal static void Notify(HopperEvent e, StatePaths paths)
    {
        if (!IsSwitch(e)) return;
        if (HopperConfig.Known(paths) is not { OnSwitch: { Length: > 0 } command } config) return;
        RunDetached(command, new Dictionary<string, string>(HopperEnvironment.VariableComparer)
        {
            ["SESSIONHOPPER_EVENT"] = e.Type,
            ["SESSIONHOPPER_FROM"] = e.From ?? "",
            ["SESSIONHOPPER_TO"] = e.To ?? "",
            ["SESSIONHOPPER_REASON"] = e.Trigger ?? "",
            ["SESSIONHOPPER_DETAIL"] = e.Detail ?? "",
            ["SESSIONHOPPER_SESSION"] = e.Session ?? "",
            // Hooks matching what the user sees need the labels as well as profile names.
            ["SESSIONHOPPER_FROM_LABEL"] = e.From is { } from ? config.Display(from) : "",
            ["SESSIONHOPPER_TO_LABEL"] = e.To is { } to ? config.Display(to) : "",
        });
    }

    public static void Wake(StatePaths paths)
    {
        if (HopperConfig.Load(paths).OnWake is not { Length: > 0 } command) return;
        // A wake belongs to no session. Inherited terminal and Claude variables can direct a command to the wrong session.
        var login = new Dictionary<string, string>(HopperEnvironment.VariableComparer);
        foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables())
            if (WakeVariables.Contains((string)variable.Key))
                login[(string)variable.Key] = (string)variable.Value!;
        RunDetached(command, new Dictionary<string, string>(HopperEnvironment.VariableComparer)
        {
            ["SESSIONHOPPER_EVENT"] = "wake",
        }, login);
    }

    internal static readonly HashSet<string> WakeVariables = new(HopperEnvironment.VariableComparer)
    {
        "HOME", "USER", "LOGNAME", "SHELL", "TMPDIR", "PATH", "LANG", "SSH_AUTH_SOCK",
        // What a program needs to run at all on Windows.
        "SystemRoot", "SystemDrive", "windir", "ComSpec", "PATHEXT", "TEMP", "TMP", "OS", "USERPROFILE", "USERNAME", "USERDOMAIN",
        "HOMEDRIVE", "HOMEPATH", "APPDATA", "LOCALAPPDATA", "ProgramData", "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "COMPUTERNAME",
        "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE",
    };

    private static void RunDetached(string cmd, IReadOnlyDictionary<string, string> extra, IReadOnlyDictionary<string, string>? @base = null)
    {
        var vars = new Dictionary<string, string>(HopperEnvironment.VariableComparer);
        if (@base is null)
        {
            foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables())
                vars[(string)variable.Key] = (string)variable.Value!;
        }
        else
        {
            foreach (var (key, value) in @base) vars[key] = value;
        }
        foreach (var (key, value) in extra) vars[key] = value;
        var (exe, args) = Os.Processes.UserShell(cmd, vars);
        Os.Processes.StartDetached(exe, args, vars);
    }

    public static List<HopperEvent> Read(StatePaths paths, int? last = null)
    {
        if (FileIO.ReadLog(paths.Events) is not { } text) return [];
        var events = new List<HopperEvent>();
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                if (JsonSerializer.Deserialize(line, CoreJson.Compact.HopperEvent) is { } e) events.Add(e);
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { }
        }
        return last is { } n ? [.. events.TakeLast(n)] : events;
    }

    public static Dictionary<string, ProfileSample> Samples(HopperConfig config, StatePaths paths, double now)
    {
        var samples = new Dictionary<string, ProfileSample>(StringComparer.Ordinal);
        foreach (var profile in config.Profiles)
        {
            var limits = FileIO.Try(() => LimitStore.Read(profile.Name, paths));
            samples[profile.Name] = new ProfileSample(profile.Dir,
                limits?.FiveHour is { } five && five.IsLive(now) ? five.UsedPercentage : null,
                limits?.SevenDay is { } week && week.IsLive(now) ? week.UsedPercentage : null,
                limits?.SampledAt);
        }
        return samples;
    }

    public static void Prune(StatePaths paths, int days = 90, DateTimeOffset? now = null)
    {
        if (!FileIO.Exists(paths.Events)) return;
        Alerts.Locked(paths, () => { PruneLocked(paths, days, now); return true; }, ".events.lock");
    }

    private static void PruneLocked(StatePaths paths, int days, DateTimeOffset? now)
    {
        if (FileIO.ReadLog(paths.Events) is not { } text) return;
        var cutoff = (now ?? DateTimeOffset.Now).AddDays(-days);
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var kept = lines.Where(line =>
        {
            var timestamp = FileIO.Str(FileIO.JsonObject(line), "ts");
            return !DateTimeOffset.TryParseExact(timestamp, "yyyy-MM-dd'T'HH:mm:ssK",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) || time >= cutoff;
        }).ToList();
        if (kept.Count != lines.Length)
            FileIO.Try(() => FileIO.Write(string.Concat(kept.Select(line => line + "\n")), paths.Events));
    }
}
