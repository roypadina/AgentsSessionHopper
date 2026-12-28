using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using PadinaDesign;
using static PadinaDesign.PD;

namespace SessionHopper.App.Screens;

internal sealed class PanelView : DockPanel
{
    private readonly PanelModel model;
    private readonly Border ring = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock title;
    private readonly PDButton refresh, settings, setup;
    private readonly Border banner = new(), setupProblem = new();
    private readonly PDEmpty empty;
    private readonly PDStack questions = V(6), profiles = V(6);
    private readonly Dictionary<string, QuestionRow> questionRows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ProfileRow> profileRows = new(StringComparer.Ordinal);
    private IReadOnlyList<RoleCount> counts = [];
    private QuestionRow? answered;
    private string? answerProblem;

    internal static FrameworkElement Make(PanelModel model) => new PanelView(model);

    private PanelView(PanelModel model)
    {
        this.model = model;
        title = Text(model.Title, PDFont.Title with { Weight = FontWeights.Bold }).Heading(1);
        refresh = PDButton.OnlyIcon(PDGlyph.Refresh, model.Refresh.Title, () => _ = model.Refresh.Run(), PDButtonKind.OnHero);
        settings = PDButton.OnlyIcon(Look.Glyph(Symbol.Gear), model.OpenSettings.Title, () => _ = model.OpenSettings.Run(), PDButtonKind.OnHero);
        PDButton? more = null;
        more = PDButton.OnlyIcon(PDGlyph.More, model.MoreTip, () => OpenMenu(more!, model.MoreMenu()), PDButtonKind.OnHero);
        var header = new Border
        {
            Child = Fill(title.Margin(8, 0, 4), left: ring, right: H(2, refresh, settings, more)),
            MinHeight = 48,
            Padding = new Thickness(12, 4, 9, 4),
        }.Color(Border.BackgroundProperty, PDColor.Hero);
        SetDock(header, Dock.Top);
        Children.Add(header);

        setup = new PDButton(model.SetUp.Title, () => _ = model.SetUp.Run(), model.SetUp.Tip,
            model.SetUp.Filled ? PDButtonKind.Filled : PDButtonKind.Quiet);
        empty = new PDEmpty(model.EmptyText, glyph: Look.Glyph(Symbol.People), role: Look.Colour(Role.News),
            action: V(6, setup, setupProblem));
        Children.Add(new PDScroll(V(6, banner, questions, empty, profiles).Margin(10, 10, 10, 10))
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        });

