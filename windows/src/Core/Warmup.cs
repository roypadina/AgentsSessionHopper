using System.Globalization;
using System.Text.Json.Serialization;
using SessionHopper.Platform;

namespace SessionHopper;

public sealed record WarmupSettings
{
    public bool? Enabled { get; set; }
    public string? Mode { get; set; }
    public string? Time { get; set; }
    public List<int>? Days { get; set; }
    public int? LeadMinutes { get; set; }
    public bool? FollowResets { get; set; }
    public int? MaxPerDay { get; set; }
    public bool? DryRun { get; set; }
    public bool? KeepAwake { get; set; }
    public string? Delivery { get; set; }
    public string? ScheduledTime { get; set; }
    public List<int>? ScheduledDays { get; set; }
    public bool? FollowResetsWhenScheduled { get; set; }
    public string? CloudJobId { get; set; }

    public static readonly string[] Modes = ["smart", "fixed"];
    public static readonly string[] Deliveries = ["local", "scheduled", "both"];

    internal void Validate(string who)
    {
        if (Mode is { } mode && !Modes.Contains(mode, StringComparer.Ordinal))
            throw new HopperException($"{who}: warm-up mode is smart or fixed");
        if (Delivery is { } delivery && !Deliveries.Contains(delivery, StringComparer.Ordinal))
            throw new HopperException($"{who}: warm-up delivery is local, scheduled or both");
        foreach (var time in new[] { Time, ScheduledTime })
            if (time is not null && Warmup.Minutes(time) is null)
                throw new HopperException($"{who}: warm-up time {time} is not HH:MM");
        if (LeadMinutes is int lead && (lead < Warmup.LeadRange.Min || lead > Warmup.LeadRange.Max))
            throw new HopperException($"{who}: warm-up lead is 30 to 270 minutes");
        if (MaxPerDay is < 1 or > Warmup.HardCap)
            throw new HopperException(FormattableString.Invariant($"{who}: warm-up max per day is 1 to {Warmup.HardCap}"));
        if ((Days ?? []).Concat(ScheduledDays ?? []).Any(day => day is < 1 or > 7))
            throw new HopperException($"{who}: warm-up days are 1 (Sunday) to 7");
    }
}

public sealed record WarmupEffective
{
    public bool Enabled { get; set; }
    public string Mode { get; set; } = "smart";
    public int? Time { get; set; }
    public HashSet<int>? Days { get; set; }
    public int Lead { get; set; } = 120;
    public bool FollowResets { get; set; } = true;
    public int MaxPerDay { get; set; } = 4;
    public bool DryRun { get; set; }
    public bool KeepAwake { get; set; } = true;
    public string Delivery { get; set; } = "local";
    public int? ScheduledTime { get; set; }
    public HashSet<int>? ScheduledDays { get; set; }
    public bool FollowResetsWhenScheduled { get; set; } = true;

    public bool Local => Delivery != "scheduled";
    public bool Cloud => Delivery != "local" && ScheduledTime is not null;
    public bool Follows => FollowResets && (Delivery != "scheduled" || FollowResetsWhenScheduled);
}

public sealed partial record HopperConfig
{
    public WarmupEffective WarmupFor(Profile profile)
    {
        var own = profile.Warmup;
        var time = own?.Time ?? Warmup.Time;
        var scheduledTime = own?.ScheduledTime ?? Warmup.ScheduledTime;
        return new WarmupEffective
        {
            Enabled = !profile.IsGateway && (own?.Enabled ?? Warmup.Enabled ?? false),
            Mode = own?.Mode ?? Warmup.Mode ?? "smart",
            Time = time is null ? null : SessionHopper.Warmup.Minutes(time),
            Days = (own?.Days ?? Warmup.Days)?.ToHashSet(),
            Lead = Math.Clamp(own?.LeadMinutes ?? Warmup.LeadMinutes ?? 120,
                SessionHopper.Warmup.LeadRange.Min, SessionHopper.Warmup.LeadRange.Max),
            FollowResets = own?.FollowResets ?? Warmup.FollowResets ?? true,
            MaxPerDay = Math.Clamp(own?.MaxPerDay ?? Warmup.MaxPerDay ?? 4, 1, SessionHopper.Warmup.HardCap),
            DryRun = own?.DryRun ?? Warmup.DryRun ?? false,
            KeepAwake = own?.KeepAwake ?? Warmup.KeepAwake ?? true,
            Delivery = own?.Delivery ?? Warmup.Delivery ?? "local",
            ScheduledTime = scheduledTime is null ? null : SessionHopper.Warmup.Minutes(scheduledTime),
            ScheduledDays = (own?.ScheduledDays ?? Warmup.ScheduledDays)?.ToHashSet(),
            FollowResetsWhenScheduled = own?.FollowResetsWhenScheduled ?? Warmup.FollowResetsWhenScheduled ?? true,
        };
    }

