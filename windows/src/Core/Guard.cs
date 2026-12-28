using System.Text;
using System.Text.Json.Serialization;

namespace SessionHopper;

public sealed record GuardState
{
    [JsonConverter(typeof(PhaseJson))]
    public enum Phase { Unarmed, Armed, Done, Wait, Gaveup }

    public sealed record Candidate
    {
        public string? PromptId { get; set; }
        [JsonRequired]
        public double Time { get; set; }

        public Candidate(string? promptId, double time)
        {
            PromptId = promptId;
            Time = time;
        }
    }

    [JsonRequired]
    public Phase State { get; set; } = Phase.Unarmed;
    [JsonRequired]
    public bool Off { get; set; }
    public string? Note { get; set; }
    [JsonRequired]
    public int Nudges { get; set; }
    [JsonRequired]
    public bool Relaunched { get; set; }
    [JsonPropertyName("candidate")]
    public Candidate? CandidatePrompt { get; set; }
    [JsonRequired]
    public double Since { get; set; }

    internal sealed class PhaseJson : CoreJsonEnum<Phase>
    {
        internal override string RawValue(Phase value) => value switch
        {
            Phase.Unarmed => "unarmed",
            Phase.Armed => "armed",
            Phase.Done => "done",
            Phase.Wait => "wait",
            Phase.Gaveup => "gaveup",
            _ => throw new ArgumentOutOfRangeException(nameof(value)),
        };
    }
}

public static class GuardStore
{
    public delegate void Change(ref GuardState state);

    public static bool ClaimSpacing(StatePaths paths, double spacing, double now)
    {
        return Alerts.Locked(paths, () =>
        {
            if (FileIO.Modified(paths.GuardLast) is double last && now - last < spacing) return false;
            FileIO.Touch(paths.GuardLast);
            return true;
        }, ".guard.lock");
    }
    public static GuardState Read(SessionFiles files) => FileIO.Decode<GuardState>(files.Guard) ?? new();
    public static GuardState Update(SessionFiles files, StatePaths paths, Change body)
    {
        return Alerts.Locked(paths, () =>
        {
            var state = Read(files);
            body(ref state);
            FileIO.Try(() => FileIO.Encode(state, files.Guard));
            return state;
        }, ".guard.lock");
    }
}

public static class IdleGuard
{
    public const int MaxNudges = 3;
    public const string MinClaude = "2.1.345";
    public const int WaiterTimeout = 86400;
    public const string ScopeVar = "SESSIONHOPPER_GUARD";
    public static string Text(int check, double idleMinutes)
    {
        var duration = idleMinutes >= 1
            ? FormattableString.Invariant($"{Math.Round(idleMinutes, MidpointRounding.AwayFromZero)} min")
            : FormattableString.Invariant($"{Math.Truncate(idleMinutes * 60):0} s");
        const string head = "[sessionhopper] guard (automatic): this is not from the user and not an error. If you are in the middle of a request, ignore it.";
        // A question for the user must never be treated as unfinished work to resume.
        var ask = "If your last message asked the user a question or needs their approval or input, do not act on it: run `" + Words.QuotedCommand + " guard wait \"<what you need>\"` and end your turn. Use `guard wait` only when the user must answer or act, never for a pause you chose yourself.";
        var done = "When all the work is finished, run `" + Words.QuotedCommand + " guard done \"<what you finished>\"` before you end your turn.";
        return check switch
        {
            1 => $"{head} {ask} Otherwise, if work is left, continue it. {done} The session has been idle for {duration} and your last request is not marked finished.",
            2 => $"{head} {ask} Still idle after the first check, and neither guard command was run. Otherwise say in one line what blocks you, then continue. {done}",
            _ => $"{head} {ask} This is the last check: after it the guard stops and tells the user the session may be stuck. Otherwise continue your work. {done}",
        };
    }
    public static double JitterMax(double idle) => Math.Min(120, idle / 4);
    public static double Jitter(string session, double max)
    {
        if (!(max > 0)) return 0;
        var hash = 5381;
        foreach (var value in Encoding.UTF8.GetBytes(session)) hash = (hash * 33 + value) & 0xffff;
        return hash % max;
    }

    public enum Decision { Wait, Wake, Relaunch, GiveUp, DropWake }

    public sealed record Facts
    {
        public bool Enabled { get; set; } = true;
        public GuardState.Phase Phase { get; set; } = GuardState.Phase.Armed;
        public bool Busy { get; set; }
        public bool JobsOrCrons { get; set; }
        public bool MoveMachinery { get; set; }
        public bool Held { get; set; }
        public bool UserStopped { get; set; }
        public bool CostBlocked { get; set; }
        public double Idle { get; set; }
        public double Threshold { get; set; } = 1200;
        public int Nudges { get; set; }
        public int MaxNudges { get; set; } = IdleGuard.MaxNudges;
        public bool Woke { get; set; }
        public double? WakeAge { get; set; }
        public double? WokeAge { get; set; }
        public double TakeWait { get; set; } = 30;
        public bool WaiterAlive { get; set; }
        public bool CanRelaunch { get; set; }
        public bool SpacingOK { get; set; } = true;
    }

    public static Decision Decide(Facts facts)
    {
        if (!facts.Enabled || facts.Phase != GuardState.Phase.Armed) return Decision.Wait;
        if (facts.Busy || facts.JobsOrCrons || facts.MoveMachinery || facts.Held || facts.UserStopped || facts.CostBlocked)
            return Decision.Wait;
        // A claimed wake can be held behind typing or a dialog. Relaunching could lose a draft.
        if (facts.Woke) return (facts.WokeAge ?? 0) >= facts.Threshold ? Decision.GiveUp : Decision.Wait;
        if (facts.WakeAge is double age)
        {
            if (!(age >= facts.TakeWait)) return Decision.Wait;
            if (facts.CanRelaunch) return facts.SpacingOK ? Decision.Relaunch : Decision.Wait;
            return facts.Nudges >= facts.MaxNudges ? Decision.GiveUp : Decision.DropWake;
        }
        if (!(facts.Idle >= facts.Threshold)) return Decision.Wait;
        if (facts.Nudges >= facts.MaxNudges) return Decision.GiveUp;
        if (!facts.SpacingOK) return Decision.Wait;
        if (facts.WaiterAlive) return Decision.Wake;
        return facts.CanRelaunch ? Decision.Relaunch : Decision.Wait;
    }

    public struct Stamp
    {
        internal double? Since { get; set; }
        public double? Age(bool present, double uptime)
        {
            if (!present)
            {
                Since = null;
                return null;
            }
            Since ??= uptime;
            return uptime - Since;
        }
    }

    public struct Clock
    {
        internal double? Base { get; set; }
        internal (double Uptime, double Wall)? Last { get; set; }
        public double Idle(double uptime, double wall, bool changed)
        {
            // After sleep, every session gets a full idle period awake.
            if (Last is { } last && (wall - last.Wall) - (uptime - last.Uptime) >= 60) Base = uptime;
            if (changed || Base is null) Base = uptime;
            Last = (uptime, wall);
            return uptime - Base.Value;
        }
        public void Reset(double uptime) => Base = uptime;
    }
}
