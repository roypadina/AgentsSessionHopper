using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media.Effects;
using PadinaDesign;
using static PadinaDesign.PD;

namespace SessionHopper.App.Screens;

internal static class PopupView
{
    internal static FrameworkElement Make(SinglePopup model, Action<PopupRole>? press = null, string? problem = null) =>
        Make(model, press, problem, () => { });

    internal static FrameworkElement Make(SinglePopup model, Action<PopupRole>? press, string? problem, Action expand)
    {
        void Press(PopupRole role) => press?.Invoke(role);
        var c = model.Content;
        var geometry = PopupLayout.Geometry(model.Shape, c);
        var open = model.Open || geometry.Collapsed is null;
        var size = open ? geometry.Open : geometry.Collapsed!.Value;
        var card = model.Shape switch
        {
            AlertStyle.Capsule => Capsule(c, open, geometry.Collapsed!.Value.Height, Press, problem, expand),
            AlertStyle.Island => Island(c, open, Press, problem, expand),
            AlertStyle.Hairline => Hairline(c, Press, problem),
            _ => Handoff(c, Press, problem),
        };
        card.MinHeight = size.Height;
        card.VerticalAlignment = VerticalAlignment.Top;
        Keys(card, c.Close is { } close ? () => Press(close.Role) : null);
        if (geometry.Inset == 0) return card;

        // The open frame leaves room for the shadow and keeps the top edge in place.
        card.Effect = new DropShadowEffect { BlurRadius = 14, ShadowDepth = 8, Direction = 270, Opacity = 0.22 };
        card.Margin(geometry.Inset, 0, geometry.Inset, geometry.Inset);
        var panel = new Grid { MinHeight = geometry.Window.Height };
        panel.Children.Add(card);
        return panel;
    }

    private static Border Hairline(PopupContent c, Action<PopupRole> press, string? problem)
    {
        var words = V(0, SourceRow(c),
            Title(c.Title, wrap: true).Margin(0, 7, 0, 3), Detail(c, problem), Meta(c)?.Margin(0, 4));
        FrameworkElement? number = null;
        if (c.Badge is { } badge)
        {
            var ink = PDColor.RoleInk(Look.Colour(c.Role));
            var value = Text(badge.Value, PDFont.Headline with { Size = 36, Weight = FontWeights.Heavy });
            Typography.SetNumeralAlignment(value, FontNumeralAlignment.Tabular);
            value.HorizontalAlignment = HorizontalAlignment.Right;
            var caption = Text($"{badge.Unit} {badge.Caption}", PDFont.SmallStrong, ink);
            caption.HorizontalAlignment = HorizontalAlignment.Right;
            number = V(3, value, caption).Named(badge.Spoken).Margin(16);
            number.VerticalAlignment = VerticalAlignment.Top;
        }
        return Box(Fill(Fill(words, right: number), bottom: Actions(c, press)?.Margin(0, 8)),
            PDColor.Surface, 2 * PDRadius.Window, stroke: PDColor.Stroke)
            .WithPadding(19, 15, 19, 11);
    }

    private static Border Capsule(PopupContent c, bool open, double lineHeight, Action<PopupRole> press, string? problem, Action expand)
    {
        var divider = new Border { Width = 1, Height = 22 }.Color(Border.BackgroundProperty, PDColor.Stroke);
        var primary = c.Actions.FirstOrDefault();
        PDButton? more = null;
        if (c.Actions.Count > 1)
        {
            var names = string.Join(" · ", c.Actions.Skip(1).Select(a => a.Title));
            more = PDButton.OnlyIcon(PDGlyph.More, names, expand, PDButtonKind.Quiet);
            // Keep the primary button under the pointer as the capsule opens.
            more.Visibility = open ? Visibility.Hidden : Visibility.Visible;
        }
        var buttons = H(6, primary is null ? null : ActionButton(primary, primary.Short, PDButtonKind.Filled, press), more);
        var line = CompactLine(10, H(8, State(c), Badge(c, 20)), divider, Title(c.Title, lines: 2).Named(c.Spoken), buttons);
        line.MinHeight = lineHeight - 2;
        var details = open ? V(6, Detail(c, problem, PDColor.Ink), Meta(c), Actions(c, press, skipPrimary: true)?.Margin(0, 4))
            : problem is null ? null : V(0, Detail(c, problem));
        return Box(V(0, line, details?.Margin(0, 0, 6, 13)),
            PDColor.Surface, 2 * PDRadius.Card, stroke: PDColor.Stroke).WithPadding(17, 0, 9, 0);
    }

