using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PadinaDesign;

namespace SessionHopper.App.Screens;

/// <summary>Draws the same model lines in Settings, sheets and Setup.</summary>
internal static partial class SettingLines
{
    internal static UIElement Groups(Observable owner, Func<IReadOnlyList<SettingGroup>> groups) => Groups(owner, groups, null);

    internal static FrameworkElement Groups(Observable owner, Func<IReadOnlyList<SettingGroup>> groups, Action? titlesChanged)
    {
        var body = PD.V(20);
        var views = new ConditionalWeakTable<SettingGroup, GroupLines>();
        var rows = new ConditionalWeakTable<SettingLine, UIElement>();
        string[]? titles = null;

        Watch(body, owner, () =>
        {
            var next = groups().Select(group => (Group: ViewOf(group),
                Rows: group.Lines.Select(line => rows.GetValue(line, value => Line(value))).ToArray())).ToArray();
            var focus = body.IsKeyboardFocusWithin ? Keyboard.FocusedElement as UIElement : null;
            KeepChildren(body, next.Select(group => group.Group.View).ToArray());
            foreach (var (group, lines) in next) group.Read(lines);
            if (focus is not null && body.IsAncestorOf(focus) && !focus.IsKeyboardFocused) focus.Focus();

            var named = next.Select(group => group.Group.View.Title).Where(title => title.Length > 0).ToArray();
            var changed = titles is not null && !titles.SequenceEqual(named);
            titles = named;
            if (changed) titlesChanged?.Invoke();
        });
        return body;

        // The library's group keeps the title it was made with. A new one takes over the rows.
        GroupLines ViewOf(SettingGroup group)
        {
            if (views.TryGetValue(group, out var view) && view.View.Title == (group.Title ?? "")) return view;
            views.AddOrUpdate(group, view = new GroupLines(group));
            return view;
        }
    }

    private sealed class GroupLines
    {
        internal PDGroup View { get; }

        private readonly SettingGroup group;
        private readonly Panel panel;
        private readonly PDCaption caption;
        private string said = "";

        internal GroupLines(SettingGroup group)
        {
            this.group = group;
            View = new PDGroup(group.Title ?? "");
            // Keep the library's panel so a changed list can keep the rows that are already there.
            var card = (Border)View.Children[^1];
            panel = (Panel)card.Child;
            caption = new PDCaption("").Margin(4, 0, 4, 7);
            View.Children.Insert(View.Children.Count - 1, caption);
        }

        internal void Read(UIElement[] lines)
        {
            var words = group.Caption ?? "";
            if (View.Title.Length > 0 && View.Children[0] is FrameworkElement heading)
                heading.Margin = new Thickness(4, 0, 4, words.Length > 0 ? 1 : 6);
            if (words != said) caption.Text = said = words;
            caption.Visibility = words.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            KeepChildren(panel, lines);
        }
    }

    internal static UIElement Button(Press press) => Button(press, showProblem: true);

