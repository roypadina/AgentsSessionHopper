using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PadinaDesign;
using static PadinaDesign.PD;

namespace SessionHopper.App.Screens;

/// <summary>What the welcome window shows.</summary>
internal static class WelcomeView
{
    internal static FrameworkElement Make(WelcomeModel model)
    {
        var support = Box(Fill(V(2,
            Text(model.SupportTitle, PDFont.Title, wrap: true),
            Text(model.SupportText, PDFont.Small, PDColor.SecondaryInk, wrap: true)),
            right: new Border { Child = SettingLines.Button(model.Support), VerticalAlignment = VerticalAlignment.Center }.Margin(12, 0, 0, 0)),
            PDColor.Window, PDRadius.Card, 12, 12, PDColor.Stroke);
        var icon = new Image { Source = PDLook.AppIcon, Width = 56, Height = 56, VerticalAlignment = VerticalAlignment.Top };
        var heading = Fill(V(4, Text(model.Title, PDFont.Sentence with { Size = 18 }, wrap: true).Heading(1),
            Text(model.Text, PDFont.Body, PDColor.SecondaryInk, wrap: true)), left: icon.Margin(0, 0, 12, 0));
        var body = V(16, heading, V(16, [.. model.Rows.Select(Row)]),
            SettingLines.Line(model.OpenAtSignIn, checkBox: true), support);
        var setup = new PDFlow(8, SettingLines.Button(model.SetUp));
        var done = SettingLines.Button(model.Close);
        KeyboardNavigation.SetTabIndex(setup, 0);
        KeyboardNavigation.SetTabIndex(done, 1);
        KeyboardNavigation.SetTabNavigation(setup, KeyboardNavigationMode.Local);
        KeyboardNavigation.SetTabNavigation(done, KeyboardNavigationMode.Local);

        var sheet = new PDSetupSheet("", "", body, [done], leading: setup);
        sheet.Children[0].Visibility = Visibility.Collapsed;
        SheetKeys(sheet, model.Close);
        return sheet;
    }

    private static FrameworkElement Row(WelcomeRow row) => Fill(
        V(2, Text(row.Title, PDFont.Title, wrap: true), Marked(row.Text, PDFont.Body, PDColor.SecondaryInk, wrap: true)),
        left: new PDSign(Look.Colour(Role.News), Look.Glyph(row.Symbol), 28).Margin(0, 0, 12, 0));

    internal static void SheetKeys(PDSetupSheet sheet, Press close)
    {
        // The sheet lays out its footer before its body, so set their keyboard order explicitly.
        KeyboardNavigation.SetTabNavigation(sheet.Children[^1], KeyboardNavigationMode.Local);
        KeyboardNavigation.SetTabIndex(sheet.Children[^1], 0);
        KeyboardNavigation.SetTabNavigation(sheet.Children[1], KeyboardNavigationMode.Local);
        KeyboardNavigation.SetTabIndex(sheet.Children[1], 1);
        sheet.KeyDown += (_, e) =>
        {
            if (!close.Enabled || e.Key is not (Key.Enter or Key.Escape) || Keyboard.Modifiers != ModifierKeys.None) return;
            e.Handled = true;
            _ = close.Run();
        };
    }
}