    [JsonIgnore]
    public bool WarmupOn => Profiles.Exists(profile => WarmupFor(profile).Enabled);
}

public sealed record WarmupState
{
    public double? Since { get; set; }
    [JsonRequired]
    public Dictionary<string, Profile> Profiles { get; set; } = new(StringComparer.Ordinal);

    public sealed record Send
    {
        [JsonRequired]
        public double T { get; set; }
        [JsonRequired]
        public string Trigger { get; set; }
        [JsonRequired]
        public string Result { get; set; }
        public double? ResetsAt { get; set; }
        public bool? Checked { get; set; }

        [JsonIgnore]
        public bool Success => Result is "started" or "open" or "preview";

        public Send(double t, string trigger, string result, double? resetsAt = null, bool? @checked = null)
        {
            T = t;
            Trigger = trigger;
            Result = result;
            ResetsAt = resetsAt;
            Checked = @checked;
        }
    }

    public sealed record Profile
    {
        [JsonRequired]
        public List<Send> Sends { get; set; } = [];
        [JsonRequired]
        public int Failures { get; set; }
        public double? BackoffUntil { get; set; }
        public double? DisabledUntil { get; set; }
        public string? DisabledWhy { get; set; }
        public string? AutoPaused { get; set; }
        [JsonRequired]
        public int Mismatches { get; set; }
        public double? PreviewUntil { get; set; }

        internal int SendsWithin(double seconds, double now) =>
            Sends.Count(send => now - send.T < seconds && (send.Result != "failed" || send.ResetsAt is not null));

        internal double? LastPlanned => Sends.FindLast(send => send.Trigger == "planned" && send.Success)?.T;
    }

    public static WarmupState Load(StatePaths paths) => FileIO.Decode<WarmupState>(paths.WarmupState) ?? new();
    public void Save(StatePaths paths) => FileIO.Try(() => FileIO.Encode(this, paths.WarmupState));
}

public static class Warmup
{
    public const double Window = 5 * 3600;
    public const int HardCap = 6;
    public static readonly (int Min, int Max) LeadRange = (30, 270);
    internal const double QuietGap = 3 * 3600;
    internal const double ActiveFor = 2 * 3600;
    public const double AwakeAhead = 30 * 60;
    internal const double KeepDays = 90;
    private const string BusyPass = "another warm-up pass is running";

