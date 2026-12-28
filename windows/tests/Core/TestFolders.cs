namespace SessionHopper.Tests;

internal static class TestFolders
{
    /// <summary>
    /// Removes a folder without following links: a junction inside may point at something that must stay, and .NET's own recursive delete
    /// fails on one whose target is gone.
    /// </summary>
    internal static void Remove(string dir)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var e in new DirectoryInfo(dir).EnumerateFileSystemInfos())
        {
            if (e is DirectoryInfo d && !d.Attributes.HasFlag(FileAttributes.ReparsePoint)) { Remove(d.FullName); continue; }
            if (e.Attributes.HasFlag(FileAttributes.ReadOnly)) e.Attributes &= ~FileAttributes.ReadOnly;
            if (e is DirectoryInfo) Directory.Delete(e.FullName, false);
            else e.Delete();
        }
        Directory.Delete(dir, false);
    }
}

/// <summary>
/// How long a test waits for something that must happen. The limit only ends a test that hangs. GitHub's machines stand still for half a minute now
/// and then, so there every wait gets five times as long. A test that measures how fast something is does not use this.
/// </summary>
internal static class Patience
{
    internal static readonly int Factor = Environment.GetEnvironmentVariable("CI") == "true" ? 5 : 1;
    internal static double Of(double seconds) => seconds * Factor;
    internal static TimeSpan Span(double seconds) => TimeSpan.FromSeconds(Of(seconds));
}
