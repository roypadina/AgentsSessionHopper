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
        var actions = H(8, c.Actions.FirstOrDefault() is { } first
                ? PopupView.ActionButton(first, first.Short, PDButtonKind.Tinted, press) : null,
            c.Close is { } button
                ? PDButton.OnlyIcon(PDGlyph.Close, row.CloseName, () => press(button.Role), size: PDFont.Small.Size)
                    .Named(row.CloseName, button.Help).Tip(button.Help)
                : null).Margin(10, 0, 0);

        // Closed: two lines at most. Open: all of it, and the whole text takes the short line's place.
        var title = PopupView.Title(c.Title, lines: row.Open ? 1 : 2, wrap: row.Open);
        var under = row.Open ? PopupView.Detail(c, problem)
            : c.Summary == problem ? null : Said(c.Summary, PDFont.Meta, PDColor.SecondaryInk, lines: 2).Tip(c.Summary);
        // An arrow only when opening shows something: more parts, or words the closed row cuts.
        var more = row.CanToggle && (c.Flow is not null || c.Meta is not null || c.Actions.Count > 1 || Cut(c, actions));

        var pill = PopupView.State(c).Margin(0, 0, 6);
        pill.VerticalAlignment = VerticalAlignment.Top;
        var words = V(3, Fill(title, left: pill), under);
        words.VerticalAlignment = VerticalAlignment.Center;
        var line = new Grid { MinHeight = 40 };
        line.Children.Add(words);
        FrameworkElement face = line;
        if (more)
        {
            // Level with the buttons, however tall the words are.
            var arrow = new Grid { Height = 40, VerticalAlignment = VerticalAlignment.Top };
            arrow.Children.Add(Icon(row.Open ? PDGlyph.Up : PDGlyph.Down, PDFont.Small.Size, PDColor.SecondaryInk).Margin(8, 0, 0));
            var expand = new PDButton("", () => toggle(row.Key), row.ToggleTip, PDButtonKind.Plain)
            {
                Content = Fill(line, right: arrow), HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(0),
            }.Named(row.Spoken, row.ToggleTip);
            AutomationProperties.SetItemStatus(expand, row.SpokenValue);
            face = expand;
        }
        else words.Named(row.Spoken, row.SpokenValue);
        face.VerticalAlignment = VerticalAlignment.Top;

        // The buttons stay at the top as the row grows.
        var held = new Grid { Height = 40, VerticalAlignment = VerticalAlignment.Top };
        actions.VerticalAlignment = VerticalAlignment.Center;
        held.Children.Add(actions);
        var header = new Grid { MinHeight = 40 };
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(held, 1);
        header.Children.Add(face);
        header.Children.Add(held);

        FrameworkElement? extras = row.Open ? V(3, PopupView.Meta(c),
            c.Flow is { } flow ? PopupView.Accounts(flow, c.Role).Margin(0, 5) : null,
            PopupView.Actions(c, press, shortLabels: true, skipPrimary: true)?.Margin(0, 7))
            : problem is null ? null : PopupView.Detail(c, problem);
        return Box(V(7, header, extras), PDColor.Surface, PDRadius.Card, 10, 6, PDColor.Stroke);
    }

    /// <summary>Whether a closed row cuts its title or the line under it: either needs more than two lines.</summary>
    private static bool Cut(PopupContent c, FrameworkElement actions)
    {
        var anyRoom = new Size(double.PositiveInfinity, double.PositiveInfinity);
        actions.Measure(anyRoom);
        var state = PopupView.State(c);
        state.Measure(anyRoom);
        // Inside the card's and the row's edges, beside the buttons.
        var room = PopupBlockLayout.Width - 36 - actions.DesiredSize.Width;
        return Over(PopupView.Title(c.Title, wrap: true), room - state.DesiredSize.Width - 6)
            || Over(Said(c.Summary, PDFont.Meta, wrap: true), room);
    }

    private static bool Over(TextBlock text, double width)
    {
        text.Measure(new Size(Math.Max(1, width), double.PositiveInfinity));
        return text.DesiredSize.Height > 2 * Math.Ceiling(text.FontSize * 1.36) + 2;
    }
}
