using System.Text.Json.Nodes;

namespace SessionHopper.Cli;

internal sealed partial class CommandLine
{
    private int WarmupCommand(List<string> a)
    {
        var config = HopperConfig.Load(env.Paths);
        Profile? ProfileArg()
        {
            if (a.FirstOrDefault() is not { } name || config.Profile(name) is not { } profile) return null;
            a.RemoveAt(0);
            if (profile.IsGateway) throw new HopperException($"{profile.Name} is an API-key profile: it has no 5-hour window to warm up");
            return profile;
        }

        void Edit(Profile? p, Action<WarmupSettings> change)
        {
            if (p is null)
            {
                var settings = config.Warmup with { };
                change(settings);
                config.Warmup = settings;
                return;
            }
            var own = p.Warmup is { } existing ? existing with { } : new WarmupSettings();
            change(own);
            p.Warmup = own == new WarmupSettings() ? null : own;
        }

        var json = Has("--json", a);
        var sub = a.Count == 0 ? "status" : Pop(a);
        switch (sub)
        {
            case "status": break;
            case "on" or "off" or "default":
            {
                var profile = ProfileArg();
                if (a.FirstOrDefault() is { } bad) return Die($"no Claude profile named {bad}");
                if (sub == "default")
                {
                    if (profile is null) return Die("usage: sessionhopper warmup default <profile>  (clears its own warm-up settings)");
                    // Only cloud off forgets an existing job and its schedule.
                    profile.Warmup = profile.Warmup is { CloudJobId: not null } old
                        ? new WarmupSettings { CloudJobId = old.CloudJobId, ScheduledTime = old.ScheduledTime, ScheduledDays = old.ScheduledDays, Delivery = old.Delivery }
                        : null;
                }
                else
                {
                    Edit(profile, w => w.Enabled = sub == "on");
                    if (profile is null && sub == "off")
                        foreach (var p in config.Profiles) Edit(p, w => w.Enabled = null);
                }

                if (sub == "on")
                {
                    using var held = Warmup.Lock(env.Paths);
                    if (held is null) return Die("another warm-up pass is running");
                    config.Save(env.Paths);
                    // A manual turn-on clears pauses from failed or mismatched sends.
                    var state = WarmupState.Load(env.Paths);
                    IEnumerable<WarmupState.Profile> chosen = profile is null ? state.Profiles.Values
                        : state.Profiles.TryGetValue(profile.Name, out var one) ? [one] : [];
                    foreach (var p in chosen)
                    {
                        p.AutoPaused = null;
                        p.Mismatches = 0;
                        p.DisabledUntil = null;
                        p.BackoffUntil = null;
                    }
                    state.Save(env.Paths);
                }
                else
                {
                    config.Save(env.Paths);
                    if (sub == "off" && config.Profiles.Exists(p => p.Warmup?.CloudJobId is not null))
                        Out("Cloud jobs keep running on claude.ai: turn each off with `sessionhopper warmup cloud off <profile>`.");
                }
                break;
            }
            case "set":
            {
                var profile = ProfileArg();
                if (a.Count == 0 || a.Count % 2 != 0)
                    return Die("usage: sessionhopper warmup set [<profile>] [mode smart|fixed] [time HH:MM|none] [days sun,mon,…|all] [lead <min>] [follow on|off] [max <n>] [dry-run on|off] [keep-awake on|off] [delivery local|scheduled|both] [scheduled-time HH:MM|none] [scheduled-days sun,…|all] [follow-when-scheduled on|off]");
                Edit(profile, settings => SetWarmup(settings, a));
                config.Save(env.Paths);
                break;
            }
            case "now":
            {
                if (ProfileArg() is not { } profile || a.Count != 0) return Die("usage: sessionhopper warmup now <profile>");
                WarnStaleClaudeBin();
                var result = Warmup.Tick(env, new Terminator(), force: profile.Name, source: "cli");
                result.Lines.ForEach(Out);
                return result.Lines.Count == 0 || result.Lines.Exists(l => l.Contains("refused", StringComparison.Ordinal)
                    || l.Contains("another warm-up pass", StringComparison.Ordinal)) ? 1 : 0;
            }
            case "tick":
                WarnStaleClaudeBin();
                Warmup.Tick(env, new Terminator()).Lines.ForEach(Out);
                return 0;
            case "cloud":
                return WarmupCloud(a);
            case "forget":
                Warmup.Forget(env.Paths);
                Out("Learned start times deleted.");
                return 0;
            default:
                return Die("usage: sessionhopper warmup [status [--json]|on|off|default [<profile>]|set …|now <profile>|tick|forget|cloud …]");
        }
        return WarmupStatus(json);
    }

