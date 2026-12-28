using System.Globalization;

namespace SessionHopper.App;

/// <summary>The scheduled job of one account on claude.ai: a line with a time and buttons that change with its state.</summary>
public sealed class CloudJobLine : SettingLine
{
    private readonly AppModel app;
    private readonly string profile;
    private readonly Press create, make, cancel, turnOff;

    internal CloudJobLine(AppModel app, string profile) : base(() => "Cloud job")
    {
        (this.app, this.profile) = (app, profile);
        create = new("Create cloud job…", "Choose a time for it", () =>
        {
            Time = (app.Config.Profile(profile) is { } p ? app.Config.WarmupFor(p).Time : null) ?? 6 * 60;
            Tell();
            return Outcome.Done;
        });
        make = new("Create", "Make the scheduled task", () =>
        {
            var at = Time ?? 6 * 60;
            Time = null;
            return Keep(app.CloudJob(profile, at));
        });
        cancel = new("Cancel", "Make nothing", () => { Time = null; Tell(); return Outcome.Done; });
        turnOff = new("Turn off", "Disable the scheduled task", () => Keep(app.CloudJob(profile, null)));
    }

    /// <summary>It is being made or turned off, which takes a minute or more: a wheel turns before <see cref="Text"/>.</summary>
    public bool Busy => app.CloudBusy(profile);
    private WarmupSettings? Job => app.Config.Profile(profile)?.Warmup is { CloudJobId: not null } w ? w : null;

    /// <summary>"Working…", "Cloud job 06:00", or null.</summary>
    public string? Text => Busy ? "Working…" : Job is { } w ? $"Cloud job {w.ScheduledTime}" : null;

    /// <summary>While a time is chosen: minutes since midnight. Null: no time to choose.</summary>
    public int? Time { get; private set; }
    public void SetTime(int minutes) { Time = minutes; Tell(); }

    /// <summary>Those that show now.</summary>
    public IReadOnlyList<Press> Buttons => Busy ? [] : Job is not null ? [turnOff] : Time is not null ? [make, cancel] : [create];
}

/// <summary>Warm-up (opt-in): starts an account's 5-hour window before the user does. Global settings; each account picks Default, On or Off.</summary>
public sealed class WarmupPage : SettingsPage
{
    private static readonly string[] Deliveries = ["local", "scheduled", "both"], ModeNames = ["smart", "fixed"];

    private readonly PerProfile<ChoiceLine> accounts;
    private readonly PerProfile<CloudJobLine> cloud;

