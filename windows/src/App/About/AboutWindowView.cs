using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PadinaDesign;

namespace SessionHopper.App.Screens;

/// <summary>What the About window shows.</summary>
internal static class AboutWindowView
{
    internal static FrameworkElement Make(AboutModel model)
    {
        var body = PD.V(12,
            new Image { Source = PDLook.AppIcon, Width = 96, Height = 96 },
            PD.V(2, Center(model.Name, PDFont.Sentence).Heading(1), Center(model.Version, PDFont.Body, PDColor.SecondaryInk)),
            Center(model.Text, PDFont.Body),
            PD.V(8, [Center(model.MadeBy, PDFont.Title).Heading(2), .. model.MadeByText.Select(t => Center(t, PDFont.Body))]),
            Buttons(model.Support, model.GitHub),
            CenterLink(model.ReportIssue),
            PD.Hairline(),
            PD.V(8, Center(model.HelpTitle, PDFont.Title).Heading(2), Center(model.HelpText, PDFont.Body, PDColor.SecondaryInk),
                Buttons(model.RequestFeature, model.Contribute)),
            Center(model.Disclaimer, PDFont.Caption, PDColor.SecondaryInk),
            Center(model.Copyright, PDFont.Caption, PDColor.SecondaryInk)).Margin(24, 24, 24, 24);
        body.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || Window.GetWindow(body) is not { } window) return;
            e.Handled = true;
            window.Close();
        };
        return body;
    }

    private static TextBlock Center(string text, PDFont font, string ink = PDColor.Ink)
    {
        var words = PD.Text(text, font, ink, wrap: true);
        words.TextAlignment = TextAlignment.Center;
        return words;
    }

    private static PDFlow Buttons(params Press[] presses) => new(8, [.. presses.Select(SettingLines.Button)])
    {
        HorizontalAlignment = HorizontalAlignment.Center,
    };

    private static FrameworkElement CenterLink(Press press)
    {
        var link = SettingLines.Link(press);
        link.HorizontalAlignment = HorizontalAlignment.Center;
        return link;
    }
}
