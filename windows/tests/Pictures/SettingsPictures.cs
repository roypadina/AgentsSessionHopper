using System.Globalization;
using System.Windows;
using PadinaDesign;
using SessionHopper;
using SessionHopper.App;
using SessionHopper.App.Screens;
using SessionHopper.App.Tests;

namespace Pictures;

internal static class SettingsPictures
{
    private const double WindowHeight = 660;
    private const string LongName = "Quarterly planning for the team that coordinates every customer integration";
    private const string RightToLeft = "תכנון רבעוני לצוות שמתאם את כל החיבורים של הלקוחות";
    private const string Failure = "The setting could not be saved. Choose another value and try again.";

    internal static readonly Picture[] All =
    [
        Page("general", "General", m => m.General),
        Page("hand-off", "Hand-off", m => m.HandOff),
        Page("extra-usage", "Extra Usage", m => m.ExtraUsage, height: WindowHeight),
        Page("warm-up", "Warm-up", m => m.Warmup),
        Page("prompts", "Prompts", m => m.Prompts, height: WindowHeight),
        Page("alerts", "Alerts", m => m.Alerts),
        Page("profiles", "Profiles", m => m.Profiles, height: WindowHeight),
        Page("command-line", "Command line", m => m.CommandLine, height: WindowHeight),
        Page("log", "Log", m => m.Log, height: WindowHeight),
        Page("about", "About", m => m.About, height: WindowHeight),
        Page("general-blocked", "General", m => m.General, world =>
        {
            world.Outside.SignInStart = SignInStart.Blocked;
            world.Outside.ShortcutTaken = true;
            _ = world.App.Settings.General.Shortcut.Set("Ctrl+Alt+J").GetAwaiter().GetResult();
            _ = world.Model.ChangeSettings(settings => settings with
            {
                TrayMode = TrayMode.Chosen, TrayProfiles = ["personal"], ShowSpend = true,
            }).GetAwaiter().GetResult();
            world.Store(config => config.IdleGuard = false);
            LongProfiles(world);
        }),
        Page("hand-off-overrides", "Hand-off", m => m.HandOff, world =>
        {
            world.Store(config =>
            {
                config.WeeklyBlockThreshold = 90;
                config.Profiles[0].SuggestThreshold = 80;
                config.Profiles[0].HardThreshold = 95;
            });
            LongProfiles(world);
        }),
        Page("warm-up-jobs", "Warm-up", m => m.Warmup, world =>
        {
            world.Store(config =>
            {
                config.Warmup.Delivery = "both";
                config.Warmup.Mode = "fixed";
                config.Warmup.Days = [2, 3, 4, 5, 6];
                config.Profiles[1].Warmup = new WarmupSettings { CloudJobId = "sample-job", ScheduledTime = "06:30" };
            });
            world.Model.Refresh();
            var jobs = world.App.Settings.Warmup.Groups.SelectMany(g => g.Lines).OfType<CloudJobLine>().ToArray();
            _ = jobs[0].Buttons.Single().Run().GetAwaiter().GetResult();
            world.Outside.HoldWork = true;
            _ = jobs[2].Buttons.Single().Run().GetAwaiter().GetResult();
            _ = jobs[2].Buttons[0].Run();
        }),
        Page("warm-up-problem", "Warm-up", m => m.Warmup, world =>
        {
            world.Engine.CloudFails = "The scheduled job could not be created. Try again.";
            var job = world.App.Settings.Warmup.Groups.SelectMany(g => g.Lines).OfType<CloudJobLine>().First();
            _ = job.Buttons.Single().Run().GetAwaiter().GetResult();
            _ = job.Buttons[0].Run().GetAwaiter().GetResult();
        }),
        Page("warm-up-scheduled", "Warm-up", m => m.Warmup, world =>
        {
            world.Store(config => config.Warmup.Delivery = "scheduled");
            world.Model.Refresh();
        }),
        Page("alerts-problem", "Alerts", m => m.Alerts, world =>
        {
            LongProfiles(world);
            _ = world.App.Settings.Alerts.Topic.Set("an unfinished topic").GetAwaiter().GetResult();
        }),
        Page("alerts-ntfy", "Alerts", m => m.Alerts, world =>
            world.App.Settings.Alerts.Topic.Set("studio-alerts").GetAwaiter().GetResult()),
        new("settings-lines", () => Lines(), SettingsModel.PageWidth),
        new("settings-lines-off", () => Lines(off: true), SettingsModel.PageWidth),
        new("settings-lines-problem", () => Lines(problem: true), SettingsModel.PageWidth),
        new("settings-lines-long", () => Lines(name: LongName), SettingsModel.PageWidth),
        new("settings-lines-right-to-left", () => Lines(name: RightToLeft), SettingsModel.PageWidth),
    ];

    internal static Picture Page(string name, string title, Func<SettingsModel, SettingsPage> select,
        Action<SampleWorld>? arrange = null, double height = 0, bool empty = false) =>
        new($"settings-{name}", () =>
        {
            using var world = empty ? Samples.Empty() : Samples.World();
            var model = world.App.Settings;
            model.Go(select(model));
            model.WindowOpened();
            try
            {
                arrange?.Invoke(world);
                var view = SettingsView.Make(model);
                // PDPicture adds the title bar above the Settings view.
                view.MinHeight = WindowHeight - 32;
                return view;
            }
            finally { model.WindowClosed(); }
        }, SettingsModel.Width, height, title);

