using System.Text.Json.Serialization;

namespace SessionHopper;

public sealed record HopperSnapshot
{
    [JsonRequired]
    public HopperConfig Config { get; set; }
    [JsonRequired]
    public Dictionary<string, ProfileLimits> Limits { get; set; }
    [JsonRequired]
    public List<LiveSession> Sessions { get; set; }
    [JsonRequired]
    public List<HopperEvent> Events { get; set; }
    [JsonRequired]
    public double Now { get; set; }
    [JsonConverter(typeof(CoreJsonDefaults.EmptyNames))]
    public Dictionary<string, string> Emails { get; set; }
    [JsonConverter(typeof(CoreJsonDefaults.EmptyNames))]
    public Dictionary<string, string> Names { get; set; }
    [JsonConverter(typeof(CoreJsonDefaults.EmptyStrings))]
    public List<string> SignedOut { get; set; }

    public HopperSnapshot(HopperConfig config, Dictionary<string, ProfileLimits> limits, List<LiveSession> sessions,
        List<HopperEvent> events, double now, Dictionary<string, string>? emails = null, Dictionary<string, string>? names = null,
        List<string>? signedOut = null)
    {
        Config = config;
        Limits = limits;
        Sessions = sessions;
        Events = events;
        Now = now;
        Emails = emails ?? new(StringComparer.Ordinal);
        Names = names ?? new(StringComparer.Ordinal);
        SignedOut = signedOut ?? [];
    }

    public static HopperSnapshot Load(StatePaths paths, string home, int events = 5)
    {
        // The app looks every two seconds for days: .NET would keep the time zone the PC had at its start.
        TimeZoneInfo.ClearCachedData();
        var config = HopperConfig.Load(paths);
        var emails = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var profile in config.Profiles)
            if (!emails.ContainsKey(profile.Name) && Profiles.Email(profile, home) is { } email)
                emails.Add(profile.Name, email);

        var sessions = SessionHopper.Sessions.Live(paths);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var projects = Profiles.ProjectsDir(config, home);
        foreach (var session in sessions)
        {
            // After /clear, the conversation id differs from the supervisor's session id.
            var id = FileIO.ReadString(paths.Session(session.Record.Session).Current) ?? session.Record.Resume;
            if (Transcripts.CachedTitle(id, projects) is { } title) names[session.Record.Session] = title;
        }
        return new HopperSnapshot(config, LimitStore.All(config, paths), sessions, EventLog.Read(paths, last: events),
            FileIO.Now(), emails, names, [.. LoginStore.All(config, paths).Order(StringComparer.Ordinal)]);
    }
    public List<LiveSession> SessionsOn(string profile) => Sessions.FindAll(session => session.Record.Profile == profile);
    public double? Percent(string profile) => Limits.GetValueOrDefault(profile)?.Percent(Now);
    [JsonIgnore]
    public double? WorstLivePercent => Sessions.Select(session => session.Record.Profile)
        .Distinct(StringComparer.Ordinal).Select(Percent).Max();
    [JsonIgnore]
    public List<LiveSession> NeedsAttention => Sessions.FindAll(session => session.Suggestion is { Dismissed: false } && session.Pending is null);
    [JsonIgnore]
    public List<SuggestionGroup> AttentionGroups
    {
        get
        {
            var groups = new List<SuggestionGroup>();
            foreach (var session in NeedsAttention)
            {
                var suggestion = session.Suggestion!;
                var key = SuggestionGroup.Key(suggestion);
                var group = groups.Find(group => group.Id == key);
                if (group is null)
                {
                    groups.Add(new SuggestionGroup(suggestion with { }, [session]));
                    continue;
                }
                group.Sessions.Add(session);
                if ((suggestion.Percent ?? 0) > (group.Suggestion.Percent ?? 0))
                    group.Suggestion.Percent = suggestion.Percent;
            }
            return groups;
        }
    }
}

public sealed record SuggestionGroup
{
    public Suggestion Suggestion { get; set; }
    public List<LiveSession> Sessions { get; set; }
    public string Id => Key(Suggestion);

    public static string Key(Suggestion suggestion) => $"{suggestion.From}|{suggestion.Reason}|{suggestion.To ?? "-"}";

    public SuggestionGroup(Suggestion suggestion, List<LiveSession> sessions)
    {
        Suggestion = suggestion;
        Sessions = sessions;
    }
}

public static class HopperInfo
{
    public const string Version = "1.33.0";
    public const string Repo = "https://github.com/roypadina/AgentsSessionHopper";
    public const string KoFi = "https://ko-fi.com/roypadina";
    public const string Disclaimer = "AgentsSessionHopper is an independent open-source tool. It is not made by, affiliated with, or endorsed by Anthropic. Claude and Claude Code are trademarks of Anthropic, PBC.";
}
