using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using static SessionHopper.Platform.WindowsProcessNative;

namespace SessionHopper.Platform;

/// <summary>The program that has our terminal. <paramref name="jobs"/>: the outer and the inner one of a supervised child, which also has its own process group.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsTerminalChild(WindowsProcess process, SafeFileHandle[] jobs, ConsoleState before) : ITerminalChild
{
    /// <summary>As after SIGKILL and SIGTERM on Unix.</summary>
    internal const int Killed = 128 + 9, Ended = 128 + 15, Interrupted = 128 + 2;

    private readonly Lock gate = new();
    private int? code;
    private bool asked, forced;

    public int Pid => process.Pid;
    public long? StartTime => process.StartTime;
    internal bool Supervised => jobs.Length > 0;

    /// <summary>Only looks: collecting it stays with whoever started it.</summary>
    internal bool Gone(uint milliseconds) => process.Wait(milliseconds);

    public int? Reap(bool block)
    {
        // Outside the lock, or nobody could end it while we wait.
        if (!process.Wait(block ? INFINITE : 0)) return null;
        lock (gate)
        {
            if (code != null) return code;
            before.Restore(forced);
            code = process.ExitCode switch
            {
                // It had no handler of its own yet, and the system ended it for the event.
                STATUS_CONTROL_C_EXIT => asked ? Ended : Interrupted,
                var c => c,
            };
            foreach (var job in jobs) job.Dispose();
            return code;
        }
    }

    public void Terminate()
    {
        lock (gate)
        {
            // We hold the process, so its id cannot be another group's by now.
            if (code != null || process.HasExited) return;
            asked = true;
            if (Supervised && GenerateConsoleCtrlEvent(CTRL_BREAK_EVENT, (uint)process.Pid)) return;
        }
        // No console, or a child in our own group: there is no way to ask it, and waiting for it would be for nothing.
        Kill();
    }

    public void Kill()
    {
        lock (gate)
        {
            if (code != null) return;
            var running = !process.HasExited;
            // The commands of Claude Code run on hidden consoles of their own. Left alone they would go on beside the resumed session.
            var ended = Supervised ? TerminateJobObject(jobs[0], Killed) : running && TerminateProcess(process.Handle, Killed);
            forced |= running && ended;
        }
        // It is gone a moment after the call. One that hangs in a driver must not hang us.
        process.Wait(5000);
    }
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsHiddenChild(WindowsProcess process, SafeFileHandle job, SafeFileHandle input, SafeFileHandle output, SafeFileHandle error) : IHiddenChild
{
    private bool asked;

    public int Pid => process.Pid;
    public Stream Input { get; } = new FileStream(input, FileAccess.Write, 0);
    public Stream Output { get; } = new FileStream(output, FileAccess.Read, 0);
    public Stream Error { get; } = new FileStream(error, FileAccess.Read, 0);
    public bool HasExited => process.HasExited;

    public int? Wait(TimeSpan? timeout = null)
    {
        var milliseconds = timeout is { } t ? (uint)Math.Clamp(t.TotalMilliseconds, 0, INFINITE - 1) : INFINITE;
        if (!process.Wait(milliseconds)) return null;
        return process.ExitCode is var code && code == STATUS_CONTROL_C_EXIT ? asked ? WindowsTerminalChild.Ended : WindowsTerminalChild.Interrupted : code;
    }

    public void Terminate()
    {
        if (process.HasExited) return;
        asked = true;
        // The end of its input is all that is left to tell it by.
        if (!WindowsBreak.Send(process.Pid)) CloseInput();
    }

    private void CloseInput()
    {
        try { Input.Dispose(); }
        catch (IOException) { }   // it stopped reading before we stopped writing
    }

    public void Kill()
    {
        // False: the job is closed already, or empty.
        TerminateJobObject(job, WindowsTerminalChild.Killed);
        process.Wait(5000);
    }

    /// <summary>Closing the job ends whatever is left of the tree.</summary>
    public void Dispose()
    {
        job.Dispose();
        CloseInput();
        Output.Dispose();
        Error.Dispose();
        process.Dispose();
    }
}
