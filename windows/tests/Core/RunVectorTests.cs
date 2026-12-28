using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SessionHopper.Tests;

public sealed class RunVectorTests
{
    public static IEnumerable<TheoryDataRow<string, string, string>> Cases() => RunVectors.Cases(later: false);

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesSwift(string suite, string group, string name)
    {
        var entry = RunVectors.Entry(suite, group, name);
        var settings = RunVectors.Entry(suite, "settings", "settings");
        var zone = TimeZoneInfo.FindSystemTimeZoneById(RunVectors.Text(settings, "time_zone"));
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(RunVectors.Text(settings, "language"));
            switch (suite)
            {
                case "one_shot": RunVectors.OneShotCase(group, entry); break;
                case "warmup": RunVectors.WarmupCase(group, entry, zone); break;
                case "cloud_job": RunVectors.CloudCase(group, entry); break;
                default: throw new InvalidOperationException(suite);
            }
        }
        finally { CultureInfo.CurrentCulture = culture; }
    }
}

public sealed class RunVectorLaterTests
{
    public static IEnumerable<TheoryDataRow<string, string, string>> Cases() => RunVectors.Cases(later: true);

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesSwift(string suite, string group, string name)
    {
        var entry = RunVectors.Entry(suite, group, name);
        using var box = new RunTestFolder();
        var env = box.Env;
        if (entry["files"] is JsonObject files)
            foreach (var (path, content) in files)
                box.Write(content!.GetValue<string>(), path.Split('/'));

        switch (group)
        {
            case "retry_args":
                var projects = Path.Combine(box.Root, "projects");
                foreach (var transcript in RunVectors.Values<string>(entry["written"]))
                    box.Write("{}\n", "projects", "-w", transcript + ".jsonl");
                RunVectors.Equal(entry["out"], RunVectors.Array(OneShot.RetryArgs(RunVectors.Values<string>(entry["args"]), projects),
                    value => value));
                break;
            case "mark_full":
                var now = RunVectors.Number(entry, "now");
                var attempt = RunVectors.ReadAttempt(entry, now);
                var profile = RunVectors.Decode<Profile>(entry["profile"])!;
                OneShot.MarkFull(profile, OneShot.Classify(attempt, now), attempt, env.Paths, now, FileIO.Str(entry, "model"));

                var actual = new JsonObject();
                foreach (var path in Directory.EnumerateFiles(env.Paths.Root, "*", SearchOption.AllDirectories))
                {
                    if (Path.GetFileName(path).StartsWith('.')) continue;
                    var key = Path.GetRelativePath(box.Root, path).Replace(Path.DirectorySeparatorChar, '/');
                    var text = File.ReadAllText(path);
                    actual[key] = FileIO.JsonObject(text) is { } obj ? obj : JsonValue.Create(text);
                }
                RunVectors.Equal(entry["out"], actual);
                break;
            case "rows":
                var settings = RunVectors.Entry(suite, "settings", "settings");
                var zone = TimeZoneInfo.FindSystemTimeZoneById(RunVectors.Text(settings, "time_zone"));
                var culture = CultureInfo.CurrentCulture;
                try
                {
                    CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(RunVectors.Text(settings, "language"));
                    var clock = RunVectors.Number(entry, "now");
                    Assert.Equal(RunVectors.Number(entry, "slack"), env.ResetSlack);
                    var context = Warmup.Context.Load(env, clock, zone);
                    RunVectors.Equal(entry["rows"], RunVectors.Array(context.Config.Profiles,
                        profile => RunVectors.Encode(Warmup.MakeRow(context, profile))));
                    RunVectors.Equal(entry["awake_until"], Warmup.AwakeUntil(context));
                    RunVectors.Equal(entry["probed"], RunVectors.Array(Warmup.GateProbes(context.Config.Profiles, env, clock, zone),
                        profile => profile.Name));
                }
                finally { CultureInfo.CurrentCulture = culture; }
                break;
            default:
                throw new InvalidOperationException(group);
        }
    }
}