    internal WarmupPage(AppModel app) : base(app, "Warm-up", Symbol.Sunrise)
    {
        ToggleLine Own(string title, Func<WarmupSettings, bool?> get, bool normal, Action<WarmupSettings, bool> set) =>
            Switch(title, c => get(c.Warmup) ?? normal, (c, on) => set(c.Warmup, on));

        Enabled = Own("Start 5-hour windows early", w => w.Enabled, false, (w, on) => w.Enabled = on);
        Delivery = new("Planned start", [new(0, "Sent by AgentsSessionHopper"), new(1, "By my scheduled job"), new(2, "Both")],
            () => Array.IndexOf(Deliveries, Config.Warmup.Delivery ?? "local"), v => app.Update(c => c.Warmup.Delivery = Deliveries[v]));
        Mode = new("When", [new(0, "Before I usually start"), new(1, "At a fixed time")],
            () => Array.IndexOf(ModeNames, Config.Warmup.Mode ?? "smart"), v => app.Update(c => c.Warmup.Mode = ModeNames[v]));
        Lead = new("Lead time", () => Config.Warmup.LeadMinutes ?? 120, v => app.Update(c => c.Warmup.LeadMinutes = (int)v),
            v => LeadText((int)v), Warmup.LeadRange.Min, Warmup.LeadRange.Max, 15);
        UntilLearned = Switch("Until a day is learned, send at a set time", c => c.Warmup.Time is not null, (c, on) => c.Warmup.Time = on ? "07:00" : null);
        SendAt = Time("Send at", w => w.Time, (w, t) => w.Time = t);
        Learned = new("Learned", LearnedText);
        Days = WeekDays(w => w.Days, (w, d) => w.Days = d);
        JobAt = Time("My scheduled job runs at", w => w.ScheduledTime, (w, t) => w.ScheduledTime = t);
        JobDays = WeekDays(w => w.ScheduledDays, (w, d) => w.ScheduledDays = d);
        FollowResets = Own("Also when a window resets while I work", w => w.FollowResets, true, (w, on) => w.FollowResets = on);
        FollowWithJob = Own("Keep doing that with my scheduled job", w => w.FollowResetsWhenScheduled, true, (w, on) => w.FollowResetsWhenScheduled = on);
        MostPerDay = new("At most per account per day", () => Config.Warmup.MaxPerDay ?? 4, v => app.Update(c => c.Warmup.MaxPerDay = (int)v),
            v => ((int)v).ToString(CultureInfo.InvariantCulture), 1, Warmup.HardCap);
        PreviewOnly = Own("Preview only", w => w.DryRun, false, (w, on) => w.DryRun = on);
        KeepAwake = Own($"Keep {Words.TheComputer} awake up to 30 minutes for a send that is due", w => w.KeepAwake, true, (w, on) => w.KeepAwake = on);

        accounts = new(name => new ChoiceLine(() => Named(name), [new(0, "Default"), new(1, "On"), new(2, "Off")],
            () => Config.Profile(name)?.Warmup?.Enabled is not bool on ? 0 : on ? 1 : 2,
            v => app.UpdateProfile(name, p =>
            {
                var w = p.Warmup ?? new WarmupSettings();
                w.Enabled = v == 0 ? null : v == 1;
                p.Warmup = w == new WarmupSettings() ? null : w;
            })) { CaptionText = () => Status(name), SpokenText = () => $"Warm-up for {Named(name)}" });
        cloud = new(name => new CloudJobLine(app, name) { Indented = true, SpokenText = () => $"Cloud job for {Named(name)}" });

        Groups =
        [
            new("Warm-up", "Experimental, off by default. On an account whose 5-hour window has ended, it sends one small request (\"reply ok\" on Haiku, no tools, nothing saved) so the next window starts before you do. Each window keeps the same allowance; nothing raises a limit. It uses Claude Code's own headless mode, but timing the window this way is not ordinary use and Anthropic has not spoken to it: use it at your own judgment.",
                Enabled),
            new("When", "Before I usually start: it learns the time of your first prompt on each weekday (a few weeks) and sends the lead time before it. A window that resets while you work is started again at once, unless the new window would still be open at the next planned start. My scheduled job: a claude.ai scheduled task on that account, made with Create cloud job… below or by you (claude.ai/code/routines or /schedule); AgentsSessionHopper sends no planned request then and keeps its own clear of that time. Not yet verified: that a scheduled run starts the window.",
                WhenLines),
            new("Accounts", $"Default follows the switch above. Paused accounts, accounts at their weekly park threshold and API-key profiles never get one, nor does an account a session is using right now. A cloud job is a claude.ai scheduled task that does the planned start while {Words.TheComputer} sleeps: making or turning one off runs one small request on that account through Claude Code's own RemoteTrigger tool, which Anthropic does not document and may change. Turn off only disables it; delete it at claude.ai/code/routines.",
                () => Claude.SelectMany(p => new SettingLine[] { accounts[p.Name], cloud[p.Name] })),
            new("Safety", $"Preview writes \"would send\" to the Log and sends nothing. A sleeping {Words.Computer} cannot send: a send missed in sleep goes out after wake while its time still applies, and a closed lid always sleeps. sessionhopper warmup status shows the same plan in the terminal.",
                MostPerDay, PreviewOnly, KeepAwake),
        ];
    }

