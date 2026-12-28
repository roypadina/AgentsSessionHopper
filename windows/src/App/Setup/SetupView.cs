using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using PadinaDesign;
using static PadinaDesign.PD;

namespace SessionHopper.App.Screens;

/// <summary>What the Setup window shows.</summary>
internal static class SetupView
{
    internal static FrameworkElement Make(SetupModel model)
    {
        var steps = V(0, [.. model.Steps.Select(step =>
            step == model.Profiles ? Profiles(model) :
            step == model.History ? History(model) :
            step == model.Shell ? Terminals(model.Shell) :
            step == model.Tools ? Tools(model) :
            step == model.Plugin ? Plugin(model) :
            Checks(model))]);
        var promises = V(6, [.. model.Promises.Select(p => Label(p.Symbol, p.Text, PDFont.Small))]);
        var body = V(16, Marked(model.Text, PDFont.Body, wrap: true),
            Box(promises, PDColor.Window, PDRadius.Card, 12, 12, PDColor.Stroke), steps,
            Marked(model.Tip, PDFont.Caption, PDColor.SecondaryInk, wrap: true),
            Text(model.Disclaimer, PDFont.Small, PDColor.SecondaryInk, wrap: true));
        var sheet = new PDSetupSheet(model.Title, "", body, [SettingLines.Button(model.Close)], scrolls: true);
        WelcomeView.SheetKeys(sheet, model.Close);
        return sheet;
    }

    private static FrameworkElement Profiles(SetupModel model)
    {
        var rows = V(8);
        var empty = new Border();
        var found = Said("", PDFont.Body, wrap: true);
        var useThese = SettingLines.Button(model.UseThese);
        var foundRow = new ActionRow(found, new PDFlow(8, useThese));
        string? loginAt = null;
        var readRows = Rows<SetupProfile>(rows, row => row.Name, row =>
        {
            var words = Runs(PDFont.Body, ("", PDColor.Ink, false), ("  ", PDColor.Ink, false), ("", PDColor.SecondaryInk, false));
            words.TextWrapping = TextWrapping.Wrap;
            var title = (Run)words.Inlines.FirstInline;
            var folder = (Run)words.Inlines.LastInline;
            var loginView = new Border { Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center }.Margin(8, 0, 0, 0);
            var mark = Mark(Symbol.CheckCircle, PDColor.RoleInk(Look.Colour(Role.Ready)));
            mark.VerticalAlignment = VerticalAlignment.Center;
            var name = Fill(words, left: mark, right: loginView);
            var loginProblem = SettingLines.ProblemText();
            SettingLines.Watch(loginProblem, model.Profiles, () => SettingLines.Say(loginProblem,
                loginAt == row.Name && model.Profiles.Problem != model.UseThese.Problem ? model.Profiles.Problem : null));

            LoginBadge? shown = null;
            return (V(4, name, loginProblem.Margin(24, 0, 0, 0)), updated =>
            {
                title.Text = updated.Title;
                title.FlowDirection = Direction(updated.Title);
                folder.Text = updated.Folder;
                folder.FlowDirection = Direction(updated.Folder);
                if (shown == updated.Login) return;
                shown = updated.Login;
                loginView.Child = shown is { } badge
                    ? ProfilesView.Login(badge, () => model.LoginMenu(row.Name), () => loginAt = row.Name) : null;
                Show(loginView, loginView.Child is not null);
            });
        });

        var add = new PDButton(model.AddTitle, () =>
        {
            if (Window.GetWindow(rows) is { } owner) ProfileSheets.Show(owner, model.Add());
        }, model.AddTip, small: true);

        return Step(model.Profiles, V(8, empty, rows, foundRow, new PDFlow(8, add)), () =>
        {
            var profiles = model.ProfileRows;
            readRows(profiles);
            Show(rows, profiles.Count > 0);
            if (empty.Child is null && model.NothingFound is { } nothing) empty.Child = Marked(nothing, PDFont.Body, PDColor.SecondaryInk, wrap: true);
            Show(empty, model.NothingFound is not null);
            var discovered = model.Found;
            SettingLines.Say(found, discovered);
            Show(foundRow, discovered is not null || model.UseThese.Problem is not null);
        }, unplacedProblem: () => loginAt is null && model.Profiles.Problem != model.UseThese.Problem ? model.Profiles.Problem : null);
    }