internal static class RunVectors
{
    private static readonly Dictionary<string, JsonObject> Suites = new[] { "one_shot", "warmup", "cloud_job" }
        .ToDictionary(suite => suite, suite =>
            VectorTests.Read(suite),
            StringComparer.Ordinal);

    internal static IEnumerable<TheoryDataRow<string, string, string>> Cases(bool later)
    {
        foreach (var (suite, groups) in Suites)
            foreach (var (group, entries) in groups)
            {
                if (later != (group is "retry_args" or "mark_full" or "rows")) continue;
                foreach (var data in entries!.AsArray())
                {
                    var entry = data!.AsObject();
                    var name = Text(entry, "name");
                    yield return new TheoryDataRow<string, string, string>(suite, group, name)
                    {
                        TestDisplayName = $"{suite}/{group}/{name}",
                    };
                }
            }
    }

    internal static JsonObject Entry(string suite, string group, string name) =>
        Suites[suite][group]!.AsArray().OfType<JsonObject>().Single(entry => Text(entry, "name") == name);

    internal static string Text(JsonObject entry, string key) => entry[key]!.GetValue<string>();
    internal static double Number(JsonObject entry, string key) => entry[key]!.GetValue<double>();
    private static int Int(JsonObject entry, string key) => entry[key]!.GetValue<int>();
    private static bool Bool(JsonObject entry, string key) => entry[key]!.GetValue<bool>();
    internal static T[] Values<T>(JsonNode? array) => array!.AsArray().Select(node => node!.GetValue<T>()).ToArray();
    internal static JsonArray? Array<T>(IEnumerable<T>? values, Func<T, JsonNode?> node) =>
        values is null ? null : new JsonArray(values.Select(node).ToArray());
    internal static T? Decode<T>(JsonNode? node) => node is null ? default : node.Deserialize(CoreJson.Compact.TypeInfo<T>());
    internal static JsonNode? Encode<T>(T? value) =>
        value is null ? null : JsonSerializer.SerializeToNode(value, CoreJson.Compact.TypeInfo<T>());

    internal static void Equal(JsonNode? expected, JsonNode? actual) =>
        Assert.True(JsonNode.DeepEquals(expected, actual), $"Expected {expected?.ToJsonString() ?? "null"}\nActual   {actual?.ToJsonString() ?? "null"}");

    internal static OneShot.Attempt ReadAttempt(JsonObject entry, double now)
    {
        var attempt = new OneShot.Attempt { Exit = Int(entry, "exit"), Stderr = FileIO.Str(entry, "stderr") ?? "" };
        foreach (var line in Values<string>(entry["lines"])) attempt.Read(line, now);
        return attempt;
    }

    private static void Settings(JsonObject entry)
    {
        Assert.Equal("en-US", Text(entry, "language"));
        Assert.Equal("America/New_York", Text(entry, "time_zone"));
        Assert.Equal(1_800_000_000, Number(entry, "now"));
    }

