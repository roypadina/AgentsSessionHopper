namespace SessionHopper.Cli;

internal sealed partial class CommandLine
{
    private int AlertsCommand(List<string> a)
    {
        var config = HopperConfig.Load(env.Paths);
        var sub = a.Count == 0 ? "status" : Pop(a);
        var kindNames = new AlertKindJson();
        var kinds = Enum.GetValues<AlertKind>();
        var macWord = CliWords.PopupChannel;
        var set = $"usage: sessionhopper alerts set <profile|all> <kind|all> [{macWord} on|off] [ntfy on|off] [active-only on|off]";
        bool? Toggle(string flag) => Take(flag, a) switch
        {
            null => null,
            "on" => true,
            "off" => false,
            _ => throw new HopperException($"{flag} takes on or off"),
        };

        switch (sub)
        {
            case "status":
                break;
            case "set":
            {
                if (a.Count < 2) return Die(set);
                var who = Pop(a);
                var what = Pop(a);
                var profile = who == "all" ? AlertSettings.EveryProfile : who;
                if (profile != AlertSettings.EveryProfile && config.Profile(profile) is null)
                    return Die($"No profile named {who}. See: sessionhopper profiles list");
                AlertKind[] selection;
                if (what == "all") selection = kinds;
                else if (kindNames.Parse(what) is { } kind) selection = [kind];
                else return Die($"kinds: {string.Join(", ", kinds.Select(kindNames.RawValue))}, all");
                var mac = Toggle(macWord);
                var ntfy = Toggle("ntfy");
                var active = Toggle("active-only");
                if ((mac is null && ntfy is null && active is null) || a.Count > 0)
                    return Die($"say what to change: {macWord} on|off, ntfy on|off, active-only on|off");
                foreach (var k in selection) config.Alerts.Set(profile, k, mac, ntfy, active);
                config.Save(env.Paths);
                if (ntfy == true && !config.Alerts.NtfyOn) Say("ntfy is not set up yet: sessionhopper alerts ntfy <server url> <topic>");
                break;
            }
            case "ntfy":
                if (a.FirstOrDefault() == "off")
                {
                    config.Alerts.NtfyServer = null;
                    config.Alerts.NtfyTopic = null;
                    config.Save(env.Paths);
                    Gateway.DeleteKey(Alerts.TokenEntry, env);
                    Gateway.DeleteKey(Alerts.FallbackEntry, env);
                    break;
                }
                if (a.FirstOrDefault() == "fallback")
                {
                    if (Terminal.InputIsTerminal) Say($"paste the fallback topic URL (https://ntfy.sh/<topic>), then {CliWords.EndInput}");
                    var url = ReadSecret().Trim();
                    if (!Gateway.ValidURL(url) || Alerts.SplitTopicURL(url) is null)
                        return Die("that is not a topic URL like https://ntfy.sh/<topic>");
                    Out($"ntfy fallback stored in {Gateway.StoreKey(url, Alerts.FallbackEntry, env)}");
                    return 0;
                }
                if (a.FirstOrDefault() == "token")
                {
                    if (Terminal.InputIsTerminal) Say($"paste the ntfy access token, then {CliWords.EndInput}");
                    Out($"ntfy token stored in {Alerts.StoreToken(ReadSecret(), env)}");
                    return 0;
                }
                if (a.Count == 1 && !Terminal.InputIsTerminal) a.Add(StdinText().Trim());
                if (a.Count != 2 || !Gateway.ValidURL(a[0]) || !Alerts.ValidTopic(a[1]))
                    return Die("usage: sessionhopper alerts ntfy <server url, e.g. https://ntfy.sh> <topic> (or the topic on stdin) | off | token < file | fallback < file");
                config.Alerts.NtfyServer = a[0].EndsWith('/') ? a[0][..^1] : a[0];
                config.Alerts.NtfyTopic = a[1];
                config.Save(env.Paths);
                if (!config.Alerts.NtfyTokenFits && HasToken())
                    Say($"The stored access token belongs to {config.Alerts.NtfyTokenServer} and is not sent to this server. If this one needs a token: sessionhopper alerts ntfy token < file");
                break;
            case "test":
                var alert = Alerts.Test(env);
                Out("Test alert written; the app shows it as a pop-up.");
                if (alert.Ntfy)
                {
                    var status = Alerts.SendNtfy(alert, env);
                    Out("ntfy: " + (status is { } code
                        ? Delivered(code) ? $"sent (HTTP {code})" : $"refused (HTTP {code})" : "no answer"));
                    return Delivered(status) ? 0 : 1;
                }
                Out("ntfy: not set up (sessionhopper alerts ntfy <server url> <topic>)");
                return 0;
            case "log":
                foreach (var r in Alerts.Read(env.Paths, last: Int(Take("-n", a)) ?? 20))
                    Out($"{r.Ts}  {Pad(r.Kind, 14)} {Pad(r.Profile, 10)} {Channels(r.Mac, r.Ntfy)}  {r.Title}");
                return 0;
            case "deliver":
                // The engine starts this detached for one alert.
                if (a.FirstOrDefault() is not { } id || Alerts.Read(env.Paths).FindLast(r => r.Id == id) is not { Ntfy: true } record) return 1;
                return Delivered(Alerts.SendNtfy(record, env)) ? 0 : 1;
            default:
                return Die("usage: sessionhopper alerts [status|set …|ntfy …|test|log]");
        }

        var settings = config.Alerts;
        var ntfyText = "not set up";
        if (settings.NtfyOn)
        {
            ntfyText = $"{settings.NtfyServer}/{settings.NtfyTopic}";
            if (settings.NtfyTokenFits && HasToken()) ntfyText += " (with an access token)";
        }
        Out("ntfy: " + ntfyText);
        Out(Pad("", 16) + " " + string.Concat(kinds.Select(k => Pad(kindNames.RawValue(k), 16))));
        foreach (var name in config.Profiles.Select(p => p.Name).Prepend(AlertSettings.EveryProfile))
        {
            var shown = AlertKind.Kinds(config.Profile(name)?.IsGateway);
            var cells = kinds.Select(k =>
            {
                if (!shown.Contains(k)) return Pad("-", 16);
                var rule = settings.GetEffective(name, k);
                var ch = Channels(rule.Mac, rule.Ntfy);
                var active = (k is AlertKind.UsageWarning or AlertKind.UsageCritical) && rule.ActiveOnly ? " (active)" : "";
                return Pad((ch.Length == 0 ? "off" : ch) + active, 16);
            });
            Out(Pad(name == AlertSettings.EveryProfile ? "all (default)" : name, 16) + " " + string.Concat(cells));
        }
        return 0;
    }

    private bool HasToken()
    {
        try { return Gateway.Key(Alerts.TokenEntry, env) is not null; } catch (Exception e) when (FileIO.IsFileError(e)) { return false; }
    }

    private static bool Delivered(int? code) => code is >= 200 and < 300;

    private static string Channels(bool mac, bool ntfy) =>
        string.Join('+', new[] { mac ? CliWords.PopupChannel : null, ntfy ? "ntfy" : null }.OfType<string>());
}
