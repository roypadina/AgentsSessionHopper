namespace SessionHopper;

public abstract record Decision
{
    private Decision() { }

    public sealed record None : Decision;
    public sealed record Suggest(string To, double Percent) : Decision;
    public sealed record AutoMove(string To, double Percent) : Decision;
    public sealed record Park(double Percent) : Decision;
}

public sealed record Slot
{
    public Profile Profile { get; set; }
    public bool Extra { get; set; }

    public Slot(Profile profile, bool extra)
    {
        Profile = profile;
        Extra = extra;
    }

    public string Name => Profile.Name;
}

public sealed record Policy
{
    public HopperConfig Config { get; set; }
    public Dictionary<string, ProfileLimits> Limits { get; set; }
    public double Now { get; set; }
    public Dictionary<string, double> ExtraSpent { get; set; }
    public HashSet<string> SignedOut { get; set; }

    public Policy(HopperConfig config, Dictionary<string, ProfileLimits> limits, double now,
        Dictionary<string, double>? extraSpent = null, HashSet<string>? signedOut = null)
    {
        Config = config;
        Limits = limits;
        Now = now;
        ExtraSpent = extraSpent ?? new(StringComparer.Ordinal);
        SignedOut = signedOut ?? new(StringComparer.Ordinal);
    }

    public static Policy Load(HopperConfig config, StatePaths paths, double now) => new(config, LimitStore.All(config, paths), now, ExtraStore.All(config, paths, now), LoginStore.All(config, paths));
    public double? Percent(string profile) => Paused(profile) ? 100 : Limits.GetValueOrDefault(profile)?.Percent(Now);
    public bool Paused(string profile) => Config.Profile(profile)?.IsPaused(Now) ?? false;
    public (double Percent, double Threshold, double? ResetsAt)? WeeklyHold(string profile)
    {
        if (Config.WeeklyBlock(profile) is not double threshold ||
            Limits.GetValueOrDefault(profile)?.SevenDay is not { } window ||
            !window.IsLive(Now) || !(window.UsedPercentage >= threshold))
            return null;
        return (window.UsedPercentage, threshold, window.ResetsAt);
    }
    public string? HoldNote(string profile) => HoldNote(profile, TimeZoneInfo.Local);

    internal string? HoldNote(string profile, TimeZoneInfo zone)
    {
        if (WeeklyHold(profile) is not { } hold) return null;
        var note = FormattableString.Invariant($"Held: weekly {Math.Round(hold.Percent, MidpointRounding.AwayFromZero)}% ≥ {Math.Round(hold.Threshold, MidpointRounding.AwayFromZero)}%");
        return hold.ResetsAt is double reset ? note + $" · resets {ProfileLimits.Clock(reset, Now, zone)}" : note;
    }
    internal bool HasRoom(string profile, double limit) => (Percent(profile) ?? 0) < limit;
    public Profile? First(IReadOnlyList<Profile> order, Func<string, double> limit, string? excluding = null) => order.FirstOrDefault(profile => profile.Name != excluding && HasRoom(profile.Name, limit(profile.Name)));
    public int Priority(Profile profile) => profile.Priority ?? (profile.IsGateway && Config.GatewayUse != "order" ? 10 : 1);
    public const int DefaultExtraPriority = 5;
    public int ExtraPriority(Profile profile) => profile.ExtraPriority ?? DefaultExtraPriority;
    public bool AllowsExtra(Profile profile) => !profile.IsGateway && (profile.ExtraUsage ?? !Config.ParkBeforePaid);
    public bool ExtraRoom(Profile profile) => AllowsExtra(profile) && !Paused(profile.Name) && !HasRoom(profile.Name, Config.Hard(profile.Name)) &&
        ExtraSpent.GetValueOrDefault(profile.Name) <= Now;
    public bool OnExtra(Profile profile) => ExtraRoom(profile) && (Percent(profile.Name) ?? 0) >= 100;
    public int Priority(Slot slot) => slot.Extra ? ExtraPriority(slot.Profile) : Priority(slot.Profile);
    internal bool Room(Slot slot, Func<string, double> limit) => slot.Extra ? ExtraRoom(slot.Profile) : HasRoom(slot.Name, limit(slot.Name));

