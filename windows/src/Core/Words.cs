using SessionHopper.Platform;

namespace SessionHopper;

public static class Words
{
    private static bool Windows => Os.Processes is WindowsProcesses;

    public static string ThisComputer => Windows ? "this PC" : "this Mac";
    public static string Computer => Windows ? "PC" : "Mac";
    public static string TheComputer => Windows ? "the PC" : "the Mac";
    public static string MenuBarApp => Windows ? "system tray app" : "menu-bar app";
    public static string MenuBar => Windows ? "system tray" : "menu bar";
    public static string MenuBarWindow => Windows ? "system tray window" : "menu-bar window";
    public static string Keychain => Windows ? "encrypted secret store" : "Keychain";
    public static string ReportABug => Windows ? "About → Report an issue" : "Report a Bug…";
    /// <summary>Our command as an agent types it. PowerShell has no such variable and Git Bash cuts its value at a space; there the name is in PATH.</summary>
    public static string Command => Windows ? "sessionhopper" : "$SESSIONHOPPER_BIN";
    public static string QuotedCommand => Windows ? Command : $"\"{Command}\"";
    public static string Terminal => Windows ? "Windows Terminal" : "Terminal";
}