    public static int? Minutes(string text)
    {
        var parts = text.Split(':', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 ||
            !int.TryParse(parts[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var hour) ||
            !int.TryParse(parts[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var minute) ||
            hour is < 0 or >= 24 || minute is < 0 or >= 60) return null;

        return hour * 60 + minute;
    }
    public static string Hhmm(int minutes) => FormattableString.Invariant($"{minutes / 60:00}:{minutes % 60:00}");

    public abstract record Learned
    {
        private Learned() { }

        public sealed record Learning(int Have) : Learned;
        public sealed record Usual(int Minute, int K, int M, int Lo, int Hi) : Learned;
        public sealed record Off(int K, int M) : Learned;
    }

    public static Dictionary<int, Learned> Learn(IReadOnlyList<double> starts, double? since, double now, TimeZoneInfo cal)
    {
        var firstOfDay = new Dictionary<DateTime, int>();
        foreach (var start in starts)
        {
            var local = LocalTime(start, cal);
            if (local.Hour is < 4 or >= 14) continue;
            var minute = local.Hour * 60 + local.Minute;
            if (!firstOfDay.TryGetValue(local.Date, out var first) || minute < first)
                firstOfDay[local.Date] = minute;
        }

        var learned = Enumerable.Range(1, 7).ToDictionary(day => day, _ => (Learned)new Learned.Learning(0));
        var firstStart = starts.Select(start => (double?)start).Append(since).Min();
        if (firstStart is null) return learned;

        var rangeStart = LocalTime(firstStart.Value, cal).Date;
        var today = LocalTime(now - 4 * 3600, cal).Date;
        var byWeekday = new Dictionary<int, List<DateTime>>();
        for (var date = today.AddDays(-1); date >= rangeStart && date >= today.AddDays(-42); date = date.AddDays(-1))
        {
            var weekday = (int)date.DayOfWeek + 1;
            if (!byWeekday.TryGetValue(weekday, out var dates)) byWeekday[weekday] = dates = [];
            dates.Add(date);
        }

        foreach (var (weekday, dates) in byWeekday)
        {
            var found = dates.Where(firstOfDay.ContainsKey).Select(date => firstOfDay[date]).Order().ToList();
            var m = dates.Count;
            var k = found.Count;
            if (m < 3) learned[weekday] = new Learned.Learning(m);
            else if (k >= Math.Max(2, m / 2.0))
            {
                var median = k % 2 == 1 ? found[k / 2] : (found[k / 2 - 1] + found[k / 2]) / 2;
                learned[weekday] = new Learned.Usual(median, k, m, found[0], found[^1]);
            }
            else learned[weekday] = new Learned.Off(k, m);
        }
        return learned;
    }

    public sealed record Slot(double P, double S);

    public static (List<Slot> Local, List<double> Cloud) Slots(WarmupEffective effective, IReadOnlyDictionary<int, Learned> learned,
        double now, TimeZoneInfo cal)
    {
        var local = new List<Slot>();
        var cloud = new List<double>();
        var today = LocalTime(now, cal).Date;
        for (var offset = -1; offset <= 2; offset++)
        {
            var day = today.AddDays(offset);
            var weekday = (int)day.DayOfWeek + 1;
            if (effective.Local)
            {
                var usual = learned.GetValueOrDefault(weekday) ?? new Learned.Learning(0);
                if (effective.Mode == "fixed")
                {
                    if (effective.Time is int minute && (effective.Days?.Contains(weekday) ?? true))
                        AddFixed(day, minute);
                }
                else if (usual is Learned.Usual start)
                {
                    var epoch = At(day, start.Minute, cal);
                    local.Add(new Slot(epoch - effective.Lead * 60.0, epoch));
                }
                else if (usual is Learned.Learning && effective.Time is int fallback)
                    AddFixed(day, fallback);
            }

            if (effective.Delivery != "local" && effective.ScheduledTime is int scheduled &&
                (effective.ScheduledDays?.Contains(weekday) ?? true))
                cloud.Add(At(day, scheduled, cal));
        }
        return (local.OrderBy(slot => slot.P).ToList(), cloud.Order().ToList());

        void AddFixed(DateTime day, int minute)
        {
            var epoch = At(day, minute, cal);
            local.Add(new Slot(epoch, epoch + effective.Lead * 60.0));
        }
    }

    private static DateTime LocalTime(double epoch, TimeZoneInfo cal) =>
        TimeZoneInfo.ConvertTime(DateTimeOffset.UnixEpoch.AddSeconds(epoch), cal).DateTime;

    private static double At(DateTime day, int minute, TimeZoneInfo cal)
    {
        var local = day.AddMinutes(minute);
        // Calendar uses the next valid wall time in a gap and the first occurrence in a fold.
        while (cal.IsInvalidTime(local)) local = local.AddMinutes(1);
        var offset = cal.IsAmbiguousTime(local) ? cal.GetAmbiguousTimeOffsets(local).Max() : cal.GetUtcOffset(local);
        return (new DateTimeOffset(local, offset) - DateTimeOffset.UnixEpoch).TotalSeconds;
    }

    public abstract record WindowState
    {
        private WindowState() { }

        public sealed record Closed : WindowState;
        public sealed record Open(double Until) : WindowState;
        public sealed record Unknown(double Until) : WindowState;
    }

    public static WindowState GetWindowState(ProfileLimits? limits, WarmupState.Profile state, double now, double slack)
    {
        double? until = state.PreviewUntil > now ? state.PreviewUntil : null;
        double? unknown = null;
        // Our verified send still counts if a later session sample lost the window.
        if (state.Sends.FindLast(send => send.Result is "started" or "open")?.ResetsAt is double sent && sent + slack > now)
            until = Math.Max(until ?? 0, sent + slack);
        if (limits is not null)
        {
            if (limits.FiveHour?.ResetsAt is double reset)
            {
                if (reset + slack > now) until = Math.Max(until ?? 0, reset + slack);
            }
            else if (limits.FiveHour is not null || limits.Session is not null)
                unknown = limits.SampledAt + Window + slack;
        }
        if (until is double open) return new WindowState.Open(open);
        if (unknown is double maybe && maybe > now) return new WindowState.Unknown(maybe);
        return new WindowState.Closed();
    }

    public sealed record Facts
    {
        public double Now { get; set; }
        public bool Paused { get; set; }
        public double? Weekly { get; set; }
        public double Park { get; set; } = 97;
        public WindowState Window { get; set; } = new WindowState.Closed();
        public bool BusyHere { get; set; }
        public bool Active { get; set; }
        public WarmupState.Profile State { get; set; } = new();
        public List<Slot> Local { get; set; } = [];
        public List<double> Cloud { get; set; } = [];
        public bool Vacation { get; set; }
        internal TimeZoneInfo? ClockZone { get; set; }

        public Facts(double now) => Now = now;
    }

    public abstract record Verdict
    {
        private Verdict() { }

        public sealed record Send(string Trigger, string Why) : Verdict;
        public sealed record Wait(double Until, string Why) : Verdict;
        public sealed record Skip(string Why) : Verdict;
    }

    internal static double? NextPlanned(Facts facts, WarmupEffective effective, double after) =>
        (effective.Local && !facts.Vacation ? facts.Local.Select(slot => slot.P) : [])
            .Concat(effective.Cloud ? facts.Cloud : []).Where(time => time > after).Select(time => (double?)time).Min();

    internal static (string Trigger, string Why)? Trigger(WarmupEffective effective, Facts facts, double at)
    {
        if (effective.Local && !facts.Vacation &&
            facts.Local.Find(slot => slot.P <= at && at < slot.S + 3600) is { } slot &&
            (facts.State.LastPlanned ?? 0) < slot.P)
            return ("planned", FormattableString.Invariant(
                $"planned start, {effective.Lead} min before {Clock(slot.S, facts.Now, facts.ClockZone)}"));

        if (effective.Follows && facts.Active && !(NextPlanned(facts, effective, at) < at + Window))
            return ("reset", "a window reset while you work");

        return null;
    }

    public static Verdict Decide(WarmupEffective effective, Facts facts, bool gateway = false)
    {
        var now = facts.Now;
        if (gateway) return new Verdict.Skip("API-key profile, no 5-hour window");
        if (!effective.Enabled) return new Verdict.Skip("off");
        if (AccountBlock(facts) is { } block) return new Verdict.Skip(block);
        if (Disabled(facts.State, now, facts.ClockZone) is { } off) return new Verdict.Skip(off);
        if (facts.Window is WindowState.Open open)
            return WaitForWindow(open.Until, "window open until ");
        if (facts.Window is WindowState.Unknown unknown)
            return WaitForWindow(unknown.Until, "window unknown (a session reported none) until ");
        if (facts.BusyHere) return new Verdict.Skip("a session on it is busy; its next request opens the window");
        if (facts.State.SendsWithin(86400, now) >= Math.Min(effective.MaxPerDay, HardCap))
            return new Verdict.Skip(FormattableString.Invariant($"{effective.MaxPerDay} sends in the last 24 h"));
        if (facts.State.BackoffUntil is double retry && retry > now)
            return new Verdict.Wait(retry, "retry after a failed send");
        if (Trigger(effective, facts, now) is { } trigger)
            return facts.Weekly is null ? new Verdict.Skip("no weekly usage sample yet") : new Verdict.Send(trigger.Trigger, trigger.Why);
        if (effective.Local && !facts.Vacation &&
            facts.Local.Where(slot => slot.P > now).Select(slot => (double?)slot.P).Min() is double planned)
            return new Verdict.Wait(planned, $"planned send at {Clock(planned, now, facts.ClockZone)}");
        if (effective.Local && facts.Vacation)
            return new Verdict.Skip("planned sends paused: two unused mornings (resumes at your next prompt)");
        return new Verdict.Skip("nothing planned");

        Verdict WaitForWindow(double until, string prefix)
        {
            var why = prefix + Clock(until, now, facts.ClockZone);
            return Trigger(effective, facts, until) is { } next
                ? new Verdict.Wait(until, $"{why}, then {next.Why}") : new Verdict.Skip(why);
        }
    }

    internal static string? AccountBlock(Facts facts)
    {
        if (facts.State.AutoPaused is { } why) return $"auto-paused: {why}";
        if (facts.Paused) return "profile paused";
        return facts.Weekly is double weekly && weekly >= facts.Park
            ? FormattableString.Invariant($"weekly limit {(int)Math.Round(weekly, MidpointRounding.AwayFromZero)}%") : null;
    }

    private static string? Disabled(WarmupState.Profile state, double now, TimeZoneInfo? cal) =>
        state.DisabledUntil is double until && until > now
            ? $"{state.DisabledWhy ?? "off for now"} until {Clock(until, now, cal)}" : null;

    public static bool Vacation(WarmupState.Profile state, double? lastPrompt, TimeZoneInfo cal)
    {
        var planned = state.Sends.Where(send => send.Trigger == "planned" && send.Success).TakeLast(2).ToList();
        return planned.Count == 2 && LocalTime(planned[0].T, cal).Date != LocalTime(planned[1].T, cal).Date &&
            (lastPrompt ?? 0) < planned[0].T;
    }

    public static string? SelfCheck(ref WarmupState.Profile state, ProfileLimits? sample)
    {
        if (sample?.Session is null || sample.FiveHour?.ResetsAt is not double seen) return null;
        var index = state.Sends.FindLastIndex(send => send.Result == "started");
        if (index < 0) return null;
        var send = state.Sends[index];
        if (send.Checked is not null || send.ResetsAt is not double reset ||
            sample.SampledAt < send.T + 600 || sample.SampledAt >= reset) return null;

        var matched = Math.Abs(seen - reset) <= Alerts.WindowTolerance;
        var sends = state.Sends.ToList();
        sends[index] = send with { Checked = matched };
        state = state with { Sends = sends, Mismatches = matched ? 0 : state.Mismatches + 1 };
        if (state.Mismatches < 2 || state.AutoPaused is not null) return null;
        state.AutoPaused = "a later session showed another 5-hour window twice, so the pings no longer seem to start one";
        return state.AutoPaused;
    }

    public static string? ScheduledCheck(IReadOnlyList<double> cloud, ProfileLimits? sample, double now) =>
        ScheduledCheck(cloud, sample, now, null);

    internal static string? ScheduledCheck(IReadOnlyList<double> cloud, ProfileLimits? sample, double now, TimeZoneInfo? cal)
    {
        if (cloud.Where(time => time <= now && now - time < 86400).Select(time => (double?)time).Max() is not double slot)
            return null;
        var prefix = $"scheduled {Clock(slot, now, cal)}: ";
        if (sample?.FiveHour?.ResetsAt is not double reset || sample.SampledAt < slot)
            return prefix + "not seen yet (no usage sample since)";
        var start = reset - Window;
        if (Math.Abs(start - slot) <= 600) return prefix + $"matched (window began {Clock(start, now, cal)})";
        if (sample.SampledAt < slot + Window) return prefix + $"window began {Clock(start, now, cal)}, not at the scheduled time";
        return prefix + "not seen yet (no usage sample inside that window)";
    }

    public static string Clock(double time, double now) => ProfileLimits.Clock(time, now);

    internal static string Clock(double time, double now, TimeZoneInfo? cal)
    {
        if (cal is null) return Clock(time, now);
        var local = LocalTime(time, cal);
        return local.ToString(local.Date == LocalTime(now, cal).Date ? "HH':'mm" : "ddd HH':'mm", CultureInfo.CurrentCulture);
    }

    public static void RecordPrompt(HopperEnvironment env, bool interactive, string? profile = null, double? now = null)
    {
        if (HopperConfig.Known(env.Paths) is not { WarmupOn: true } config || (profile is not null && config.Profile(profile)?.IsGateway == true)) return;
        var time = now ?? FileIO.Now();
        var previous = LastPrompt(env.Paths);
        FileIO.Touch(env.Paths.WarmupActivity);
        if (!interactive || (previous is double last && time - last < QuietGap)) return;
        // Appending lets independent hooks record starts without replacing each other's writes.
        FileIO.AppendLine(FormattableString.Invariant($"{{\"t\":{(long)time}}}"), env.Paths.WarmupStarts);
    }

    public static double? LastPrompt(StatePaths paths) => FileIO.Modified(paths.WarmupActivity);

    public static List<double> Starts(StatePaths paths)
    {
        var starts = (FileIO.ReadString(paths.WarmupStarts) ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => FileIO.Num(FileIO.JsonObject(line), "t")).OfType<double>().ToList();
        if (starts.Count == 0) return starts;
        var last = starts[^1];
        return starts.Where(time => last - time < KeepDays * 86400).ToList();
    }

    public static void Forget(StatePaths paths)
    {
        using var held = Lock(paths);
        if (held is null) throw new HopperException(BusyPass);
        FileIO.Remove(paths.WarmupStarts);
        FileIO.Remove(paths.WarmupActivity);
        var state = WarmupState.Load(paths) with { Since = null };
        state.Save(paths);
    }

    public sealed record Context
    {
        public HopperConfig Config { get; set; } = new();
        public WarmupState State { get; set; } = new();
        public Dictionary<string, ProfileLimits> Limits { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<int, Learned> Learned { get; set; } = [];
        public double? LastPrompt { get; set; }
        internal HashSet<string> BusyProfiles { get; set; } = new(StringComparer.Ordinal);
        internal bool AnyBusy { get; set; }
        public double Now { get; set; }
        internal double Slack { get; set; }
        internal TimeZoneInfo Cal { get; set; } = TimeZoneInfo.Local;

        public static Context Load(HopperEnvironment env, double now, TimeZoneInfo? cal = null)
        {
            var config = HopperConfig.Load(env.Paths);
            var state = WarmupState.Load(env.Paths);
            var busy = Sessions.Live(env.Paths).Where(session => session.Busy)
                .Select(session => session.Record.Profile).ToHashSet(StringComparer.Ordinal);
            var zone = cal ?? TimeZoneInfo.Local;
            return new Context
            {
                Config = config,
                State = state,
                Limits = LimitStore.All(config, env.Paths),
                Learned = Learn(Starts(env.Paths), state.Since, now, zone),
                LastPrompt = Warmup.LastPrompt(env.Paths),
                BusyProfiles = busy,
                AnyBusy = config.Profiles.Any(profile => !profile.IsGateway && busy.Contains(profile.Name)),
                Now = now,
                Slack = env.ResetSlack,
                Cal = zone,
            };
        }

        public Facts Facts(Profile profile)
        {
            var effective = Config.WarmupFor(profile);
            var state = State.Profiles.GetValueOrDefault(profile.Name) ?? new WarmupState.Profile();
            // A preview's would-be window does not apply after preview is off.
            if (!effective.DryRun) state = state with { PreviewUntil = null };
            var limits = Limits.GetValueOrDefault(profile.Name);
            var (local, cloud) = Slots(effective, Learned, Now, Cal);
            return new Facts(Now)
            {
                Paused = profile.IsPaused(Now),
                Weekly = limits?.SevenDay is { } week ? week.IsLive(Now) ? week.UsedPercentage : 0 : null,
                Park = Config.Hard(profile.Name),
                Window = GetWindowState(limits, state, Now, Slack),
                BusyHere = BusyProfiles.Contains(profile.Name),
                Active = AnyBusy || Now - LastPrompt < ActiveFor,
                State = state,
                Local = local,
                Cloud = cloud,
                Vacation = Warmup.Vacation(state, LastPrompt, Cal),
                ClockZone = Cal,
            };
        }
        public Verdict Verdict(Profile profile) => Decide(Config.WarmupFor(profile), Facts(profile), profile.IsGateway);
    }

    public sealed record Row
    {
        [JsonRequired]
        public string Profile { get; set; }
        [JsonRequired]
        public bool Enabled { get; set; }
        [JsonRequired]
        public string Delivery { get; set; }
        [JsonRequired]
        public string Verdict { get; set; }
        [JsonRequired]
        public string Why { get; set; }
        public double? Until { get; set; }
        public string? Scheduled { get; set; }
        public string? CloudJob { get; set; }
        public string? CloudTime { get; set; }

        public Row(string profile, bool enabled, string delivery, string verdict, string why, double? until = null,
            string? scheduled = null, string? cloudJob = null, string? cloudTime = null)
        {
            Profile = profile;
            Enabled = enabled;
            Delivery = delivery;
            Verdict = verdict;
            Why = why;
            Until = until;
            Scheduled = scheduled;
            CloudJob = cloudJob;
            CloudTime = cloudTime;
        }
    }

    public static Row MakeRow(Context context, Profile profile)
    {
        var effective = context.Config.WarmupFor(profile);
        var facts = context.Facts(profile);
        var verdict = Decide(effective, facts, profile.IsGateway);
        var scheduled = effective.Enabled && effective.Cloud
            ? ScheduledCheck(facts.Cloud, context.Limits.GetValueOrDefault(profile.Name), context.Now, context.Cal) : null;
        var (name, why, until) = verdict switch
        {
            Verdict.Send send => ("send", $"{send.Trigger}: {send.Why}", (double?)null),
            Verdict.Wait wait => ("wait", wait.Why, wait.Until),
            Verdict.Skip skip => ("skip", skip.Why, null),
            _ => throw new InvalidOperationException(),
        };
        var job = profile.Warmup?.CloudJobId;
        return new Row(profile.Name, effective.Enabled, effective.Delivery, name, why, until, scheduled, job,
            job is not null && effective.ScheduledTime is int time ? Hhmm(time) : null);
    }

    public static double? AwakeUntil(Context context) => context.Config.Profiles
        .Where(profile => context.Config.WarmupFor(profile).KeepAwake)
        .Select(context.Verdict).OfType<Verdict.Wait>().Where(wait => wait.Until - context.Now <= AwakeAhead)
        .Select(wait => (double?)wait.Until).Min();

    public static List<Profile> GateProbes(IReadOnlyList<Profile> profiles, HopperEnvironment env, double? now = null, TimeZoneInfo? cal = null)
    {
        var config = HopperConfig.Load(env.Paths);
        if (!config.WarmupOn) return profiles.ToList();
        var time = now ?? FileIO.Now();
        var context = Context.Load(env, time, cal);
        return profiles.Where(profile =>
        {
            var effective = config.WarmupFor(profile);
            if (!effective.Enabled) return true;
            var facts = context.Facts(profile);
            return facts.Window is WindowState.Open || !(NextPlanned(facts, effective, time) < time + Window);
        }).ToList();
    }

    public sealed record TickResult
    {
        public List<string> Lines { get; set; } = [];
        public double? AwakeUntil { get; set; }
    }

    public static TickResult Tick(HopperEnvironment env, Terminator stop, double? now = null, string? force = null,
        string source = "engine", TimeZoneInfo? cal = null)
    {
        var time = now ?? FileIO.Now();
        var output = new TickResult();
        using var held = Lock(env.Paths);
        if (held is null) return new TickResult { Lines = [BusyPass] };

        var context = Context.Load(env, time, cal);
        if (!context.Config.WarmupOn && force is null) return output;
        // Each ping is verified against when it started, even if earlier profiles took a while.
        var realStart = FileIO.Now();
        context.State.Since ??= time;
        foreach (var profile in context.Config.Profiles.Where(profile => !profile.IsGateway))
        {
            if (stop.Requested) break;
            var state = context.State.Profiles.GetValueOrDefault(profile.Name) ?? new WarmupState.Profile();
            if (SelfCheck(ref state, context.Limits.GetValueOrDefault(profile.Name)) is { } pause)
            {
                EventLog.Append(new HopperEvent("warmup", to: profile.Name, trigger: "self-check", source: source,
                    detail: $"auto-paused: {pause}"), env.Paths);
                Alerts.Warmup(profile.Name, $"Warm-up paused on {context.Config.Display(profile.Name)}",
                    $"Warm-up paused itself: {pause}. Turn it back on with: sessionhopper warmup on {profile.Name}", env, time);
            }
            context.State.Profiles[profile.Name] = state;

            string trigger;
            string why;
            if (force is not null)
            {
                if (force != profile.Name) continue;
                var facts = context.Facts(profile);
                if (facts.Window is WindowState.Open open)
                {
                    output.Lines.Add($"{profile.Name}: refused, its window is open until {Clock(open.Until, time, context.Cal)}");
                    continue;
                }

                var block = AccountBlock(facts) ?? Disabled(state, time, context.Cal) ??
                    (Policy.Load(context.Config, env.Paths, time).OnExtra(profile) ? "it runs on extra usage" : null);
                if (block is not null)
                {
                    output.Lines.Add($"{profile.Name}: refused, {block}");
                    continue;
                }
                if (state.SendsWithin(86400, time) >= HardCap)
                {
                    output.Lines.Add(FormattableString.Invariant($"{profile.Name}: refused, {HardCap} sends in the last 24 h"));
                    continue;
                }
                (trigger, why) = ("manual", "asked for");
            }
            else
            {
                if (context.Verdict(profile) is not Verdict.Send send) continue;
                (trigger, why) = (send.Trigger, send.Why);
            }

            var line = Send(profile, trigger, why, ref context, env, stop, time + Math.Max(0, FileIO.Now() - realStart), source);
            output.Lines.Add($"{profile.Name}: {line}");
            context.State.Save(env.Paths);
        }
        context.State.Save(env.Paths);
        // The next read sees the newly opened window.
        output.AwakeUntil = AwakeUntil(Context.Load(env, time, cal));
        return output;
    }

    internal static IDisposable? Lock(StatePaths paths) => Os.Files.TryLock(Path.Combine(paths.Root, ".warmup.lock"));

    internal static string Send(Profile profile, string trigger, string why, ref Context context, HopperEnvironment env,
        Terminator stop, double now, string source)
    {
        var effective = context.Config.WarmupFor(profile);
        var state = context.State.Profiles.TryGetValue(profile.Name, out var stored)
            ? stored with { } : new WarmupState.Profile();
        var record = new WarmupState.Send(now, trigger, "failed");
        string detail;
        if (effective.DryRun)
        {
            record.Result = "preview";
            state.PreviewUntil = Math.Floor(now / 600) * 600 + Window;
            detail = $"preview: would send ({why})";
        }
        else
        {
            (record, detail) = Verify(UsageRefresh.Probe(profile, env, stop), record, now, context.Cal);
            switch (record.Result)
            {
                case "started":
                case "open":
                    state.Failures = 0;
                    state.BackoffUntil = null;
                    break;
                case "login":
                    state.DisabledUntil = now + 6 * 3600;
                    state.DisabledWhy = "not logged in";
                    break;
                case "no-window":
                    state.DisabledUntil = now + 86400;
                    state.DisabledWhy = "no 5-hour window on this account";
                    break;
                case "rejected":
                    state.BackoffUntil = now + 3600;
                    break;
                case "overage":
                    state.AutoPaused = "a ping ran on extra usage";
                    Alerts.Warmup(profile.Name, $"Warm-up paused on {context.Config.Display(profile.Name)}",
                        $"Warm-up paused itself: {state.AutoPaused}. Turn it back on with: sessionhopper warmup on {profile.Name}", env, now);
                    break;
                default:
                    state.Failures++;
                    var backoff = state.Failures switch { 1 => 300, 2 => 900, _ => 3600 };
                    state.BackoffUntil = now + backoff;
                    break;
            }
        }

        state.Sends = state.Sends.Append(record).TakeLast(40).ToList();
        context.State.Profiles[profile.Name] = state;
        EventLog.Append(new HopperEvent("warmup", to: profile.Name, trigger: trigger, source: source, detail: detail), env.Paths);
        if (record.Result == "started")
            Alerts.Warmup(profile.Name, $"Warm-up: {context.Config.Display(profile.Name)}",
                $"{context.Config.Display(profile.Name)}: {detail}.", env, now);
        return detail;
    }

    public static (WarmupState.Send Record, string Detail) Verify(OneShot.Attempt attempt, WarmupState.Send record, double now) =>
        Verify(attempt, record, now, null);

    internal static (WarmupState.Send Record, string Detail) Verify(OneShot.Attempt attempt, WarmupState.Send record, double now,
        TimeZoneInfo? cal)
    {
        if (attempt.Overage)
            return (record with { Result = "overage", ResetsAt = attempt.Limits?.FiveHour?.ResetsAt },
                "not a start: the reply shows extra usage in use");
        if (attempt.Rejected is not null || attempt.Status == "rejected")
            return (record with { Result = "rejected" },
                $"refused: the account is at a limit ({attempt.Rejected?.Type ?? "rejected"})");
        if (attempt.Limits is null)
        {
            var login = OneShot.Classify(attempt, now) is OneShot.Failure.Login;
            return (record with { Result = login ? "login" : "failed" },
                login ? "not logged in" : FormattableString.Invariant($"no usage in the reply (exit {attempt.Exit})"));
        }
        if (attempt.Limits.FiveHour?.ResetsAt is not double reset)
            return (record with { Result = "no-window" }, "no 5-hour window in the reply");
        record = record with { ResetsAt = reset };
        if (attempt.IsError || attempt.ResultLine is null)
            return (record with { Result = "failed" }, FormattableString.Invariant($"the run failed (exit {attempt.Exit})"));
        if (reset >= now + Window - 1800 && reset <= now + Window + 60)
            return (record with { Result = "started" }, $"started the window until {Clock(reset, now, cal)}");
        return (record with { Result = "open" }, $"already open until {Clock(reset, now, cal)}");
    }

    internal static readonly string[] WeekdayNames = ["sun", "mon", "tue", "wed", "thu", "fri", "sat"];

    public static List<int>? ParseDays(string text)
    {
        if (text == "all") return null;
        var days = new List<int>();
        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var token = part.Trim(' ', '\t', '\u00a0', '\u1680', '\u2000', '\u2001', '\u2002', '\u2003', '\u2004', '\u2005',
                '\u2006', '\u2007', '\u2008', '\u2009', '\u200a', '\u202f', '\u205f', '\u3000').ToLowerInvariant();
            if (int.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var day) && day is >= 1 and <= 7)
                days.Add(day);
            else
            {
                var index = Array.FindIndex(WeekdayNames, name => token.StartsWith(name, StringComparison.Ordinal));
                if (index < 0) throw new HopperException($"days: sun,mon,… or all (not {part})");
                days.Add(index + 1);
            }
        }
        return days;
    }

    private static string WeekdayName(int day)
    {
        var name = WeekdayNames[day - 1];
        return char.ToUpperInvariant(name[0]) + name[1..];
    }

    public static string DayList(IReadOnlySet<int>? days) => days is null || days.Count >= 7
        ? "every day" : string.Join(",", days.Order().Select(WeekdayName));

    public static string Summary(WarmupEffective effective)
    {
        var parts = new List<string> { effective.Enabled ? "on" : "off" };
        var lead = effective.Lead % 60 == 0 ? FormattableString.Invariant($"{effective.Lead / 60} h")
            : FormattableString.Invariant($"{effective.Lead} min");
        if (effective.Local)
        {
            var time = effective.Time is int minute ? Hhmm(minute) : null;
            parts.Add(effective.Mode == "fixed" ? $"fixed, {time ?? "no time set"} {DayList(effective.Days)}"
                : $"smart, {lead} before your usual start" + (time is null ? "" : $" ({time} while learning)"));
        }
        if (effective.Delivery != "local")
        {
            var time = effective.ScheduledTime is int minute ? Hhmm(minute) : "time not set";
            parts.Add($"scheduled job {time} {DayList(effective.ScheduledDays)}" + (effective.Delivery == "both" ? " and local" : ""));
        }
        parts.Add($"delivery {effective.Delivery}");
        if (effective.Follows) parts.Add("also when a window resets while you work");
        if (effective.DryRun) parts.Add("preview only");
        parts.Add(FormattableString.Invariant($"max {effective.MaxPerDay}/day"));
        return string.Join(" · ", parts);
    }

    public static List<string> Describe(IReadOnlyDictionary<int, Learned> learned, int? fallback) =>
        Enumerable.Range(1, 7).Select(day =>
        {
            var name = WeekdayName(day);
            return learned.GetValueOrDefault(day) switch
            {
                Learned.Usual usual => FormattableString.Invariant(
                    $"{name} {Hhmm(usual.Minute)} ({usual.K} of {usual.M}, {Hhmm(usual.Lo)}-{Hhmm(usual.Hi)})"),
                Learned.Off => $"{name} off",
                Learned.Learning learning => LearningText(learning.Have),
                _ => LearningText(0),
            };

            string LearningText(int have) => FormattableString.Invariant(
                $"{name} learning ({have} so far{(fallback is int minute ? $", using {Hhmm(minute)}" : ", no send")})");
        }).ToList();
}
