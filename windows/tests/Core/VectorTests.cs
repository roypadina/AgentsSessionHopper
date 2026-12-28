using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SessionHopper.Tests;

[CollectionDefinition("Shared vector settings", DisableParallelization = true)]
public sealed class SharedVectorSettings;

[Collection("Shared vector settings")]
public sealed class VectorTests
{
    [Theory]
    [InlineData("policy")]
    [InlineData("limits")]
    [InlineData("config")]
    [InlineData("gateway")]
    [InlineData("guard")]
    [InlineData("alert_style")]
    [InlineData("limit_resets")]
    [InlineData("snapshot")]
    public void SharedVectors(string file) => Check(file, fileTests: false);

    /// <summary>What the Swift engine answers. On Windows with the words that <see cref="Words"/> has for a Mac's.</summary>
    internal static JsonObject Read(string file)
    {
        var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "vectors", file + ".json"));
        if (OperatingSystem.IsWindows())
            text = text.Replace("\\\"$SESSIONHOPPER_BIN\\\"", Words.QuotedCommand).Replace("$SESSIONHOPPER_BIN", Words.Command).Replace(@"Report a Bug\u2026", Words.ReportABug);
        return JsonNode.Parse(text)!.AsObject();
    }

    internal static void Check(string file, bool fileTests)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "vectors", file + ".json");
        if (!File.Exists(path)) Assert.Skip($"Vector file {file}.json is missing.");
        var groups = Read(file);
        using var settings = new VectorSettings(groups["settings"]![0]!.AsObject());
        var failures = new List<string>();
        foreach (var (group, entries) in groups)
        {
            if (group == "settings" || (file, group) is ("gateway", "store_key") or ("snapshot", "questions")) continue;
            foreach (var item in entries!.AsArray())
            {
                var entry = item!.AsObject();
                var needsFiles = (file, group) is ("guard", "file") or ("limit_resets", "read") or
                    ("snapshot", "load") or ("config", "round_trip") ||
                    (file, group) == ("config", "save") && NeedsWarmupOrFiles(entry);
                if (needsFiles != fileTests) continue;
                var name = $"{file}.json / {group} / {Str(entry, "name")}";
                try { Run(file, group, entry, settings.Zone); }
                catch (Exception error) { failures.Add($"{name}\n{error.Message}"); }
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n\n", failures));
    }

    private static bool NeedsWarmupOrFiles(JsonObject entry) =>
        entry["refused"] is null || Str(entry, "name").Contains("warm-up", StringComparison.Ordinal);

    private static void Run(string file, string group, JsonObject entry, TimeZoneInfo zone)
    {
        var now = FileIO.Num(entry, "now") ?? 0;
        switch (file, group)
        {
            case ("policy", "worlds"):
                Equal(entry, "out", World(entry, now, zone));
                break;
            case ("policy", "manual_filtered"):
                Equal(entry, "out", Names(Policy.ManualFiltered(Decode<List<Profile>>(entry["order"])!,
                    Decode<List<Profile>>(entry["asked"])!, Str(entry, "gateway_use"), FileIO.Str(entry, "keep"))));
                break;
            case ("limits", _):
                Limits(group, entry, now, zone);
                break;
            case ("config", _):
                Config(group, entry, now);
                break;
            case ("gateway", _):
                Gateways(group, entry, now);
                break;
            case ("guard", _):
                Guard(group, entry);
                break;
            case ("alert_style", _):
                Styles(group, entry);
                break;
            case ("limit_resets", "parse"):
                var grants = LimitResets.Parse(Encoding.UTF8.GetBytes(entry["body"]!.ToJsonString()));
                Equal(entry, "out", Array(grants.Select(grant => Obj(("label", grant.Label), ("left", grant.Left),
                    ("expires_at", grant.ExpiresAt), ("usable_now", grant.UsableNow)))));
                Equal(entry, "hint", LimitResets.Hint(grants, now));
                Equal(entry, "summary", LimitResets.Summary(grants, now, zone));
                break;
            case ("limit_resets", "read"):
                using (var sandbox = new ValuesSandbox())
                {
                    var profile = Decode<Profile>(entry["profile"])!;
                    var cache = LimitResets.File(profile.Dir, sandbox.Env.Home);
                    Equal(entry, "file", Path.GetRelativePath(sandbox.Env.Home, cache).Replace(Path.DirectorySeparatorChar, '/'));
                    if (entry["content"] is JsonNode content) FileIO.Write(content.ToJsonString(), cache);
                    Equal(entry, "grants", LimitResets.Read(profile, sandbox.Env.Home, now).Count);
                }
                break;
            case ("snapshot", "suggestion_plan"):
                var plan = Suggestion.PlanFor(Decode<Suggestion>(entry["old"]), Decode<Suggestion>(entry["new"]));
                Equal(entry, "out", plan switch
                {
                    Suggestion.Plan.Keep => Obj(("do", "keep")),
                    Suggestion.Plan.Remove => Obj(("do", "remove")),
                    Suggestion.Plan.Write write => Obj(("do", "write"), ("suggestion", Encode(write.Suggestion))),
                    _ => throw new InvalidOperationException(),
                });
                break;
            case ("snapshot", "load"):
                SessionSnapshot(entry);
                break;
            default:
                throw new InvalidOperationException($"Unknown vector group {group}.");
        }
    }

    private static void SessionSnapshot(JsonObject entry)
    {
        using var sandbox = new ValuesSandbox();
        foreach (var (name, content) in entry["files"]!.AsObject())
        {
            if (!name.StartsWith("state/sessions/", StringComparison.Ordinal)) continue;
            var text = content!.GetValue<string>().Replace("@PID@", Environment.ProcessId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
            FileIO.Write(text, Path.Combine(sandbox.Env.Paths.SessionsDir, Path.GetFileName(name)));
        }

        var sessions = Sessions.Live(sandbox.Env.Paths);
        var expected = entry["out"]!["sessions"]!.AsArray();
        Assert.Equal(expected.Count, sessions.Count);
        for (var i = 0; i < sessions.Count; i++)
        {
            var actual = Encode(sessions[i])!.AsObject();
            var wanted = expected[i]!.AsObject();
            if (FileIO.Str(wanted, "pendingSince") == "@NOW@")
            {
                Assert.NotNull(sessions[i].PendingSince);
                actual["pendingSince"] = "@NOW@";
            }
            if (FileIO.Str(wanted["record"]!.AsObject(), "pid") == "@PID@")
                actual["record"]!["pid"] = "@PID@";
            Assert.True(JsonNode.DeepEquals(wanted, actual), $"Expected {wanted}\nActual {actual}");
        }
    }

    private static JsonObject World(JsonObject entry, double now, TimeZoneInfo zone)
    {
        var config = Decode<HopperConfig>(entry["config"])!;
        var order = config.Profiles;
        var policy = new Policy(config, Decode<Dictionary<string, ProfileLimits>>(entry["limits"])!, now,
            Decode<Dictionary<string, double>>(entry["extra_spent"]), new HashSet<string>(Strings(entry["signed_out"]), StringComparer.Ordinal));
        var current = config.Profile(Str(entry, "current"))!;
        var decision = policy.Evaluate(current, order, Bool(entry, "held"));
        var profiles = new JsonObject();
        foreach (var profile in order)
        {
            var name = profile.Name;
            profiles[name] = Obj(("percent", policy.Percent(name)), ("paused", policy.Paused(name)),
                ("hold_note", policy.HoldNote(name, zone)), ("allows_extra", policy.AllowsExtra(profile)),
                ("extra_room", policy.ExtraRoom(profile)), ("on_extra", policy.OnExtra(profile)));
        }

        var next = policy.NextRoom(order);
        return Obj(("evaluate", DecisionValue(decision)), ("urgent", policy.IsUrgent(decision, current)),
            ("pick_fresh", SlotValue(policy.PickSlot(order))), ("pick_staying", SlotValue(policy.PickSlot(order, current: current.Name))),
            ("pick_leaving", SlotValue(policy.PickSlot(order, excluding: current.Name))), ("automatic", Names(policy.Automatic(order))),
            ("use_order", Array(policy.UseOrder(order).Select(pair =>
                Obj(("profile", pair.Slot.Name), ("extra", pair.Slot.Extra), ("priority", pair.Priority))))),
            ("slot_kind", policy.SlotKind(current)), ("better_than_current", Names(order.Where(profile => policy.IsBetter(profile.Name, current, order)))),
            ("next_room", next is { } room ? Obj(("profile", room.Profile.Name), ("at", room.At)) : null),
            ("skipped", Array(policy.Skipped(order, policy.Pick(order) ?? new Profile("?", "", true), zone).Select(text => JsonValue.Create(text)))),
            ("profiles", profiles));
    }

    private static JsonObject DecisionValue(Decision decision) => decision switch
    {
        Decision.None => Obj(("do", "none")),
        Decision.Suggest suggest => Obj(("do", "suggest"), ("to", suggest.To), ("percent", suggest.Percent)),
        Decision.AutoMove move => Obj(("do", "auto_move"), ("to", move.To), ("percent", move.Percent)),
        Decision.Park park => Obj(("do", "park"), ("percent", park.Percent)),
        _ => throw new InvalidOperationException(),
    };

    private static JsonObject? SlotValue(Slot? slot) =>
        slot is null ? null : Obj(("profile", slot.Name), ("extra", slot.Extra));

    private static void Limits(string group, JsonObject entry, double now, TimeZoneInfo zone)
    {
        var limits = Decode<ProfileLimits>(entry["limits"]);
        switch (group)
        {
            case "merge":
                Equal(entry, "out", Encode(Decode<ProfileLimits>(entry["report"])!.Merged(
                    Decode<ProfileLimits>(entry["stored"]), Decode<ProfileLimits>(entry["last"]), now)));
                break;
            case "from_status_line":
                Equal(entry, "out", Encode(ProfileLimits.FromStatusLine(entry["in"]!.AsObject(), now)));
                break;
            case "state":
                Equal(entry, "out", Obj(("label", ProfileLimits.Label(limits, now, zone)), ("note", limits?.Note(now, zone)),
                    ("percent", limits?.Percent(now)), ("blocking", limits?.Blocking(now)?.Name)));
                break;
            case "free_at":
                Equal(entry, "out", limits!.FreeAt(Num(entry, "limit"), now));
                break;
            case "reaches":
                Equal(entry, "out", limits!.Reaches(Num(entry, "limit"), now));
                break;
            case "reset_at":
                var at = Num(entry, "at");
                Equal(entry, "clock", ProfileLimits.Clock(at, now, zone));
                Equal(entry, "relative", ProfileLimits.Relative(at, now));
                Equal(entry, "out", ProfileLimits.ResetAt(at, now, zone));
                break;
            case "age":
                Equal(entry, "out", ProfileLimits.Age(Num(entry, "seconds")));
                break;
            default:
                throw new InvalidOperationException($"Unknown limits group {group}.");
        }
    }

    private static void Config(string group, JsonObject entry, double now)
    {
        var config = Decode<HopperConfig>(entry["config"]);
        switch (group)
        {
            case "decode":
                HopperConfig loaded;
                // Swift goes on with an empty config here; ours is an error (windows/PORTING.md).
                try { loaded = HopperConfig.Decode(FileIO.Str(entry, "file") is { } text ? Encoding.UTF8.GetBytes(text) : null); }
                catch (Exception e) when (HopperConfig.IsUndecodable(e)) { loaded = new(); }
                var encoded = Encode(loaded);
                Equal(entry, "out", encoded);
                Equal(entry, "defaults", JsonNode.DeepEquals(Encode(new HopperConfig()), encoded));
                break;
            case "round_trip":
                using (var sandbox = new ValuesSandbox())
                {
                    Decode<HopperConfig>(entry["in"])!.Save(sandbox.Env.Paths);
                    Equal(entry, "out", FileIO.JsonObject(FileIO.Read(sandbox.Env.Paths.Config)));
                    Equal(entry, "out", Encode(HopperConfig.Load(sandbox.Env.Paths)));
                }
                break;
            case "save":
                using (var sandbox = new ValuesSandbox())
                    Equal(entry, "refused", Refusal(() => config!.Save(sandbox.Env.Paths)));
                break;
            case "pause_end":
                Equal(entry, "out", Profile.PauseEnd(Str(entry, "in"), Decode<ProfileLimits>(entry["limits"]), now));
                break;
            case "order":
                JsonNode? order = null;
                Equal(entry, "refused", Refusal(() => order = Names(config!.Order(Strings(entry["prefer"]), Bool(entry, "only")))));
                Equal(entry, "out", order);
                break;
            case "label_clashes":
                Equal(entry, "out", config!.LabelClashes(Str(entry, "label"), Str(entry, "for")));
                break;
            case "display":
                var name = Str(entry, "name");
                Equal(entry, "out", config!.Display(name));
                Equal(entry, "park", config.Hard(name));
                Equal(entry, "suggest", config.Suggest(name));
                Equal(entry, "weekly_block", config.WeeklyBlock(name));
                break;
            default:
                throw new InvalidOperationException($"Unknown config group {group}.");
        }
    }

    private static void Gateways(string group, JsonObject entry, double now)
    {
        var profile = Decode<Profile>(entry["profile"]);
        switch (group)
        {
            case "environment":
                Equal(entry, "out", Encode(Gateway.Environment(profile!, Str(entry, "key"))));
                Equal(entry, "kind_name", Gateway.KindName(profile!));
                Equal(entry, "is_gateway", profile!.IsGateway);
                break;
            case "model_args":
                Equal(entry, "out", Encode(Gateway.ModelArgs(Strings(entry["args"]), profile!)));
                break;
            case "next_reset":
                Equal(entry, "out", Gateway.NextReset(new Profile("api", "api", true, resets: FileIO.Str(entry, "resets")), now));
                break;
            case "valid_url":
                Equal(entry, "out", Gateway.ValidURL(Str(entry, "in")));
                break;
            default:
                throw new InvalidOperationException($"Unknown gateway group {group}.");
        }
    }

    private static void Guard(string group, JsonObject entry)
    {
        switch (group)
        {
            case "decide":
                var facts = entry["facts"]!.AsObject();
                var decision = IdleGuard.Decide(new IdleGuard.Facts
                {
                    Enabled = Bool(facts, "enabled"), Phase = new GuardState.PhaseJson().Parse(Str(facts, "phase"))!.Value,
                    Busy = Bool(facts, "busy"), JobsOrCrons = Bool(facts, "jobs_or_crons"), MoveMachinery = Bool(facts, "move_machinery"),
                    Held = Bool(facts, "held"), UserStopped = Bool(facts, "user_stopped"), CostBlocked = Bool(facts, "cost_blocked"),
                    Idle = Num(facts, "idle"), Threshold = Num(facts, "threshold"), Nudges = (int)Num(facts, "nudges"),
                    MaxNudges = (int)Num(facts, "max_nudges"), Woke = Bool(facts, "woke"), WakeAge = FileIO.Num(facts, "wake_age"),
                    WokeAge = FileIO.Num(facts, "woke_age"), TakeWait = Num(facts, "take_wait"), WaiterAlive = Bool(facts, "waiter_alive"),
                    CanRelaunch = Bool(facts, "can_relaunch"), SpacingOK = Bool(facts, "spacing_ok"),
                });
                var name = decision.ToString();
                Equal(entry, "out", char.ToLowerInvariant(name[0]) + name[1..]);
                break;
            case "text":
                Equal(entry, "out", IdleGuard.Text((int)Num(entry, "check"), Num(entry, "idle_minutes")));
                break;
            case "jitter":
                Equal(entry, "out", IdleGuard.Jitter(Str(entry, "session"), Num(entry, "max")));
                break;
            case "jitter_max":
                Equal(entry, "out", IdleGuard.JitterMax(Num(entry, "idle")));
                break;
            case "clock":
                var clock = new IdleGuard.Clock();
                foreach (var step in entry["steps"]!.AsArray().OfType<JsonObject>())
                    Equal(step, "idle", clock.Idle(Num(step, "uptime"), Num(step, "wall"), Bool(step, "changed")));
                break;
            case "stamp":
                var stamp = new IdleGuard.Stamp();
                foreach (var step in entry["steps"]!.AsArray().OfType<JsonObject>())
                    Equal(step, "age", stamp.Age(Bool(step, "present"), Num(step, "uptime")));
                break;
            case "file":
                using (var sandbox = new ValuesSandbox())
                {
                    var files = sandbox.Env.Paths.Session("s");
                    FileIO.Write(Str(entry, "file"), files.Guard);
                    Equal(entry, "out", Encode(GuardStore.Read(files)));
                }
                break;
            default:
                throw new InvalidOperationException($"Unknown guard group {group}.");
        }
    }

    private static void Styles(string group, JsonObject entry)
    {
        var kinds = new AlertKindJson();
        var styles = new AlertStyleJson();
        switch (group)
        {
            case "kinds":
                var kind = kinds.Parse(Str(entry, "name"))!.Value;
                Equal(entry, "default_style", styles.RawValue(kind.DefaultStyle));
                Equal(entry, "label", kind.Label);
                Equal(entry, "priority", kind.Priority);
                Equal(entry, "for_api_key_profile", AlertKind.Kinds(true).Contains(kind));
                Equal(entry, "for_claude_profile", AlertKind.Kinds(false).Contains(kind));
                break;
            case "style":
                var config = new HopperConfig { AlertStyles = Decode<Dictionary<string, string>>(entry["alert_styles"])! };
                Equal(entry, "out", styles.RawValue(config.AlertStyle(Str(entry, "kind"))));
                break;
            case "for_question":
                Equal(entry, "out", kinds.RawValue(AlertKind.ForQuestion(Str(entry, "reason"), Bool(entry, "has_target"))));
                break;
            default:
                throw new InvalidOperationException($"Unknown alert styles group {group}.");
        }
    }

    private static string Str(JsonObject entry, string key) => FileIO.Str(entry, key) ?? throw new JsonException($"Missing {key}.");
    private static double Num(JsonObject entry, string key) => FileIO.Num(entry, key) ?? throw new JsonException($"Missing {key}.");
    private static bool Bool(JsonObject entry, string key) => FileIO.Bool(entry, key) ?? throw new JsonException($"Missing {key}.");
    private static List<string> Strings(JsonNode? value) => Decode<List<string>>(value) ?? throw new JsonException("Missing strings.");
    private static JsonArray Names(IEnumerable<Profile> profiles) => Array(profiles.Select(profile => JsonValue.Create(profile.Name)));
    private static JsonArray Array(IEnumerable<JsonNode?> items) => new(items.ToArray());
    private static JsonObject Obj(params (string Key, JsonNode? Value)[] items) =>
        new(items.Select(item => KeyValuePair.Create(item.Key, item.Value)));

    internal static T? Decode<T>(JsonNode? value) where T : class =>
        value?.Deserialize(CoreJson.Compact.TypeInfo<T>());

    internal static JsonNode? Encode<T>(T? value) where T : class =>
        value is null ? null : JsonSerializer.SerializeToNode(value, CoreJson.Compact.TypeInfo<T>());

    internal static string? Refusal(Action body)
    {
        try { body(); return null; }
        catch (HopperException error) { return error.Message; }
    }

    private static void Equal(JsonObject entry, string key, JsonNode? actual)
    {
        Assert.True(entry.TryGetPropertyValue(key, out var expected), $"Missing expected {key}.");
        Assert.True(JsonNode.DeepEquals(expected, actual),
            $"{key}: expected {expected?.ToJsonString() ?? "null"}, got {actual?.ToJsonString() ?? "null"}");
    }

    private sealed class VectorSettings : IDisposable
    {
        private readonly CultureInfo culture = CultureInfo.CurrentCulture;
        internal TimeZoneInfo Zone { get; }

        internal VectorSettings(JsonObject settings)
        {
            Zone = TimeZoneInfo.FindSystemTimeZoneById(Str(settings, "time_zone"));
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(Str(settings, "language"));
        }

        public void Dispose() => CultureInfo.CurrentCulture = culture;
    }
}

[Collection("Shared vector settings")]
public sealed class VectorFileTests
{
    [Theory]
    [InlineData("config")]
    [InlineData("guard")]
    [InlineData("limit_resets")]
    [InlineData("snapshot")]
    public void SharedFileVectors(string file) => VectorTests.Check(file, fileTests: true);
}

internal sealed class ValuesSandbox : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("hopper-values-").FullName;
    internal HopperEnvironment Env => new(Path.Combine(root, "home"), Path.Combine(root, "state"), Path.Combine(root, "hopper"));
    public void Dispose() => TestFolders.Remove(root);
}