    private static Border Island(PopupContent c, bool open, Action<PopupRole> press, string? problem, Action expand)
    {
        var line = CompactLine(8, State(c), Dot(), open ? null : Title(c.Title).Named(c.Spoken), Badge(c, 17));
        FrameworkElement top = line;
        if (!open)
        {
            top = new PDButton("", expand, c.Spoken, PDButtonKind.Plain)
            {
                Content = line, Padding = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Stretch,
            }.Named(c.Spoken);
        }
        var words = V(0, top,
            open ? Title(c.Title, wrap: true).Margin(0, 6, 0, 3) : null,
            open || problem is not null ? Detail(c, problem) : null,
            open ? Meta(c)?.Margin(0, 3) : null);
        var card = Box(Fill(words, bottom: open ? Actions(c, press, shortLabels: true)?.Margin(0, 10) : null),
            PDColor.Hero, 0, stroke: PDColor.Stroke).WithPadding(open ? 21 : 17, open ? 11 : 8, open ? 21 : 17, open ? 15 : 8);
        var radius = PDRadius.Group + PDRadius.Window;
        card.CornerRadius = new CornerRadius(0, 0, radius, radius);
        return card;
    }

    private static Border Handoff(PopupContent c, Action<PopupRole> press, string? problem)
    {
        var subject = c.Flow?.Subject;
        var source = subject is null ? SourceRow(c)
            : Fill(Said(c.Title, PDFont.Meta, PDColor.SecondaryInk, wrap: true).Tip(c.Title),
                left: H(6, SourceRow(c), Dot()).Margin(0, 0, 6));
        var words = V(0, source, Title(subject ?? c.Title, wrap: true).Margin(0, 6, 0, 2), Detail(c, problem),
            c.Flow is { } flow ? Accounts(flow, c.Role, all: true).Margin(0, 10) : Meta(c)?.Margin(0, 4));
        return Box(Fill(words, bottom: Actions(c, press, shortLabels: true)?.Margin(0, 8)),
            PDColor.Surface, 2 * PDRadius.Window, stroke: PDColor.Stroke).WithPadding(14, 11, 14, 11);
    }

    private static FrameworkElement SourceRow(PopupContent c) => H(5, Source(), Dot(), State(c));

    internal static FrameworkElement Source() => H(6, AppSign(), SourceName());

    private static Image? AppSign() => PDLook.AppIcon is { } icon
        ? new Image { Source = icon, Width = PDFont.Small.Size, Height = PDFont.Small.Size, VerticalAlignment = VerticalAlignment.Center }
        : null;

    private static TextBlock SourceName() => Text(PopupQueue.Source, PDFont.SmallStrong, PDColor.SecondaryInk);

    internal static TextBlock Dot() => Text("·", PDFont.SmallStrong, PDColor.SecondaryInk);

    internal static TextBlock Title(string title, int lines = 1, bool wrap = false) =>
        Said(title, PDFont.BodyStrong with { Weight = FontWeights.Bold }, wrap: wrap, lines: lines).Tip(title);

    internal static PDPill State(PopupContent c) => new(c.State, Look.Glyph(c.Symbol), Look.Colour(c.Role), filled: true);

    private static FrameworkElement? Badge(PopupContent c, double size)
    {
        if (c.Badge is not { } badge) return null;
        var line = Text(badge.Value, PDFont.Headline with { Size = size, Weight = FontWeights.Heavy }, PDColor.RoleInk(Look.Colour(c.Role)));
        Typography.SetNumeralAlignment(line, FontNumeralAlignment.Tabular);
        line.Inlines.Add(new Run($" {badge.Unit}") { FontSize = PDFont.Small.Size, FontWeight = FontWeights.Bold });
        return line.Named(badge.Spoken);
    }

    internal static TextBlock Detail(PopupContent c, string? problem, string ink = PDColor.SecondaryInk) => problem is null
        ? Said(c.Detail, PDFont.Meta, ink, wrap: true).Tip(c.Detail)
        : Said(problem, PDFont.Meta, PDColor.RoleInk(PDRole.Fix), wrap: true).Tip(problem);

    internal static TextBlock? Meta(PopupContent c) => c.Meta is { } meta
        ? Said(meta, PDFont.Meta, PDColor.SecondaryInk, wrap: true).Tip(meta) : null;

    private static FrameworkElement CompactLine(double gap, FrameworkElement state, FrameworkElement separator,
        FrameworkElement? title, FrameworkElement? trailing)
    {
        var name = SourceName();
        var before = H(gap, H(6, AppSign(), name), separator, state).Margin(0, 0, title is null ? 0 : gap);
        var line = Fill(title ?? new Border(), left: before, right: trailing?.Margin(gap));
        return new SourceFit(name) { Child = line };
    }

