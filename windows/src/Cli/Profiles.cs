using SessionHopper.Platform;

namespace SessionHopper.Cli;

internal sealed partial class CommandLine
{
    private int ProfilesCommand(List<string> a)
    {
        var config = HopperConfig.Load(env.Paths);
        var sub = a.Count == 0 ? "list" : Pop(a);
        var name = a.FirstOrDefault();
        var profile = name is null ? null : config.Profile(name);
        void Save() { if (config.Save(env.Paths) is { } note) Out(note); }

        switch (sub)
        {
            case "list":
                ListProfiles(config);
                break;
            case "import":
            {
                var added = Profiles.FindNew(env.Home, config);
                foreach (var p in added)
                {
                    if (Profiles.NameClash(p.Name, config) is { } clash) return Die($"profile '{clash}' exists");
                    config.Profiles.Add(p);
                }
                config.Save(env.Paths, imported: true);
                Out(added.Count == 0 ? "Nothing new found." : "Added: " + string.Join(", ", added.Select(p => $"{p.Name} ({env.Tilde(p.Dir)})")));
                Out("Nothing inside the profile folders was changed. Check sharing with: sessionhopper doctor");
                break;
            }
            case "add":
            {
                if (name is null || name.StartsWith('-'))
                    return Die("usage: sessionhopper profiles add <name> [--dir D] [--no-share] [--no-login]");
                a.RemoveAt(0);
                if (Profiles.NameClash(name, config) is { } clash) return Die($"profile '{clash}' exists");
                if (Has("--openrouter", a)) return AddGateway(name, Gateway.OpenRouter, a, config);
                if (Has("--anthropic", a)) return AddGateway(name, Gateway.Anthropic, a, config);
                if (a.Contains("--gateway")) return AddGateway(name, Gateway.Custom, a, config);

                var dir = Take("--dir", a) is { } path ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(Gateway.Expand(path, env.Home))) : Path.Combine(env.Home, $".claude-{name}");
                var share = !Has("--no-share", a);
                var login = !Has("--no-login", a);
                foreach (var line in Profiles.Create(name, dir, config.Profiles.FirstOrDefault(), env.Home, share, env.Paths)) Out("  " + line);
                var defaultDir = Path.Combine(env.Home, ".claude");
                var isDefault = Os.Processes is WindowsProcesses ? Profiles.SamePath(dir, defaultDir) : dir == defaultDir;
                var added = new Profile(name, dir, !isDefault);
                config.Profiles.Add(added);
                Save();
                Out($"Added profile {name} ({env.Tilde(dir)}).");
                if (login)
                {
                    if (Os.Processes is not WindowsProcesses) return RunLogin(added);
                    Claude.OpenLogin(added, env);
                    return 0;
                }
                Claude.Recheck([added], env);
                Out($"Log it in with: sessionhopper login {name}   (or: {Profiles.LoginCommand(added, env.Tilde)})");
                break;
            }
            case "share":
            {
                var dry = Has("--dry-run", a);
                if (a.FirstOrDefault() is not { } target || config.Profile(target) is not { } p || config.Profiles.FirstOrDefault() is not { } basis)
                    return Die("usage: sessionhopper profiles share <name> [--dry-run]   (links history and setup to the first profile)");
                foreach (var line in Setup.Share(p, basis, dry)) Out("  " + line);
                if (dry) Out("Dry run: nothing changed. Run again without --dry-run to apply.");
                break;
            }
            case "remove":
                if (profile is null) return Die("usage: sessionhopper profiles remove <name>");
                config.Profiles.RemoveAll(p => p.Name == name);
                Save();
                Out($"Removed {name} from the list. Its folder and login are untouched.");
                break;
            case "label":
            {
                if (a.Count < 2) return Die("usage: sessionhopper profiles label <name> <text>|--clear   (display name only; the profile name stays)");
                if (profile is null) return Die($"No profile named {name}. See: sessionhopper profiles list");
                var label = a[1] == "--clear" ? "" : string.Join(' ', a.Skip(1)).Trim();
                if (config.LabelClashes(label, profile.Name)) return Die($"\"{label}\" is already another profile's name or label.");
                profile.Label = label.Length == 0 ? null : label;
                Save();
                Out($"{name}: " + (profile.Label is { } shown ? $"label \"{shown}\"" : "label cleared"));
                break;
            }
            case "order":
                if (name is null) return Die("usage: sessionhopper profiles order a,b,c");
                config.Profiles = config.Order(SplitNames(name), only: false);
                Save();
                Out("Order: " + string.Join(", ", config.Profiles.Select(p => p.Name)));
                break;
            case "key":
                if (profile is null) return Die("usage: sessionhopper profiles key <profile> < file   (API key, or a Claude setup-token)");
                if (Terminal.InputIsTerminal) Say($"paste the key, then {CliWords.EndInput}");
                var raw = ReadSecret();
                Out($"{name}: key stored in {Gateway.StoreKey(profile.IsGateway ? raw : ParseSetupToken(raw), profile, env)}");
                Claude.Recheck([profile], env);
                break;
            case "thresholds":
                if (profile is null || !(a is [_, "default"] || (a.Count == 3 && Number(a[1]) is not null && Number(a[2]) is not null)))
                    return Die("usage: sessionhopper profiles thresholds <name> <suggest %> <park %> | default   (default = the global ones)");
                profile.SuggestThreshold = a.Count == 3 ? Number(a[1]) : null;
                profile.HardThreshold = a.Count == 3 ? Number(a[2]) : null;
                Save();
                Out($"{name}: suggest at {(int)config.Suggest(profile.Name)}%, park at {(int)config.Hard(profile.Name)}%" + (a.Count == 2 ? " (the global ones)" : ""));
                break;
            case "weekly-block":
                if (profile is null || a.Count != 2 || !(a[1] is "default" or "off" || Number(a[1]) is not null))
                    return Die("usage: sessionhopper profiles weekly-block <name> <percent>|off|default   (default = the global one)");
                profile.WeeklyBlockThreshold = a[1] switch { "default" => null, "off" => 100, _ => Number(a[1]) };
                Save();
                Out($"{name}: weekly hold {WeeklyHold(config, profile)}" + (a[1] == "default" ? " (the global one)" : ""));
                break;
            case "share-plugins" or "unshare-plugins":
                return SharePlugins(sub, a, config);
            case "pause":
                if (a.Count != 2 || profile is null)
                    return Die("usage: sessionhopper profiles pause <name> <30m|2h|1d|forever|5h-reset|weekly-reset>   (undo: profiles unpause <name>)");
                if (Profile.PauseEnd(a[1], LimitStore.Read(profile.Name, env.Paths), FileIO.Now()) is not { } until)
                    return Die($"{a[1]}: use 30m, 2h, 1d, forever, 5h-reset or weekly-reset (a reset needs a usage sample with its reset time: sessionhopper refresh {name})");
                profile.PausedUntil = until;
                Save();
                Out($"{name}: paused " + (until >= Profile.PausedForever ? "until you unpause it" : $"until {ProfileLimits.Clock(until)}")
                    + $". Nothing starts or moves there; its sessions move off at their turn end. Undo: sessionhopper profiles unpause {name}");
                break;
            case "unpause":
                if (a.Count != 1 || profile is null) return Die("usage: sessionhopper profiles unpause <name>");
                profile.PausedUntil = null;
                Save();
                Out($"{name}: in use again");
                break;
            case "priority":
                if (a.Count != 2 || profile is null || !(a[1] == "default" || Int(a[1]) is not null))
                    return Die("usage: sessionhopper profiles priority <name> <n>|default   (lower is preferred; Claude 1, API keys 10 by default)");
                profile.Priority = Int(a[1]);
                Save();
                var policy = new Policy(config, [], now: 0);
                Out("Priorities: " + string.Join(", ", config.Profiles.Select(p => FormattableString.Invariant($"{p.Name} {policy.Priority(p)}"))));
                break;
            case "extra":
                return ProfileExtra(a, config, profile);
            case "export-config-dir":
                if (a.Count != 2 || profile is null || a[1] is not ("on" or "off"))
                    return Die("usage: sessionhopper profiles export-config-dir <name> on|off");
                profile.ExportConfigDir = a[1] == "on";
                Save();
                Out($"{name}: CLAUDE_CONFIG_DIR is {(profile.ExportConfigDir ? "set" : "left unset")} when launching.");
                break;
            default:
                return Die($"unknown: profiles {sub}");
        }
        return 0;
    }

    private void ListProfiles(HopperConfig config)
    {
        if (config.Profiles.Count == 0)
        {
            var found = Profiles.Discover(env.Home);
            Out(found.Count == 0 ? "No profiles configured or found." : "No profiles configured. Found on disk (add them with `sessionhopper profiles import`):");
            foreach (var p in found) Out($"  {Pad(p.Name, 10)} {env.Tilde(p.Dir)}");
        }
        Claude.RecheckUnknown(config.Profiles, env);
        var policy = new Policy(config, [], now: 0, signedOut: LoginStore.All(config, env.Paths));
        for (var i = 0; i < config.Profiles.Count; i++)
        {
            var p = config.Profiles[i];
            var kind = p.IsGateway ? $"{Gateway.KindName(p)}, pay per use, key: {Gateway.KeySource(p, env)}"
                : p.ExportConfigDir ? "CLAUDE_CONFIG_DIR set" : "CLAUDE_CONFIG_DIR unset (default profile)";
            var email = Profiles.Email(p, env.Home) is { } address ? "  " + address : "";
            var extra = policy.AllowsExtra(p) ? $"  extra usage allowed (priority {policy.ExtraPriority(p)})" : "";
            var login = LoginStore.SignedOut(p.Name, env.Paths) ? $"  not logged in (sessionhopper login {p.Name})" : "";
            Out(FormattableString.Invariant($"  {i + 1}. {Pad(ProfileLabel(p), 10)} priority {policy.Priority(p)}  {Pad(env.Tilde(p.Dir), 22)} {kind}{email}{PausedNote(p)}{extra}{login}"));
        }
        if (config.Profiles.Exists(policy.AllowsExtra))
            Out("Order of use: " + string.Join(" → ", policy.UseOrder(config.Profiles).Select(x => SlotName(x.Slot))));
    }

    private static string ProfileLabel(Profile p) => p.DisplayName != p.Name ? $"{p.DisplayName} (name: {p.Name})" : p.Name;

    private static string SlotName(Slot slot) => slot.Name + (slot.Extra ? " extra usage" : "");

    private static string WeeklyHold(HopperConfig config, Profile profile) =>
        config.WeeklyBlock(profile.Name) is { } week ? $"at {(int)week}%" : "off";

    private static string PausedNote(Profile p) =>
        p.PausedUntil is { } until && until > FileIO.Now()
            ? until >= Profile.PausedForever ? "  paused until you unpause it" : $"  paused until {ProfileLimits.Clock(until)}" : "";

    private int AddGateway(string name, string kind, List<string> a, HopperConfig config)
    {
        if (!Profiles.IsValidName(name) || config.Profiles.Find(p => !p.IsGateway) is not { } basis)
            return Die("add your Claude profiles first (sessionhopper profiles import); the API-key profile goes last");
        var url = Take("--gateway", a);
        if (kind != Gateway.Custom && url is not null) return Die("--gateway is its own kind: use it without --openrouter or --anthropic");
        if (kind == Gateway.Custom && (url is null || !Gateway.ValidURL(url)))
            return Die("--gateway takes the gateway's http(s) URL, e.g. --gateway http://localhost:4000");
        var models = new Dictionary<string, string>(StringComparer.Ordinal);
        while (Take("--model", a) is { } model)
        {
            var parts = model.TrimStart('=').Split('=', 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2) return Die("--model takes alias=name, e.g. opus=anthropic/claude-opus-5");
            models[parts[0]] = parts[1];
        }
        var resets = Take("--resets", a);
        if (resets is not (null or "daily" or "weekly" or "monthly")) return Die("--resets is daily, weekly or monthly");
        var profile = new Profile(name, basis.Dir, basis.ExportConfigDir)
        {
            Kind = kind, KeyFile = Take("--key-file", a), Models = models.Count == 0 ? null : models, BaseURL = url, Resets = resets,
        };
        config.Profiles.Add(profile);
        config.Save(env.Paths);
        Out($"Added {name}: {Gateway.KindName(profile)}, pay per use, used only when no Claude profile has room. Runs in {env.Tilde(basis.Dir)}.");
        bool hasKey;
        try { hasKey = Gateway.Key(profile, env) is not null; }
        catch (Exception e) when (FileIO.IsFileError(e)) { hasKey = false; }
        if (!hasKey) Out($"Store its key: sessionhopper profiles key {name} < keyfile   (key goes to {Gateway.KeySource(profile, env)})");
        return 0;
    }

    private int SharePlugins(string sub, List<string> a, HopperConfig config)
    {
        var on = sub == "share-plugins";
        var names = a is ["--all"]
            ? PluginShare.Base(config) is { } basis
                ? config.Profiles.Where(p => !p.IsGateway && p.Name != basis.Name).Select(p => p.Name).ToList() : []
            : a;
        if (names.Count == 0) return Die($"usage: sessionhopper profiles {sub} <name...>|--all");
        List<string> done = [], failed = [];
        foreach (var name in names)
        {
            string? backup;
            try { backup = PluginShare.Set(on, name, ref config, env.Paths.BackupsDir); }
            catch (Exception e) when (FileIO.IsFileError(e))
            {
                failed.Add($"{name}: {e.Message}");
                continue;
            }
            if (backup is not null) Out($"{name}: backup {env.Tilde(backup)}");
            // A later failure must leave earlier profiles with their config flag.
            config.Save(env.Paths);
            done.Add(name);
        }
        PluginShare.Sync(config).ForEach(Out);
        if (done.Count > 0)
        {
            var list = string.Join(", ", done);
            Out(on ? $"{list} now use {PluginShare.Base(config)?.Name ?? ""}'s plugins ({PluginShare.Root(config) ?? ""}). Their own plugins folders are left as they are. Restart their sessions to load them."
                : $"{list} use their own plugins folders again (as they were when sharing started; update them: claude plugin update)");
        }
        return failed.Count == 0 ? 0 : Die(string.Join('\n', failed));
    }

    private int ProfileExtra(List<string> a, HopperConfig config, Profile? profile)
    {
        var usage = $"usage: sessionhopper profiles extra <name> on|off|default [--priority 1-10|default]   (past the park threshold, keep going on the account's paid extra usage; priority default {Policy.DefaultExtraPriority})";
        if (!(a.Count == 2 || a is [_, _, "--priority", _]) || profile is null || a[1] is not ("on" or "off" or "default")) return Die(usage);
        if (profile.IsGateway) return Die($"{profile.Name} is an API-key profile: it has no plan limit and no extra usage");
        profile.ExtraUsage = a[1] == "default" ? null : a[1] == "on";
        // A fresh choice forgets an earlier "used up".
        ExtraStore.Clear(profile.Name, env.Paths);
        if (a.Count == 4)
        {
            var priority = Int(a[3]);
            if (a[3] != "default" && priority is not (>= 1 and <= 10)) return Die(usage);
            profile.ExtraPriority = priority;
        }
        config.Save(env.Paths);
        var policy = new Policy(config, [], now: 0);
        Out("Order of use: " + string.Join(" → ", policy.UseOrder(config.Profiles).Select(p => $"{SlotName(p.Slot)} ({p.Priority})")));
        return 0;
    }
}
