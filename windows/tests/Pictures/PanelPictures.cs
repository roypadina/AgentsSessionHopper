using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SessionHopper;
using SessionHopper.App;
using SessionHopper.App.Screens;
using SessionHopper.App.Tests;

namespace Pictures;

internal static class PanelPictures
{
    internal static readonly Picture[] All =
    [
        new("panel", () => Panel(Samples.World()), PanelModel.Width),
        new("panel-empty", () => Panel(Samples.Empty()), PanelModel.Width),
        new("panel-no-target", NoTarget, PanelModel.Width),
        new("panel-long-names", LongNames, PanelModel.Width),
        new("panel-overflow", Overflow, PanelModel.Width, 420),
        .. from sign in Enum.GetValues<TraySign>()
           from number in new[] { false, true }
           from size in new[] { 16, 20, 24, 32 }
           select new Picture($"tray-{sign.ToString().ToLowerInvariant()}-{(number ? "usage" : "sign")}-{size}",
               () => TrayPicture(sign, number, size), size / 2.0),
    ];

    private static FrameworkElement Panel(SampleWorld world)
    {
        using (world) return PanelView.Make(world.App.Panel);
    }

    private static FrameworkElement NoTarget()
    {
        var world = Samples.World();
        world.SetLimits("work", 100);
        foreach (var id in new[] { Samples.App, Samples.Api })
            FileIO.Encode(new Suggestion("work", null, 100, "limit", detail: "5-hour limit"), world.Env.Paths.Session(id).Suggest);
        world.Store(c => c.Profile("spare")!.PausedUntil = Profile.PausedForever);
        world.Outside.Refuses = "Could not open the link.";
        world.Model.Refresh();
        var menu = world.App.Panel.MoreMenu();
        menu.Single(item => item.Title == "Contribute").Run!();
        return Panel(world);
    }

    private static FrameworkElement LongNames()
    {
        var world = Samples.World();
        world.Store(c =>
        {
            c.Profile("work")!.Label = "فريق المنتجات والتصميم والتطوير";
            c.Profile("personal")!.Label = "Personal research and product development";
            c.Profile("openrouter")!.Label = "خدمة الحسابات حسب الاستخدام";
        });
        var fetched = world.Outside.Now.ToString(CultureInfo.InvariantCulture);
        FileIO.Write("{\"fetched_at\":" + fetched + ""","body":"{\"cedar_ember\":{\"grants\":[{\"label\":\"unused\",\"resets_left\":2,\"usable_now\":true}]}}"}""",
            LimitResets.File(world.Home(".claude"), world.Env.Home));
        world.Model.Refresh();
        return Panel(world);
    }

    private static FrameworkElement Overflow()
    {
        var world = Samples.World();
        world.Store(c =>
        {
            foreach (var name in new[] { "violet", "maple", "cedar", "pine", "birch", "willow", "spruce", "alder" })
                c.Profiles.Add(new(name, world.Home(".claude-" + name), true));
        });
        world.Model.Refresh();
        return Panel(world);
    }

    private static FrameworkElement TrayPicture(TraySign sign, bool number, int pixels)
    {
        using var world = Samples.World();
        if (sign != TraySign.Question)
        {
            foreach (var id in new[] { Samples.App, Samples.Api }) FileIO.Remove(world.Env.Paths.Session(id).Suggest);
            world.SetLimits("work", sign == TraySign.Full ? 100 : 42);
            world.Model.Refresh();
        }
        if (!number) world.App.Settings.General.TrayUsage.Set((int)TrayMode.Off).GetAwaiter().GetResult();
        // PDPicture draws at 2x. Keep one source pixel per output pixel.
        var image = new Image { Source = TrayArtwork.Draw(world.App.Tray.Icon, pixels), Width = pixels / 2.0, Height = pixels / 2.0 };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.NearestNeighbor);
        return image;
    }
}
