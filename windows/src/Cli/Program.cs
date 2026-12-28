using SessionHopper;
using SessionHopper.Cli;
using SessionHopper.Platform;

if (RealFolders.Refused() is { } why)
{
    Console.Error.Write($"[sessionhopper] {why}\n");
    return 64;
}

if (Os.Processes is WindowsProcesses) OwnCode.Load();

return new CommandLine(HopperEnvironment.Current()).Run(args, Environment.GetCommandLineArgs()[0]);
