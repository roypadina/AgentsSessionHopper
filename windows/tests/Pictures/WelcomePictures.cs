using System.Windows;
using SessionHopper;
using SessionHopper.App;
using SessionHopper.App.Screens;
using SessionHopper.App.Tests;

namespace Pictures;

internal static class WelcomePictures
{
    internal static readonly Picture[] All = MakePictures();

    private static Picture[] MakePictures()
    {
        using var sample = Samples.Empty();
        var setupTitle = sample.App.Setup.WindowTitle;
        return
        [
            new("welcome", Welcome, 480, Title: sample.App.Welcome.WindowTitle),
            new("welcome-sign-in-blocked", () => Welcome(SignInStart.Blocked), 480, Title: sample.App.Welcome.WindowTitle),
            new("setup-empty", () => Setup(Samples.Empty()), 560, Title: setupTitle),
            new("setup-done", () => Setup(Samples.World(), Complete), 560, Title: setupTitle),
            new("setup-failed", () => Setup(Samples.World(), FailHistory), 560, Title: setupTitle),
            new("setup-busy", () => Setup(Samples.World(), CheckInProgress), 560, Title: setupTitle),
            new("setup-shell-before", () => Setup(Samples.World()), 560, Title: setupTitle),
            new("setup-shell-after", () => Setup(Samples.World(), TurnOn), 560, Title: setupTitle),
            new("setup-long-names", () => Setup(Samples.World(), LongNames), 560, Title: setupTitle),
        ];
    }

    private static FrameworkElement Welcome() => Welcome(SignInStart.Off);

    private static FrameworkElement Welcome(SignInStart signIn)
    {
        using var world = Samples.Empty();
        world.Outside.SignInStart = signIn;
        world.App.Welcome.WindowActivated();
        return WelcomeView.Make(world.App.Welcome);
    }

    private static FrameworkElement Setup(SampleWorld world, Action<SampleWorld>? prepare = null)
    {
        using (world)
        {
            world.Engine.Plan = Samples.Shell();
            world.App.Setup.Shell.LookAgain().GetAwaiter().GetResult();
            prepare?.Invoke(world);
            return SetupView.Make(world.App.Setup);
        }
    }

    private static void Complete(SampleWorld world)
    {
        world.Store(config => config.Profiles.RemoveAll(profile => profile.IsGateway));
        world.Model.Refresh();
        var setup = world.App.Setup;
        foreach (var profile in setup.ProfileRows) world.Engine.Logins[profile.Name] = true;
        world.Model.CheckLogins().GetAwaiter().GetResult();
        foreach (var row in setup.ShareRows) row.Share.Run().GetAwaiter().GetResult();
        TurnOn(world);
        setup.MakeTool.Run().GetAwaiter().GetResult();
        setup.InstallPlugin.Run().GetAwaiter().GetResult();
        world.Engine.Checks = [new(Doctor.Level.Ok, "Claude Code found."), new(Doctor.Level.Ok, "Profiles share conversation history.")];
        setup.RunChecks.Run().GetAwaiter().GetResult();
    }

    private static void FailHistory(SampleWorld world)
    {
        world.Engine.ShareFails = "claude is running on work (pid 1). Quit those sessions first, then share.";
        world.App.Setup.ShareRows[0].Share.Run().GetAwaiter().GetResult();
    }

    private static void CheckInProgress(SampleWorld world)
    {
        world.Outside.HoldWork = true;
        _ = world.App.Setup.RunChecks.Run();
    }

    private static void TurnOn(SampleWorld world)
    {
        world.App.Setup.Shell.TurnOn.Run().GetAwaiter().GetResult();
        world.Engine.Plan = Samples.Shell(on: true);
        world.App.Setup.Shell.LookAgain().GetAwaiter().GetResult();
    }

    private static void LongNames(SampleWorld world)
    {
        world.Store(config =>
        {
            config.Profile("personal")!.Label = "Quarterly planning for the team that coordinates every customer integration";
            config.Profile("work")!.Label = "חשבון גיבוי לצוות שעובד על שילוב המערכות";
        });
        world.Model.Refresh();
    }
}
