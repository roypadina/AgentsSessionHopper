namespace SessionHopper;

public static class UsageRefresh
{
    public const double MaxAge = 6 * 3600;
    internal const double Timeout = 60;

    public static List<Profile> Due(HopperConfig config, IReadOnlyDictionary<string, ProfileLimits> limits, double now,
        IReadOnlyDictionary<string, double>? tried = null) => config.Profiles.Where(profile =>
            !profile.IsGateway &&
            (!limits.TryGetValue(profile.Name, out var sample) || now - sample.SampledAt >= MaxAge) &&
            (tried is null || !tried.TryGetValue(profile.Name, out var last) || now - last >= MaxAge)).ToList();

    internal static readonly string[] Args =
    [
        "-p", "--model", "haiku", "--tools", "", "--strict-mcp-config", "--setting-sources", "",
        "--no-session-persistence", "--max-turns", "1", "--output-format", "stream-json", "--verbose",
    ];

    public static (List<string> Lines, bool Ok) Run(IReadOnlyList<Profile> profiles, HopperEnvironment env, Terminator stop)
    {
        if (Claude.Locate(env) is null) return (["claude not found on PATH"], false);
        var lines = new List<string>();
        var ok = true;
        foreach (var profile in profiles)
        {
            if (stop.Requested) break;
            if (profile.IsGateway)
            {
                lines.Add($"{profile.Name}: skipped (pay-per-use profile, no plan windows)");
                continue;
            }

            var attempt = Probe(profile, env, stop);
            var now = FileIO.Now();
            if (attempt.Limits is null && attempt.Rejected is null)
            {
                ok = false;
                var reason = OneShot.Classify(attempt, now) is OneShot.Failure.Login
                    ? "not logged in" : FormattableString.Invariant($"no usage in the reply (exit {attempt.Exit})");
                lines.Add($"{profile.Name}: {reason}");
            }
            else
                lines.Add($"{profile.Name}: {ProfileLimits.Label(LimitStore.Read(profile.Name, env.Paths), now)}");
        }
        return (lines, ok);
    }

    public static OneShot.Attempt Probe(Profile profile, HopperEnvironment env, Terminator stop)
    {
        if (Claude.Locate(env) is not { } claude)
            return new OneShot.Attempt { Exit = 127, Stderr = "claude not found on PATH" };

        var childEnv = LaunchPlan.ChildEnvironment(env.Vars, profile, "", env, userStatusCommand: null);
        var attempt = OneShot.RunAttempt(claude, Args, childEnv, new InputFeed("reply ok"u8.ToArray()),
            false, stop, Path.GetTempPath(), Timeout);
        var now = FileIO.Now();
        if (attempt.Limits is { } limits)
        {
            FileIO.Try(() => LimitStore.Write(limits, profile.Name, env.Paths));
            Alerts.Usage(profile.Name, env);
        }
        // Failure text alone could stamp an old sample as new.
        if (attempt.Rejected is not null)
            OneShot.MarkFull(profile, OneShot.Classify(attempt, now), attempt, env.Paths, now);
        return attempt;
    }
}
