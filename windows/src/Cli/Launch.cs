using System.Text;
using SessionHopper.Platform;

namespace SessionHopper.Cli;

internal sealed partial class CommandLine
{
    private int Launch(List<string> a)
    {
        WarnStaleClaudeBin();
        var options = new LaunchOptions();
        var listOnly = false;
        var picker = false;
        var allDirs = false;
        var listArgs = new List<string>();
        var i = 0;
        string Value() => i + 1 < a.Count ? a[++i] : throw new HopperException($"{a[i]} needs a value");

        for (; i < a.Count; i++)
        {
            switch (a[i])
            {
                case "-P" or "--profile" or "--account":
                    options.Prefer.AddRange(SplitNames(Value()));
                    break;
                case "--only":
                    options.Prefer.AddRange(SplitNames(Value()));
                    options.Only = true;
                    break;
                case "--hold":
                    options.Hold = Value();
                    break;
                case "-c" or "--continue":
                    options.ContinueLast = true;
                    break;
                case "--session-id":
                    options.SessionID = Value();
                    options.SessionIsNew = true;
                    break;
                case "-r" or "--resume":
                    if (i + 1 < a.Count && !a[i + 1].StartsWith('-')) options.SessionID = Value();
                    else picker = true;
                    break;
                case "--all-dirs":
                    allDirs = true;
                    break;
                case "--sessions" or "--list":
                    listOnly = true;
                    if (i + 1 < a.Count && (a[i + 1] == "all" || Int(a[i + 1]) is not null)) listArgs = [Value()];
                    break;
                case "--":
                    options.ClaudeArgs.AddRange(a.Skip(i + 1));
                    i = a.Count;
                    break;
                default:
                    options.ClaudeArgs.Add(a[i]);
                    break;
            }
        }

        if (options.Hold is { } hold)
        {
            options.Prefer = [hold];
            options.Only = true;
        }
        if (picker && !listOnly && Terminal.InputIsTerminal && Terminal.ErrorIsTerminal)
        {
            if (Pick(allDirs) is not { } id) return 1;
            options.SessionID = id;
        }
        else if (picker || listOnly)
        {
            if (allDirs) listArgs.Add("--all-dirs");
            return SessionsCommand(listArgs);
        }
        return new Supervisor(env, options, Say).Run();
    }

    private static readonly HashSet<string> PassthroughCommands = new(StringComparer.Ordinal)
    {
        "agents", "attach", "auth", "auto-mode", "daemon", "doctor", "gateway", "import", "install", "logs", "mcp", "plugin",
        "plugins", "project", "respawn", "rm", "setup-token", "stop", "kill", "ultrareview", "update", "upgrade",
    };

    private static readonly HashSet<string> PassthroughFlags = new(StringComparer.Ordinal)
    {
        "-p", "--print", "-v", "--version", "-h", "--help", "--bg", "--background", "--cloud", "--fork-session", "--from-pr", "--remote-control",
    };

    private int ShimCommand(List<string> a)
    {
        // Older sessions call their shim for hooks and the status line.
        var first = a.FirstOrDefault();
        if (first == "hook") return HookCommand(a.GetRange(1, a.Count - 1));
        if (first == "statusline") return StatusLineCommand(a.GetRange(1, a.Count - 1));
        if (a is ["alerts", "deliver", ..]) return AlertsCommand(a.GetRange(1, a.Count - 1));
        WarnStaleClaudeBin();
        var direct = env.CurrentSessionID is not null || (first is not null && PassthroughCommands.Contains(first))
            || a.Exists(PassthroughFlags.Contains);
        if (!direct) return Launch(a);
        var claude = Claude.Locate(env);
        // Locate skips our shim. When it finds no real Claude, check what the caller pointed to.
        var candidate = claude ?? Os.Processes.Which(env.ClaudeBin, env.Vars.GetValueOrDefault("PATH"));
        if (candidate is not null && Claude.IsOurs(candidate, env))
            return Die("`claude` on PATH is this shim; point the shim at the real claude with SESSIONHOPPER_CLAUDE_BIN");
        if (claude is null) return Die("claude not found on PATH");

        try
        {
            using var signals = Os.Processes.TakeSignals(() => { });
            var child = Os.Processes.StartInTerminal(claude, a, env.Vars, supervised: false);
            signals.Child = child;
            return child.Reap(block: true) ?? 1;
        }
        catch (HopperException e)
        {
            var start = $"cannot start {claude}: ";
            var detail = e.Message.StartsWith(start, StringComparison.Ordinal) ? e.Message[start.Length..] : e.Message;
            return Die($"cannot run {claude}: {detail}");
        }
    }

