using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Interop;

namespace SessionHopper.App;

internal sealed partial class DesktopMessages : IDisposable
{
    private const int PowerBroadcast = 0x218, SessionChange = 0x2B1, Hotkey = 0x312;
    private const int DisplayChange = 0x7E, SettingChange = 0x1A, DpiChange = 0x2E0;
    private const uint NoRepeat = 0x4000;
    private readonly HwndSource source;
    private readonly TextBlock announcements = new();
    private readonly int taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private readonly bool watchingSession;
    private int hotkeyId;
    private string shortcut = "";

    internal DesktopMessages()
    {
        // Broadcasts reach top-level windows, but not message-only windows.
        source = new HwndSource(new HwndSourceParameters("AgentsSessionHopper")
        {
            WindowStyle = unchecked((int)0x80000000),
            Width = 1,
            Height = 1,
        }) { RootVisual = announcements };
        source.AddHook(Message);
        watchingSession = WTSRegisterSessionNotification(source.Handle, 0);
    }

    internal event Action<SystemMoment>? Happened;
    internal event Action? ShortcutPressed;
    internal event Action<bool>? TaskbarChanged;

    internal bool SetShortcut(string text)
    {
        if (text == shortcut) return true;
        if (text.Length == 0)
        {
            ClearShortcut();
            return true;
        }

        var parts = text.Split('+');
        uint modifiers = 0;
        foreach (var part in parts[..^1])
        {
            var flag = part switch { "Alt" => 1u, "Ctrl" => 2u, "Shift" => 4u, "Win" => 8u, _ => 0u };
            if (flag == 0 || (modifiers & flag) != 0) return false;
            modifiers |= flag;
        }
        if ((modifiers & ~4u) == 0) return false;
        var name = parts[^1];
        if (name is [>= '0' and <= '9']) name = "D" + name;
        if (!Enum.TryParse<Key>(name, out var key) || !ValidKey(key)) return false;
        var vk = KeyInterop.VirtualKeyFromKey(key);

        // Keep the old shortcut if Windows refuses the new one.
        var nextId = hotkeyId == 1 ? 2 : 1;
        if (!RegisterHotKey(source.Handle, nextId, modifiers | NoRepeat, (uint)vk)) return false;
        ClearShortcut();
        (hotkeyId, shortcut) = (nextId, text);
        return true;
    }

    private static bool ValidKey(Key key) => key is >= Key.A and <= Key.Z or >= Key.F1 and <= Key.F24
        or >= Key.D0 and <= Key.D9 or >= Key.NumPad0 and <= Key.NumPad9
        or Key.Space or Key.Insert or Key.Delete or Key.Home or Key.End or Key.PageUp or Key.PageDown
        or Key.Left or Key.Up or Key.Right or Key.Down or Key.Pause;

    private void ClearShortcut()
    {
        if (hotkeyId != 0) UnregisterHotKey(source.Handle, hotkeyId);
        (hotkeyId, shortcut) = (0, "");
    }

    internal void Announce(string text)
    {
        if (!AutomationPeer.ListenerExists(AutomationEvents.Notification)) return;
        UIElementAutomationPeer.CreatePeerForElement(announcements)?.RaiseNotificationEvent(
            AutomationNotificationKind.Other, AutomationNotificationProcessing.ImportantMostRecent, text, "Alert");
    }

    private nint Message(nint window, int message, nint w, nint l, ref bool handled)
    {
        if (message == taskbarCreated)
            TaskbarChanged?.Invoke(true);
        switch (message)
        {
            case DisplayChange or SettingChange or DpiChange:
                TaskbarChanged?.Invoke(false);
                break;
            case Hotkey when w == hotkeyId:
                handled = true;
                ShortcutPressed?.Invoke();
                break;
            case PowerBroadcast:
                // The automatic resume arrives even if the user is away. Windows can then send another wake when they return.
                if (w == 4) Happened?.Invoke(SystemMoment.Sleep);
                if (w is 7 or 18) Happened?.Invoke(SystemMoment.Wake);
                break;
            case SessionChange when w is 7 or 8:
                Happened?.Invoke(w == 7 ? SystemMoment.Lock : SystemMoment.Unlock);
                break;
        }
        return 0;
    }

    public void Dispose()
    {
        ClearShortcut();
        if (watchingSession) WTSUnRegisterSessionNotification(source.Handle);
        source.Dispose();
    }

    [LibraryImport("user32.dll", EntryPoint = "RegisterWindowMessageW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegisterWindowMessage(string name);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RegisterHotKey(nint window, int id, uint modifiers, uint key);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnregisterHotKey(nint window, int id);

    [LibraryImport("wtsapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSRegisterSessionNotification(nint window, uint flags);

    [LibraryImport("wtsapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSUnRegisterSessionNotification(nint window);
}