    private static FrameworkElement History(SetupModel model)
    {
        var rows = V(8);
        var readRows = Rows<ShareRow>(rows, row => row.Name, row =>
        {
            var title = Said("", PDFont.Body, wrap: true);
            var actions = new PDFlow(8, SettingLines.Button(row.Preview, showProblem: false), SettingLines.Button(row.Share, showProblem: false));
            return (V(4, new ActionRow(title, actions), SettingLines.ProblemOf(row.Preview, row.Share)), updated => SettingLines.Say(title, updated.Title));
        });
        return Step(model.History, rows, () =>
        {
            var shares = model.ShareRows;
            readRows(shares);
            Show(rows, shares.Count > 0);
        });
    }

    private static FrameworkElement Terminals(ShellStep shell)
    {
        var status = Text("", PDFont.Body, wrap: true);
        var state = new Border();
        var changes = V(4);
        var terminals = V(4);
        var notes = V(4);
        var turnOn = SettingLines.Button(shell.TurnOn, showProblem: false);
        var turnOff = SettingLines.Button(shell.TurnOff, showProblem: false);
        var actions = new PDFlow(8, turnOn, turnOff).Margin(0, 5, 0, 0);
        var readChanges = Rows<string>(changes, line => Bullet(line, PDFont.Small, PDColor.Ink));
        var readTerminals = Rows<string>(terminals, line => Bullet(line, PDFont.Small, PDColor.Ink));
        var readNotes = Rows<string>(notes, line => Bullet(line, PDFont.Small, PDColor.SecondaryInk));

        return Step(shell, V(8, Fill(status, left: state), changes, terminals, notes, actions), () =>
        {
            SettingLines.Say(status, shell.Status);
            var ink = shell.Done ? PDColor.RoleInk(Look.Colour(Role.Ready)) : PDColor.SecondaryInk;
            status.Color(TextBlock.ForegroundProperty, ink);
            var glyph = Look.Glyph(shell.Done ? Symbol.CheckCircle : Symbol.EmptyCircle);
            if (state.Child is not TextBlock sign || sign.Text != glyph)
                state.Child = Icon(glyph, 14, ink).Margin(0, 0, 8);

            readChanges(shell.Changes);
            // What was just done stands in the box below.
            var sentences = shell.Shells.Select(terminal => terminal.Sentence).Except(shell.Result).ToArray();
            readTerminals(sentences);
            readNotes(shell.Notes);
            Show(changes, shell.Changes.Count > 0);
            Show(terminals, sentences.Length > 0);
            Show(notes, shell.Notes.Count > 0);
            Show(turnOn, !shell.Done || shell.Changes.Count > 0 || shell.TurnOn.Problem is not null);
            Show(turnOff, shell.Done || shell.TurnOff.Problem is not null);
        }, unplacedProblem: () => shell.Problem ?? shell.TurnOn.Problem ?? shell.TurnOff.Problem);
    }

    private static FrameworkElement Bullet(string text, PDFont font, string ink)
    {
        var dot = Text("•", font, ink).Margin(0, 0, 8, 0);
        dot.VerticalAlignment = VerticalAlignment.Top;
        return Fill(Said(text, font, ink, wrap: true), left: dot);
    }

    private static FrameworkElement Tools(SetupModel model) => Step(model.Tools, V(8,
        new PDSelectable(model.ToolPath, PDFont.Code) { IsReadOnlyCaretVisible = true },
        SettingLines.Buttons(model.CopyTool, model.MakeTool)));

