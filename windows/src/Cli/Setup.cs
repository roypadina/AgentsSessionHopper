using SessionHopper.Platform;

namespace SessionHopper.Cli;

internal sealed partial class CommandLine
{
    private int ShellCommand(List<string> a)
    {
        var hasShell = a.Contains("--shell");
        var force = Has("--force", a);
        var shell = Take("--shell", a);
        var sub = a.FirstOrDefault() ?? "status";

        if (Os.Processes is WindowsProcesses)
        {
            if (hasShell || force) return Die(CliWords.ShellUsage);
            switch (sub)
            {
                case "status":
                case "install":
                    var plan = Setup.PlanShell(env);
                    if (sub == "status")
                        Out(!plan.On ? "The wrapper is off. `sessionhopper shell install` does this:"
                            : plan.Changes.Count == 0 ? "The wrapper is on." : "The wrapper is on. `sessionhopper shell install` adds what is missing:");
                    plan.Changes.ForEach(Out);
                    foreach (var result in plan.Shells) Out(result.Sentence);
                    plan.Notes.ForEach(Out);
                    if (sub == "install") Setup.InstallShell(env).ForEach(Out);
                    break;
                case "remove":
                    Setup.RemoveShell(env).ForEach(Out);
                    break;
                case "link-shim":
                    Out(Setup.LinkShim(Os.Files.Resolve(env.SelfPath), env.Home));
                    break;
                default:
                    return Die(CliWords.ShellUsage);
            }
            return 0;
        }

        var kind = shell switch
        {
            null => Setup.GetShellKind(env.Vars),
            "zsh" => Setup.ShellKind.Zsh,
            "bash" => Setup.ShellKind.Bash,
            "fish" => Setup.ShellKind.Fish,
            "tcsh" or "csh" => Setup.ShellKind.Tcsh,
            _ => throw new HopperException($"unknown shell {shell}: zsh, bash, fish or tcsh"),
        };
        var cli = Os.Files.Resolve(env.SelfPath);
        switch (sub)
        {
            case "install": Out(Setup.InstallShell(kind, cli, env.Home, env.Vars, force)); break;
            case "remove": Out(Setup.RemoveShell(kind, env.Home, env.Vars)); break;
            case "link-shim": Out(Setup.LinkShim(cli, env.Home)); break;
            case "status":
                var name = kind.ToString().ToLowerInvariant();
                var rc = env.Tilde(Setup.RcFile(kind, env.Home, env.Vars));
                Out($"{name} ({rc}): " + (Setup.ShellInstalled(kind, env.Home, env.Vars) ? "claude runs through sessionhopper" : "not set up"));
                Out($"line: {Setup.AliasLine(kind, cli)}");
                break;
            default:
                return Die(CliWords.ShellUsage);
        }
        return 0;
    }

    /// <summary>The wrapper of every terminal and the hooks in the profiles. Settings, history and stored keys stay. 1: something could not be put back.</summary>
    private int RemoveTraces()
    {
        var code = 0;
        void Try(string what, Func<IEnumerable<string>> remove)
        {
            try { foreach (var line in remove()) Out(line); }
            catch (Exception e) when (FileIO.IsFileError(e)) { Say($"{what}: {e.Message}"); code = 1; }
        }
        if (Os.Processes is WindowsProcesses && Setup.ShellIsOurs(env)) Try("terminals", () => Setup.RemoveShell(env));
        // Also in folders that were taken off the list: their hooks are still there.
        List<Profile> listed = [];
        Try("settings", () => { listed = HopperConfig.Load(env.Paths).Profiles; return []; });
        foreach (var profile in listed.Concat(Profiles.Discover(env.Home).Where(p => !listed.Any(l => Os.Files.Same(l.Dir, p.Dir)))))
            Try(profile.Name, () => HookInstaller.HasTraces(profile) ? HookInstaller.Uninstall(profile, env) : []);
        return code;
    }

    private int PluginCommand(List<string> a)
    {
        var only = Take("--profile", a);
        var profiles = HopperConfig.Load(env.Paths).Profiles.FindAll(p => only is null || p.Name == only);
        if (profiles.Count == 0) return Die("no such profile");
        var code = 0;
        foreach (var profile in profiles)
        {
            switch (a.FirstOrDefault() ?? "status")
            {
                case "install":
                    try { Out(Setup.InstallPlugin(profile, env)); }
                    catch (Exception e) when (FileIO.IsFileError(e)) { Out(e.Message); code = 1; }
                    break;
                case "status":
                    var status = Setup.PluginInstalled(profile, env) switch
                    {
                        true => "installed",
                        false => "not installed (sessionhopper plugin install)",
                        null => "unknown (claude not found)",
                    };
                    Out($"{Pad(profile.Name, 10)} {status}");
                    break;
                default:
                    return Die("usage: sessionhopper plugin [install|status] [--profile X]   (Claude Code plugins: sessionhopper plugins …)");
            }
        }
        return code;
    }

    private int PluginsCommand(List<string> a)
    {
        var config = HopperConfig.Load(env.Paths);
        switch (a.FirstOrDefault() ?? "status")
        {
            case "sync":
                var lines = PluginShare.Sync(config);
                Out(lines.Count == 0 ? "plugin on/off lists already match" : string.Join('\n', lines));
                return 0;
            case "status":
                var sharing = PluginShare.Sharing(config);
                Out($"base: {PluginShare.Base(config)?.Name ?? "-"} ({PluginShare.Root(config) ?? "-"})");
                Out("sharing: " + (sharing.Count == 0 ? "none (sessionhopper profiles share-plugins <name...>|--all)" : string.Join(", ", sharing.Select(p => p.Name))));
                var problems = PluginShare.Problems(config);
                Out(problems.Count == 0 ? "no problems" : string.Join('\n', problems.Select(p => "problem: " + p)));
                return problems.Count == 0 ? 0 : 1;
            default:
                return PluginShare.Run(a, env);
        }
    }

    private int HooksCommand(List<string> a, bool install)
    {
        if (Take("--profile", a) is not { } name)
            return Die($"usage: sessionhopper {(install ? "install" : "uninstall")}-hooks --profile <name>  (one profile, on purpose)");
        if (HopperConfig.Load(env.Paths).Profile(name) is not { } profile) return Die($"unknown profile '{name}'");
        var lines = install ? HookInstaller.Install(profile, env) : HookInstaller.Uninstall(profile, env);
        foreach (var line in lines) Out("  " + line);
        var file = env.Tilde(Path.Combine(profile.Dir, "settings.json"));
        Out(install ? $"Installed into {file}. Undo with: sessionhopper uninstall-hooks --profile {name}" : $"Removed from {file}.");
        return 0;
    }
}
