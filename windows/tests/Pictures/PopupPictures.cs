using System.Windows;
using System.Windows.Controls;
using SessionHopper;
using SessionHopper.App;
using SessionHopper.App.Screens;
using SessionHopper.App.Tests;

namespace Pictures;

internal static class PopupPictures
{
    internal static readonly Picture[] All =
    [
        .. Singles(),
        new("popup-group-few", () => Group(3), PopupBlockLayout.Width),
        new("popup-group-closed", () => Group(3, clickFirst: false), PopupBlockLayout.Width),
        new("popup-group-always", () => Group(3, alwaysOpen: true), PopupBlockLayout.Width),
        new("popup-group-many", () => Group(9), PopupBlockLayout.Width),
        new("popup-handoff-failed", FailedMove, PopupLayout.Geometry(AlertStyle.Handoff, Samples.Popup(AlertKind.UsageWarning).Content).Window.Width),
    ];

    private static IEnumerable<Picture> Singles()
    {
        foreach (var (name, item) in Samples.AllPopups())
            foreach (var shape in Enum.GetValues<AlertStyle>())
                foreach (var open in new[] { false, true })
                {
                    var model = new SinglePopup(item.Key, shape, item.Content, open);
                    var size = PopupLayout.Geometry(shape, item.Content).Window;
                    yield return new($"popup-{name}-{shape.ToString().ToLowerInvariant()}-{(open ? "open" : "closed")}",
                        () => Transparent(PopupView.Make(model)), size.Width);
                }
    }

    private static FrameworkElement Group(int count, bool clickFirst = true, bool alwaysOpen = false)
    {
        using var world = Samples.Empty();
        var model = Samples.Group(count, clickFirst);
        if (alwaysOpen)
            model = model with { Rows = new(model.Rows.Select(r => r with { Open = true, CanToggle = false })) };
        return Transparent(PopupGroupView.Make(model, world.App.Popups));
    }

    private static FrameworkElement FailedMove()
    {
        using var world = Samples.World();
        var queue = world.App.Popups;
        world.Store(config => config.Profile("personal")!.PausedUntil = FileIO.Now() + 1e7);
        var result = queue.Press(queue.Single!.Key, PopupRole.Move).GetAwaiter().GetResult();
        return Transparent(PopupView.Make(queue.Single!, problem: result.Problem));
    }

    private static FrameworkElement Transparent(FrameworkElement view)
    {
        // The picture helper supplies a page background. These views supply their own surface.
        view.Loaded += (_, _) =>
        {
            if (view.Parent is Border ground) ground.Background = null;
        };
        return view;
    }
}
