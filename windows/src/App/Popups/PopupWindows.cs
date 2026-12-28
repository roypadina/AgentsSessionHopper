using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using PadinaDesign;

namespace SessionHopper.App.Screens;

/// <summary>Shows what the queue says, for as long as the queue says so.</summary>
internal sealed partial class PopupWindows : IDisposable
{
    private const uint NoActivateOrReorder = 0x0010 | 0x0004;
    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    private readonly Dictionary<string, string> problems = new(StringComparer.Ordinal);
    private Window? window;
    private ScrollViewer? scroll;
    private DispatcherOperation? update;
    private nint monitor;
    private SinglePopup? single;
    private GroupPopup? group;
    private bool dirty, disposed;

    internal PopupWindows(PopupQueue queue)
    {
        Queue = queue;
        // The presenter has to hear about the first item even when there is no window yet.
        Queue.PropertyChanged += Changed;
        Schedule();
    }

    internal PopupQueue Queue { get; }

    private void Changed(object? sender, PropertyChangedEventArgs e) => Schedule();

    private void Schedule()
    {
        dispatcher.VerifyAccess();
        if (disposed || dispatcher.HasShutdownStarted || update is { Status: DispatcherOperationStatus.Pending }) return;
        update = dispatcher.InvokeAsync(Render, DispatcherPriority.Loaded);
    }

    private void Render()
    {
        var (nextSingle, nextGroup) = (Queue.Single, Queue.Group);
        if (nextSingle is null && nextGroup is null)
        {
            Close();
            return;
        }

        var newForm = single?.Key != nextSingle?.Key || (group is null) != (nextGroup is null);
        if (newForm) monitor = 0;
        if (window is null) MakeWindow();
        var current = window!;
        if (dirty || single != nextSingle || group != nextGroup)
        {
            var view = nextSingle is { } one
                ? PopupView.Make(one, role => _ = Press(one.Key, role), Problem(one), () => Queue.Activate(true))
                : PopupGroupView.Make(nextGroup!, Queue, (key, role) => _ = Press(key, role), problems);
            ReplaceContent(view, newForm);
            (single, group, dirty) = (nextSingle, nextGroup, false);
        }
        if (!Place(current))
        {
            current.Hide();
            Queue.Pointer(false);
            Queue.Activate(false);
            return;
        }
        if (current.IsVisible)
        {
            if (newForm && current.IsMouseOver) Queue.Pointer(true);
            return;
        }

        var opening = new DoubleAnimation(0, 1, TimeSpan.FromSeconds(PDLook.Motion ? PopupLayout.OpenSeconds : PopupLayout.OpenStill))
        {
            FillBehavior = FillBehavior.Stop,
        };
        current.BeginAnimation(UIElement.OpacityProperty, opening);
        current.Show();
    }

    private string? Problem(SinglePopup one) => problems.GetValueOrDefault(one.Key) is { } text && text == one.Content.Detail ? text : null;

    private async Task Press(string key, PopupRole role)
    {
        problems.Remove(key);
        if (await Queue.Press(key, role) is { Problem: { } problem } && !disposed)
        {
            problems[key] = problem;
            dirty = true;
            Schedule();
        }
    }

    private void ReplaceContent(FrameworkElement view, bool newForm)
    {
        var body = scroll!;
        var offset = newForm ? 0 : body.VerticalOffset;
        body.Content = view;
        body.ScrollToVerticalOffset(offset);
    }

    private void MakeWindow()
    {
        scroll = new ScrollViewer
        {
            Background = null, Focusable = false, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        var current = new Window
        {
            Title = PopupQueue.Source, Content = scroll, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.Manual, AllowsTransparency = true, Background = null,
            ShowActivated = false, ShowInTaskbar = false, Topmost = true, Focusable = false, UseLayoutRounding = true,
            FontFamily = PDFont.TextFamily, FontSize = PDFont.Body.Size,
        };
        window = current;
        current.SourceInitialized += (_, _) =>
        {
            const int extendedStyle = -20, noActivate = 0x08000000, toolWindow = 0x80;
            var handle = new WindowInteropHelper(current).Handle;
            _ = SetWindowLongW(handle, extendedStyle, GetWindowLongW(handle, extendedStyle) | noActivate | toolWindow);
            HwndSource.FromHwnd(handle)?.AddHook(WindowMessage);
        };
        current.PreviewGotKeyboardFocus += (_, e) => e.Handled = true;
        current.PreviewMouseLeftButtonDown += (_, _) => Queue.Activate(true);
        current.MouseEnter += (_, _) => Queue.Pointer(true);
        current.MouseLeave += (_, _) =>
        {
            Queue.Pointer(false);
            Queue.Activate(false);
        };
        current.Loaded += (_, _) => Schedule();
        current.DpiChanged += (_, _) => Schedule();
        current.Closed += (_, _) =>
        {
            (window, scroll, single, group, monitor) = (null, null, null, null, 0);
            Queue.Pointer(false);
            Queue.Activate(false);
        };
        new WindowInteropHelper(current).EnsureHandle();
    }

    private nint WindowMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int mouseActivate = 0x0021, settingChange = 0x001A, displayChange = 0x007E, enable = 0x000A;
        if (message == mouseActivate)
        {
            handled = true;
            return 3; // MA_NOACTIVATE still delivers the click.
        }
        // A sheet or question disables every window of the thread. A pop-up belongs to none of them and stays usable.
        if (message == enable && wParam == 0) _ = EnableWindow(hwnd, 1);
        if (message is settingChange or displayChange) Schedule();
        return 0;
    }

