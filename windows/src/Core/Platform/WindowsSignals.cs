using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using static SessionHopper.Platform.WindowsProcessNative;

namespace SessionHopper.Platform;

/// <summary>
/// Our own handler for what the console sends. Never the switch that ignores Ctrl-C: every child would inherit it.
/// Windows calls the handler on a thread of its own.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsSignals : ITerminalSignals
{
    /// <summary>Windows ends us 4.9 seconds after the event, and at once when the handler returns.</summary>
    private const int Grace = 4700;

    private readonly Action ending;
    private readonly HandlerRoutine handler;
    private readonly ManualResetEvent done = new(false), ran = new(false);
    private volatile int asked, runner;
    private volatile bool waiting;
    private volatile WindowsTerminalChild? child;

    internal WindowsSignals(Action ending)
    {
        this.ending = ending;
        handler = Handle;
        // Whoever started us may have switched Ctrl-C off; our children would inherit that too.
        SetConsoleCtrlHandler(0, 0);
        // Never freed: Windows may be inside it on another thread while we let go of it. There is one per process.
        GCHandle.Alloc(handler);
        if (!SetConsoleCtrlHandler(Marshal.GetFunctionPointerForDelegate(handler), 1)) throw new HopperException($"cannot watch the console: {LastError()}");
    }

    public bool Waiting { get => waiting; set => waiting = value; }
    public bool Interrupted { get; private set; }
    public ITerminalChild? Child { get => child; set => child = (WindowsTerminalChild?)value; }

    /// <summary>1 = dealt with; 0 = the next handler, in the end the system's own, which ends us.</summary>
    private int Handle(uint type)
    {
        if (type is CTRL_C_EVENT or CTRL_BREAK_EVENT)
        {
            // The second time means that the first one did not help.
            if (waiting) { Interrupted |= asked == 0; return End() ? 1 : 0; }
            // Ctrl-C does not reach a group of its own. Ctrl-Break from the keyboard does, and one in our group gets both.
            if (type == CTRL_C_EVENT && child is { Supervised: true } c) c.Terminate();
            return 1;
        }
        var clock = Stopwatch.StartNew();
        WindowsLaunch.NoMore();
        End();
        // It got the same event and is ending by itself. Then our own code has the rest of the time to clean up and leave.
        child?.Gone((uint)Math.Max(0, Grace - clock.ElapsedMilliseconds));
        done.WaitOne((int)Math.Max(0, Grace - clock.ElapsedMilliseconds));
        return 1;
    }

    /// <summary>False when it was run before.</summary>
    private bool End()
    {
        if (Interlocked.Exchange(ref asked, 1) != 0) return false;
        // An error thrown here would end us at once, and Claude Code with us before it could finish.
        try { runner = Environment.CurrentManagedThreadId; ending(); } catch (Exception) { }
        ran.Set();
        return true;
    }

    /// <summary>Whoever leaves the program now would cut off an <see cref="ending"/> that still cleans up on its own thread.</summary>
    public void Dispose()
    {
        if (asked != 0 && runner != Environment.CurrentManagedThreadId) ran.WaitOne(Grace);
        // First: Windows holds its list of handlers while one runs, so taking ours off it would wait for ours to give up.
        done.Set();
        SetConsoleCtrlHandler(Marshal.GetFunctionPointerForDelegate(handler), 0);
    }
}
