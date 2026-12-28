using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PadinaDesign;

namespace SessionHopper.App;

internal static class AppMenus
{
    internal static IReadOnlyList<PDMenuEntry?> Entries(IReadOnlyList<MenuEntry> items) =>
        items.Select(item => item.IsSeparator ? null : new PDMenuEntry(item.Title, item.Run, Key: item.Key ?? "",
            Enabled: item.Enabled, Items: item.Items is null ? null : Entries(item.Items))).ToArray();

    internal static ContextMenu Make(IReadOnlyList<MenuEntry> entries)
    {
        var menu = PDMenu.Make(Entries(entries));
        Prepare(menu, entries);
        return menu;
    }

    internal static void Prepare(ContextMenu menu, IReadOnlyList<MenuEntry> entries)
    {
        Decorate(menu.Items, entries);
        menu.PreviewKeyDown += (_, e) =>
        {
            if (Keyboard.Modifiers == ModifierKeys.None || !RunKey(entries, e)) return;
            menu.IsOpen = false;
            e.Handled = true;
        };
    }

    private static void Decorate(ItemCollection items, IReadOnlyList<MenuEntry> entries)
    {
        using var source = entries.Where(entry => !entry.IsSeparator).GetEnumerator();
        foreach (var item in items.OfType<MenuItem>())
        {
            if (!source.MoveNext()) return;
            var entry = source.Current;
            if (entry.Tip is { } tip)
            {
                item.Tip(tip).Named(entry.Title, tip);
                ToolTipService.SetShowOnDisabled(item, true);
            }
            if (item.Header is TextBlock title)
            {
                title.FlowDirection = PD.Direction(entry.Title);
                title.TextWrapping = TextWrapping.Wrap;
                title.MaxWidth = 380;
            }
            if (entry.Items is { } children) Decorate(item.Items, children);
        }
    }

    internal static bool RunKey(IEnumerable<MenuEntry> entries, KeyEventArgs args)
    {
        var converter = new KeyGestureConverter();
        foreach (var item in entries)
        {
            if (!item.Enabled || item.Key is not { } key || item.Run is not { } run) continue;
            // A comma splits a gesture from its display text in WPF's converter.
            var gesture = key == "Ctrl+," ? new KeyGesture(Key.OemComma, ModifierKeys.Control)
                : converter.ConvertFromInvariantString(key) as KeyGesture;
            if (gesture?.Matches(null, args) != true) continue;
            run();
            return true;
        }
        return false;
    }
}
