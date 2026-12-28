using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using PadinaDesign;

namespace SessionHopper.App.Screens;

internal static class ProfileSheets
{
    internal static void Show(Window owner, RenameModel model)
    {
        var window = Sheet(owner, model.Title, Make(model), 380);
        model.Finished += window.Close;
        try { window.ShowDialog(); }
        finally { model.Finished -= window.Close; }
    }

    internal static void Show(Window owner, AddProfileModel model)
    {
        var window = Sheet(owner, model.Title, Make(model), 530);
        model.Finished += window.Close;
        try { window.ShowDialog(); }
        finally { model.Finished -= window.Close; }
    }

    private static PDWindow Sheet(Window owner, string title, FrameworkElement body, double width)
    {
        var work = PDScreen.Room(owner);
        body.MaxHeight = Math.Max(1, work.Height - 48);
        return new PDWindow(title, body, Math.Min(width, work.Width))
        {
            Owner = owner,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
    }

    internal static FrameworkElement Make(RenameModel model)
    {
        var field = new TextBox { Text = model.Text, FlowDirection = PD.Direction(model.Text) }.Named(model.FieldName);
        PDHint.SetText(field, model.Hint);
        field.TextChanged += (_, _) =>
        {
            field.FlowDirection = PD.Direction(field.Text);
            if (field.Text != model.Text) model.Set(field.Text);
        };
        var note = PD.Text(model.Note, PDFont.Caption, PDColor.SecondaryInk, wrap: true);
        var save = new Press(() => model.Rename.Title, () => model.Rename.Tip, async () =>
        {
            await model.Rename.Run();
            return default; // The model's problem belongs under the field and clears as the draft changes.
        }, () => model.Rename.Enabled, model.Rename.Filled);
        AutomationProperties.SetLiveSetting(note, AutomationLiveSetting.Polite);
        var content = PD.V(8, field, note);
        var sheet = new PDSetupSheet(model.Title, "", content, [SettingLines.Button(model.Cancel), SettingLines.Button(save)],
            scrolls: true, sign: new PDSign(Look.Colour(Role.News), PDGlyph.Edit));
        sheet.Loaded += (_, _) => field.Focus();
        Keys(sheet, () => save, () => model.Cancel);
        SettingLines.Watch(sheet, model, () =>
        {
            if (field.Text != model.Text && !field.IsKeyboardFocusWithin) field.Text = model.Text;
            note.Text = model.Problem ?? model.Note;
            note.Color(TextBlock.ForegroundProperty, model.Problem is null ? PDColor.SecondaryInk : PDColor.RoleInk(Look.Colour(Role.Fix)));
            AutomationProperties.SetItemStatus(field, model.Problem ?? "");
        });
        return sheet;
    }

    internal static FrameworkElement Make(AddProfileModel model)
    {
        const double fieldWidth = 232;
        var (key, password) = SettingLines.DraftSecret(model.Key, fieldWidth);

        var kind = new PDGroup("", new PDBlock(SettingLines.Choice(model.Kind, showTitle: false)));
        var details = new Border();
        var folder = PD.Text("", PDFont.Caption, PDColor.SecondaryInk, wrap: true);
        var history = PD.Text("", PDFont.Caption, PDColor.SecondaryInk, wrap: true);
        var notes = new Border();
        var created = new Border();
        var footer = new PDFlow(8);
        var problem = SettingLines.ProblemText();
        var body = PD.V(12, kind, details, folder, notes, history, created, problem);
        var sheet = new PDSetupSheet(model.Title, "", body, [footer], scrolls: true);
        var fields = new Dictionary<SettingLine, UIElement>();
        Border? secret = null;
        IReadOnlyList<Press> previous = [], active = [];
        ProfileKind? shown = null;
        var complete = false;
        var submitting = false;
        Press? add = null;

        Press WithPassword(Press press) => new(() => press.Title, () => press.Tip, async () =>
        {
            submitting = true;
            try
            {
                Task<Outcome> pending;
                // Run takes the key before it hands the save to the worker. The field keeps it for a second try; the sheet that closes clears it.
                model.Key.Text = password.Password;
                try { pending = press.Run(); }
                finally { model.Key.Text = ""; }
                return await pending;
            }
            finally
            {
                submitting = false;
                add?.Tell();
            }
        }, () =>
        {
            if (submitting) return false;
            using var typed = password.SecurePassword;
            if (typed.Length == 0) return false;
            // Check the other fields through the model without reading the password.
            model.Key.Text = "•";
            try { return press.Enabled; }
            finally { model.Key.Text = ""; }
        }, press.Filled);

        void Refresh()
        {
            var choice = (ProfileKind)model.Kind.Value;
            bool isComplete = model.CreatedText is not null;
            kind.Visibility = isComplete ? Visibility.Collapsed : Visibility.Visible;
            var changed = choice != shown || isComplete != complete;
            var focusWasInside = sheet.IsKeyboardFocusWithin;
            if (changed)
            {
                complete = isComplete;
                shown = choice;
                if (secret is not null) secret.Child = null;
                details.Child = null;
                notes.Child = model.Share is { } share ? SettingLines.Line(share, checkBox: true)
                    : model.GetKey is { } get ? SettingLines.Link(get) : null;
                notes.Visibility = notes.Child is null ? Visibility.Collapsed : Visibility.Visible;
                if (complete)
                {
                    created.Child = PD.V(8, PD.Text(model.CreatedText!, PDFont.Body, wrap: true),
                        new PDSelectable(model.LoginCommand ?? "", PDFont.Code));
                }
                else
                {
                    var forms = model.Groups.Skip(1).ToArray();
                    details.Child = PD.V(12, [.. forms.Select((group, i) => new PDGroup(i == 0 ? group.Title ?? "" : model.ModelNamesTitle,
                        group.Caption ?? "", null, [.. group.Lines.Select(Field)]))]);
                }
                created.Visibility = complete ? Visibility.Visible : Visibility.Collapsed;
                details.Visibility = complete ? Visibility.Collapsed : Visibility.Visible;
            }

            SettingLines.Say(folder, model.Folder ?? model.KeyNote);
            SettingLines.Say(history, model.HistoryNote);
            SettingLines.Say(problem, model.Problem);
            var buttons = model.Buttons;
            if (changed || !previous.SequenceEqual(buttons))
            {
                previous = buttons;
                add = !complete && choice != ProfileKind.Claude ? WithPassword(buttons[^1]) : null;
                active = add is null ? buttons : [.. buttons.Take(buttons.Count - 1), add];
                footer.Children.Clear();
                foreach (var press in active) footer.Children.Add(SettingLines.Button(press, showProblem: false));
                if (complete && focusWasInside) sheet.Dispatcher.BeginInvoke(() => footer.MoveFocus(new TraversalRequest(FocusNavigationDirection.First)));
            }
            add?.Tell();
        }

        password.PasswordChanged += (_, _) => add?.Tell();
        sheet.Unloaded += (_, _) => password.Clear();
        SettingLines.Watch(sheet, model, Refresh);
        Keys(sheet, () => active.FirstOrDefault(p => p.Filled), () => complete ? null : active.FirstOrDefault());
        return sheet;

        UIElement Field(SettingLine line)
        {
            if (ReferenceEquals(line, model.Key)) return secret = new Border { Child = key };
            if (!fields.TryGetValue(line, out var field))
                fields.Add(line, field = SettingLines.Line(line, fieldWidth: fieldWidth));
            if (field is FrameworkElement { Parent: Panel parent }) parent.Children.Remove(field);
            return field;
        }
    }

    private static void Keys(PDSetupSheet sheet, Func<Press?> enter, Func<Press?> escape)
    {
        KeyboardNavigation.SetTabIndex(sheet.Children[^1], 0);
        KeyboardNavigation.SetTabIndex(sheet.Children[1], 1);
        sheet.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Enter or Key.Escape) || Keyboard.Modifiers != ModifierKeys.None) return;
            if (e.Key == Key.Enter && Keyboard.FocusedElement is Hyperlink) return;
            for (var target = e.OriginalSource as Visual; target is not null && target != sheet; target = VisualTreeHelper.GetParent(target) as Visual)
            {
                if (target is ComboBox { IsDropDownOpen: true } || e.Key == Key.Enter && target is ButtonBase) return;
            }
            e.Handled = true;
            if (e.IsRepeat) return;
            if ((e.Key == Key.Enter ? enter() : escape()) is { } press) _ = press.Run();
            else if (e.Key == Key.Escape) Window.GetWindow(sheet)?.Close();
        };
    }
}
