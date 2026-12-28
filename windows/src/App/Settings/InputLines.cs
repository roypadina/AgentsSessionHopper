using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PadinaDesign;
using WpfControl = System.Windows.Controls.Control;

namespace SessionHopper.App.Screens;

internal static partial class SettingLines
{
    internal static UIElement Line(SettingLine line, bool checkBox = false, double? fieldWidth = null)
    {
        var view = line switch
        {
            ToggleLine value => checkBox ? CheckBoxLine(value, () => value.On, on => _ = value.Set(on)) : Toggle(value),
            StepperLine value => Stepper(value),
            ChoiceLine value => Choice(value),
            TimeLine value => Time(value),
            DaysLine value => Days(value),
            FieldLine { Secret: true } value => Secret(value),
            FieldLine value => Field(value, fieldWidth),
            EditorLine value => Editor(value),
            InfoLine value => Info(value),
            ButtonsLine value => Actions(value),
            CopyLine value => Copy(value),
            ChecksLine value => Checks(value),
            SignInLine value => SignIn(value, checkBox),
            ShortcutLine value => Shortcut(value),
            CloudJobLine value => CloudJob(value),
            _ => throw new ArgumentOutOfRangeException(nameof(line)),
        };
        if (line.Indented) view.Margin = new Thickness(16, 0, 0, 0);
        return view;
    }

    private static void ReadRow(PDLine row, SettingLine line, FrameworkElement? input, Action? read = null, bool ownsProblem = true)
    {
        var labels = (PDStack)row.Children[0];
        var title = (TextBlock)labels.Children[0];
        title.TextWrapping = TextWrapping.Wrap;
        var caption = labels.Children.Count > 1 ? (TextBlock)labels.Children[1] : PD.Text("", PDFont.Caption, PDColor.SecondaryInk, wrap: true);
        if (labels.Children.Count == 1) labels.Children.Add(caption);

        Watch(row, line, () =>
        {
            Say(title, line.Title);
            Say(caption, line.Caption);
            row.IsEnabled = line.Enabled;
            if (ownsProblem)
            {
                row.Problem = line.Problem ?? "";
                ((DockPanel)row.Children[1]).FlowDirection = PD.Direction(line.Problem);
            }
            input?.Named(line.Spoken, line.Caption ?? "");
            if (input is not null && ownsProblem) AutomationProperties.SetItemStatus(input, line.Problem ?? "");
            read?.Invoke();
        });
    }

    private static FrameworkElement Toggle(ToggleLine line)
    {
        var row = new PDToggle(line.Title, line.On, on => _ = line.Set(on));
        var box = (CheckBox)row.Children[^1];
        ReadRow(row, line, box, () => row.On = line.On);
        return row;
    }

    private static FrameworkElement CheckBoxLine(SettingLine line, Func<bool> on, Action<bool> set, Func<bool>? available = null)
    {
        var title = PD.Said("", PDFont.Body, wrap: true);
        var box = new CheckBox { Content = title, VerticalAlignment = VerticalAlignment.Top };
        box.Click += (_, _) => set(box.IsChecked == true);
        return WithoutTitle(line, box, box, () =>
        {
            Say(title, line.Title);
            box.IsChecked = on();
        }, available);
    }

    private static FrameworkElement WithoutTitle(SettingLine line, FrameworkElement control, FrameworkElement input,
        Action? read = null, Func<bool>? available = null)
    {
        var caption = PD.Said("", PDFont.Caption, PDColor.SecondaryInk, wrap: true);
        var problem = ProblemText();
        var body = PD.V(4, control, caption, problem);
        Watch(body, line, () =>
        {
            body.IsEnabled = line.Enabled && (available?.Invoke() ?? true);
            input.Named(line.Spoken, line.Caption ?? "");
            AutomationProperties.SetItemStatus(input, line.Problem ?? "");
            Say(caption, line.Caption);
            Say(problem, line.Problem);
            read?.Invoke();
        });
        return body;
    }