    private bool Place(Window current)
    {
        if (!WorkArea(monitor, out var work))
        {
            monitor = GetCursorPos(out var pointer) != 0 ? MonitorFromPoint(pointer, 2) : MonitorFromPoint(default, 1);
            if (!WorkArea(monitor, out work)) return false;
        }
        var handle = new WindowInteropHelper(current).Handle;
        if (!current.IsVisible)
        {
            // A hidden HWND has to be on the target monitor before Windows can give us its DPI.
            _ = SetWindowPos(handle, 0, work.Left, work.Top, 1, 1, NoActivateOrReorder);
        }
        var dpi = Math.Max(96u, GetDpiForWindow(handle));
        if (!PlaceAtDpi(handle, work, dpi)) return false;
        var actual = GetDpiForWindow(handle);
        return actual == 0 || actual == dpi || PlaceAtDpi(handle, work, actual);
    }

    private bool PlaceAtDpi(nint handle, ScreenRect work, uint dpi)
    {
        var scale = dpi / 96.0;
        var free = new PopupRect(0, 0, (work.Right - work.Left) / scale, (work.Bottom - work.Top) / scale);
        var (width, topOffset) = (PopupBlockLayout.Width, PopupLayout.Margin);
        if (single is { } one)
        {
            var target = PopupLayout.Place(one.Shape, one.Content, free);
            (width, topOffset) = (target.Width, target.Y);
        }
        var marginsFit = free.Height > 2 * PopupLayout.Margin;
        var top = marginsFit ? (int)Math.Ceiling(topOffset * scale) : 0;
        var bottom = marginsFit ? (int)Math.Floor(PopupLayout.Margin * scale) : 0;
        var pixelsWide = Math.Clamp((int)Math.Floor(width * scale), 1, work.Right - work.Left);
        var pixelsHigh = Math.Max(1, work.Bottom - work.Top - top - bottom);
        // The model picks the rows. WPF measures their height with the Windows fonts and controls.
        scroll!.Measure(new Size(pixelsWide / scale, pixelsHigh / scale));
        var height = Math.Clamp((int)Math.Ceiling(scroll.DesiredSize.Height * scale), 1, pixelsHigh);
        var left = work.Left + (work.Right - work.Left - pixelsWide) / 2;
        return SetWindowPos(handle, 0, left, work.Top + top, pixelsWide, height, NoActivateOrReorder) != 0;
    }

    private static bool WorkArea(nint screen, out ScreenRect work)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        var found = screen != 0 && GetMonitorInfoW(screen, ref info) != 0;
        work = info.Work;
        return found && work.Right > work.Left && work.Bottom > work.Top;
    }

    private void Close()
    {
        window?.Close();
        problems.Clear();
    }

    public void Dispose()
    {
        dispatcher.VerifyAccess();
        if (disposed) return;
        disposed = true;
        Queue.PropertyChanged -= Changed;
        update?.Abort();
        Close();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenPoint { internal int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenRect { internal int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { internal int Size; internal ScreenRect Bounds, Work; internal uint Flags; }

    [LibraryImport("user32.dll")] private static partial int GetCursorPos(out ScreenPoint point);
    [LibraryImport("user32.dll")] private static partial nint MonitorFromPoint(ScreenPoint point, uint flags);
    [LibraryImport("user32.dll")] private static partial int GetMonitorInfoW(nint screen, ref MonitorInfo info);
    [LibraryImport("user32.dll")] private static partial uint GetDpiForWindow(nint window);
    [LibraryImport("user32.dll")] private static partial int SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [LibraryImport("user32.dll")] private static partial int EnableWindow(nint window, int on);
    [LibraryImport("user32.dll")] private static partial int GetWindowLongW(nint window, int index);
    [LibraryImport("user32.dll")] private static partial int SetWindowLongW(nint window, int index, int value);
}
