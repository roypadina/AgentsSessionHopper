namespace SessionHopper.Tests;

public class RealFoldersTests
{
    [Fact]
    public void OutsideWindowsTheRealFoldersAreRefused()
    {
        if (OperatingSystem.IsWindows()) return;
        var home = Environment.GetEnvironmentVariable("SESSIONHOPPER_HOME");
        var state = Environment.GetEnvironmentVariable("SESSIONHOPPER_STATE_DIR");
        try
        {
            void Set(string? h, string? s) { Environment.SetEnvironmentVariable("SESSIONHOPPER_HOME", h); Environment.SetEnvironmentVariable("SESSIONHOPPER_STATE_DIR", s); }
            var user = $"/Users/{Environment.UserName}";
            Set(null, null); Assert.NotNull(RealFolders.Refused());
            Set("/tmp/x/home", null); Assert.NotNull(RealFolders.Refused());
            Set(user, "/tmp/x/state"); Assert.NotNull(RealFolders.Refused());
            Set("/tmp/x/home", user + "/Library/Application Support/AgentsSessionHopper"); Assert.NotNull(RealFolders.Refused());
            Set("/tmp/x/home", "/tmp/x/state"); Assert.Null(RealFolders.Refused());
            Set("/nonexistent-home", "/private/var/folders/x/state"); Assert.Null(RealFolders.Refused());
            var link = Path.Combine(Directory.CreateTempSubdirectory("hopper-guard-").FullName, "home");
            Directory.CreateSymbolicLink(link, user);
            try { Set(link, "/tmp/x/state"); Assert.Equal(Directory.Exists(user), RealFolders.Refused() is not null); }
            finally { File.Delete(link); Directory.Delete(Path.GetDirectoryName(link)!); }
        }
        finally
        {
            Environment.SetEnvironmentVariable("SESSIONHOPPER_HOME", home);
            Environment.SetEnvironmentVariable("SESSIONHOPPER_STATE_DIR", state);
        }
    }
}
