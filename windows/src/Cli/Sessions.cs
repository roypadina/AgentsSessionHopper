namespace SessionHopper.Cli;

internal sealed partial class CommandLine
{
    private int SessionsCommand(List<string> a)
    {
        var allDirs = Has("--all-dirs", a);
        var first = a.FirstOrDefault();
        var list = Resumable(first == "all" ? int.MaxValue : Int(first) ?? 10, allDirs);
        var cwd = env.Tilde(Environment.CurrentDirectory);
        if (list.Count == 0)
        {
            Out($"No resumable sessions in {(allDirs ? "any folder" : cwd)}.");
            return 1;
        }
        Out($"Resumable sessions in {(allDirs ? "every folder" : cwd)}:");
        foreach (var info in list) Out($"  {info.Id}  {Row(info, allDirs)}");
        Out("\n  resume:  sessionhopper --resume <id>      newest:  sessionhopper -c");
        return 0;
    }

    private List<Transcripts.Info> Resumable(int limit, bool allDirs)
    {
        var config = HopperConfig.Load(env.Paths);
        return Transcripts.List(Environment.CurrentDirectory, Profiles.ProjectsDir(config, env.Home),
            Transcripts.LiveIDs(config, env.Paths), limit, allDirs);
    }

    private string Row(Transcripts.Info info, bool allDirs)
    {
        var age = Ago(info.Modified.ToUnixTimeMilliseconds() / 1000d, FileIO.Now());
        var dir = allDirs ? $"[{env.Tilde(info.Cwd ?? "?")}]  " : "";
        return Transcripts.Printable($"{Pad(age, 8)} {dir}" + Prefix(string.Join(" - ", new[] { info.Title, info.FirstPrompt }.OfType<string>()), 74));
    }

    private string? Pick(bool allDirs)
    {
        // Keep one row beyond the current page so the picker can offer more.
        var cache = Resumable(11, allDirs);
        var choice = Picker.Choose(cache.Count, i =>
        {
            if (i + 1 >= cache.Count) cache = Resumable(i + 11, allDirs);
            return Row(cache[i], allDirs);
        }, () => Terminal.ReadLine(block: true), Console.Error.Write);
        return choice is { } index ? cache[index].Id : null;
    }

    private string SessionArg(List<string> a) => Take("--session", a) ?? env.CurrentSessionID
        ?? throw new HopperException("not inside a sessionhopper session; pass --session <id> (see: sessionhopper status)");

    private void WarnHeld(string? to)
    {
        if (to is null) return;
        var config = HopperConfig.Load(env.Paths);
        if (Policy.Load(config, env.Paths, FileIO.Now()).HoldNote(to) is { } note)
            Say($"warning: {to} is held ({note}); moving there anyway because you asked for it.");
    }

    private int SwitchCommand(List<string> a)
    {
        if (Has("--all", a))
        {
            if (a.FirstOrDefault() is not { } target || HopperConfig.Load(env.Paths).Profile(target) is null)
                return Die("usage: sessionhopper switch <profile> --all");
            var atOnce = Has("--now", a);
            var moving = Sessions.Live(env.Paths).FindAll(s => s.Record.Profile != target);
            if (moving.Count > 0) RefuseLoggedOut(target);
            foreach (var s in moving) Control.RequestMove(s.Id, target, atOnce, source: "cli", env);
            if (moving.Count > 0) WarnHeld(target);
            Out(moving.Count == 0 ? $"No session to move: every live session is on {target} already."
                : $"{moving.Count} session(s) move to {target} " + (atOnce ? "now." : "when their turn ends."));
            return 0;
        }

        var id = SessionArg(a);
        if (Has("--cancel", a))
        {
            var shortId = Prefix(Sessions.Find(id, env.Paths)?.Id ?? id, 8);
            var pending = Control.CancelMove(id, env);
            if (pending is null) Out($"Session {shortId} has no pending move.");
            else
            {
                var what = pending.To == PendingMove.Park ? "park"
                    : $"move to {(pending.To == PendingMove.Anywhere ? "the next profile with room" : pending.To)}";
                Out($"Cancelled: session {shortId} won't {what} at turn end."
                    + (pending.Source == "engine" ? " The engine queued it and may queue it again; to keep this session where it is: sessionhopper hold on" : ""));
            }
            return 0;
        }

        var now = Has("--now", a);
        var to = a.FirstOrDefault();
        if (Sessions.Find(id, env.Paths) is { } live && live.Record.Profile != to) RefuseLoggedOut(to);
        var session = Control.RequestMove(id, to, now, source: "cli", env);
        WarnHeld(to);
        var dest = to ?? "the next profile with room";
        var shortSession = Prefix(session.Id, 8);
        Out(now ? $"Moving session {shortSession} to {dest} now; Claude Code restarts there within a second."
            : $"Session {shortSession} moves to {dest} when this turn ends and no background work is left.");
        return 0;
    }

    private int HoldCommand(List<string> a)
    {
        var all = Has("--all", a);
        var explicitId = Take("--session", a);
        var mode = a.FirstOrDefault();
        if (mode is not ("on" or "off")) return Die("usage: sessionhopper hold on|off [--all] [--session <id>]");
        var id = all ? null : explicitId ?? env.CurrentSessionID;
        if (!all && id is null) return Die("not inside a sessionhopper session; pass --session <id> or --all");
        Control.SetHold(id, mode == "on", env);
        Out(mode == "on" ? $"Held: {(all ? "every session stays" : "this session stays")} on its profile; no park, no automatic move. Past 100% Claude Code may bill extra usage if your plan allows it."
            : "Hold removed.");
        return 0;
    }

    private int GuardCommand(List<string> a)
    {
        var json = Has("--json", a);
        var explicitId = Take("--session", a);
        var mode = a.FirstOrDefault();
        if (mode is not ("done" or "wait" or "on" or "off" or "status"))
            return Die("usage: sessionhopper guard done|wait \"<note>\" | on | off | status [--json]  [--session <id>]");
        if ((explicitId ?? env.CurrentSessionID) is not { } id) return Die("not inside a sessionhopper session; pass --session <id>");
        if (Sessions.Find(id, env.Paths) is not { } live) return Die($"no live session {id}");
        var files = env.Paths.Session(live.Id);
        var state = GuardStore.Read(files);
        if (mode != "status")
        {
            var note = string.Join(' ', a.Skip(1)).Trim();
            state = GuardStore.Update(files, env.Paths, (ref GuardState s) =>
            {
                if (mode is "done" or "wait")
                {
                    s.State = mode == "done" ? GuardState.Phase.Done : GuardState.Phase.Wait;
                    s.Note = note.Length == 0 ? null : note;
                    s.Since = FileIO.Now();
                }
                else s.Off = mode == "off";
            });
            if (mode is "done" or "wait")
                EventLog.Append(new HopperEvent($"guard_{mode}", session: live.Id, cwd: live.Record.Cwd, detail: note.Length == 0 ? null : note), env.Paths);
        }
        if (json) OutJson(state);
        else Out($"guard: {GuardText(state)}, checks sent: {state.Nudges}");
        return 0;
    }

    private static string GuardText(GuardState state) =>
        (state.Off ? "off" : new GuardState.PhaseJson().RawValue(state.State)) + (state.Note is { } note ? $" ({note})" : "");
}