    internal List<Profile> Automatic(IReadOnlyList<Profile> order)
    {
        var free = order.Where(profile => WeeklyHold(profile.Name) is null && !SignedOut.Contains(profile.Name));
        // Holding every Claude profile does not open a manual gateway.
        if (Config.GatewayUse == "manual" && order.Any(profile => !profile.IsGateway))
            free = free.Where(profile => !profile.IsGateway);
        return free.ToList();
    }
    public static List<Profile> ManualFiltered(IReadOnlyList<Profile> order, IReadOnlyList<Profile> asked, string gatewayUse, string? keep = null) => gatewayUse == "manual" && asked.Any(profile => !profile.IsGateway)
            ? order.Where(profile => !profile.IsGateway || profile.Name == keep).ToList()
            : [.. order];
    public List<Slot> Slots(IReadOnlyList<Profile> order)
    {
        var automatic = Automatic(order);
        return [.. automatic.Select(profile => new Slot(profile, extra: false)),
            .. automatic.Where(AllowsExtra).Select(profile => new Slot(profile, extra: true))];
    }
    internal List<List<Slot>> Levels(IReadOnlyList<Profile> order) => Slots(order).GroupBy(Priority).OrderBy(group => group.Key).Select(group => group.ToList()).ToList();
    public Profile? Pick(IReadOnlyList<Profile> order, string? excluding = null, string? current = null) => PickSlot(order, excluding, current)?.Profile;
    public Slot? PickSlot(IReadOnlyList<Profile> order, string? excluding = null, string? current = null)
    {
        foreach (var level in Levels(order))
        {
            if (current is not null && current != excluding &&
                level.Find(slot => slot.Name == current && Room(slot, Config.Hard)) is { } staying)
                return staying;
            var others = level.Where(slot => slot.Name != excluding);
            var pick = others.FirstOrDefault(slot => Room(slot, Config.Suggest))
                ?? others.FirstOrDefault(slot => Room(slot, Config.Hard));
            if (pick is not null) return pick;
        }
        return null;
    }
    public List<(Slot Slot, int Priority)> UseOrder(IReadOnlyList<Profile> order) => Levels(order).SelectMany(level => level).Select(slot => (slot, Priority(slot))).ToList();
    public bool IsBetter(string to, Profile current, IReadOnlyList<Profile> order)
    {
        var here = new Slot(current, ExtraRoom(current));
        return Levels(order).SelectMany(level => level).Any(slot => slot.Name == to && Priority(slot) < Priority(here));
    }

    public string SlotKind(Profile current) => current.IsGateway ? "pay per use" : OnExtra(current) ? "extra usage" : "fallback";

    public Decision Evaluate(Profile current, IReadOnlyList<Profile> order, bool held)
    {
        var name = current.Name;
        // A hold on a paused gateway is the user's choice to stay on it.
        if (held && current.IsGateway && Paused(name)) return new Decision.None();
        if (!held && Paused(name))
        {
            if (Pick(order, excluding: name) is { } target)
                return Config.AutoMove ? new Decision.AutoMove(target.Name, 100) : new Decision.Suggest(target.Name, 100);
            return Config.ParkBeforePaid ? new Decision.Park(100) : new Decision.None();
        }

        var here = new Slot(current, ExtraRoom(current));
        var up = Levels(order).SelectMany(level => level)
            .FirstOrDefault(slot => slot.Name != name && Priority(slot) < Priority(here) && Room(slot, Config.Suggest));
        if (up is not null)
        {
            var usage = Percent(name) ?? 0;
            return Config.AutoMove && !held ? new Decision.AutoMove(up.Name, usage) : new Decision.Suggest(up.Name, usage);
        }

        // Lower priorities become candidates at the hard threshold.
        var peers = Automatic(order).FindAll(profile => Priority(profile) == Priority(current));
        var roomy = First(peers, Config.Suggest, excluding: name);
        if (Percent(name) is not double percent) return new Decision.None();
        if (!held && percent >= Config.Hard(name))
        {
            var best = PickSlot(order, current: name);
            if (here.Extra && best?.Name == name) return new Decision.None();
            if (Config.AutoMove && Pick(order, excluding: name) is { } target)
                return new Decision.AutoMove(target.Name, percent);
            if (!AllowsExtra(current) && (Config.ParkBeforePaid || current.ExtraUsage == false))
                return new Decision.Park(percent);
            if (roomy is null && best is not null && best.Name != name && !(here.Extra && Priority(best) >= Priority(here)))
                return new Decision.Suggest(best.Name, percent);
        }

        if (!(percent >= Config.Suggest(name)) || roomy is null) return new Decision.None();
        return Config.AutoMove && !held ? new Decision.AutoMove(roomy.Name, percent) : new Decision.Suggest(roomy.Name, percent);
    }
    public bool IsUrgent(Decision decision, Profile current) => Config.MoveNowAtHard && !Paused(current.Name) && Percent(current.Name) >= Config.Hard(current.Name) &&
        decision is Decision.AutoMove or Decision.Park;
    public List<string> Skipped(IReadOnlyList<Profile> order, Profile chosen) => Skipped(order, chosen, TimeZoneInfo.Local);

    internal List<string> Skipped(IReadOnlyList<Profile> order, Profile chosen, TimeZoneInfo zone) => order.TakeWhile(profile => profile.Name != chosen.Name).Select(profile =>
            $"{profile.Name} {(SignedOut.Contains(profile.Name) ? "not logged in" : ProfileLimits.Label(Limits.GetValueOrDefault(profile.Name), Now, zone))}").ToList();
    public (Profile Profile, double At)? NextRoom(IReadOnlyList<Profile> order)
    {
        (Profile Profile, double At)? next = null;
        foreach (var profile in order)
        {
            var name = profile.Name;
            if (SignedOut.Contains(name)) continue;
            var freeAt = Limits.GetValueOrDefault(name)?.FreeAt(Config.Hard(name), Now) ?? (Paused(name) ? Now : (double?)null);
            if (freeAt is not double free) continue;
            if (WeeklyHold(name) is { } hold)
            {
                if (hold.ResetsAt is not double reset) continue;
                free = Math.Max(free, reset);
            }
            if (Config.Profile(name)?.PausedUntil is double until && until > Now)
            {
                if (until >= Profile.PausedForever) continue;
                free = Math.Max(free, until);
            }
            if (next is null || free < next.Value.At) next = (profile, free);
        }
        return next;
    }
}
