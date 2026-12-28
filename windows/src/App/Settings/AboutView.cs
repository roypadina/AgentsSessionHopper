using System.Windows;
using System.Windows.Controls;
using PadinaDesign;

namespace SessionHopper.App.Screens;

/// <summary>The About page of the Settings.</summary>
internal static class AboutView
{
    internal static UIElement Make(AboutPage model)
    {
        var buttons = new PDFlow(8, SettingLines.Button(model.About), SettingLines.Button(model.Welcome), SettingLines.Button(model.Support))
        {
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        var disclaimer = PD.Text(model.Disclaimer, PDFont.Caption, PDColor.SecondaryInk, wrap: true);
        disclaimer.TextAlignment = TextAlignment.Center;
        var body = PD.V(10,
            new Image { Source = PDLook.AppIcon, Width = 64, Height = 64 },
            PD.Text(model.Name, PDFont.Sentence).Heading(2),
            PD.Text(model.Version, PDFont.Caption, PDColor.SecondaryInk),
            buttons.Margin(0, 4, 0, 0), disclaimer.Margin(0, 8, 0, 0));
        foreach (var text in body.Children.OfType<TextBlock>()) text.TextAlignment = TextAlignment.Center;
        return new PDPane(new PDGroup("", new PDBlock(body.Margin(0, 16, 0, 16))));
    }
}
