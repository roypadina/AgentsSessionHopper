using System.Globalization;
using SessionHopper.Platform;

namespace SessionHopper;

/// <summary>
/// The terminal menu a launch shows when no profile has room: wait for a reset, force-start on one profile (held there, so it may bill extra
/// usage), or quit. Only on a terminal; scripts and agents keep the old behaviour.
/// </summary>
public static class LaunchMenu
{
    public abstract record Choice
    {
        private Choice() { }

        public sealed record Wait : Choice;
        public sealed record Quit : Choice;
        public sealed record Force(string Profile) : Choice;
    }

    /// <param name="profiles">With their usage label, or what using one costs ("pay per use").</param>
    /// <param name="waitLine">What waiting does; null = no reset is known.</param>
    public static List<string> Lines(IReadOnlyList<(string Name, string Usage)> profiles, string? waitLine)
    {
        List<string> lines = ["", "No profile has room. What now?"];
        if (waitLine is not null) lines.Add($"  w  {waitLine}  (default, Enter)");
        for (var i = 0; i < profiles.Count; i++)
            lines.Add(FormattableString.Invariant($"  {i + 1}  start on {profiles[i].Name} anyway and hold it there ({profiles[i].Usage})"));
        lines.Add("  q  quit, nothing starts");
        return lines;
    }

    /// <summary>One typed line as a choice; null = not understood. A number or a profile name forces that profile.</summary>
    public static Choice? Parse(string input, IReadOnlyList<string> profiles, bool canWait)
    {
        var text = input.Trim().ToLowerInvariant();
        if (canWait && text is ("" or "w" or "wait")) return new Choice.Wait();
        if (text is "q" or "quit") return new Choice.Quit();
        if (int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) && n >= 1 && n <= profiles.Count)
            return new Choice.Force(profiles[n - 1]);
        return profiles.FirstOrDefault(p => p.ToLowerInvariant() == text) is { } name ? new Choice.Force(name) : null;
    }

    /// <summary>Shown only when both ends are a person at a terminal, and not turned off with <c>SESSIONHOPPER_NO_MENU=1</c>.</summary>
    public static bool Interactive(IReadOnlyDictionary<string, string> env) =>
        Os.Processes.Terminal.InputIsTerminal && Os.Processes.Terminal.ErrorIsTerminal && string.IsNullOrEmpty(env.GetValueOrDefault("SESSIONHOPPER_NO_MENU"));

    /// <summary>A line typed so far, without blocking when <paramref name="block"/> is false. Null = nothing typed yet. End of input reads as "q".</summary>
    public static string? ReadLine(bool block) => Os.Processes.Terminal.ReadLine(block) ?? (block ? "q" : null);
}
