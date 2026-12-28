using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using PadinaDesign;

namespace SessionHopper.App.Screens;

/// <summary>What the Settings window shows: the pages beside the sidebar.</summary>
internal static class SettingsView
{
    internal static FrameworkElement Make(SettingsModel model)
    {
        PDSettings? settings = null;
        Window? window = null;
        PageView? shown = null;

        var pages = model.Pages.Select(page => new PageView(page, view =>
        {
            if (settings is null) return;
            settings.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (!settings.IsLoaded || view != shown || settings.Open != page.Title) return;
                var focus = view.Body.IsKeyboardFocusWithin ? Keyboard.FocusedElement : null;
                settings.Refresh();
                if (focus is not null)
                {
                    settings.UpdateLayout();
                    Keyboard.Focus(focus);
                }
            });
        })).ToArray();

        settings = new PDSettings(pages.Select(view =>
            new PDPage(view.Page.Title, Look.Glyph(view.Page.Symbol), () =>
            {
                shown?.RememberScroll();
                shown = view;
                return view.Mount();
            })).ToArray(),
            model.Page.Title, title =>
            {
                var page = model.Pages.First(page => page.Title == title);
                if (model.Page != page) model.Go(page);
                if (window is not null) window.Title = page.Title;
            });

        settings.Loaded += (_, _) =>
        {
            window = Window.GetWindow(settings);
            if (window is not null) model.WindowOpened();
        };
        settings.Unloaded += (_, _) =>
        {
            if (window is not null) model.WindowClosed();
            window = null;
        };
        SettingLines.Watch(settings, model, () =>
        {
            if (settings.Open != model.Page.Title) settings.Go(model.Page.Title);
            if (window is not null) window.Title = model.Page.Title;
        });
        return settings;
    }

    private sealed class PageView(SettingsPage page, Action<PageView> titlesChanged)
    {
        internal SettingsPage Page { get; } = page;
        internal FrameworkElement Body => body!;

        private FrameworkElement? body;
        private Border? host;
        private double scroll;

        internal void RememberScroll()
        {
            if (body is PDPane pane) scroll = pane.VerticalOffset;
        }

        internal UIElement Mount()
        {
            body ??= MakeBody();
            // The sidebar creates a new host on navigation. The page keeps its fields and scroll viewer.
            if (host is not null) host.Child = null;
            host = new Border { Child = body };
            if (body is PDPane pane && scroll > 0) pane.ScrollToVerticalOffset(scroll);
            return host;
        }

        private FrameworkElement MakeBody()
        {
            if (Page is ProfilesPage profiles) return (FrameworkElement)ProfilesView.Make(profiles);
            if (Page is LogPage log) return (FrameworkElement)LogView.Make(log);
            if (Page is AboutPage about) return (FrameworkElement)AboutView.Make(about);
            var problem = SettingLines.ProblemText();
            var content = new PDPane(SettingLines.Groups(Page, () => Page.Groups, () => titlesChanged(this)), problem);
            SettingLines.Watch(content, Page, () => SettingLines.Say(problem, Page.Problem));
            return content;
        }
    }
}
