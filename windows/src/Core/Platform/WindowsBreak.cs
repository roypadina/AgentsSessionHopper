using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using static SessionHopper.Platform.WindowsProcessNative;

namespace SessionHopper.Platform;

/// <summary>
/// Ctrl-Break for a hidden child. It has a console of its own, and only a process on that console can send it something. Leaving our own console for
/// it would lose the terminal (and close its window when nobody else is on it), so a second, short run of our own program does it.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsBreak
{
    private const string Variable = "SESSIONHOPPER_BREAK";
    private static readonly Lock Gate = new();

    /// <summary>
    /// Only a program that is known to answer such a run may be started for it: any other one would do its usual work instead. That is the command line
    /// program, whatever its file is called; a test program says so itself, after it has called <see cref="IfAsked"/> before anything else.
    /// </summary>
    internal static bool Answers { get; set; } = Assembly.GetEntryAssembly()?.GetName().Name == "sessionhopper";

    /// <summary>To the group that <paramref name="group"/> leads. The caller holds that process, so the id is still its own. False: it cannot be reached.</summary>
    internal static bool Send(int group)
    {
        lock (Gate)
        {
            int[] streams = [STD_INPUT_HANDLE, STD_OUTPUT_HANDLE, STD_ERROR_HANDLE];
            var ours = Array.ConvertAll(streams, GetStdHandle);
            // Works at once in a program without a console, as the tray app. While our own window closes the question would hang until it is gone.
            if (!WindowsLaunch.Ended && Attach(group) is var error and not ERROR_ACCESS_DENIED)
            {
                if (error != 0) return false;
                var sent = GenerateConsoleCtrlEvent(CTRL_BREAK_EVENT, (uint)group);
                FreeConsole();
                for (var i = 0; i < streams.Length; i++) SetStdHandle(streams[i], ours[i]);
                return sent;
            }
        }
        if (!Answers || Environment.ProcessPath is not { } self) return false;
        var env = new Dictionary<string, string>(HopperEnvironment.Current().Vars, StringComparer.OrdinalIgnoreCase) { [Variable] = group.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        try
        {
            // Also while our window closes: a hidden child does not hear of that.
            using var helper = WindowsLaunch.Start(self, [], env, null, DETACHED_PROCESS, default, [], evenAtTheEnd: true);
            return helper.Wait(5000) && helper.ExitCode == 0;
        }
        catch (HopperException) { return false; }
    }

    /// <summary>0, or the error. "Access denied" means that we have a console already.</summary>
    private static int Attach(int pid)
    {
        for (var i = 0; ; i++)
        {
            if (AttachConsole(pid)) return 0;
            var error = Marshal.GetLastPInvokeError();
            // One that was started this moment has no console yet.
            if (error == ERROR_ACCESS_DENIED || i == 50) return error;
            Thread.Sleep(20);
        }
    }

    /// <summary>
    /// The second run. It ends here, before the command line can look at its arguments: that needs this library, and this comes first.
    /// </summary>
#pragma warning disable CA2255 // meant for programs, and this library is only ever part of ours
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void IfAsked()
    {
        if (!OperatingSystem.IsWindows() || !int.TryParse(Environment.GetEnvironmentVariable(Variable), out var group)) return;
        Environment.Exit(Attach(group) == 0 && GenerateConsoleCtrlEvent(CTRL_BREAK_EVENT, (uint)group) ? 0 : 1);
    }
}
