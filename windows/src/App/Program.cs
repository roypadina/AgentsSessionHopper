using System.Windows;
using System.Windows.Threading;
using WindowsKit;

namespace SessionHopper.App;

internal static class Program
{
    private const string Quit = "--quit";
    internal const string Background = "--background";
    private const string Name = "AgentsSessionHopper";
    private static int reported;

    [STAThread]
    private static int Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception error) Report(error);
        };
        try { return Run(args); }
        catch (Exception error)
        {
            Report(error);
            return 1;
        }
    }

    private static int Run(string[] args)
    {
        if (RealFolders.Refused() is { } why) return Refuse(why);

        var dispatcher = Dispatcher.CurrentDispatcher;
        Desktop? desktop = null;
        var request = args is [Quit] ? Quit : args is [Background] ? Background : "";
        using var instance = SingleInstance.Claim(Name, request, text =>
        {
            if (text is "" or Quit)
                dispatcher.BeginInvoke(() =>
                {
                    if (text == Quit) desktop?.Quit();
                    else desktop?.StartedAgain();
                });
        });
        if (instance is null || request == Quit) return 0;

        var executable = Environment.ProcessPath!;
        var cli = Path.Combine(Path.GetDirectoryName(executable)!, "sessionhopper.exe");
        if (!File.Exists(cli)) return Refuse("AgentsSessionHopper needs sessionhopper.exe beside its own executable.");

        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        application.DispatcherUnhandledException += (_, e) =>
        {
            e.Handled = true;
            instance.StopTaking();
            Report(e.Exception);
            application.Shutdown(1);
        };

        Look.Start(application);
        var env = HopperEnvironment.Current(cli) with { SelfPath = cli };
        using (desktop = new Desktop(application, env, executable, request == Background, instance.StopTaking))
        {
            application.SessionEnding += (_, e) => e.Cancel = !desktop.SessionEnding();
            desktop.Start();
            return application.Run();
        }
    }

    private static int Refuse(string sentence)
    {
        MessageBox.Show(sentence, Name, MessageBoxButton.OK, MessageBoxImage.Error);
        return 1;
    }

    private static void Report(Exception error)
    {
        if (Interlocked.Exchange(ref reported, 1) != 0) return;
        var site = error.TargetSite;
        var place = site is null ? "" : $" in {site.DeclaringType?.Name}.{site.Name}";
        MessageBox.Show(error.GetType().Name + place, Name, MessageBoxButton.OK, MessageBoxImage.Error);
    }
}
