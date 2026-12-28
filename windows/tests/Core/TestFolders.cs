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