    private static FrameworkElement Stepper(StepperLine line)
    {
        var amount = PD.Said("", PDFont.Body, wrap: true);
        AutomationProperties.SetLiveSetting(amount, AutomationLiveSetting.Polite);
        // The model keeps the exact value and bounds, including values written by hand to the config.
        var less = PDButton.OnlyIcon(PDGlyph.Remove, $"{line.Spoken}: less", () => { }, PDButtonKind.Quiet, 12);
        var more = PDButton.OnlyIcon(PDGlyph.Add, $"{line.Spoken}: more", () => { }, PDButtonKind.Quiet, 12);
        var control = new PDFlow(6, less, amount, more);
        var row = new PDLine(line.Title, control: control);
        double? pending = null;
        var revision = 0;
        less.Click += (_, _) => Change(-line.Step);
        more.Click += (_, _) => Change(line.Step);
        ReadRow(row, line, control, Show);
        return row;

        async void Change(double step)
        {
            // Two quick presses should still take two steps while the file worker catches up.
            var value = Math.Clamp((pending ?? line.Value) + step, line.Least, line.Most);
            var change = ++revision;
            pending = value;
            Show();
            try { await line.Set(value); }
            finally
            {
                if (revision == change)
                {
                    pending = null;
                    if (row.IsLoaded) Show();
                }
            }
        }

        void Show()
        {
            var value = pending ?? line.Value;
            var text = pending is null ? line.Text : line.TextOf(value);
            Say(amount, text);
            less.IsEnabled = value > line.Least;
            more.IsEnabled = value < line.Most;
            AutomationProperties.SetItemStatus(less, text);
            AutomationProperties.SetItemStatus(more, text);
        }
    }

    internal static FrameworkElement Choice(ChoiceLine line, bool showTitle = true, double width = double.NaN)
    {
        if (line.Radio) return Radios(line, showTitle);

        var box = new ComboBox { Width = width, MaxWidth = 300, Height = double.NaN, MinHeight = 32 };
        var control = line.Button is { } press ? new PDFlow(8, box, Button(press)) : (FrameworkElement)box;
        ChoiceOption[] options = [];
        var reading = false;
        box.SelectionChanged += (_, _) =>
        {
            if (!reading && box.SelectedItem is ComboBoxItem { Tag: int value }) _ = line.Set(value);
        };
        // WPF picks the next entry when the wheel turns over a closed list that has the keyboard. The page has to scroll instead.
        box.PreviewMouseWheel += (_, e) =>
        {
            if (box.IsDropDownOpen) return;
            e.Handled = true;
            (VisualTreeHelper.GetParent(box) as UIElement)?.RaiseEvent(
                new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = UIElement.MouseWheelEvent });
        };
        if (!showTitle) return WithoutTitle(line, control, box, Read);
        var row = new PDLine(line.Title, control: control);
        ReadRow(row, line, box, Read);
        return row;

