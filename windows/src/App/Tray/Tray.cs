using System.ComponentModel;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using PadinaDesign;

namespace SessionHopper.App;

internal sealed class Tray : IDisposable
{
    private readonly TrayModel model;
    private readonly PDTray tray;
    private readonly DispatcherTimer startupRetry;
    private System.Drawing.Icon icon;
    private TrayIcon state;
    private int size;
    private bool disposed;

    internal Tray(TrayModel model)
    {
        this.model = model;
        state = model.Icon;
        size = WindowsDesktop.TrayIconSize;
        icon = TrayArtwork.Icon(state, size);
        tray = new PDTray(icon, model.Click, Menu) { Tip = model.Tip };
        model.PropertyChanged += Changed;
        PDLook.Changed += ThemeChanged;

        startupRetry = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        startupRetry.Tick += (_, _) =>
        {
            startupRetry.Stop();
            TaskbarChanged(recreated: true);
        };
        startupRetry.Start();
    }

    internal void PanelClosed() => tray.PanelClosed = DateTime.UtcNow;

    private IEnumerable<PDMenuEntry?> Menu()
    {
        var entries = model.Menu();
        // PDTray creates and focuses the menu after this callback returns.
        Dispatcher.CurrentDispatcher.BeginInvoke(() =>
        {
            if (disposed) return;
            var focus = Keyboard.FocusedElement;
            while (focus is MenuItem item) focus = ItemsControl.ItemsControlFromItemContainer(item);
            if (focus is not ContextMenu { IsOpen: true } menu) return;
            var titles = menu.Items.OfType<MenuItem>().Select(item => (item.Header as TextBlock)?.Text);
            if (titles.SequenceEqual(entries.Where(entry => !entry.IsSeparator).Select(entry => entry.Title)))
                AppMenus.Prepare(menu, entries);
        }, DispatcherPriority.Input);
        return AppMenus.Entries(entries);
    }

    internal void TaskbarChanged(bool recreated)
    {
        if (disposed) return;
        var nextSize = WindowsDesktop.TrayIconSize;
        if (size != nextSize) Paint(nextSize);
        if (recreated) tray.ShowAgain();
    }

    private void Changed(object? sender, PropertyChangedEventArgs args)
    {
        tray.Tip = model.Tip;
        if (model.Icon != state) Paint(size);
    }

    private void ThemeChanged() => Paint(size);

    private void Paint(int pixels)
    {
        var next = TrayArtwork.Icon(model.Icon, pixels);
        tray.Icon = next;
        icon.Dispose();
        (icon, state, size) = (next, model.Icon, pixels);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        startupRetry.Stop();
        model.PropertyChanged -= Changed;
        PDLook.Changed -= ThemeChanged;
        tray.Dispose();
        icon.Dispose();
    }
}