    internal static void OneShotCase(string group, JsonObject entry)
    {
        switch (group)
        {
            case "settings": Settings(entry); break;
            case "prepare":
                var args = Values<string>(entry["args"]);
                var (prepared, format) = OneShot.Prepare(args);
                Equal(entry["out"], Array(prepared, value => value));
                Equal(entry["format"], format == OneShot.Format.StreamJSON ? "stream-json" : format.ToString().ToLowerInvariant());
                Equal(entry["model"], OneShot.ModelArg(args));
                break;
            case "session_id":
                var input = Values<string>(entry["args"]);
                Equal(entry["out"], OneShot.SessionID(input));
                Equal(entry["model"], OneShot.ModelArg(input));
                break;
            case "output":
                var now = Number(entry, "now");
                var attempt = ReadAttempt(entry, now);
                var failure = OneShot.Classify(attempt, now);
                var classification = new JsonObject { ["is"] = failure.GetType().Name.ToLowerInvariant() };
                if (failure is OneShot.Failure.Limit limit)
                {
                    classification["until"] = limit.Until;
                    classification["weekly"] = limit.Weekly;
                }
                Equal(entry["out"], new JsonObject
                {
                    ["limits"] = Encode(attempt.Limits),
                    ["rejected"] = attempt.Rejected is { } rejected
                        ? new JsonObject { ["type"] = rejected.Type, ["resets_at"] = rejected.ResetsAt } : null,
                    ["status"] = attempt.Status,
                    ["overage"] = attempt.Overage,
                    ["result_text"] = attempt.ResultText,
                    ["has_result"] = attempt.ResultLine is not null,
                    ["is_error"] = attempt.IsError,
                    ["remote"] = Array(attempt.Remote, call => new JsonObject
                    {
                        ["id"] = call.Id, ["action"] = call.Action, ["trigger_id"] = call.TriggerID,
                        ["status"] = call.Status, ["body"] = call.Body,
                    }),
                    ["failure"] = classification,
                });
                break;
            case "reset_epoch":
                Equal(entry["out"], OneShot.ResetEpoch(Text(entry, "name"), Number(entry, "now")));
                break;
            default: throw new InvalidOperationException(group);
        }
    }

    private static WarmupEffective Effective(JsonObject entry)
    {
        var profile = new Profile("sample", "sample-profile", true);
        var config = new HopperConfig { Warmup = Decode<WarmupSettings>(entry["warmup"])! };
        return config.WarmupFor(profile);
    }

    private static Warmup.Learned Learned(JsonObject value) => Text(value, "is") switch
    {
        "learning" => new Warmup.Learned.Learning(Int(value, "have")),
        "learned" => new Warmup.Learned.Usual(Int(value, "minute"), Int(value, "k"), Int(value, "m"), Int(value, "lo"), Int(value, "hi")),
        "off" => new Warmup.Learned.Off(Int(value, "k"), Int(value, "m")),
        var kind => throw new InvalidOperationException(kind),
    };

    private static JsonNode ShowLearned(Warmup.Learned learned) => learned switch
    {
        Warmup.Learned.Learning l => new JsonObject { ["is"] = "learning", ["have"] = l.Have },
        Warmup.Learned.Off off => new JsonObject { ["is"] = "off", ["k"] = off.K, ["m"] = off.M },
        Warmup.Learned.Usual u => new JsonObject
        {
            ["is"] = "learned", ["minute"] = u.Minute, ["k"] = u.K, ["m"] = u.M, ["lo"] = u.Lo, ["hi"] = u.Hi,
        },
        _ => throw new InvalidOperationException(),
    };

    private static Warmup.WindowState Window(JsonObject value) => Text(value, "is") switch
    {
        "closed" => new Warmup.WindowState.Closed(),
        "open" => new Warmup.WindowState.Open(Number(value, "until")),
        "unknown" => new Warmup.WindowState.Unknown(Number(value, "until")),
        var kind => throw new InvalidOperationException(kind),
    };

    private static List<Warmup.Slot> Slots(JsonNode? value) => value!.AsArray().OfType<JsonObject>()
        .Select(slot => new Warmup.Slot(Number(slot, "send"), Number(slot, "start"))).ToList();

