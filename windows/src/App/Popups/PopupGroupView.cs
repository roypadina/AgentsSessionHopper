using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using PadinaDesign;
using static PadinaDesign.PD;

namespace SessionHopper.App.Screens;

internal static class PopupGroupView
{
    internal static FrameworkElement Make(GroupPopup model, PopupQueue queue, Action<string, PopupRole>? press = null,
        IReadOnlyDictionary<string, string>? problems = null)
    {
        press ??= (key, role) => _ = queue.Press(key, role);
        var dismiss = new PDButton(model.DismissAll, queue.DismissAll, model.DismissAllTip, small: true);
        var sign = Icon(Look.Glyph(Symbol.TrayWindow), PDFont.Meta.Size, PDColor.SecondaryInk);
        var heading = H(6, PopupView.Source(), sign, PopupView.Title(model.Title).Heading(2)).Margin(0, 0, 6);
        var header = Fill(heading, right: dismiss).Margin(6, 0, 4);
        header.MinHeight = PopupBlockLayout.Header;
        var contents = V(5, header);
        foreach (var row in model.Rows)
        {
            var problem = problems?.GetValueOrDefault(row.Key) is { } text && text == row.Content.Detail ? text : null;
            contents.Children.Add(Row(row, queue.Toggle, role => press(row.Key, role), problem));
        }
        if (model.More > 0)
        {
            var open = new PDButton(queue.MoreButton, queue.OpenPanel, queue.MoreTip, small: true);
            var more = Fill(Text(model.MoreText, PDFont.Meta, PDColor.SecondaryInk), right: open).Margin(6, 0, 6);
            more.MinHeight = PopupBlockLayout.More;
            contents.Children.Add(more);
        }
        var card = Box(contents, PDColor.Hero, PDRadius.Group + PDRadius.Window, stroke: PDColor.Stroke);
        card.Padding = new Thickness(7, 0, 7, 7);
        PopupView.Keys(card, queue.DismissAll);
        return card;
    }

    private static FrameworkElement Row(GroupRow row, Action<string> toggle, Action<PopupRole> press, string? problem)
    {
        var c = row.Content;
        var title = PopupView.Title(c.Title);
        var summary = c.Summary == problem ? null : Said(c.Summary, PDFont.Meta, PDColor.SecondaryInk).Tip(c.Summary);
        var words = V(3, Fill(title, left: PopupView.State(c).Margin(0, 0, 6)), summary);
        FrameworkElement face = words;
        if (row.CanToggle)
        {
            var arrow = Icon(row.Open ? PDGlyph.Up : PDGlyph.Down, PDFont.Small.Size, PDColor.SecondaryInk).Margin(8, 0, 0);
            var expand = new PDButton("", () => toggle(row.Key), row.ToggleTip, PDButtonKind.Plain)
            {
                Content = Fill(words, right: arrow), HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(0),
            }.Named(row.Spoken, row.ToggleTip);
            AutomationProperties.SetItemStatus(expand, row.SpokenValue);
            face = expand;
        }
        else words.Named(row.Spoken, row.SpokenValue);
        face.VerticalAlignment = VerticalAlignment.Center;

        var actions = H(8, c.Actions.FirstOrDefault() is { } first
                ? PopupView.ActionButton(first, first.Short, PDButtonKind.Tinted, press) : null,
            c.Close is { } button
                ? PDButton.OnlyIcon(PDGlyph.Close, row.CloseName, () => press(button.Role), size: PDFont.Small.Size)
                    .Named(row.CloseName, button.Help).Tip(button.Help)
                : null).Margin(10, 0, 0);
        var header = new Grid { MinHeight = 40 };
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(actions, 1);
        header.Children.Add(face);
        header.Children.Add(actions);

        FrameworkElement? extras = row.Open ? V(3, PopupView.Detail(c, problem), PopupView.Meta(c),
            c.Flow is { } flow ? PopupView.Accounts(flow, c.Role).Margin(0, 5) : null,
            PopupView.Actions(c, press, shortLabels: true, skipPrimary: true)?.Margin(0, 7))
            : problem is null ? null : PopupView.Detail(c, problem);
        return Box(V(7, header, extras), PDColor.Surface, PDRadius.Card, 10, 6, PDColor.Stroke);
    }
}
