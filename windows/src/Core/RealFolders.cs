namespace SessionHopper;

/// <summary>
/// This engine is the Windows one. On a Mac or Linux it runs only so that the Swift integration tests can drive it, and there it
/// must never meet the real engine's data: both folders have to be named, and neither may be the user's own.
/// </summary>
public static class RealFolders
{
    /// <summary>Why this program must not run here, or null.</summary>
    public static string? Refused()
    {
        if (OperatingSystem.IsWindows()) return null;
        var home = Environment.GetEnvironmentVariable("SESSIONHOPPER_HOME");
        var state = Environment.GetEnvironmentVariable("SESSIONHOPPER_STATE_DIR");
        if (string.IsNullOrEmpty(home) || string.IsNullOrEmpty(state))
            return "this build runs outside Windows for tests only: set SESSIONHOPPER_HOME and SESSIONHOPPER_STATE_DIR to test folders";
        // HOME itself may be a test folder, so the account's own home is asked from the system as well.
        var real = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify);
        foreach (var user in new[] { real, $"/Users/{Environment.UserName}", $"/home/{Environment.UserName}" })
        {
            if (Same(home, user) && !IsTestFolder(user)) return "SESSIONHOPPER_HOME is your real home folder";
            if (Inside(state, Path.Combine(user, "Library")) || Inside(state, Path.Combine(user, ".local")))
                return "SESSIONHOPPER_STATE_DIR is the real app's folder";
        }
        return null;
    }

    /// <summary>Links followed: one that leads to the real home is the real home.</summary>
    private static string Full(string p) => Path.TrimEndingDirectorySeparator(Platform.Os.Files.Resolve(p));
    private static bool Same(string a, string b) => string.Equals(Full(a), Full(b), StringComparison.OrdinalIgnoreCase);
    private static bool Inside(string p, string folder) =>
        (Full(p) + "/").StartsWith(Full(folder) + "/", StringComparison.OrdinalIgnoreCase);
    private static bool IsTestFolder(string p) =>
        new[] { "/tmp", "/private/tmp", "/private/var/folders", "/var/folders" }.Any(t => Inside(p, t));
}