    private static void LongProfiles(SampleWorld world)
    {
        world.Store(config =>
        {
            config.Profiles[0] = config.Profiles[0] with { Label = LongName };
            config.Profiles[1] = config.Profiles[1] with { Label = RightToLeft };
        });
        world.Model.Refresh();
    }

    private static FrameworkElement Lines(bool off = false, bool problem = false, string? name = null)
    {
        using var world = Samples.World();
        var settings = world.App.Settings;
        Task<Outcome> Change() => problem ? Outcome.Failed(Failure) : Outcome.Done;
        bool Enabled() => !off;
        string Word(string normal) => name ?? normal;
        Press Action(string title, bool filled = false) => new(Word(title), Word(title), Change, Enabled, filled);

        var toggle = new ToggleLine(Word("Notify before moving"), () => !off, _ => Change())
        {
            CaptionText = () => Word("Applies to every profile."), EnabledWhen = Enabled,
        };
        var stepper = new StepperLine(Word("Suggest a move at"), () => off ? 50 : 80, _ => Change(),
            value => FormattableString.Invariant($"{value}%"), 50, 95)
        {
            EnabledWhen = Enabled, Indented = true,
        };
        ChoiceOption[] options = [new(0, Word("Same as above")), new(1, Word("Never hold"), Divided: true)];
        var choice = new ChoiceLine(Word("Weekly hold"), options, () => 1, _ => Change()) { EnabledWhen = Enabled, Button = Action("Preview") };
        var radio = new ChoiceLine(Word("Usage in the icon"), options, () => 0, _ => Change()) { EnabledWhen = Enabled, Radio = true };
        var time = new TimeLine(Word("Send at"), () => 7 * 60 + 15, _ => Change()) { EnabledWhen = Enabled };
        var dates = CultureInfo.CurrentCulture.DateTimeFormat;
        var days = new DaysLine(Word("On"), () => [.. Enumerable.Range(1, 7)
            .Select(i => new DayChoice(i, dates.AbbreviatedDayNames[i - 1], dates.DayNames[i - 1], !off && i is >= 2 and <= 6))], (_, _) => Change())
        {
            EnabledWhen = Enabled,
        };
        var field = new FieldLine(Word("Topic"), () => Word("Enter a topic"), _ => Change()) { EnabledWhen = Enabled };
        var secret = new FieldLine(Word("Access token"), () => Word("Stored for this account"), _ => Change(), Change)
        {
            Secret = true, EnabledWhen = Enabled, Button = Action("Save"),
        };
        var editor = new EditorLine(Word("Continue prompt"), 110, _ => Change())
        {
            NoteText = () => Word("Your own"), EnabledWhen = Enabled,
            Buttons = [Action("Reset to Built-in"), Action("Save", filled: true)],
        };
        var info = new InfoLine(Word("Learned"), () => Word("Still learning") + "\n" + Word("Nothing sent yet"))
        {
            WarningWhen = () => problem, EnabledWhen = Enabled,
        };
        var buttons = new ButtonsLine(Word("Test"), Action("Send Test Alert")) { Note = Word("Ready to send"), EnabledWhen = Enabled };
        var copy = new CopyLine(() => Word("sessionhopper warmup status"), _ => Change()) { EnabledWhen = Enabled };
        var check = new ToggleLine(Word("Only with a session here"), () => true, _ => Change()) { EnabledWhen = Enabled };
        var checks = new ChecksLine(Word("Usage warning"), check,
            new ToggleLine(Word("ntfy"), () => false, _ => Change()) { EnabledWhen = () => false }) { EnabledWhen = Enabled };
        var signIn = settings.General.OpenAtSignIn;
        var shortcut = settings.General.Shortcut;
        var cloud = settings.Warmup.Groups.SelectMany(g => g.Lines).OfType<CloudJobLine>().First();

        world.Outside.SignInStart = off ? SignInStart.Blocked : SignInStart.On;
        signIn.Read();
        _ = field.Set(problem ? "unfinished topic" : Word("project-news")).GetAwaiter().GetResult();
        _ = editor.Set(Word("Continue the work from the last turn.") + "\n" + Word("Check that the requested result is ready.")).GetAwaiter().GetResult();
        if (problem)
        {
            world.Outside.SignInRefused = Failure;
            world.Outside.ShortcutTaken = true;
            world.Engine.CloudFails = Failure;
            foreach (var attempt in new[]
            {
                toggle.Set(true), stepper.Set(81), choice.Set(0), radio.Set(1), time.Set(360), days.Set(2, false),
                secret.Submit(), buttons.Buttons[0].Run(), copy.Copy.Run(), check.Set(false), signIn.Set(false),
                shortcut.Set("Ctrl+Alt+J"), cloud.Buttons[0].Run(),
            }) _ = attempt.GetAwaiter().GetResult();
            _ = cloud.Buttons[0].Run().GetAwaiter().GetResult();
        }
        else if (!off)
        {
            _ = shortcut.Set("Ctrl+Alt+J").GetAwaiter().GetResult();
        }

        SettingGroup[] groups = [new(Word("Setting rows"), Word("Invented settings for the picture."),
            toggle, stepper, choice, radio, time, days, field, secret, editor, info, buttons, copy, checks, signIn, shortcut, cloud)];
        return new PDPane(SettingLines.Groups(settings, () => groups));
    }
}
