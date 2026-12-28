using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PadinaDesign;

namespace SessionHopper.App.Screens;

internal static class ProfilesView
{
    internal static UIElement Make(ProfilesPage model)
    {
        PDList list = null!;
        void Rename(string name)
        {
            if (Window.GetWindow(list) is { } owner) ProfileSheets.Show(owner, model.Rename(name));
        }

        void Remove(string name)
        {
            if (Window.GetWindow(list) is { } owner &&
                PDWindow.Ask(owner, model.RemoveTitle(name), model.RemoveText(name), model.RemoveButton, danger: true))
                _ = model.Remove(name);
        }

        var import = SettingLines.Button(model.Import);
        var footer = new PDFlow(8, import, SettingLines.Button(model.CheckLogins));
        list = new PDList(model.Title, _ => { }, model.AddTip, () =>
        {
            if (Window.GetWindow(list) is { } owner) ProfileSheets.Show(owner, model.Add());
        }, model.RemoveTip, Remove, moved: (name, index) => _ = model.Place(name, index),
            menu: name => [.. model.RowMenu(name, () => Rename(name), () => Remove(name)).Select(item => Entry(item, () => { }))],
            opened: Rename)
        {
            RowHeight = 60,
            MaxHeight = 8 * 60 + 60,
            End = footer,
        };
        // Leave room for + and − when the import title contains long folder names.
        list.SizeChanged += (_, e) => footer.MaxWidth = Math.Max(1, e.NewSize.Width - 108);

        var caption = new PDCaption(model.Caption).Margin(4, 0, 4, 0);
        var problem = SettingLines.ProblemText();
        var page = new PDPane(PD.V(7, caption, list, problem));
        Dictionary<string, RowControls> controls = new(StringComparer.Ordinal);

        SettingLines.Watch(page, model, () =>
        {
            var focus = list.IsKeyboardFocusWithin ? Keyboard.FocusedElement as FrameworkElement : null;
            var next = new Dictionary<string, RowControls>(StringComparer.Ordinal);
            var rows = model.Rows.Select(row =>
            {
                if (!controls.TryGetValue(row.Name, out var view)) view = new RowControls(model, row.Name);
                view.Read(row);
                next.Add(row.Name, view);
                var detail = row.Email is { } email ? email + "\n" + row.Detail : row.Detail;
                return new PDListItem(row.Name, row.Title, detail, Said: true, Control: view.Mount);
            }).ToArray();
            controls = next;
            list.Set(rows);
            if (focus is not null && list.IsAncestorOf(focus) && !focus.IsKeyboardFocused)
            {
                list.UpdateLayout();
                focus.Focus();
            }
            import.Visibility = model.HasFound ? Visibility.Visible : Visibility.Collapsed;
            SettingLines.Say(problem, model.Problem == model.Import.Problem || model.Problem == model.CheckLogins.Problem
                ? null : model.Problem);
        });
        return page;
    }

    internal static FrameworkElement Login(LoginBadge badge, Func<IReadOnlyList<MenuEntry>> menu, Action pressed)
    {
        var tip = badge.Tip ?? badge.Text;
        if (badge.CanLogIn)
        {
            PDButton button = null!;
            button = new PDButton(badge.Text, () => PDMenu.Below(button, menu().Select(item => Entry(item, pressed))),
                tip, small: true, menu: true);
            return button;
        }

        var ink = PDColor.RoleInk(Look.Colour(badge.Role));
        return PD.H(5, badge.Symbol is { } symbol ? PD.Icon(Look.Glyph(symbol), 12, ink) : null,
            PD.Text(badge.Text, PDFont.Small, ink)).Tip(tip).Named(badge.Text, badge.Tip ?? "");
    }

    private static PDMenuEntry? Entry(MenuEntry item, Action pressed) => item.IsSeparator ? null :
        new(item.Title, item.Run is { } run ? () => { pressed(); run(); } : null, item.Key ?? "", Enabled: item.Enabled,
            Items: item.Items?.Select(child => Entry(child, pressed)).ToArray());

    private sealed class RowControls
    {
        private readonly ChoiceLine priority;
        private readonly FrameworkElement picker;
        private readonly Border login = new() { VerticalAlignment = VerticalAlignment.Center };
        private readonly ProfilesPage model;
        private readonly string name;
        private Border? host;
        private LoginBadge? shown;

        internal RowControls(ProfilesPage model, string name)
        {
            (this.model, this.name) = (model, name);
            priority = model.Priority(name);
            picker = SettingLines.Choice(priority, showTitle: false, width: 116);
            picker.MaxWidth = 116;
            var actions = PD.H(8, login, picker);
            Mount = () =>
            {
                // The library makes a new host when a row's words change. Keep its inputs.
                if (host is not null) host.Child = null;
                return host = new Border { Child = actions };
            };
        }

        internal Func<UIElement?> Mount { get; }

        internal void Read(ProfileRow row)
        {
            if (shown != row.Login)
            {
                var focused = login.IsKeyboardFocusWithin;
                shown = row.Login;
                login.Child = shown is { } badge ? Login(badge, () => model.LoginMenu(name), () => { }) : null;
                if (focused)
                {
                    if (login.Child is PDButton button) button.Focus();
                    else picker.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
                }
            }
            login.Visibility = shown is null ? Visibility.Collapsed : Visibility.Visible;
            picker.Tip(row.PriorityTip);
            priority.Tell();
        }
    }
}
