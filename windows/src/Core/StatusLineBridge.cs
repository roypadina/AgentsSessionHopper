using System.Globalization;
using System.Text.Json.Nodes;
using SessionHopper.Platform;

namespace SessionHopper;

public static class StatusLineBridge
{
    public const double ChainTimeout = 5;

    public static string Run(byte[] input, HopperEnvironment env, string? installedProfile)
    {
        var profile = env.Vars.GetValueOrDefault("SESSIONHOPPER_PROFILE") ?? installedProfile;
        var json = FileIO.JsonObject(input) ?? new JsonObject();
        var limits = ProfileLimits.FromStatusLine(json, FileIO.Now());
        if (profile is not null && limits is not null && LimitStore.Report(limits, profile, env.Paths))
            Alerts.Usage(profile, env);

        if (UserCommand(env, installedProfile) is { } command)
        {
            var (exe, args) = Os.Processes.UserShell(command, env.Vars);
            return Shell.Run(exe, args, ChainTimeout, input, env.Vars).Stdout;
        }

        var parts = new List<string> { profile ?? "sessionhopper" };
        if (limits?.FiveHour is { } five) parts.Add("5h " + Percent(five.UsedPercentage) + "%");
        if (limits?.SevenDay is { } week) parts.Add("7d " + Percent(week.UsedPercentage) + "%");
        return string.Join(" · ", parts) + "\n";
    }

    internal static string? UserCommand(HopperEnvironment env, string? installedProfile)
    {
        if (env.Vars.GetValueOrDefault("SESSIONHOPPER_USER_STATUSLINE") is { Length: > 0 } command) return command;
        if (env.Vars.ContainsKey("SESSIONHOPPER_PROFILE") || installedProfile is null) return null;
        var saved = FileIO.JsonObject(FileIO.Read(env.Paths.SavedStatusLine(installedProfile)));
        return FileIO.Str(saved, "command") is { Length: > 0 } value ? value : null;
    }

    public static JsonObject? EffectiveUserStatusLine(string cwd, Profile profile, StatePaths paths)
    {
        var candidates = new[]
        {
            Path.Combine(cwd, ".claude", "settings.local.json"),
            Path.Combine(cwd, ".claude", "settings.json"),
            Path.Combine(profile.Dir, "settings.json"),
        };
        foreach (var path in candidates)
        {
            if (FileIO.Obj(FileIO.JsonObject(FileIO.Read(path)), "statusLine") is not { } statusLine) continue;
            return IsOurs(FileIO.Str(statusLine, "command"), kind: "statusline")
                ? FileIO.JsonObject(FileIO.Read(paths.SavedStatusLine(profile.Name))) : statusLine;
        }
        return null;
    }

    internal static bool IsOurs(string? command, string kind) => command is not null
        && command.Contains("sessionhopper", StringComparison.Ordinal) && command.Contains(" " + kind, StringComparison.Ordinal);

    private static string Percent(double value) => Math.Round(value, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture);
}
