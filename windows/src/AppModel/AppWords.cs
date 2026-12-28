using System.Globalization;
using SessionHopper.Platform;

namespace SessionHopper.App;

/// <summary>The words about the system that only the app needs; the others are in <see cref="Words"/>.</summary>
internal static class AppWords
{
    internal const string App = "AgentsSessionHopper";

    private static bool Windows => Os.Processes is WindowsProcesses;

    internal static string System => Windows ? "Windows" : "macOS";
    internal static string OpenAtSignIn => Windows ? "Open at sign-in" : "Open at Login";
    internal static string ShowFile => Windows ? "Show in File Explorer" : "Reveal in Finder";
    internal static string Modifiers => Windows ? "Ctrl, Alt or Win" : "⌘, ⌃ or ⌥";
    internal static string Tools => Windows ? "Mac and Windows tools" : "Mac tools";
    internal static string Return => Windows ? "Enter" : "Return";
    internal static string TrayTitle => Windows ? "System Tray" : "Menu Bar";

    /// <summary>"88%", or "–" when nothing is known.</summary>
    internal static string Percent(double? value) => value is double v ? $"{Whole(v)}%" : "–";

    internal static string Whole(double value) => ((int)Math.Round(value, MidpointRounding.AwayFromZero)).ToString(CultureInfo.InvariantCulture);

    /// <summary>"2026-10-23T14:02:11+03:00" becomes "14:02" (today) or "Oct 23 14:02".</summary>
    internal static string EventTime(string iso, double now)
    {
        string[] formats = ["yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:sszzz"];
        if (!DateTimeOffset.TryParseExact(iso, formats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)) return iso;
        var local = time.ToLocalTime();
        return local.ToString(local.Date == Local(now).Date ? "HH':'mm" : "MMM d HH':'mm", CultureInfo.CurrentCulture);
    }

    internal static DateTimeOffset Local(double epoch) => DateTimeOffset.UnixEpoch.AddSeconds(epoch).ToLocalTime();
}