    private static FrameworkElement Plugin(SetupModel model)
    {
        var rows = new PDFlow(10);
        var readRows = Rows<(string Title, bool Has)>(rows, row => Fill(Said(row.Title, PDFont.Body, wrap: true), left:
            Mark(row.Has ? Symbol.CheckCircle : Symbol.EmptyCircle,
                row.Has ? PDColor.RoleInk(Look.Colour(Role.Ready)) : PDColor.SecondaryInk)));
        var actions = SettingLines.Buttons(model.CheckPlugin, model.InstallPlugin);
        return Step(model.Plugin, V(8, rows, actions), () =>
        {
            var plugins = model.PluginRows;
            readRows(plugins);
            Show(rows, plugins.Count > 0);
        });
    }

    private static FrameworkElement Checks(SetupModel model)
    {
        var rows = V(4);
        var readRows = Rows<CheckRow>(rows, row => Said(row.Text, PDFont.Caption,
            row.Warning ? PDColor.RoleInk(Look.Colour(Role.Turn)) : PDColor.SecondaryInk, wrap: true));
        return Step(model.Checks, V(8, new PDFlow(8, SettingLines.Button(model.RunChecks)), rows), () =>
        {
            var checks = model.CheckRows;
            readRows(checks);
            Show(rows, checks.Count > 0);
        }, last: true);
    }

    private static FrameworkElement Step(SetupStep step, UIElement content, Action? read = null, bool last = false, Func<string?>? unplacedProblem = null)
    {
        var heading = Marked(step.Title, PDFont.Title, wrap: true).Heading(2);
        heading.MinHeight = 26;
        AutomationProperties.SetPositionInSet(heading, step.Number);
        var number = new PDSign(PDColor.AccentPale, PDColor.Accent, PDIcon.Initials(step.Number.ToString(CultureInfo.InvariantCulture)), 26);
        var done = new PDSign(Look.Colour(Role.Ready), Look.Icon(Symbol.Check), 26);
        var failed = new PDSign(Look.Colour(Role.Fix), Look.Icon(Symbol.Exclamation), 26);
        var progress = new ProgressBar { IsIndeterminate = true, Width = 26, Height = 5, Focusable = false }
            .Color(ProgressBar.ForegroundProperty, PDColor.Accent).Named(step.Title);
        var marker = new Grid { Width = 26, Height = 26, Children = { number, done, failed, progress } };
        var rail = new DockPanel { Margin = new Thickness(0, 0, 10, 0) };
        DockPanel.SetDock(marker, Dock.Top);
        rail.Children.Add(marker);
        if (!last)
            rail.Children.Add(new Border { Width = 1, Margin = new Thickness(0, 3, 0, 3) }.Color(Border.BackgroundProperty, PDColor.Stroke));
        else rail.LastChildFill = false;

        var problem = SettingLines.ProblemText();
        var result = new PDSelectable("", PDFont.Code) { IsReadOnlyCaretVisible = true };
        var log = Box(result, PDColor.Soft, PDRadius.Quote, 10, 8);
        var body = Fill(V(8, heading, Marked(step.Text, PDFont.Caption, PDColor.SecondaryInk, wrap: true), content, problem, log)
            .Margin(0, 0, 0, last ? 0 : 12), left: rail);

        SettingLines.Watch(body, step, () =>
        {
            read?.Invoke();
            Show(number, !step.Busy && !step.Done && step.Problem is null);
            Show(done, !step.Busy && step.Done && step.Problem is null);
            Show(failed, !step.Busy && step.Problem is not null);
            Show(progress, step.Busy);
            AutomationProperties.SetItemStatus(heading, step.Problem ?? "");
            SettingLines.Say(problem, unplacedProblem?.Invoke());
            var lines = string.Join('\n', step.Result);
            if (result.Text != lines)
            {
                var start = result.SelectionStart;
                var length = result.SelectionLength;
                result.Text = lines;
                result.FlowDirection = Direction(lines);
                result.Select(Math.Min(start, lines.Length), Math.Min(length, Math.Max(0, lines.Length - start)));
            }
            Show(log, step.Result.Count > 0);
        });
        return body;
    }