        void Read()
        {
            reading = true;
            try
            {
                var next = line.Options;
                if (!options.SequenceEqual(next))
                {
                    options = next.ToArray();
                    box.Items.Clear();
                    foreach (var option in options)
                    {
                        if (option.Divided)
                            box.Items.Add(new ComboBoxItem { Content = new Separator(), IsEnabled = false, Focusable = false });
                        box.Items.Add(new ComboBoxItem { Tag = option.Value, Content = PD.Said(option.Text, PDFont.Body, wrap: true) }.Named(option.Text));
                    }
                }
                box.SelectedItem = box.Items.OfType<ComboBoxItem>().FirstOrDefault(item => item.Tag is int value && value == line.Value);
            }
            finally { reading = false; }
        }
    }

    private static FrameworkElement Radios(ChoiceLine line, bool showTitle)
    {
        var choices = PD.V(4);
        KeyboardNavigation.SetTabNavigation(choices, KeyboardNavigationMode.Once);
        ChoiceOption[] options = [];
        RadioButton[] buttons = [];
        var group = Guid.NewGuid().ToString();
        var control = line.Button is { } press ? new PDFlow(8, choices, Button(press)) : (FrameworkElement)choices;
        choices.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Up or Key.Down or Key.Left or Key.Right) || e.OriginalSource is not RadioButton selected) return;
            var at = Array.IndexOf(buttons, selected);
            if (at < 0) return;
            var next = (at + (e.Key is Key.Down or Key.Right ? 1 : buttons.Length - 1)) % buttons.Length;
            buttons[next].Focus();
            buttons[next].IsChecked = true;
            _ = line.Set(options[next].Value);
            e.Handled = true;
        };
        if (!showTitle) return WithoutTitle(line, control, choices, Read);
        var row = new PDLine(line.Title, control: control);
        ReadRow(row, line, choices, Read);
        return row;

        void Read()
        {
            var next = line.Options;
            if (!options.SequenceEqual(next))
            {
                var focused = (Keyboard.FocusedElement as RadioButton)?.Tag;
                options = next.ToArray();
                buttons = options.Select(option =>
                {
                    var button = new RadioButton
                    {
                        GroupName = group, Tag = option.Value, MinHeight = 26,
                        Content = PD.Said(option.Text, PDFont.Body, wrap: true),
                    }.Named(option.Text);
                    button.Click += (_, _) => _ = line.Set(option.Value);
                    return button;
                }).ToArray();
                KeepChildren(choices, buttons);
                if (focused is not null) buttons.FirstOrDefault(button => Equals(button.Tag, focused))?.Focus();
            }
            for (var i = 0; i < options.Length; i++) buttons[i].IsChecked = options[i].Value == line.Value;
        }
    }

    /// <summary>The library keeps the field beside its two arrows and has no name for it.</summary>
    private static TextBox Field(PDTime time) => ((Panel)time.Children[^1]).Children.OfType<TextBox>().First();

    private static FrameworkElement Time(TimeLine line)
    {
        Action<TimeOnly>? chosen = null;
        var row = new PDTime(line.Title, Clock(line.Minutes), value => chosen?.Invoke(value));
        var box = Field(row);
        var problem = ProblemText().Margin(16, 0, 16, 7);
        var pending = 0;
        chosen = Change;
        ReadRow(row, line, box, Read, ownsProblem: false);
        box.LostKeyboardFocus += (_, _) => box.Dispatcher.BeginInvoke(DispatcherPriority.DataBind, Read);
        return PD.V(0, row, problem);

        async void Change(TimeOnly value)
        {
            pending++;
            try { await line.Set(Minutes(value)); }
            finally
            {
                pending--;
                if (row.IsLoaded) Read();
            }
        }

        void Read()
        {
            var value = Clock(line.Minutes);
            var editing = box.IsKeyboardFocusWithin && box.Text != row.Value.ToString("t", CultureInfo.CurrentCulture);
            if (pending == 0 && !editing && row.Value != value)
                ReplaceText(box, () => row.Value = value);
            Say(problem, line.Problem);
            AutomationProperties.SetItemStatus(box, line.Problem ?? row.Problem);
        }
    }

    private static TimeOnly Clock(int minutes) => TimeOnly.FromTimeSpan(TimeSpan.FromMinutes(minutes));
    private static int Minutes(TimeOnly time) => time.Hour * 60 + time.Minute;

    private static FrameworkElement Days(DaysLine line)
    {
        var choices = new PDFlow(4);
        KeyboardNavigation.SetDirectionalNavigation(choices, KeyboardNavigationMode.Cycle);
        var buttons = new Dictionary<int, ToggleButton>();
        var row = new PDLine(line.Title, control: choices);
        ReadRow(row, line, choices, () =>
        {
            List<UIElement> visible = [];
            foreach (var day in line.Days)
            {
                var number = day.Number;
                if (!buttons.TryGetValue(number, out var button))
                {
                    buttons.Add(number, button = new ToggleButton { MinWidth = 32, MinHeight = 28, Padding = new Thickness(5, 0, 5, 1) });
                    button.Click += (_, _) => _ = line.Set(number, button.IsChecked == true);
                    button.Content = PD.Said("", PDFont.Caption, wrap: true);
                }
                Say((TextBlock)button.Content, day.Short);
                button.Named(day.Name).Tip(day.Name);
                button.IsChecked = day.On;
                button.SetResourceReference(FrameworkElement.StyleProperty, day.On ? "PD.Tinted" : "PD.Quiet");
                visible.Add(button);
            }
            KeepChildren(choices, visible);
        });
        return row;
    }

    private static FrameworkElement Field(FieldLine line, double? width)
    {
        var reading = false;
        var button = line.Button is { } press ? Button(press, showProblem: true, () => line.Problem) : null;
        var row = new PDField(line.Title, line.Text, value => { if (!reading) _ = line.Set(value); },
            width: width ?? (button is null ? 270 : 200), button: button);
        var box = row.Box;

        void ReadText()
        {
            if (box.IsKeyboardFocusWithin || box.Text == line.Text) return;
            reading = true;
            try { ReplaceText(box, () => box.Text = line.Text); }
            finally { reading = false; }
        }

        ReadRow(row, line, box, () =>
        {
            PDHint.SetText(box, line.Hint);
            box.Named(line.Spoken, line.Caption ?? line.Hint);
            ReadText();
        });
        box.LostKeyboardFocus += (_, _) => box.Dispatcher.BeginInvoke(DispatcherPriority.DataBind, ReadText);
        SubmitOnEnter(box, line);
        return row;
    }

    private static FrameworkElement Secret(FieldLine line)
    {
        var reading = false;
        var button = line.Button is { } press ? Button(press, showProblem: true, () => line.Problem) : null;
        var row = new PDSecret(line.Title, value => { if (!reading) _ = line.Set(value); }, width: button is null ? 270 : 200, button: button);
        var box = row.Box;

        void Clear()
        {
            reading = true;
            try { box.Clear(); }
            finally { reading = false; }
        }

        ReadRow(row, line, box, () =>
        {
            PDHint.SetText(box, line.Hint);
            box.Named(line.Spoken, line.Hint.Length > 0 ? line.Hint : line.Caption ?? "");
            using var current = box.SecurePassword;
            if (line.Text.Length == 0 && current.Length > 0) Clear();
        });
        row.Unloaded += (_, _) =>
        {
            Clear();
            if (line.Text.Length > 0) _ = line.Set("");
        };
        SubmitOnEnter(box, line);
        return row;
    }

    internal static (PDLine Row, PasswordBox Box) DraftSecret(FieldLine line, double width)
    {
        // The Add sheet reads the draft at submission time.
        var box = new PasswordBox { Width = width };
        var row = new PDLine(line.Title, control: box, said: true);
        ReadRow(row, line, box, () =>
        {
            PDHint.SetText(box, line.Hint);
            box.Named(line.Spoken, line.Hint);
        });
        return (row, box);
    }

    private static void SubmitOnEnter(WpfControl box, FieldLine line)
    {
        box.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None) return;
            e.Handled = true;
            if (!e.IsRepeat) _ = line.Submit();
        };
    }

    private static void ReplaceText(TextBox box, Action write)
    {
        var start = box.SelectionStart;
        var length = box.SelectionLength;
        var offset = box.VerticalOffset;
        write();
        box.Select(Math.Min(start, box.Text.Length), Math.Min(length, Math.Max(0, box.Text.Length - start)));
        box.ScrollToVerticalOffset(offset);
    }

    private static FrameworkElement Editor(EditorLine line)
    {
        var editor = new PDEditor(line.Spoken, line.Text, text => _ = line.Set(LineBreaks(text)), line.Height);
        var box = ((PDStack)editor.Child).Children.OfType<TextBox>().Single();
        var caption = PD.Said("", PDFont.Caption, PDColor.SecondaryInk, wrap: true);
        var buttons = new PDFlow(8);
        var presses = new ConditionalWeakTable<Press, FrameworkElement>();
        var bar = new PDLine("", control: buttons, said: true);
        var note = (TextBlock)((PDStack)bar.Children[0]).Children[0];
        note.FontWeight = FontWeights.Normal;
        note.TextWrapping = TextWrapping.Wrap;
        note.SetResourceReference(TextBlock.ForegroundProperty, PDColor.SecondaryInk);
        var body = PD.V(0, new PDBlock(PD.V(5, caption, editor)), bar);

        void ReadText()
        {
            if (!box.IsKeyboardFocusWithin && LineBreaks(editor.Text) != LineBreaks(line.Text))
                ReplaceText(box, () => editor.Text = line.Text);
        }

        Watch(body, line, () =>
        {
            body.IsEnabled = line.Enabled;
            box.Named(line.Spoken, line.Caption ?? "");
            editor.Problem = line.Problem ?? "";
            Say(caption, line.Caption);
            Say(note, line.Note);
            KeepChildren(buttons, line.Buttons.Select(press => presses.GetValue(press, p => Button(p, showProblem: true, () => line.Problem))).ToArray());
            bar.Visibility = line.Note is not null || line.Buttons.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            ReadText();
        });
        box.LostKeyboardFocus += (_, _) => box.Dispatcher.BeginInvoke(DispatcherPriority.DataBind, ReadText);
        return body;
    }

    private static string LineBreaks(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);
}