    internal static void WarmupCase(string group, JsonObject entry, TimeZoneInfo zone)
    {
        switch (group)
        {
            case "settings": Settings(entry); break;
            case "minutes":
                var minutes = Warmup.Minutes(Text(entry, "in"));
                Equal(entry["out"], minutes);
                Equal(entry["shown"], minutes is int minute ? Warmup.Hhmm(minute) : null);
                break;
            case "parse_days":
                List<int>? days = null;
                var refusal = Record.Exception(() => { days = Warmup.ParseDays(Text(entry, "in")); });
                if (refusal is not null) Assert.IsType<HopperException>(refusal);
                Equal(entry["out"], Array(days, value => value));
                Equal(entry["refused"], refusal?.Message);
                Equal(entry["list"], Warmup.DayList(days?.ToHashSet()));
                break;
            case "effective":
                var config = Decode<HopperConfig>(entry["config"])!;
                var e = config.WarmupFor(config.Profiles[0]);
                Equal(entry["out"], new JsonObject
                {
                    ["enabled"] = e.Enabled, ["mode"] = e.Mode, ["time"] = e.Time, ["days"] = Array(e.Days?.Order(), value => value),
                    ["lead"] = e.Lead, ["follow_resets"] = e.FollowResets, ["max_per_day"] = e.MaxPerDay, ["dry_run"] = e.DryRun,
                    ["keep_awake"] = e.KeepAwake, ["delivery"] = e.Delivery, ["scheduled_time"] = e.ScheduledTime,
                    ["scheduled_days"] = Array(e.ScheduledDays?.Order(), value => value),
                    ["follow_resets_when_scheduled"] = e.FollowResetsWhenScheduled, ["local"] = e.Local, ["cloud"] = e.Cloud,
                    ["follows"] = e.Follows,
                });
                Equal(entry["summary"], Warmup.Summary(e));
                Equal(entry["api_key_enabled"], config.WarmupFor(config.Profiles[1]).Enabled);
                Equal(entry["on"], config.WarmupOn);
                break;
            case "learn":
                var learned = Warmup.Learn(Values<double>(entry["starts"]), FileIO.Num(entry, "since"), Number(entry, "now"), zone);
                var shown = new JsonObject();
                foreach (var (day, knowledge) in learned) shown[day.ToString(CultureInfo.InvariantCulture)] = ShowLearned(knowledge);
                Equal(entry["out"], shown);
                Equal(entry["described"], Array(Warmup.Describe(learned, null), value => value));
                Equal(entry["described_with_time"], Array(Warmup.Describe(learned, 420), value => value));
                break;
            case "slots":
                var known = entry["learned"]!.AsObject().ToDictionary(
                    pair => int.Parse(pair.Key, CultureInfo.InvariantCulture), pair => Learned(pair.Value!.AsObject()));
                var (local, cloud) = Warmup.Slots(Effective(entry), known, Number(entry, "now"), zone);
                Assert.Equal(Slots(entry["local"]), local);
                Equal(entry["cloud"], Array(cloud, value => value));
                break;
            case "window_state":
                Assert.Equal(Window(entry["out"]!.AsObject()), Warmup.GetWindowState(Decode<ProfileLimits>(entry["limits"]),
                    Decode<WarmupState.Profile>(entry["state"])!, Number(entry, "now"), Number(entry, "slack")));
                break;
            case "decide":
                var f = entry["facts"]!.AsObject();
                var facts = new Warmup.Facts(Number(f, "now"))
                {
                    Paused = Bool(f, "paused"), Weekly = FileIO.Num(f, "weekly"), Park = Number(f, "park"),
                    Window = Window(f["window"]!.AsObject()), BusyHere = Bool(f, "busy_here"), Active = Bool(f, "active"),
                    State = Decode<WarmupState.Profile>(f["state"])!, Vacation = Bool(f, "vacation"),
                    Local = Slots(f["local"]), Cloud = Values<double>(f["cloud"]).ToList(), ClockZone = zone,
                };
                Equal(entry["out"], Warmup.Decide(Effective(entry), facts, Bool(entry, "gateway")) switch
                {
                    Warmup.Verdict.Send send => new JsonObject { ["do"] = "send", ["trigger"] = send.Trigger, ["why"] = send.Why },
                    Warmup.Verdict.Wait wait => new JsonObject { ["do"] = "wait", ["until"] = wait.Until, ["why"] = wait.Why },
                    Warmup.Verdict.Skip skip => new JsonObject { ["do"] = "skip", ["why"] = skip.Why },
                    _ => throw new InvalidOperationException(),
                });
                break;
            case "vacation":
                Equal(entry["out"], Warmup.Vacation(Decode<WarmupState.Profile>(entry["state"])!, FileIO.Num(entry, "last_prompt"), zone));
                break;
            case "self_check":
                var state = Decode<WarmupState.Profile>(entry["state"])!;
                Equal(entry["out"], Warmup.SelfCheck(ref state, Decode<ProfileLimits>(entry["limits"])));
                Equal(entry["state_after"], Encode(state));
                break;
            case "verify":
                var now = Number(entry, "now");
                var (record, detail) = Warmup.Verify(ReadAttempt(entry, now), new WarmupState.Send(now, "planned", "failed"), now, zone);
                Equal(entry["out"], Encode(record));
                Equal(entry["text"], detail);
                break;
            case "scheduled_check":
                Equal(entry["out"], Warmup.ScheduledCheck(Values<double>(entry["cloud"]), Decode<ProfileLimits>(entry["limits"]),
                    Number(entry, "now"), zone));
                break;
            default: throw new InvalidOperationException(group);
        }
    }