    internal static FrameworkElement Link(Press press)
    {
        var title = new Run();
        var link = new Hyperlink(title);
        link.SetResourceReference(TextElement.ForegroundProperty, PDColor.Accent);
        link.Click += (_, _) => _ = press.Run();
        link.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Space || Keyboard.Modifiers != ModifierKeys.None) return;
            e.Handled = true;
            if (!e.IsRepeat) _ = press.Run();
        };
        var words = PD.Text("", PDFont.Body, wrap: true);
        words.Inlines.Add(link);
        var problem = ProblemText();
        var body = PD.V(4, words, problem);
        Watch(body, press, () =>
        {
            title.Text = press.Title;
            link.IsEnabled = press.Enabled;
            ToolTipService.SetToolTip(link, press.Tip);
            AutomationProperties.SetName(link, press.Title);
            AutomationProperties.SetItemStatus(link, press.Problem ?? "");
            Say(problem, press.Problem);
        });
        return body;
    }

    /// <summary>Buttons in one line, and under all of them what the last press could not do.</summary>
    internal static FrameworkElement Buttons(params Press[] presses) =>
        PD.V(4, new PDFlow(8, [.. presses.Select(press => Button(press, showProblem: false))]), ProblemOf(presses));

    /// <summary>What a press could not do, for a place away from its button.</summary>
    internal static TextBlock ProblemOf(params Press[] presses)
    {
        var problem = ProblemText();
        foreach (var press in presses) Watch(problem, press, () => Say(problem, presses.Select(p => p.Problem).FirstOrDefault(p => p is not null)));
        return problem;
    }

    internal static FrameworkElement Button(Press press, bool showProblem, Func<string?>? rowProblem = null)
    {
        var button = new PDButton(press.Title, () => _ = press.Run(), press.Tip,
            press.Filled ? PDButtonKind.Filled : PDButtonKind.Quiet, small: true)
        {
            Height = double.NaN,
            MinHeight = 26,
        };
        var problem = ProblemText();
        var body = showProblem ? (FrameworkElement)PD.V(4, button, problem) : button;
        body.VerticalAlignment = VerticalAlignment.Center;
        Watch(body, press, () =>
        {
            var title = press.Title;
            var tip = press.Tip;
            if (button.Content is TextBlock label ? label.Text != title : title.Length > 0)
                button.Label(title);
            if (button.Content is TextBlock words)
            {
                words.TextWrapping = TextWrapping.Wrap;
                words.FlowDirection = PD.Direction(title);
            }
            button.Named(title.Length > 0 ? title : tip).Tip(tip);
            AutomationProperties.SetHelpText(button, tip);
            if (tip.Length == 0) button.ToolTip = null;
            button.IsEnabled = press.Enabled;
            AutomationProperties.SetItemStatus(button, press.Problem ?? "");
            if (showProblem) Say(problem, press.Problem == rowProblem?.Invoke() ? null : press.Problem);
        });
        return body;
    }

    internal static TextBlock ProblemText()
    {
        var text = PD.Text("", PDFont.Caption with { Weight = FontWeights.SemiBold }, PDColor.RoleInk(Look.Colour(Role.Fix)), wrap: true);
        AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Assertive);
        return text;
    }

    internal static void Say(TextBlock label, string? words)
    {
        words ??= "";
        label.FlowDirection = PD.Direction(words);
        label.Visibility = words.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        var current = BindingOperations.IsDataBound(label, AutomationProperties.NameProperty) ? AutomationProperties.GetName(label) : label.Text;
        if (current != words)
        {
            PDEmoji.Fill(label, words);
            if (words.Length > 0 && AutomationProperties.GetLiveSetting(label) != AutomationLiveSetting.Off)
                UIElementAutomationPeer.CreatePeerForElement(label)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
    }

    // A model can tell while WPF is still dispatching the input that changed it.
    internal static void Watch(FrameworkElement view, Observable model, Action read)
    {
        DispatcherOperation? queued = null;
        PropertyChangedEventHandler changed = (_, _) =>
        {
            if (queued is not null) return;
            queued = view.Dispatcher.BeginInvoke(DispatcherPriority.DataBind, () =>
            {
                queued = null;
                if (view.IsLoaded) read();
            });
        };

        view.Loaded += (_, _) =>
        {
            model.PropertyChanged += changed;
            read();
        };
        view.Unloaded += (_, _) =>
        {
            model.PropertyChanged -= changed;
            queued?.Abort();
            queued = null;
        };
        read();
    }

    private static void KeepChildren(Panel parent, IReadOnlyList<UIElement> next)
    {
        var children = parent.Children;
        if (children.Cast<UIElement>().SequenceEqual(next)) return;

        var focus = parent.IsKeyboardFocusWithin ? Keyboard.FocusedElement as UIElement : null;
        var focusedChild = children.Cast<UIElement>().FirstOrDefault(child => child.IsKeyboardFocusWithin);
        var scroll = ScrollOf(parent);
        var offset = scroll?.VerticalOffset ?? 0;
        for (var i = children.Count - 1; i >= 0; i--)
            if (!next.Contains(children[i])) children.RemoveAt(i);

        for (var i = 0; i < next.Count; i++)
        {
            var child = next[i];
            if (i < children.Count && children[i] == child) continue;
            if (child == focusedChild)
            {
                // Move the intervening rows out of its way so an active editor stays attached.
                while (children[i] != child)
                {
                    var before = children[i];
                    children.RemoveAt(i);
                    children.Add(before);
                }
                continue;
            }
            if (child is FrameworkElement { Parent: Panel previous }) previous.Children.Remove(child);
            children.Insert(i, child);
        }

        if (focus is not null && parent.IsAncestorOf(focus) && !focus.IsKeyboardFocused) focus.Focus();
        scroll?.ScrollToVerticalOffset(offset);
    }

    private static ScrollViewer? ScrollOf(DependencyObject? current)
    {
        for (; current is not null; current = VisualTreeHelper.GetParent(current))
            if (current is ScrollViewer scroll) return scroll;
        return null;
    }
}
