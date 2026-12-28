namespace SessionHopper.Cli;

internal sealed partial class CommandLine
{
    private int HookCommand(List<string> a)
    {
        try
        {
            if (Has("--guard-wait", a)) return HookHandler.GuardWait(ReadStdin(), env);
            var profile = Take("--profile", a);
            if (HookHandler.Handle(ReadStdin(), env, profile) is { } text) Out(text);
        }
        catch (Exception e) when (FileIO.IsFileError(e)) { }
        return 0;
    }

    private int StatusLineCommand(List<string> a)
    {
        var profile = Take("--profile", a);
        Console.Out.Write(StatusLineBridge.Run(ReadStdin(), env, profile));
        return 0;
    }

    private int StatusCommand(List<string> a)
    {
        var json = Has("--json", a);
        // Text rechecks profiles with no sample or a dead login; scripts poll the last check.
        if (!json) Claude.RecheckUnknown(HopperConfig.Load(env.Paths).Profiles, env);
        var s = HopperSnapshot.Load(env.Paths, env.Home, events: 5);
        if (json)
        {
            OutJson(s);
            return 0;
        }

        if (s.Config.Profiles.Count == 0)
        {
            Out("No profiles yet. Run: sessionhopper profiles import");
            return 0;
        }

        Out("Profiles (fallback order)");
        var c = s.Config;
        for (var i = 0; i < c.Profiles.Count; i++)
        {
            var p = c.Profiles[i];
            var limits = s.Limits.GetValueOrDefault(p.Name);
            var five = limits?.FiveHour is { } f && f.IsLive(s.Now) ? f.UsedPercentage : (double?)null;
            var week = limits?.SevenDay is { } w && w.IsLive(s.Now) ? w.UsedPercentage : (double?)null;
            var note = s.SignedOut.Contains(p.Name) ? $"not logged in (sessionhopper login {p.Name})" : limits?.Note(s.Now) ?? "no sample yet";
            if (s.Percent(p.Name) >= c.Suggest(p.Name)) note += ", near limit";
            var n = s.SessionsOn(p.Name).Count;
            var sessions = n > 0 ? $", {n} session{(n == 1 ? "" : "s")}" : "";
            var email = s.Emails.TryGetValue(p.Name, out var address) ? "  " + address : "";
            var dir = p.IsGateway ? Gateway.KindName(p) : env.Tilde(p.Dir);
            Out($"  {i + 1}. {Pad(ProfileLabel(p), 10)} {Pad(dir, 20)} 5h {Pad(Pct(five), 5)} 7d {Pad(Pct(week), 5)} {note}{sessions}{PausedNote(p)}{email}");
        }

        var policy = new Policy(c, s.Limits, s.Now);
        foreach (var p in c.Profiles)
            if (policy.HoldNote(p.Name) is { } held) Out($"  {Pad(p.Name, 10)} {held}");
        Out($"Hand-off: suggest at {(int)c.SuggestThreshold}%, park at {(int)c.HardThreshold}% ({OnOff(c.ParkBeforePaid)}), move without asking: {OnOff(c.AutoMove)}"
            + (c.WeeklyBlockThreshold < 100 ? $", weekly hold at {(int)c.WeeklyBlockThreshold}%" : ""));
        if (s.Sessions.Count > 0)
        {
            Out("Sessions");
            foreach (var x in s.Sessions)
            {
                var state = x.Busy ? "busy" : "idle";
                if (x.Held) state += ", held";
                if (x.GuardState is { } g && (g.Off || g.State != GuardState.Phase.Unarmed)) state += ", guard: " + GuardText(g);
                if (x.WaitingUntil is { } waiting) state += $", parked, waits for a reset: {ProfileLimits.ResetAt(waiting)}";
                if (x.StalledSince is { } stalled) state += $", stalled since {ProfileLimits.Clock(stalled)}: Claude Code did not start or did not take the continue prompt";
                if (x.Pending is { } p)
                {
                    state += $", moving to {(p.To == "-" ? "next with room" : p.To)} at turn end";
                    if (x.PendingSince is { } queued) state += $" (queued {Ago(queued, s.Now)})";
                    if (x.WaitingOn == "turn") state += ", waiting for the turn to end";
                    if (x.WaitingOn == "jobs")
                    {
                        string? first = null;
                        try
                        {
                            first = FileIO.ReadString(env.Paths.Session(x.Id).Jobs)
                                ?.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                        }
                        catch (Exception e) when (FileIO.IsFileError(e)) { }
                        state += ", waiting for background work: " + (first ?? "background jobs");
                        state += "; waits at most 10 min (SESSIONHOPPER_JOB_WAIT), or move now with `sessionhopper switch --now`";
                    }
                }
                else if (x.Suggestion is { Dismissed: false } suggestion)
                    state += ", suggest: " + HookHandler.SuggestionText(suggestion).Replace("[sessionhopper] ", "", StringComparison.Ordinal);

                var name = s.Names.TryGetValue(x.Id, out var title) ? title + "  " : "";
                Out(Transcripts.Printable($"  {Prefix(x.Id, 8)}  {Pad(x.Record.Profile, 10)} {name}{env.Tilde(x.Record.Cwd)}  {state}"));
            }
        }
        if (s.Events.Count > 0)
        {
            Out("Recent");
            foreach (var e in s.Events) Out("  " + Describe(e));
        }
        return 0;
    }

    private static string Describe(HopperEvent e)
    {
        var ts = new System.Globalization.StringInfo(e.Ts);
        var time = ts.LengthInTextElements >= 16 ? ts.SubstringByTextElements(5, 11).Replace('T', ' ') : e.Ts;
        var id = Prefix(e.Session ?? "", 8);
        var move = string.Join(" -> ", new[] { e.From, e.To }.OfType<string>());
        var why = string.Join(", ", new[] { e.Trigger, e.Source }.OfType<string>());
        return $"{time}  {Pad(e.Type, 7)} {id}  {move}" + (why.Length == 0 ? "" : $"  ({why})");
    }

    private int LogCommand(List<string> a)
    {
        var json = Has("--json", a);
        var n = Int(Take("-n", a)) ?? 20;
        var events = EventLog.Read(env.Paths, last: n);
        if (json)
        {
            foreach (var e in events) OutJson(e, pretty: false);
        }
        else
        {
            if (events.Count == 0) Out("No hand-offs yet.");
            foreach (var e in events) Out(Describe(e));
        }
        return 0;
    }

    private int DoctorCommand()
    {
        var checks = Doctor.Run(env);
        foreach (var check in checks) Out($"{Pad(check.Level.ToString().ToLowerInvariant(), 5)} {check.Message}");
        return checks.Exists(c => c.Level == Doctor.Level.Fail) ? 1 : 0;
    }

    private int RefreshCommand(List<string> a)
    {
        var stale = Has("--stale", a);
        var config = HopperConfig.Load(env.Paths);
        var profiles = a.Count == 0 ? config.Profiles : config.Profiles.FindAll(p => a.Contains(p.Name));
        if (a.Find(n => config.Profile(n) is null) is { } bad) return Die($"no profile named {bad}");
        if (stale)
        {
            // A probe can consume a planned warm-up slot.
            var due = Warmup.GateProbes(UsageRefresh.Due(config, LimitStore.All(config, env.Paths), FileIO.Now()), env)
                .Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
            profiles = profiles.FindAll(p => due.Contains(p.Name));
        }
        var result = UsageRefresh.Run(profiles, env, new Terminator());
        result.Lines.ForEach(Out);
        return result.Ok ? 0 : 1;
    }
}
