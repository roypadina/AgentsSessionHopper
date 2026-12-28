using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;
using WindowsKit;

namespace SessionHopper.App;

internal sealed partial class WindowsDesktop(string executable)
{
    private readonly WindowsKit.SignInStart start = new("AgentsSessionHopper", executable, Program.Background);

    private static bool RegistryError(Exception e) => e is IOException or UnauthorizedAccessException or System.Security.SecurityException;

    internal SignInStart SignInStart
    {
        get
        {
            try
            {
                return start.State switch
                {
                    SignInState.On => SignInStart.On,
                    SignInState.SwitchedOffInWindows => SignInStart.Blocked,
                    _ => SignInStart.Off,
                };
            }
            catch (Exception e) when (RegistryError(e))
            {
                return SignInStart.Off;
            }
        }
    }

    internal void SetSignInStart(bool on)
    {
        try
        {
            if (on) start.TurnOn();
            else start.TurnOff();
        }
        catch (Exception e) when (RegistryError(e))
        {
            throw new HopperException("Could not change whether AgentsSessionHopper opens at sign-in.");
        }
    }

    internal static void OpenSignInSettings() => Open("ms-settings:startupapps", "Could not open Startup Apps in Windows Settings.");

    internal static void OpenLink(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http" or "mailto"))
            throw new HopperException("Only HTTP, HTTPS and mailto links can be opened.");
        Open(uri.AbsoluteUri, "Could not open the link.");
    }

    private static void Open(string target, string problem)
    {
        try { using var started = Process.Start(new ProcessStartInfo { FileName = target, UseShellExecute = true }); }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or ArgumentException)
        {
            throw new HopperException(problem);
        }
    }

    internal static void ShowFile(string path)
    {
        // A shell item ID selects the file without passing its path through Explorer's command-line parser.
        const string problem = "Could not show the file in File Explorer.";
        var initialized = CoInitializeEx(0, 0);
        const int changedMode = unchecked((int)0x80010106);
        if (initialized < 0 && initialized != changedMode) throw new HopperException(problem);
        try
        {
            if (SHParseDisplayName(path, 0, out var item, 0, 0) < 0) throw new HopperException(problem);
            try
            {
                if (SHOpenFolderAndSelectItems(item, 0, 0, 0) < 0) throw new HopperException(problem);
            }
            finally { Marshal.FreeCoTaskMem(item); }
        }
        finally { if (initialized >= 0) CoUninitialize(); }
    }

    internal static void Copy(string text)
    {
        try { Clipboard.SetDataObject(text, copy: true); }
        catch (ExternalException) { throw new HopperException("Could not copy to the clipboard."); }
    }

    internal static void KeepAwake(bool on)
    {
        const uint continuous = 0x80000000, systemRequired = 1;
        if (SetThreadExecutionState(continuous | (on ? systemRequired : 0)) == 0)
            throw new HopperException("Could not change whether the PC stays awake.");
    }

    /// <summary>Windows shows <paramref name="why"/> to the user who signs out, for as long as the window is there.</summary>
    internal static void BlockSignOut(Window window, string why) => ShutdownBlockReasonCreate(new WindowInteropHelper(window).Handle, why);

    internal static double? ScreenRoom
    {
        get
        {
            if (!GetCursorPos(out var pointer)) return null;
            var monitor = MonitorFromPoint(pointer, 2);
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (monitor == 0 || !GetMonitorInfo(monitor, ref info)
                || GetDpiForMonitor(monitor, 0, out _, out var dpi) < 0 || dpi == 0) return null;
            return (info.Work.Bottom - info.Work.Top) * 96.0 / dpi;
        }
    }

    internal static int TrayIconSize
    {
        get
        {
            var taskbar = FindWindow("Shell_TrayWnd", null);
            var dpi = taskbar == 0 ? GetDpiForSystem() : GetDpiForWindow(taskbar);
            return Math.Max(16, GetSystemMetricsForDpi(49, dpi == 0 ? 96 : dpi));
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PixelPoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PixelRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public PixelRect Monitor, Work; public uint Flags; }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint flags);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHParseDisplayName(string path, nint binding, out nint item, uint mask, nint attributes);

    [LibraryImport("shell32.dll")]
    private static partial int SHOpenFolderAndSelectItems(nint folder, uint count, nint items, uint flags);

    [LibraryImport("kernel32.dll")]
    private static partial uint SetThreadExecutionState(uint flags);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShutdownBlockReasonCreate(nint window, string reason);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out PixelPoint point);

    [LibraryImport("user32.dll")]
    private static partial nint MonitorFromPoint(PixelPoint point, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    [LibraryImport("shcore.dll")]
    private static partial int GetDpiForMonitor(nint monitor, int kind, out uint x, out uint y);

    [LibraryImport("user32.dll", EntryPoint = "FindWindowW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindow(string className, string? title);

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(nint window);

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForSystem();

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetricsForDpi(int metric, uint dpi);
}
