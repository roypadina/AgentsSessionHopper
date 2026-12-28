using System.Globalization;

namespace SessionHopper.Cli;

internal sealed partial class CommandLine
{
    private int ConfigCommand(List<string> a)
    {
        var c = HopperConfig.Load(env.Paths);
        if (a.FirstOrDefault() is "prompt" or "rules")
        {
            var setting = Pop(a);
            return ConfigText(setting, a, c);
        }

        if (a.Count == 2)
        {
            var value = a[1];
            switch (a[0])
            {
                case "suggest": c.SuggestThreshold = Number(value) ?? c.SuggestThreshold; break;
                case "park-at": c.HardThreshold = Number(value) ?? c.HardThreshold; break;
                case "weekly-block":
                    var weekly = value == "off" ? 100 : Number(value);
                    if (weekly is null) return Die("usage: sessionhopper config weekly-block <percent>|off");
                    c.WeeklyBlockThreshold = weekly.Value;
                    break;
                case "park": c.ParkBeforePaid = value == "on"; break;
                case "auto-move": c.AutoMove = value == "on"; break;
                case "move-now": c.MoveNowAtHard = value == "on"; break;
                case "wait": c.WaitForReset = value == "on"; break;
                case "gateway": c.GatewayUse = value; break;
                case "on-switch": c.OnSwitch = value == "off" ? null : value; break;
                case "on-wake": c.OnWake = value == "off" ? null : value; break;
                case "guard":
                    if (value is not ("on" or "off")) return Die("usage: sessionhopper config guard on|off");
                    c.IdleGuard = value == "on";
                    break;
                case "guard-idle":
                    if (Number(value) is not { } minutes) return Die($"guard-idle takes minutes, at least {(int)HopperConfig.MinGuardIdleMinutes}");
                    c.GuardIdleMinutes = minutes;
                    break;
                default: return Die($"unknown setting {a[0]}");
            }
            c.Save(env.Paths);
        }
        else if (a.Count != 0)
            return Die("usage: sessionhopper config [suggest N|park-at N|weekly-block N|off|park on|off|auto-move on|off|move-now on|off|wait on|off|gateway last|order|manual|on-switch <cmd>|off|on-wake <cmd>|off|guard on|off|guard-idle <min>]");

        Out($"suggest at:          {(int)c.SuggestThreshold}%");
        Out($"park at:             {(int)c.HardThreshold}%  (park before paid usage: {OnOff(c.ParkBeforePaid)})");
        foreach (var p in c.Profiles.Where(p => p.SuggestThreshold is not null || p.HardThreshold is not null))
            Out($"  {Pad(p.Name, 16)} own: suggest {(int)c.Suggest(p.Name)}%, park {(int)c.Hard(p.Name)}%");
        Out("weekly hold:         " + (c.WeeklyBlockThreshold < 100
            ? $"at {(int)c.WeeklyBlockThreshold}% of the weekly window: no pick, new session or hop lands there until it resets" : "off")
            + " (sessionhopper config weekly-block <percent>|off)");
        foreach (var p in c.Profiles.Where(p => p.WeeklyBlockThreshold is not null))
            Out($"  {Pad(p.Name, 16)} own: weekly hold {WeeklyHold(c, p)}");
        Out($"move without asking: {OnOff(c.AutoMove)}");
        Out($"move/park at once past park threshold: {OnOff(c.MoveNowAtHard)}");
        Out($"all full, wait for a reset: {OnOff(c.WaitForReset)}");
        var gateway = c.GatewayUse switch
        {
            "last" => "only after every Claude subscription is full or held",
            "order" => "by list order",
            "manual" => "only when asked for",
            _ => "",
        };
        Out($"pay-per-use profiles: {c.GatewayUse} ({gateway})");
        Out($"continue prompt:     {(c.ContinuePrompt is null ? "built-in" : "your own")} (sessionhopper config prompt)");
        Out($"on switch:           {c.OnSwitch ?? "off"}");
        Out($"on wake:             {c.OnWake ?? "off"} (run by the {Words.MenuBarApp})");
        Out($"idle guard:          {OnOff(c.IdleGuard)}, checks an unfinished session idle for {c.GuardIdleMinutes.ToString("g6", CultureInfo.InvariantCulture)} min (the first check comes after that plus up to a quarter of it, max 2 min, so many sessions don't fire at once; off and the idle time apply at once, on from a session's next start or move)");
        return 0;
    }

    private int ConfigText(string setting, List<string> a, HopperConfig config)
    {
        if (a.Count > 0)
        {
            string? text;
            if (a is ["--reset"]) text = null;
            else if (a is ["--file", var path])
            {
                try { text = FileIO.ReadString(Gateway.Expand(path, env.Home)); }
                catch (Exception e) when (FileIO.IsFileError(e) || e is ArgumentException) { text = null; }
                if (text is null) return Die($"cannot read {path}");
                if (string.IsNullOrWhiteSpace(text)) text = null;
            }
            else return Die($"usage: sessionhopper config {setting} [--file F | --reset]");

            if (setting == "prompt") config.ContinuePrompt = text;
            else config.SessionRules = text;
            config.Save(env.Paths);
        }

        if (setting == "rules")
        {
            Out(config.SessionRules is { } rules ? "session rules (given to every session at its start; new sessions and resumes pick them up):\n\n" + rules
                : "no session rules. Add: sessionhopper config rules --file rules.md");
        }
        else
        {
            Out(config.ContinuePrompt is null ? "continue prompt: built-in" : "continue prompt: your own (back to the built-in one: sessionhopper config prompt --reset)");
            Out("placeholders: {reason} {jobs} {crons} {from} {to}; \"[sessionhopper] \" is always put in front");
            Out("");
            Out(config.ContinuePrompt ?? LaunchPlan.DefaultContinuePrompt);
        }
        return 0;
    }
}
