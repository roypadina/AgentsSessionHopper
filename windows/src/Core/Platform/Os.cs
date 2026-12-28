namespace SessionHopper.Platform;

/// <summary>
/// The parts that differ between systems. The Windows ones are the product. The Unix ones exist for the parity run only: they let
/// the Swift integration tests drive this engine on a Mac, so they do what the Swift engine does there.
/// </summary>
internal static class Os
{
    internal static readonly IProcesses Processes = OperatingSystem.IsWindows() ? new WindowsProcesses() : new UnixProcesses();
    internal static readonly IFiles Files = OperatingSystem.IsWindows() ? new WindowsFiles() : new UnixFiles();
}