        KeyboardNavigation.SetDirectionalNavigation(this, KeyboardNavigationMode.Contained);
        // It takes the keys itself when it opens: a card with the focus would show its tip at once.
        (Focusable, FocusVisualStyle) = (true, null);
        Loaded += (_, _) =>
        {
            model.PropertyChanged += Changed;
            model.OpenSettings.PropertyChanged += Changed;
            model.SetUp.PropertyChanged += Changed;
            Read();
        };
        Unloaded += (_, _) =>
        {
            model.PropertyChanged -= Changed;
            model.OpenSettings.PropertyChanged -= Changed;
            model.SetUp.PropertyChanged -= Changed;
        };
        PreviewKeyDown += KeyPressed;
        Read();
    }

    private void Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (Dispatcher.CheckAccess()) Read();
        else Dispatcher.BeginInvoke(() => { if (IsLoaded) Read(); });
    }

    private void Read()
    {
        var nextCounts = model.Counts;
        if (ring.Child is null || !counts.SequenceEqual(nextCounts))
        {
            counts = nextCounts;
            ring.Child = new PDRing(counts.Select(c => new PDCount(Look.Colour(c.Role), c.Count, c.Words)), 32);
            ring.Tip(model.CountsTip);
            AutomationProperties.SetHelpText(title, model.CountsTip);
        }

        ReadPress(refresh, model.Refresh);
        ReadPress(settings, model.OpenSettings);
        ReadPress(setup, model.SetUp);
        Problem(setupProblem, model.SetUp.Problem);
        empty.Visibility = model.Empty ? Visibility.Visible : Visibility.Collapsed;

        var focus = IsKeyboardFocusWithin ? Keyboard.FocusedElement as FrameworkElement : null;
        UpdateRows(questions, questionRows, model.Questions, card => card.Id, card => new QuestionRow(this, card.Id),
            (row, card) => row.Read(card));
        UpdateRows(profiles, profileRows, model.Profiles, card => card.Name, card => new ProfileRow(model, card.Name),
            (row, card) => row.Read(card));

        if (focus is { IsVisible: true, IsEnabled: true } && !IsKeyboardFocusWithin && IsAncestorOf(focus)) focus.Focus();
        ReadProblem();
    }

    private static void ReadPress(PDButton button, Press press)
    {
        button.IsEnabled = press.Enabled;
        button.Tip(press.Tip).Named(press.Title, press.Tip);
    }

    private static void UpdateRows<TCard, TRow>(PDStack stack, Dictionary<string, TRow> rows, IReadOnlyList<TCard> cards,
        Func<TCard, string> key, Func<TCard, TRow> make, Action<TRow, TCard> read) where TRow : UIElement
    {
        var keys = cards.Select(key).ToHashSet(StringComparer.Ordinal);
        foreach (var missing in rows.Keys.Where(name => !keys.Contains(name)).ToArray())
        {
            stack.Children.Remove(rows[missing]);
            rows.Remove(missing);
        }
        for (var index = 0; index < cards.Count; index++)
        {
            var card = cards[index];
            var name = key(card);
            if (!rows.TryGetValue(name, out var row)) rows.Add(name, row = make(card));
            read(row, card);
            if (index < stack.Children.Count && stack.Children[index] == row) continue;
            stack.Children.Remove(row);
            stack.Children.Insert(index, row);
        }
        stack.Visibility = cards.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void Reply(QuestionRow row, string id, Answer answer)
    {
        var outcome = await model.Reply(id, answer);
        if (!IsLoaded) return;
        answered?.Problem(null);
        (answered, answerProblem) = (row, outcome.Problem);
        ReadProblem();
    }

    private void ReadProblem()
    {
        var sentence = model.Banner;
        if (answered is not null)
        {
            var alongside = answerProblem is not null && sentence == answerProblem && questions.Children.Contains(answered);
            answered.Problem(alongside ? sentence : null);
            if (alongside) sentence = null;
            else (answered, answerProblem) = (null, null);
        }
        Problem(banner, sentence ?? model.OpenSettings.Problem);
    }

    private static void Problem(Border place, string? sentence)
    {
        if (!Equals(place.Tag, sentence)) place.Child = sentence is null ? null : new PDBanner(sentence);
        place.Tag = sentence;
        place.Visibility = sentence is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void KeyPressed(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        if (e.Key == Key.R) _ = model.Refresh.Run();
        else if (e.Key == Key.OemComma) _ = model.OpenSettings.Run();
        else if (!AppMenus.RunKey(model.MoreMenu(), e)) return;
        e.Handled = true;
    }

    private static void OpenMenu(FrameworkElement target, IReadOnlyList<MenuEntry> entries, PlacementMode placement = PlacementMode.Bottom)
    {
        var menu = AppMenus.Make(entries);
        menu.PlacementTarget = target;
        menu.Placement = placement;
        void Close(object? sender, RoutedEventArgs e) => menu.IsOpen = false;
        target.Unloaded += Close;
        menu.Closed += (_, _) => target.Unloaded -= Close;
        menu.IsOpen = true;
        menu.Focus();
    }

    private sealed class QuestionRow : Border
    {
        private readonly TextBlock text = Text("", PDFont.BodyStrong, wrap: true);
        private readonly TextBlock detail = Text("", PDFont.Meta, PDColor.SecondaryInk, lines: 2);
        private readonly PDButton move, wait, hold;
        private readonly Border problem = new() { Visibility = Visibility.Collapsed };
        private QuestionCard? card;

        internal QuestionRow(PanelView view, string id)
        {
            move = new PDButton("", () => view.Reply(this, id, Answer.Move), "", PDButtonKind.Filled, small: true)
            {
                Height = double.NaN,
                MinHeight = 26,
                Padding = new Thickness(11, 3, 11, 4),
            };
            wait = new PDButton("", () => view.Reply(this, id, Answer.NotNow), "", small: true);
            hold = new PDButton("", () => view.Reply(this, id, Answer.Hold), "", small: true);
            Child = V(8, text, detail, new PDFlow(6, move, wait, hold), problem);
            CornerRadius = new CornerRadius(PDRadius.Card);
            Padding = new Thickness(11, 9, 11, 9);
            this.Color(BackgroundProperty, PDColor.RolePill(Look.Colour(Role.Turn)));
        }

        internal void Read(QuestionCard next)
        {
            if (next == card) return;
            card = next;
            Words(text, next.Text);
            Words(detail, next.Detail);
            move.Label(next.Move);
            ((TextBlock)move.Content).TextWrapping = TextWrapping.Wrap;
            move.IsEnabled = next.CanMove;
            move.Tip(next.MoveTip).Named(next.Move, next.MoveTip);
            wait.Label(next.NotNow);
            wait.Tip(next.NotNowTip).Named(next.NotNow, next.NotNowTip);
            hold.Label(next.Hold);
            hold.Tip(next.HoldTip).Named(next.Hold, next.HoldTip);
        }

        internal void Problem(string? sentence) => PanelView.Problem(problem, sentence);
    }

    private sealed class ProfileRow : Border
    {
        private const double SignSize = 24;
        private readonly Border sign = new() { VerticalAlignment = VerticalAlignment.Top };
        private readonly TextBlock name = Said("", PDFont.BodyStrong);
        private readonly TextBlock usage = Text("", PDFont.Small, PDColor.SecondaryInk);
        private readonly TextBlock email = Said("", PDFont.Small, PDColor.SecondaryInk);
        private readonly TextBlock next = Text("", PDFont.Small, PDColor.SecondaryInk, wrap: true);
        private readonly TextBlock resets = Text("", PDFont.Small, PDColor.SecondaryInk, wrap: true);
        private readonly TextBlock hint = Text("", PDFont.Small, PDColor.SecondaryInk, wrap: true);
        private readonly PDUsageBar bar = new(0, PDRole.Quiet) { VerticalAlignment = VerticalAlignment.Center };
        private readonly PDButton sessions;
        private readonly TextBlock sessionTitle = new() { TextTrimming = TextTrimming.CharacterEllipsis };
        private readonly ColumnDefinition nameColumn = new();
        private readonly ColumnDefinition barColumn = new();
        private readonly FrameworkElement resetsLine, line;
        private ProfileCard? card;

        internal ProfileRow(PanelModel model, string id)
        {
            sessions = new PDButton("", () => OpenMenu(sessions!, model.SessionsMenu(id)), "", small: true)
            {
                Width = PanelModel.SessionsWidth,
                Padding = new Thickness(6, 0, 6, 1),
                Content = Fill(sessionTitle, right: Icon(PDGlyph.Down, 10).Margin(3, 0)),
            };
            var top = new Grid { ColumnDefinitions = { nameColumn, barColumn, new() { Width = GridLength.Auto } } };
            name.Margin = new Thickness(0, 0, 8, 0);
            bar.Margin = new Thickness(0, 0, 6, 0);
            usage.TextAlignment = TextAlignment.Right;
            Typography.SetNumeralAlignment(usage, FontNumeralAlignment.Tabular);
            Grid.SetColumn(bar, 1);
            Grid.SetColumn(usage, 2);
            top.Children.Add(name);
            top.Children.Add(bar);
            top.Children.Add(usage);
            resetsLine = Fill(resets, left: Icon(Look.Glyph(Symbol.LimitReset), 13, PDColor.SecondaryInk).Margin(0, 0, 5));
            line = Fill(top, right: sessions.Margin(8, 0, 0));
            Child = Fill(V(2, line, email, next, resetsLine, hint.Margin(18, 0)), left: sign);
            Padding = new Thickness(10, 8, 9, 8);
            CornerRadius = new CornerRadius(PDRadius.Card);
            BorderThickness = new Thickness(1);
            Focusable = true;
            this.Color(BackgroundProperty, PDColor.Surface).Color(BorderBrushProperty, PDColor.Stroke);
            ContextMenu = new ContextMenu();
            ContextMenuOpening += (_, e) =>
            {
                // Rebuild only when opening: a change to the model must not move an item under the pointer.
                e.Handled = true;
                OpenMenu(this, model.CardMenu(id), e.CursorLeft < 0 ? PlacementMode.Bottom : PlacementMode.MousePoint);
            };
            KeyDown += (_, e) =>
            {
                if (e.OriginalSource != this || e.Key is not (Key.Enter or Key.Space)) return;
                e.Handled = true;
                OpenMenu(this, model.CardMenu(id));
            };
        }

        protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);

        internal void Read(ProfileCard value)
        {
            if (value == card) return;
            if (card?.Symbol != value.Symbol || card.Role != value.Role)
                sign.Child = new PDSign(Look.Colour(value.Role), Look.Icon(value.Symbol), SignSize);
            card = value;
            this.Tip(value.Tip).Named(value.Spoken, value.SpokenValue);
            Words(name, value.Title, said: true);
            Words(usage, value.PayPerUse ? value.Spent : value.Usage);
            usage.Width = value.PayPerUse ? double.NaN : PanelModel.UsageWidth;
            nameColumn.Width = value.PayPerUse ? new GridLength(1, GridUnitType.Star) : new GridLength(PanelModel.NameWidth);
            barColumn.Width = value.PayPerUse ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            bar.Visibility = value.Percent is not null && !value.PayPerUse ? Visibility.Visible : Visibility.Hidden;
            bar.Percent = value.Percent ?? 0;
            bar.Role = Look.Colour(value.Role);

            Words(email, value.Email, said: true);
            Words(next, value.Next);
            Words(resets, value.Resets);
            resetsLine.Visibility = resets.Visibility;
            resetsLine.Tip(value.ResetsTip);
            Words(hint, value.Hint);
            sessionTitle.Text = value.Sessions;
            sessions.Visibility = value.Sessions is null ? Visibility.Hidden : Visibility.Visible;
            // The name stands level with the sign. The button keeps its width only, so a card without one is no taller.
            (sessions.Height, line.MinHeight) = value.Sessions is null ? (0, SignSize) : (26, 26);
            sign.Margin = new Thickness(0, (line.MinHeight - SignSize) / 2, 9, 0);
            if (value.Sessions is { } caption) sessions.Tip(caption).Named(caption);
        }
    }

    /// <param name="said">A name alone goes in its own direction; our sentences stay as they are, also with such a name at the front.</param>
    private static void Words(TextBlock block, string? text, bool said = false)
    {
        block.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
        if (said) block.FlowDirection = Direction(text);
        block.Text = text ?? "";
    }
}
