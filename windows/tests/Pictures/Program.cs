using System.Windows;
using PadinaDesign;
using SessionHopper.App;

namespace Pictures;

/// <summary>One screen with invented data. <c>Height</c> 0: as high as its content. <c>Title</c>: draws a title bar over it.</summary>
internal sealed record Picture(string Name, Func<FrameworkElement> Make, double Width, double Height = 0, string? Title = null);

/// <summary>
/// Draws every screen of the app to PNG files, light and dark, without opening a window: <c>Pictures &lt;folder&gt; [part of a name …]</c>.
/// A screen adds a class with a static <c>All</c> to the list below.
/// </summary>
internal static class Program
{
    private static readonly IEnumerable<Picture> All =
        [.. PanelPictures.All, .. SettingsPictures.All, .. SettingsMorePictures.All, .. PopupPictures.All, .. WelcomePictures.All];

    [STAThread]
    private static int Main(string[] args)
    {
        var folder = Directory.CreateDirectory(args.Length > 0 ? args[0] : "pictures").FullName;
        Look.Start(new Application(), dark: false);
        var failed = PDContrast.Problems(Look.Accent).Count;
        foreach (var dark in new[] { false, true })
        {
            PDLook.Use(dark);
            foreach (var p in All.Where(p => args.Length < 2 || args.Skip(1).Any(p.Name.Contains)))
            {
                try { PDPicture.Save(p.Make(), Path.Combine(folder, $"{p.Name}-{(dark ? "dark" : "light")}.png"), p.Width, p.Height, title: p.Title, rounded: p.Height > 0); }
                catch (Exception e)
                {
                    failed++;
                    Console.WriteLine($"{p.Name}: {e}");
                }
            }
        }
        return failed;
    }
}