    private void RefuseLoggedOut(string? to)
    {
        if (to is not null && HopperConfig.Load(env.Paths).Profile(to) is { } profile && Claude.IsLoggedIn(profile, env) == false)
            throw new HopperException(Claude.NotLoggedIn(profile, env));
    }

    private void RefuseAllLoggedOut(IReadOnlyList<string> names)
    {
        var dead = Claude.AllNamedLoggedOut(names, HopperConfig.Load(env.Paths), env);
        if (dead.Count == 0) return;
        foreach (var profile in dead.SkipLast(1)) Say(Claude.NotLoggedIn(profile, env));
        throw new HopperException(Claude.NotLoggedIn(dead[^1], env));
    }

    private int RunCommand(List<string> a)
    {
        WarnStaleClaudeBin();
        var only = Has("--only", a);
        var prefer = SplitNames(Take("-P", a) ?? Take("--profile", a) ?? "");
        if (a.FirstOrDefault() == "--") a.RemoveAt(0);
        RefuseAllLoggedOut(prefer);
        var input = Terminal.InputIsTerminal ? new InputFeed(Array.Empty<byte>()) : new InputFeed(Console.OpenStandardInput());
        return OneShot.Run(env, prefer, only, a, input, Say);
    }

    private int DelegateCommand(List<string> a)
    {
        WarnStaleClaudeBin();
        var separator = a.IndexOf("--");
        var extra = separator < 0 ? [] : a.GetRange(separator + 1, a.Count - separator - 1);
        if (separator >= 0) a.RemoveRange(separator, a.Count - separator);
        const string usage = "usage: sessionhopper delegate [--model M] [-P a,b] [--here] \"<self-contained task>\" [-- <claude args>]   (or the task on stdin)";
        string? model = null;
        var attached = a.FindIndex(x => x.StartsWith("--model=", StringComparison.Ordinal));
        if (attached >= 0)
        {
            model = a[attached][8..];
            a.RemoveAt(attached);
        }
        if (a.Contains("--model"))
        {
            model = Take("--model", a);
            if (model is null || model.StartsWith('-')) return Die(usage);
        }
        var here = Has("--here", a);
        var named = Take("-P", a) ?? Take("--profile", a);
        if (a.Find(x => x.StartsWith('-') && !x.Any(char.IsWhiteSpace)) is { } bad) return Die($"unknown option {bad}. {usage}");
        RefuseAllLoggedOut(named is null ? [] : SplitNames(named));

        var config = HopperConfig.Load(env.Paths);
        var current = env.Vars.GetValueOrDefault("SESSIONHOPPER_PROFILE");
        // Only explicit requests can delegate to pay-per-use profiles.
        List<string> prefer = named is not null ? [.. SplitNames(named)] : [.. config.Profiles.Where(p => !p.IsGateway).Select(p => p.Name)];
        if (!here && current is not null) prefer.RemoveAll(p => p == current);
        if (prefer.Count == 0) return Die("no other profile to delegate to");
        var task = string.Join(' ', a);
        if (task.Length == 0 && !Terminal.InputIsTerminal) task = StdinText();
        if (string.IsNullOrWhiteSpace(task)) return Die(usage);
        List<string> args = ["-p"];
        if (model is not null) args.AddRange(["--model", model]);
        args.AddRange(extra);
        return OneShot.Run(env, prefer, only: true, args, new InputFeed(Encoding.UTF8.GetBytes(task)), Say);
    }
}