    public override IReadOnlyList<SettingGroup> Groups { get; }
    public ToggleLine Enabled { get; }
    public ChoiceLine Delivery { get; }
    /// <summary>This one to <see cref="Days"/>: only while AgentsSessionHopper sends the planned start.</summary>
    public ChoiceLine Mode { get; }
    public StepperLine Lead { get; }
    public ToggleLine UntilLearned { get; }
    public TimeLine SendAt { get; }
    public InfoLine Learned { get; }
    public DaysLine Days { get; }
    /// <summary>With <see cref="JobDays"/> only when a scheduled job sends it.</summary>
    public TimeLine JobAt { get; }
    public DaysLine JobDays { get; }
    public ToggleLine FollowResets { get; }
    public ToggleLine FollowWithJob { get; }
    public StepperLine MostPerDay { get; }
    public ToggleLine PreviewOnly { get; }
    public ToggleLine KeepAwake { get; }

    /// <summary>The defaults as they apply to a profile with no settings of its own.</summary>
    private WarmupEffective Effective => Config.WarmupFor(new Profile("", "", false));

    private IEnumerable<SettingLine> WhenLines()
    {
        var e = Effective;
        yield return Delivery;
        if (e.Local)
        {
            yield return Mode;
            if (e.Mode == "smart")
            {
                yield return Lead;
                yield return UntilLearned;
                if (e.Time is not null) yield return SendAt;
                yield return Learned;
            }
            else
            {
                yield return SendAt;
                yield return Days;
            }
        }
        if (e.Delivery != "local")
        {
            yield return JobAt;
            yield return JobDays;
        }
        yield return FollowResets;
        if (e.Delivery == "scheduled" && e.FollowResets) yield return FollowWithJob;
    }

    internal override void Opened()
    {
        App.WantsWarmup = true;
        App.Refresh();
    }

    internal override void Closed() => App.WantsWarmup = false;

    private string LearnedText()
    {
        if (App.WarmupContext is not { } ctx) return "";
        var time = Effective.Time;
        return ctx.Learned.Values.All(l => l is Warmup.Learned.Learning)
            ? "Still learning" + (time is int t ? $", sending at {Warmup.Hhmm(t)}" : ", nothing sent yet")
            : string.Join("\n", Warmup.Describe(ctx.Learned, time));
    }

    /// <summary>"Open until 11:50", "Next 06:50", "Weekly limit 97%".</summary>
    private string? Status(string name)
    {
        if (App.WarmupContext is not { } ctx || ctx.Config.Profile(name) is not { } p) return null;
        var row = Warmup.MakeRow(ctx, p);
        if (!row.Enabled) return "Off";
        return row.Verdict switch
        {
            "send" => "Due now",
            "wait" => row.Until is double until ? $"Next {Warmup.Clock(until, App.Snapshot.Now)}" : row.Why,
            _ => row.Why.Length == 0 ? "" : char.ToUpperInvariant(row.Why[0]) + row.Why[1..],
        };
    }

    private static string LeadText(int m) => (m % 60 == 0 ? $"{m / 60} h" : FormattableString.Invariant($"{m / 60} h {m % 60} min"));

    private TimeLine Time(string title, Func<WarmupSettings, string?> get, Action<WarmupSettings, string> set) =>
        new(title, () => (get(Config.Warmup) is { } text ? Warmup.Minutes(text) : null) ?? 7 * 60, m => App.Update(c => set(c.Warmup, Warmup.Hhmm(m))));

    private DaysLine WeekDays(Func<WarmupSettings, List<int>?> get, Action<WarmupSettings, List<int>?> set) => new("On", () =>
    {
        var (names, picked) = (CultureInfo.CurrentCulture.DateTimeFormat, get(Config.Warmup));
        return [.. Enumerable.Range(1, 7).Select(d => new DayChoice(d, names.AbbreviatedDayNames[d - 1], names.DayNames[d - 1], picked?.Contains(d) ?? true))];
    }, (day, on) => App.Update(c =>
    {
        var days = (get(c.Warmup) ?? [1, 2, 3, 4, 5, 6, 7]).ToHashSet();
        if (on) days.Add(day);
        else days.Remove(day);
        set(c.Warmup, days.Count == 7 ? null : [.. days.Order()]);
    }));
}