    private sealed class SourceFit(TextBlock name) : Decorator
    {
        protected override Size MeasureOverride(Size room)
        {
            // The app icon still identifies a compact alert when the title needs the name's space.
            name.Visibility = Visibility.Visible;
            Child.Measure(new Size(double.PositiveInfinity, room.Height));
            if (Child.DesiredSize.Width > room.Width) name.Visibility = Visibility.Collapsed;
            return base.MeasureOverride(room);
        }
    }

    internal static FrameworkElement Accounts(PopupFlow flow, Role signal, bool all = false)
    {
        var pair = new Grid();
        pair.ColumnDefinitions.Add(new ColumnDefinition());
        pair.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        pair.ColumnDefinitions.Add(new ColumnDefinition());
        var arrow = V(1, Icon(Look.Glyph(flow.VerbSymbol), PDFont.Title.Size, PDColor.SecondaryInk),
            Text(flow.Verb, PDFont.Small, PDColor.SecondaryInk)).Margin(8, 0, 8);
        arrow.VerticalAlignment = VerticalAlignment.Center;
        var to = Account(flow.To, signal);
        Grid.SetColumn(arrow, 1);
        Grid.SetColumn(to, 2);
        pair.Children.Add(Account(flow.From, signal));
        pair.Children.Add(arrow);
        pair.Children.Add(to);
        if (!all || flow.All.Count == 0) return pair;

        var tiles = new UniformGrid { Columns = 3 }.Margin(-3, 7, -3, -3);
        foreach (var account in flow.All) tiles.Children.Add(MiniAccount(account).Margin(3, 3, 3, 3));
        return V(0, pair, tiles);
    }

    private static Border Account(PopupAccount account, Role signal)
    {
        var iconInk = account.Percent is null ? PDColor.RoleInk(Look.Colour(signal)) : PDColor.SecondaryInk;
        var name = Said(account.Name, PDFont.BodyStrong, wrap: true).Tip(account.Name);
        var title = Fill(name, left: Icon(Look.Glyph(account.Symbol), PDFont.Small.Size, iconInk).Margin(0, 0, 5));
        var caption = Said(account.Caption, PDFont.Caption, PDColor.SecondaryInk).Tip(account.Caption);
        var used = account.Used is { } usage ? Text(usage, PDFont.Caption, PDColor.SecondaryInk).Margin(4) : null;
        return Box(V(4, title, Usage(account), Fill(caption, right: used)), PDColor.Soft, PDRadius.Quote, 8, 6, PDColor.Stroke);
    }

    private static Border MiniAccount(PopupAccount account)
    {
        var name = Said(account.Name, PDFont.Small).Tip(account.Name);
        if (account.Used is { } used) AutomationProperties.SetItemStatus(name, used);
        var caption = Said(account.ShortCaption, PDFont.Small, PDColor.SecondaryInk).Tip(account.Caption).Margin(4);
        return Box(V(4, Fill(name, right: caption), Usage(account)), PDColor.Soft, PDRadius.Quote, 6, 4, PDColor.Stroke);
    }

    private static FrameworkElement Usage(PopupAccount account) => account.Percent is double percent
        ? new PDUsageBar(percent, Look.Colour(account.Role), 5)
        : new Border { Height = 5 };

    internal static FrameworkElement? Actions(PopupContent c, Action<PopupRole> press, bool shortLabels = false, bool skipPrimary = false)
    {
        var skip = skipPrimary ? 1 : 0;
        return c.Actions.Count <= skip ? null : new PDFlow(6, c.Actions.Skip(skip).Select((a, i) =>
            ActionButton(a, shortLabels ? a.Short : a.Title, i + skip == 0 ? PDButtonKind.Filled : PDButtonKind.Quiet, press)).ToArray());
    }

    internal static PDButton ActionButton(PopupButton action, string label, PDButtonKind kind, Action<PopupRole> press)
    {
        var button = new PDButton(label, () => press(action.Role), action.Help, kind, small: true).Named(action.Title);
        if (button.Content is TextBlock words) words.TextTrimming = TextTrimming.CharacterEllipsis;
        return button;
    }

    private static Border WithPadding(this Border card, double left, double top, double right, double bottom)
    {
        card.Padding = new Thickness(left, top, right, bottom);
        return card;
    }

    internal static void Keys(FrameworkElement view, Action? close)
    {
        KeyboardNavigation.SetDirectionalNavigation(view, KeyboardNavigationMode.Cycle);
        if (close is null) return;
        view.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            close();
        };
    }
}
