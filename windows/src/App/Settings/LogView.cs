using System.Windows;
using System.Windows.Controls;
using PadinaDesign;

namespace SessionHopper.App.Screens;

/// <summary>What happened, newest first.</summary>
internal static class LogView
{
    internal static UIElement Make(LogPage model)
    {
        // A Windows cell holds its padding too, so the event and the reason need more room than on the Mac.
        double[] widths = [90, 66, 112, 116, 0];
        var table = new PDTable(model.Title, [.. LogPage.Columns.Zip(widths, (c, width) => new PDTableColumn(c.Title, width, KeepsEnd: width == 0))])
        {
            Empty = new PDEmpty(model.EmptyTitle, model.EmptyText, Look.Glyph(model.Symbol)),
            MinHeight = 260,
        };
        var count = PD.Text(model.Footer, PDFont.Caption, PDColor.SecondaryInk);
        var footer = new PDBlock(PD.Fill(count, right: SettingLines.Button(model.Reveal)));
        var page = PD.Box(PD.Fill(table, bottom: footer), PDColor.Soft, PDRadius.Group).Margin(24, 4, 24, 24);
        IReadOnlyList<LogPage.Row> shown = [];

        void Refresh()
        {
            count.Text = model.Footer;
            var rows = model.Rows;
            if (shown.SequenceEqual(rows)) return;
            shown = rows;
            table.Set([.. rows.Select(row => (IReadOnlyList<string>)[row.Time, row.Event, row.FromTo, row.Why, row.Folder])]);
        }

        SettingLines.Watch(page, model, Refresh);
        return page;
    }
}
