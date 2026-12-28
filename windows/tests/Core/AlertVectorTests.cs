using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SessionHopper.Tests;

public sealed class AlertVectorTests
{
    internal static JsonObject Vectors() =>
        VectorTests.Read("alerts");

    public static TheoryData<string, string> Cases()
    {
        var data = new TheoryData<string, string>();
        foreach (var (group, cases) in Vectors())
        {
            if (group == "tell") continue;
            foreach (var row in cases!.AsArray()) data.Add(group, row!["name"]!.GetValue<string>());
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void TestAlerts(string group, string name)
    {
        var row = Find(group, name);
        switch (group)
        {
            case "settings":
                Assert.True(TimeZoneInfo.TryFindSystemTimeZoneById(row["time_zone"]!.GetValue<string>(), out _), name);
                Assert.Equal(row["language"]!.GetValue<string>(), CultureInfo.GetCultureInfo(row["language"]!.GetValue<string>()).Name);
                Assert.Equal(row["now"]!.GetValue<long>(), DateTimeOffset.FromUnixTimeSeconds(row["now"]!.GetValue<long>()).ToUnixTimeSeconds());
                break;
            case "effective":
            {
                var settings = Decode<AlertSettings>(row["alerts"]!);
                var result = settings.GetEffective(row["profile"]!.GetValue<string>(), Decode<AlertKind>(row["kind"]!));
                Equal(row["out"], new JsonObject { ["mac"] = result.Mac, ["ntfy"] = result.Ntfy, ["active_only"] = result.ActiveOnly }, name);
                break;
            }
            case "set":
            {
                var settings = Decode<AlertSettings>(row["alerts"]!);
                var change = row["set"]!.AsObject();
                settings.Set(row["profile"]!.GetValue<string>(), Decode<AlertKind>(row["kind"]!),
                    FileIO.Bool(change, "mac"), FileIO.Bool(change, "ntfy"), FileIO.Bool(change, "activeOnly"));
                Equal(row["out"], JsonSerializer.SerializeToNode(settings, CoreJson.Compact.AlertSettings), name);
                break;
            }
            case "topic_url":
            {
                var result = Alerts.SplitTopicURL(name);
                Equal(row["server"], (JsonNode?)result?.Server, name);
                Equal(row["topic"], (JsonNode?)result?.Topic, name);
                break;
            }
            case "valid_topic":
                Equal(row["out"], (JsonNode?)Alerts.ValidTopic(row["in"]!.GetValue<string>()), name);
                break;
            default:
                Assert.Fail($"Unhandled alerts vector group: {group} / {name}");
                break;
        }
    }

    internal static JsonObject Find(string group, string name) =>
        Vectors()[group]!.AsArray().Select(row => row!.AsObject()).Single(row => FileIO.Str(row, "name") == name);

    internal static T Decode<T>(JsonNode node) => node.Deserialize(CoreJson.Compact.TypeInfo<T>())!;

    internal static void Equal(JsonNode? expected, JsonNode? actual, string name) =>
        Assert.True(JsonNode.DeepEquals(expected, actual), $"{name}\nExpected: {expected?.ToJsonString()}\nActual: {actual?.ToJsonString()}");
}

public sealed class AlertVectorLaterTests
{
    public static TheoryData<string> Cases()
    {
        var data = new TheoryData<string>();
        foreach (var row in AlertVectorTests.Vectors()["tell"]!.AsArray()) data.Add(row!["name"]!.GetValue<string>());
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void TestAlertsTell(string name)
    {
        using var box = new AlertTestFolder();
        var paths = box.Env.Paths;
        var vector = AlertVectorTests.Find("tell", name);
        var settings = AlertVectorTests.Find("settings", "settings");
        var culture = CultureInfo.GetCultureInfo(settings["language"]!.GetValue<string>());
        var zone = TimeZoneInfo.FindSystemTimeZoneById(settings["time_zone"]!.GetValue<string>());
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = culture;
            foreach (var (relative, value) in vector["files"]!.AsObject())
            {
                var path = Path.Combine(box.Root, Path.Combine(relative.Split('/')));
                FileIO.Write(value!.GetValue<string>().Replace("@PID@", Environment.ProcessId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal), path);
            }

            var count = 0;
            var step = 0;
            foreach (var node in vector["calls"]!.AsArray())
            {
                var call = node!.AsObject();
                var label = $"{name} / call {++step}";
                var now = FileIO.Num(call, "now")!.Value;
                foreach (var (profile, value) in call["limits"]!.AsObject())
                    FileIO.Write(value!.ToJsonString(), paths.Limits(profile));
                if (call["event"] is { } trigger)
                    Alerts.Event(AlertVectorTests.Decode<HopperEvent>(trigger), box.Env, now);
                else
                    Alerts.Usage(FileIO.Str(call, "usage")!, box.Env, now);

                var alerts = Alerts.Read(paths);
                var actual = new JsonArray();
                foreach (var alert in alerts.Skip(count))
                {
                    Assert.Matches(@"\A[0-9]{8}-[0-9]{6}-[0-9a-f]{4}\z", alert.Id);
                    Assert.True(Spend.ParseDate(alert.Ts).HasValue, label);
                    actual.Add(JsonSerializer.SerializeToNode(alert with { Id = "@ID@", Ts = "@TS@" }, CoreJson.Compact.AlertRecord));
                }
                count = alerts.Count;
                var expected = call["new_alerts"]!.DeepClone().AsArray();
                foreach (var row in expected) AdjustClock(row!.AsObject(), call, now, zone, culture, label);
                AlertVectorTests.Equal(expected, actual, label + " alerts");
                AlertVectorTests.Equal(call["memory"], FileIO.JsonObject(FileIO.Read(paths.AlertMemory)), label + " memory");
            }
        }
        finally { CultureInfo.CurrentCulture = previousCulture; }
    }

    private static void AdjustClock(JsonObject alert, JsonObject call, double now, TimeZoneInfo zone, CultureInfo culture, string label)
    {
        var kind = FileIO.Str(alert, "kind");
        var profile = FileIO.Str(alert, "profile");
        var memory = FileIO.Obj(call, "memory");
        var key = kind switch
        {
            "switch" => $"switch|{profile}",
            "no-room" => "no-room",
            "paid" when FileIO.Str(FileIO.Obj(call, "event"), "type") == "extra" => $"paid|{profile}",
            "usage-warning" or "usage-critical" =>
                $"{kind}|{profile}|{(FileIO.Str(alert, "title")!.EndsWith("weekly limit", StringComparison.Ordinal) ? "7d" : "5h")}",
            _ => null
        };
        if (key is null) return;
        var next = FileIO.Obj(memory, key);
        var usage = kind is "usage-warning" or "usage-critical";
        if (FileIO.Num(next, usage ? "window" : "until") is not double at) return;

        // The vector records New York clock text. Only its clock changes in the runner's time zone.
        static string Clock(double epoch, double now, TimeZoneInfo zone, CultureInfo culture)
        {
            var time = TimeZoneInfo.ConvertTime(DateTimeOffset.UnixEpoch.AddSeconds(epoch), zone);
            var today = TimeZoneInfo.ConvertTime(DateTimeOffset.UnixEpoch.AddSeconds(now), zone);
            return time.ToString(time.Date == today.Date ? "HH:mm" : "ddd HH:mm", culture);
        }
        var body = FileIO.Str(alert, "body")!;
        var oldClock = Clock(at, now, zone, culture);
        Assert.Contains(oldClock, body, StringComparison.Ordinal);
        alert["body"] = body.Replace(oldClock, Clock(at, now, TimeZoneInfo.Local, culture), StringComparison.Ordinal);
    }
}
