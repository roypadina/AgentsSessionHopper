using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PadinaDesign;

namespace SessionHopper.App;

internal static class TrayArtwork
{
    internal static BitmapSource Draw(TrayIcon icon, int pixels)
    {
        Brush Colour(string key) => (Brush)Application.Current.FindResource(key);

        var role = Look.Colour(icon.Role);
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            drawing.PushTransform(new ScaleTransform(pixels / 16.0, pixels / 16.0));
            var fill = Colour(PDColor.RoleCircle(role));
            var ink = Colour(PDColor.CircleInk);
            // The face and its edge stay visible even when app and taskbar themes differ.
            drawing.DrawRoundedRectangle(Colour(PDColor.Window), new Pen(Colour(PDColor.Ink), 0.8),
                new Rect(0.5, 0.5, 15, 15), 4, 4);
            drawing.DrawRoundedRectangle(fill, null, new Rect(1.4, 1.4, 13.2, 13.2), 3, 3);

            var sign = icon.Sign switch { TraySign.Question => "?", TraySign.Full => "!", _ => "⇄" };
            if (icon.Number is int number)
            {
                Mark(drawing, number.ToString(CultureInfo.InvariantCulture), ink, new Rect(1.7, 2.0, 12.6, 7.3));
                Mark(drawing, sign, ink, new Rect(4, 10.1, 8, 4.1));
            }
            else
            {
                Mark(drawing, sign, ink, new Rect(2.8, 3.3, 10.4, 9.4));
            }
            drawing.Pop();
        }
        var bitmap = new RenderTargetBitmap(pixels, pixels, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private static void Mark(DrawingContext drawing, string text, Brush ink, Rect box)
    {
        var face = new Typeface(PDFont.TextFamily, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
        var shape = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, 12, ink, 1)
            .BuildGeometry(new Point());
        var bounds = shape.Bounds;
        var scaleY = box.Height / bounds.Height;
        var scaleX = Math.Min(scaleY, box.Width / bounds.Width);
        drawing.PushTransform(new TranslateTransform(box.X + (box.Width - bounds.Width * scaleX) / 2, box.Y));
        drawing.PushTransform(new ScaleTransform(scaleX, scaleY));
        drawing.PushTransform(new TranslateTransform(-bounds.X, -bounds.Y));
        drawing.DrawGeometry(ink, null, shape);
        drawing.Pop();
        drawing.Pop();
        drawing.Pop();
    }

    internal static System.Drawing.Icon Icon(TrayIcon state, int pixels)
    {
        var png = new PngBitmapEncoder { Frames = { BitmapFrame.Create(Draw(state, pixels)) } };
        using var payload = new MemoryStream();
        png.Save(payload);
        using var file = new MemoryStream();
        using var header = new BinaryWriter(file);
        // An ICO has a six-byte header and one sixteen-byte directory entry before the PNG.
        header.Write((ushort)0);
        header.Write((ushort)1);
        header.Write((ushort)1);
        header.Write((byte)pixels);
        header.Write((byte)pixels);
        header.Write((ushort)0);
        header.Write((ushort)1);
        header.Write((ushort)32);
        header.Write((int)payload.Length);
        header.Write(22);
        payload.Position = 0;
        payload.CopyTo(file);
        file.Position = 0;
        return new System.Drawing.Icon(file, pixels, pixels);
    }
}