    internal static void CloudCase(string group, JsonObject entry)
    {
        switch (group)
        {
            case "settings": Settings(entry); break;
            case "cron":
                Equal(entry["out"], CloudJob.Cron(Int(entry, "minutes"), entry["days"] is { } days ? Values<int>(days) : null, Text(entry, "zone")));
                break;
            case "texts":
                CloudText(entry);
                break;
            case "trigger":
                var trigger = CloudJob.ParseTrigger(entry["in"]?.AsObject());
                Equal(entry["out"], trigger is null ? null : new JsonObject
                {
                    ["id"] = trigger.Id, ["name"] = trigger.Name, ["cron"] = trigger.Cron, ["enabled"] = trigger.Enabled,
                    ["next_run_at"] = trigger.NextRunAt,
                });
                break;
            case "unexpected":
                var attempt = new OneShot.Attempt
                {
                    Remote = entry["calls"]!.AsArray().OfType<JsonObject>()
                        .Select(call => new OneShot.Attempt.RemoteCall("x", Text(call, "action"), FileIO.Str(call, "trigger_id"))).ToList(),
                };
                var profile = new Profile(Text(entry, "profile"), "sample-profile", true);
                bool Expected(OneShot.Attempt.RemoteCall call) => call.Action == Text(entry, "asked_for");
                Equal(entry["out"], CloudJob.Unexpected(attempt, Expected));
                var refusal = Record.Exception(() => CloudJob.CheckUnexpected(attempt, profile, Expected));
                if (refusal is not null) Assert.IsType<HopperException>(refusal);
                Equal(entry["refused"], refusal?.Message);
                break;
            case "ok":
                Equal(entry["out"], CloudJob.Ok(new OneShot.Attempt.RemoteCall("x", "create", status: entry["status"]?.GetValue<int>())));
                break;
            case "why":
                Equal(entry["out"], CloudJob.Why(ReadAttempt(entry, 0)));
                break;
            default: throw new InvalidOperationException(group);
        }
    }

    private static void CloudText(JsonObject entry)
    {
        Profile Profile() => new(Text(entry, "profile"), "sample-profile", true);
        switch (Text(entry, "name"))
        {
            case "body":
                var body = CloudJob.CreateBody(Text(entry, "cron"));
                var data = JsonNode.Parse(body)!["job_config"]!["ccr"]!["events"]![0]!["data"]!;
                var id = data["uuid"]!.GetValue<string>();
                Assert.True(Guid.TryParseExact(id, "D", out var uuid));
                Assert.Equal(uuid.ToString("D"), id);
                Equal(entry["out"], FileIO.JsonObject(body.Replace(id, "@UUID@", StringComparison.Ordinal)));
                break;
            case "create":
                Equal(entry["out"], CloudJob.CreatePrompt(Profile(), Text(entry, "body")));
                break;
            case "intro of off":
                Equal(entry["out"], CloudJob.Intro(Profile(), "off"));
                break;
            case "address":
                Equal(entry["out"], CloudJob.Url(Text(entry, "id")));
                break;
            default: throw new InvalidOperationException(Text(entry, "name"));
        }
    }
}