    private static void SetWarmup(WarmupSettings w, List<string> a)
    {
        static bool Toggle(string key, string value) => value switch
        {
            "on" => true,
            "off" => false,
            _ => throw new HopperException($"{key} takes on or off"),
        };
        static int Integer(string key, string value) => Int(value) ?? throw new HopperException($"{key} takes a number");

        for (var i = 0; i < a.Count; i += 2)
        {
            var (k, v) = (a[i], a[i + 1]);
            switch (k)
            {
                case "mode": w.Mode = v; break;
                case "time": w.Time = v == "none" ? null : v; break;
                case "days": w.Days = Warmup.ParseDays(v); break;
                case "lead": w.LeadMinutes = Integer(k, v); break;
                case "follow": w.FollowResets = Toggle(k, v); break;
                case "max": w.MaxPerDay = Integer(k, v); break;
                case "dry-run": w.DryRun = Toggle(k, v); break;
                case "keep-awake": w.KeepAwake = Toggle(k, v); break;
                case "delivery": w.Delivery = v; break;
                case "scheduled-time": w.ScheduledTime = v == "none" ? null : v; break;
                case "scheduled-days": w.ScheduledDays = Warmup.ParseDays(v); break;
                case "follow-when-scheduled": w.FollowResetsWhenScheduled = Toggle(k, v); break;
                default: throw new HopperException($"unknown setting {k} (see: sessionhopper help)");
            }
        }
    }

    private int WarmupStatus(bool json)
    {
        var ctx = Warmup.Context.Load(env, FileIO.Now());
        var profiles = ctx.Config.Profiles;
        var defaults = ctx.Config.WarmupFor(new Profile("", "", false));
        if (json)
        {
            OutJson(new JsonObject
            {
                ["settings"] = Json(ctx.Config.Warmup),
                ["learned"] = Json(Warmup.Describe(ctx.Learned, defaults.Time)),
                ["profiles"] = Json(profiles.Select(p => Warmup.MakeRow(ctx, p)).ToList()),
            });
            return 0;
        }
        Out("Warm-up: " + Warmup.Summary(defaults));
        foreach (var p in profiles)
        {
            var row = Warmup.MakeRow(ctx, p);
            var own = p.Warmup is not null && row.Enabled ? $" [own: {Warmup.Summary(ctx.Config.WarmupFor(p))}]" : "";
            var why = p.IsGateway ? "no 5-hour window (API key)" : !row.Enabled ? "off" : (row.Verdict == "send" ? "due now, " : "") + row.Why;
            Out($"  {Pad(p.Name, 15)} {why}{own}");
            if (row.Scheduled is { } scheduled) Out($"  {Pad("", 15)} {scheduled}");
            if (row.CloudJob is { } id) Out($"  {Pad("", 15)} cloud job {id} {row.CloudTime ?? ""}");
        }
        if (profiles.Exists(p => ctx.Config.WarmupFor(p) is { Enabled: true, Mode: "smart" }))
            Out("Learned: " + string.Join(" · ", Warmup.Describe(ctx.Learned, defaults.Time)));
        return 0;
    }

    private int WarmupCloud(List<string> a)
    {
        var replace = Has("--replace", a);
        const string usage = "usage: sessionhopper warmup cloud create <profile> [time HH:MM] [days sun,…|all] [delivery scheduled|both] [--replace] | list <profile> | off <profile>";
        if (a.Count < 2) return Die(usage);
        if (HopperConfig.Load(env.Paths).Profile(a[1]) is not { } profile) return Die($"no profile named {a[1]}");
        var sub = a[0];
        a.RemoveRange(0, 2);
        var stop = new Terminator();
        switch (sub)
        {
            case "create":
                if (a.Count % 2 != 0) return Die(usage);
                int? time = null;
                List<int>? days = null;
                var delivery = "both";
                for (var i = 0; i < a.Count; i += 2)
                {
                    var value = a[i + 1];
                    switch (a[i])
                    {
                        case "time":
                            time = Warmup.Minutes(value);
                            if (time is null) return Die("time is HH:MM");
                            break;
                        case "days": days = Warmup.ParseDays(value); break;
                        case "delivery": delivery = value; break;
                        default: return Die(usage);
                    }
                }
                WarnStaleClaudeBin();
                var result = CloudJob.Create(profile, time, days, delivery, replace, env, stop);
                var trigger = result.Trigger;
                Out($"Cloud job {trigger.Id} created on {profile.Name}: {result.Time} {Warmup.DayList(days?.ToHashSet())}, delivery {delivery}"
                    + (trigger.NextRunAt is { } next ? $", next run {next}" : ""));
                Out($"Manage or delete it on claude.ai: {CloudJob.Url(trigger.Id)}");
                if (result.Extra > 0)
                    Say($"warning: {result.Extra} more create call(s) ran: check `sessionhopper warmup cloud list {profile.Name}` and turn extra jobs off on claude.ai");
                break;
            case "list":
                if (a.Count != 0) return Die(usage);
                Out("Stored: " + (profile.Warmup?.CloudJobId ?? "none"));
                var list = CloudJob.List(profile, env, stop);
                if (list.Warning is { } warning) Say(warning);
                foreach (var t in list.Jobs)
                {
                    var enabled = t.Enabled is { } e ? e ? "enabled" : "disabled" : "-";
                    Out($"  {t.Id}  {t.Name ?? "-"}  {t.Cron ?? "-"}  {enabled}  next {t.NextRunAt ?? "-"}");
                }
                break;
            case "off":
                if (a.Count != 0) return Die(usage);
                var (id, gone) = CloudJob.Off(profile, env, stop);
                Out(gone ? $"Cloud job {id} is already gone on claude.ai; forgotten, {profile.Name} is back to local delivery."
                    : $"Cloud job {id} turned off; {profile.Name} is back to local delivery.");
                Out($"There is no delete here: delete it on claude.ai: {CloudJob.Url(id)}");
                break;
            default:
                return Die(usage);
        }
        return 0;
    }
}
