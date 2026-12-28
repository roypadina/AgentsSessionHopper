using System.Globalization;
using SessionHopper.Platform;

namespace SessionHopper;

/// <summary>How much memory a process holds, to notice a leak: a supervisor stays at the same size for days.</summary>
public static class Footprint
{
    /// <summary>
    /// Past this a supervisor says so once ("High memory use" alert) and <c>doctor</c> warns. Far above anything a healthy one reaches.
    /// <c>SESSIONHOPPER_MEMORY_LIMIT_MB</c> is a test knob.
    /// </summary>
    public const double LimitMB = 500;

    /// <summary>
    /// Bytes the process holds as its own. Not what is in memory right now: leaked pages are never touched again, so they are moved out, and a
    /// process holding 10 GB can show 35 MB. Null: no such process, or not ours to read.
    /// </summary>
    public static ulong? Bytes(int? pid = null) => Os.Processes.Footprint(pid);

    /// <summary>"38 MB", "7.8 GB".</summary>
    public static string Text(ulong bytes)
    {
        var mb = bytes / 1_048_576.0;
        return mb < 1000
            ? string.Create(CultureInfo.InvariantCulture, $"{Math.Round(mb, MidpointRounding.AwayFromZero)} MB")
            // C rounds a half to the even digit, .NET's own format away from zero.
            : string.Create(CultureInfo.InvariantCulture, $"{Math.Round(mb / 1024, 1, MidpointRounding.ToEven):F1} GB");
    }
}
