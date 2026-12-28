using System.Windows;
using SessionHopper;
using SessionHopper.App;
using SessionHopper.App.Screens;
using SessionHopper.App.Tests;

namespace Pictures;

internal static class SettingsMorePictures
{
    internal static readonly Picture[] All =
    [
        SettingsPictures.Page("profiles-logins", "Profiles", model => model.Profiles, Profiles),
        SettingsPictures.Page("profiles-empty", "Profiles", model => model.Profiles, height: 660, empty: true),
        SettingsPictures.Page("log-empty", "Log", model => model.Log, height: 660, empty: true),
        SettingsPictures.Page("log-older", "Log", model => model.Log, OlderLog, height: 660),
        new("about-window", AboutWindow, 400, Title: "About AgentsSessionHopper"),
        new("profile-rename", () => Rename(clash: false), 380),
        new("profile-rename-clash", () => Rename(clash: true), 380),
        new("profile-add-claude", () => Add(ProfileKind.Claude), 530),
        new("profile-add-openrouter", () => Add(ProfileKind.OpenRouter), 530),
        new("profile-add-anthropic", () => Add(ProfileKind.Anthropic), 530),
        new("profile-add-gateway", () => Add(ProfileKind.Gateway), 530),
        new("profile-add-created", () => Add(ProfileKind.Claude, "studio"), 530),
        new("profile-add-clash", () => Add(ProfileKind.Claude, "work"), 530),
    ];

    private static void Profiles(SampleWorld w)
    {
        Directory.CreateDirectory(w.Home(".claude-archive", "projects"));
        w.Store(config =>
        {
            config.Profile("work")!.Label = "Engineering team account for customer integrations and partner services";
            config.Profile("spare")!.Label = "חשבון גיבוי לצוות שעובד על שילוב המערכות";
            config.Profiles.Add(new("anthropic", w.Home(".claude"), false, kind: Gateway.Anthropic));
        });
        w.Model.Refresh();
        w.Engine.Logins["personal"] = true;
        w.Engine.Logins["work"] = false;
        w.Engine.Logins["openrouter"] = false;
        w.Engine.Logins["anthropic"] = true;
        w.App.Settings.Profiles.CheckLogins.Run().GetAwaiter().GetResult();
    }

    private static void OlderLog(SampleWorld w)
    {
        foreach (var ts in new[] { "2026-12-27T14:02:00Z", "2027-01-14T23:58:00Z" })
            EventLog.Append(new HopperEvent("resume_failed", "9", @"C:\Users\me\source\repos\customer-integrations\warehouse", "Engineering", "openrouter", "login_stop", "engine", ts: ts), w.Env.Paths);
        w.Model.Refresh();
    }

    private static FrameworkElement AboutWindow()
    {
        using var w = Samples.World();
        return AboutWindowView.Make(w.App.About);
    }

    private static FrameworkElement Rename(bool clash)
    {
        using var w = Samples.World();
        var model = w.App.Settings.Profiles.Rename("work");
        if (clash)
        {
            model.Set("Personal");
            model.Rename.Run().GetAwaiter().GetResult();
        }
        return ProfileSheets.Make(model);
    }

    private static FrameworkElement Add(ProfileKind kind, string? createName = null)
    {
        using var w = Samples.World();
        var model = w.App.Settings.Profiles.Add();
        model.Kind.Set((int)kind).GetAwaiter().GetResult();
        if (createName is not null)
        {
            model.Name.Set(createName).GetAwaiter().GetResult();
            model.Buttons.Single(b => b.Filled).Run().GetAwaiter().GetResult();
        }
        return ProfileSheets.Make(model);
    }
}