    private static FrameworkElement Label(Symbol symbol, string text, PDFont font) => Fill(Marked(text, font, wrap: true), left: Mark(symbol, PDColor.Ink));

    private static FrameworkElement Mark(Symbol symbol, string colour) => new Border { Width = 24, Height = 20, VerticalAlignment = VerticalAlignment.Top,
        Child = Icon(Look.Glyph(symbol), 14, colour).Margin(0, 0, 8, 0) };

    private static void Show(UIElement element, bool visible) => element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

    private sealed class ActionRow : Panel
    {
        private const double Gap = 8;
        private readonly UIElement name, actions;
        private bool below;

        internal ActionRow(UIElement name, UIElement actions)
        {
            (this.name, this.actions) = (name, actions);
            Children.Add(name);
            Children.Add(actions);
        }

        protected override Size MeasureOverride(Size room)
        {
            var available = new Size(room.Width, double.PositiveInfinity);
            name.Measure(available);
            actions.Measure(available);
            var words = name.DesiredSize;
            var buttons = actions.DesiredSize;
            below = words.Width + Gap + buttons.Width > room.Width;
            return below
                ? new Size(Math.Max(words.Width, buttons.Width), words.Height + Gap + buttons.Height)
                : new Size(words.Width + Gap + buttons.Width, Math.Max(words.Height, buttons.Height));
        }

        protected override Size ArrangeOverride(Size size)
        {
            var words = name.DesiredSize;
            var buttons = actions.DesiredSize;
            var nameTop = below ? 0 : (size.Height - words.Height) / 2;
            var actionTop = below ? words.Height + Gap : (size.Height - buttons.Height) / 2;
            var actionWidth = Math.Min(size.Width, buttons.Width);
            name.Arrange(new Rect(0, nameTop, below ? size.Width : Math.Max(0, size.Width - actionWidth - Gap), words.Height));
            actions.Arrange(new Rect(below ? 0 : size.Width - actionWidth, actionTop, actionWidth, buttons.Height));
            return size;
        }
    }

    private static Action<IReadOnlyList<T>> Rows<T>(Panel panel, Func<T, FrameworkElement> make) where T : notnull =>
        Rows<T>(panel, row => row, row => (make(row), null));

    private static Action<IReadOnlyList<T>> Rows<T>(Panel panel, Func<T, object> key,
        Func<T, (FrameworkElement View, Action<T>? Read)> make)
    {
        (object Key, FrameworkElement View, Action<T>? Read)[] current = [];
        return rows =>
        {
            // Keep controls for unchanged rows attached, including when another row is inserted or removed.
            var available = current.ToLookup(row => row.Key);
            var slots = new Dictionary<object, int>();
            var next = rows.Select(row =>
            {
                var id = key(row);
                var slot = slots.GetValueOrDefault(id);
                slots[id] = slot + 1;
                var item = available[id].ElementAtOrDefault(slot);
                if (item.View is null)
                {
                    var (view, read) = make(row);
                    item = (id, view, read);
                }
                item.Read?.Invoke(row);
                return item;
            }).ToArray();
            if (current.SequenceEqual(next)) return;

            foreach (var item in current.Except(next)) panel.Children.Remove(item.View);
            for (var i = 0; i < next.Length; i++)
            {
                var child = next[i].View;
                if (i < panel.Children.Count && panel.Children[i] == child) continue;
                if (child.IsKeyboardFocusWithin)
                {
                    while (panel.Children[i] != child)
                    {
                        var before = panel.Children[i];
                        panel.Children.RemoveAt(i);
                        panel.Children.Add(before);
                    }
                    continue;
                }
                panel.Children.Remove(child);
                panel.Children.Insert(i, child);
            }
            current = next;
        };
    }
}
