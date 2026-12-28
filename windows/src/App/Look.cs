using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PadinaDesign;

namespace SessionHopper.App;

/// <summary>The shared look with the violet of the app's icon, as on the Mac.</summary>
internal static class Look
{
    internal static readonly PDAccent Accent = new(0x5A3DBE, 0xC4B5FB);

    internal static void Start(Application app, bool? dark = null) => PDLook.Start(app, "AgentsSessionHopper", Accent, AppIcon(), dark);

    internal static PDRole Colour(Role role) => (PDRole)role;

    /// <summary>In a circle: the font's own "!" and "?" are hard to read there, so the text font's letters stand in.</summary>
    internal static PDIcon Icon(Symbol symbol) => symbol switch
    {
        Symbol.Exclamation => new PDIcon("!", true),
        Symbol.Question => new PDIcon("?", true),
        Symbol.Dollar => new PDIcon("$", true),
        _ => Glyph(symbol),
    };

    /// <summary>The Windows glyph for each picture the texts name.</summary>
    internal static string Glyph(Symbol symbol) => symbol switch
    {
        Symbol.Question => "\uE897",
        Symbol.Check => PDGlyph.Check,
        Symbol.Exclamation => PDGlyph.Important,
        Symbol.Cross => PDGlyph.Close,
        Symbol.Pause or Symbol.PauseCircle => PDGlyph.Pause,
        Symbol.Dollar => "$",  // the icon font has none: the text font steps in
        Symbol.LimitReset => PDGlyph.Undo,
        Symbol.CheckCircle => "\uEC61",
        Symbol.EmptyCircle => "\uEA3A",
        Symbol.WarningTriangle => PDGlyph.Warning,
        Symbol.Gear => PDGlyph.Gear,
        Symbol.Swap => "\uE8AB",
        Symbol.Card => "\uE8C7",
        Symbol.Sunrise => "\uE706",
        Symbol.Speech => PDGlyph.Chat,
        Symbol.Bell => PDGlyph.Bell,
        Symbol.People => PDGlyph.People,
        Symbol.Terminal => "\uE756",
        Symbol.List => "\uE8FD",
        Symbol.Info => PDGlyph.Info,
        Symbol.StopSign => "\uEA39",
        Symbol.FullTray => "\uE7B8",
        Symbol.Hourglass => "\uE916",
        Symbol.Memory => "\uE950",
        Symbol.PersonWarning => "\uE8D7",
        Symbol.UpCircle => "\uE74A",
        Symbol.Person or Symbol.PersonCheck => PDGlyph.Person,
        Symbol.ArrowRight => "\uE72A",
        Symbol.TrayWindow => "\uE7C4",
        Symbol.Lock => PDGlyph.Shield,
        Symbol.QuestionCircle => "\uE9CE",
        _ => PDGlyph.Info,
    };

    private static ImageSource AppIcon()
    {
        using var stream = typeof(Look).Assembly.GetManifestResourceStream("AppIcon.png")!;
        var picture = BitmapFrame.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        picture.Freeze();
        return picture;
    }
}
