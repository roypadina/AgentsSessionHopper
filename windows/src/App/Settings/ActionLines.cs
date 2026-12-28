using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using PadinaDesign;

namespace SessionHopper.App.Screens;

internal static partial class SettingLines
{
    private static FrameworkElement Info(InfoLine line)
    {
        var words = PD.Said("", PDFont.Body, PDColor.SecondaryInk, wrap: true);
        var row = new PDLine(line.Title, control: words);
        ReadRow(row, line, null, () =>
        {
            Say(words, line.Text);
            words.SetResourceReference(TextBlock.ForegroundProperty, line.Warning ? PDColor.RoleInk(Look.Colour(Role.Turn)) : PDColor.SecondaryInk);
        });
        return row;
    }

    private static FrameworkElement Actions(ButtonsLine line)
    {
        var note = PD.Said("", PDFont.Body, PDColor.SecondaryInk, wrap: true);
        var flow = new PDFlow(8, note);
        foreach (var press in line.Buttons) flow.Children.Add(Button(press, showProblem: false));
        var row = new PDLine(line.Title, control: flow);
        ReadRow(row, line, flow, () => Say(note, line.Note));
        return row;
    }

    private static FrameworkElement Copy(CopyLine line)
    {
        // The model owns copying, including the failure message.
        var words = new PDSelectable(line.Text, PDFont.Code)
        {
            IsReadOnlyCaretVisible = true,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var caption = PD.Said("", PDFont.Caption, PDColor.SecondaryInk, wrap: true);
        var body = new PDBlock(PD.V(5, caption, PD.Fill(words, right: Button(line.Copy, showProblem: false).Margin(8))));
        var problem = ProblemText();
        var view = PD.V(4, body, problem.Margin(16, 0, 16, 7));
        Watch(view, line, () =>
        {
            view.IsEnabled = line.Enabled;
            if (words.Text != line.Text) ReplaceText(words, () => words.Text = line.Text);
            words.FlowDirection = PD.Direction(line.Text);
            words.Named(line.Spoken, line.Caption ?? "").Tip(line.Text);
            Say(caption, line.Caption);
            Say(problem, line.Problem ?? line.Copy.Problem);
        });
        Watch(problem, line.Copy, () => Say(problem, line.Problem ?? line.Copy.Problem));
        return view;
    }

    private static FrameworkElement Checks(ChecksLine line)
    {
        // Side by side at the right, so that the boxes of all rows stand in columns.
        var boxes = new PDFlow(16, [.. line.Boxes.Select(Box)]) { HorizontalAlignment = HorizontalAlignment.Right };
        var row = new PDLine(line.Title, control: boxes);
        ReadRow(row, line, boxes);
        return row;

        UIElement Box(ToggleLine model)
        {
            var check = new CheckBox { MinHeight = 26 };
            check.SetResourceReference(FrameworkElement.StyleProperty, typeof(CheckBox));
            check.Click += (_, _) => _ = model.Set(check.IsChecked == true);
            var title = PD.Said("", PDFont.Body, wrap: true);
            var caption = PD.Said("", PDFont.Caption, PDColor.SecondaryInk, wrap: true);
            var problem = ProblemText();
            check.Content = PD.V(2, title, caption, problem);
            Watch(check, model, () =>
            {
                Say(title, model.Title);
                Say(caption, model.Caption);
                Say(problem, model.Problem);
                check.IsEnabled = model.Enabled;
                check.IsChecked = model.On;
                check.Named(model.Spoken, model.Caption ?? "");
                AutomationProperties.SetItemStatus(check, model.Problem ?? "");
            });
            return check;
        }
    }

    private static FrameworkElement SignIn(SignInLine line, bool checkBox)
    {
        var action = Button(line.OpenSettings, showProblem: true);
        action.HorizontalAlignment = checkBox ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        FrameworkElement settings = checkBox ? action : new PDBlock(action);
        Watch(settings, line, () =>
        {
            settings.IsEnabled = line.Enabled;
            settings.Visibility = line.Blocked ? Visibility.Visible : Visibility.Collapsed;
        });
        if (checkBox)
            return PD.V(4, CheckBoxLine(line, () => line.On, on => _ = line.Set(on), () => !line.Blocked), settings);

        var row = new PDToggle(line.Title, line.On, on => _ = line.Set(on));
        var box = (CheckBox)row.Children[^1];
        ReadRow(row, line, box, () =>
        {
            row.IsEnabled = line.Enabled && !line.Blocked;
            row.On = line.On;
        });
        return PD.V(0, row, settings);
    }

    private static FrameworkElement Shortcut(ShortcutLine line)
    {
        var host = new Border();
        var displayed = line.Value;
        var recording = false;
        var pending = 0;

        void Recording(bool on)
        {
            if (recording == on) return;
            recording = on;
            line.Recording(on);
        }

        async void Write(string value)
        {
            displayed = value;
            pending++;
            try { await line.Set(value); }
            finally
            {
                pending--;
                if (host.IsLoaded) Read();
            }
        }

        void Read()
        {
            if (host.Child is PDShortcut && (recording || pending > 0 || displayed == line.Value)) return;
            var focused = host.IsKeyboardFocusWithin;
            displayed = line.Value;
            var row = new PDShortcut(line.Title, displayed, Write, Recording);
            ReadRow(row, line, (Border)row.Children[^1]);
            host.Child = row;
            if (focused) Recorder(row).Focus();
        }

        static PDButton Recorder(PDShortcut row) => ((PDStack)((Border)row.Children[^1]).Child).Children.OfType<PDButton>().First();

        host.PreviewKeyDown += (_, e) =>
        {
            if (!recording && displayed.Length == 0 || !host.IsEnabled || e.Key != Key.Delete || Keyboard.Modifiers != ModifierKeys.None) return;
            e.Handled = true;
            if (e.IsRepeat) return;
            // A second click on the recorder ends the recording.
            if (recording) Recorder((PDShortcut)host.Child).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            if (displayed.Length > 0) _ = line.Set("");
        };
        host.Unloaded += (_, _) => Recording(false);
        Watch(host, line, () =>
        {
            host.IsEnabled = line.Enabled;
            Read();
        });
        return host;
    }

    private static FrameworkElement CloudJob(CloudJobLine line)
    {
        var progress = new ProgressBar { IsIndeterminate = true, Width = 42, Height = 4, VerticalAlignment = VerticalAlignment.Center };
        progress.SetResourceReference(ProgressBar.ForegroundProperty, PDColor.Accent);
        var text = PD.Said("", PDFont.Body, PDColor.SecondaryInk, wrap: true);
        var actions = new PDFlow(8, progress, text) { HorizontalAlignment = HorizontalAlignment.Right };
        var presses = new ConditionalWeakTable<Press, FrameworkElement>();
        var row = new PDLine(line.Title, control: actions);
        var time = new PDTime(line.Title, Clock(line.Time ?? 0), value => line.SetTime(Minutes(value)));
        var box = Field(time);
        var problem = ProblemText();
        var timeActions = new PDFlow(8) { HorizontalAlignment = HorizontalAlignment.Right };
        var footer = new PDBlock(timeActions);
        var main = PD.V(0, row, time, footer, problem.Margin(16, 0, 16, 7));

        ReadRow(time, line, box, ownsProblem: false);
        ReadRow(row, line, actions, () =>
        {
            var choosing = line.Time is not null;
            var focusTime = choosing && row.IsKeyboardFocusWithin;
            progress.Named(line.Spoken);
            progress.Visibility = line.Busy ? Visibility.Visible : Visibility.Collapsed;
            Say(text, line.Text);
            Say(problem, line.Problem);
            row.Visibility = choosing ? Visibility.Collapsed : Visibility.Visible;
            time.Visibility = footer.Visibility = choosing ? Visibility.Visible : Visibility.Collapsed;
            var buttons = line.Buttons.Select(press => presses.GetValue(press, p => Button(p, showProblem: false))).ToArray();
            KeepChildren(choosing ? actions : timeActions, choosing ? [progress, text] : []);
            KeepChildren(choosing ? timeActions : actions, choosing ? buttons : [progress, text, .. buttons]);
            if (line.Time is int at && !box.IsKeyboardFocusWithin && time.Value != Clock(at)) time.Value = Clock(at);
            footer.IsEnabled = line.Enabled;
            if (focusTime) box.Focus();
        }, ownsProblem: false);
        return main;
    }
}
