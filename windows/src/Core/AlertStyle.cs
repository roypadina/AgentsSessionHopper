using System.Text.Json.Serialization;

namespace SessionHopper;

[JsonConverter(typeof(AlertStyleJson))]
public enum AlertStyle { Hairline, Capsule, Island, Handoff }

internal sealed class AlertStyleJson : CoreJsonEnum<AlertStyle>
{
    internal override string RawValue(AlertStyle value) => value switch
    {
        AlertStyle.Hairline => "hairline",
        AlertStyle.Capsule => "capsule",
        AlertStyle.Island => "island",
        AlertStyle.Handoff => "handoff",
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };
}

public static partial class AlertKindExtensions
{
    extension(AlertKind kind)
    {
        public AlertStyle DefaultStyle => kind switch
        {
            AlertKind.Switched or AlertKind.UsageWarning or AlertKind.UsageCritical or AlertKind.NoRoom => AlertStyle.Handoff,
            AlertKind.Warmup => AlertStyle.Island,
            _ => AlertStyle.Capsule,
        };

        public static AlertKind ForQuestion(string reason, bool hasTarget) => !hasTarget ? AlertKind.NoRoom
            : reason is "limit" or "login" ? AlertKind.UsageCritical : AlertKind.UsageWarning;
    }
}

public sealed partial record HopperConfig
{
    public AlertStyle AlertStyle(string kind)
    {
        var kinds = new AlertKindJson();
        var alert = kinds.Parse(kind) ?? AlertKind.Switched;
        return new AlertStyleJson().Parse(AlertStyles.GetValueOrDefault(kinds.RawValue(alert))) ?? alert.DefaultStyle;
    }
}

public sealed partial record SessionRecord
{
    public SessionRecord(string session, string profile, string cwd) : this(session, session, 0, 0, profile, cwd, "") { }
}

public sealed partial record LiveSession
{
    public LiveSession(SessionRecord record, bool busy) : this(record, busy, false) { }
}

public sealed partial record Suggestion
{
    public Suggestion(string from, string? to, double? percent, string reason, string? detail)
        : this(from, to, percent, reason, false, detail) { }
}

public sealed partial record AlertRecord
{
    public AlertRecord(string kind, string profile, string title, string body, string? to = null)
        : this("sample", "", kind, profile, title, body, true, false, to) { }
}
