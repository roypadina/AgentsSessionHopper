using static SessionHopper.Tests.PolicyFixtures;

namespace SessionHopper.Tests;

// testPickerPagesAndPicks exercises Picker, which belongs to the CLI package.
public sealed class PolicyTests
{
    private readonly List<Profile> order = [P("a"), P("b"), P("c")];

    private Policy PolicyFor(Dictionary<string, ProfileLimits> limits, bool auto = false, bool park = true, double now = 1000) =>
        new(new HopperConfig { Profiles = order, AutoMove = auto, ParkBeforePaid = park }, limits, now);

    private Decision Evaluate(Dictionary<string, ProfileLimits> limits, bool auto = false, bool park = true, bool held = false) =>
        PolicyFor(limits, auto, park).Evaluate(order[0], order, held);

    [Fact]
    public void TestOrderBeatsHeadroom() =>
        Assert.Equal("a", PolicyFor(new() { ["a"] = L(80), ["b"] = L(0) }).Pick(order)?.Name);

    [Fact]
    public void TestSkipsFullProfileAndPrefersUnderSuggest()
    {
        Assert.Equal("c", PolicyFor(new() { ["a"] = L(99), ["b"] = L(90), ["c"] = L(10) }).Pick(order)?.Name);
        Assert.Equal("b", PolicyFor(new() { ["a"] = L(99), ["b"] = L(90), ["c"] = L(98) }).Pick(order)?.Name);
        Assert.Null(PolicyFor(new() { ["a"] = L(99), ["b"] = L(97), ["c"] = L(98) }).Pick(order));
    }

    [Fact]
    public void TestUnknownAndResetCountAsRoom()
    {
        Assert.Equal("b", PolicyFor(new() { ["a"] = L(99) }).Pick(order)?.Name);
        Assert.Equal("a", PolicyFor(new() { ["a"] = L(99, resets: 500) }).Pick(order)?.Name);
    }

    [Fact]
    public void TestNextRoomIsTheLatestResetOfAFullProfile()
    {
        var policy = PolicyFor(new()
        {
            ["a"] = new(new LimitWindow(99, 2000), new LimitWindow(98, 5000), 0),
            ["b"] = L(99, resets: 3000),
            ["c"] = L(100, resets: 4000),
        });
        Assert.Equal("b", policy.NextRoom(order)?.Profile.Name);
        Assert.Equal(3000, policy.NextRoom(order)?.At);
        Assert.Null(PolicyFor(new() { ["a"] = L(99) }).NextRoom([order[0]]));
        Assert.Equal(2000, PolicyFor(new() { ["a"] = L(99, resets: 2000) }).NextRoom([order[0]])?.At);
        Assert.Equal("a", PolicyFor(new() { ["a"] = L(99, resets: 2000), ["b"] = L(99, resets: 2000) })
            .NextRoom(order[..2])?.Profile.Name);
    }

    [Fact]
    public void TestBelowSuggestDoesNothing() => Assert.Equal(new Decision.None(), Evaluate(new() { ["a"] = L(84) }));

    [Fact]
    public void TestSuggestByDefault() =>
        Assert.Equal(new Decision.Suggest("b", 88), Evaluate(new() { ["a"] = L(88), ["b"] = L(40) }));

    [Fact]
    public void TestNoSuggestWhenNobodyHasRoom() =>
        Assert.Equal(new Decision.None(), Evaluate(new() { ["a"] = L(88), ["b"] = L(90), ["c"] = L(86) }));

    [Fact]
    public void TestAutoMoveOnlyWhenOptedIn() =>
        Assert.Equal(new Decision.AutoMove("b", 88), Evaluate(new() { ["a"] = L(88) }, auto: true));

    [Fact]
    public void TestParkPastHardThreshold() =>
        Assert.Equal(new Decision.Park(97), Evaluate(new() { ["a"] = L(97), ["b"] = L(10) }));

    [Fact]
    public void TestAutoMovePastHardMovesInsteadOfParking()
    {
        Assert.Equal(new Decision.AutoMove("b", 98), Evaluate(new() { ["a"] = L(98), ["b"] = L(90), ["c"] = L(99) }, auto: true));
        Assert.Equal(new Decision.Park(98), Evaluate(new() { ["a"] = L(98), ["b"] = L(99), ["c"] = L(99) }, auto: true));
    }

    [Fact]
    public void TestHoldNeverParksOrAutoMoves()
    {
        Assert.Equal(new Decision.Suggest("b", 99), Evaluate(new() { ["a"] = L(99) }, auto: true, held: true));
        Assert.Equal(new Decision.None(), Evaluate(new() { ["a"] = L(99), ["b"] = L(99), ["c"] = L(99) }, auto: true, held: true));
    }

    [Fact]
    public void TestParkOffJustSuggests() =>
        Assert.Equal(new Decision.Suggest("b", 99), Evaluate(new() { ["a"] = L(99) }, park: false));

    [Fact]
    public void TestL14PolicyDoesNotLeaveThePickedProfileForAThird()
    {
        double?[] usages = [null, 50, 90, 98];
        var examples = new List<string>();
        var cases = 0;
        foreach (var a in usages)
        foreach (var b in usages)
        foreach (var c in usages)
        foreach (var extra in new[] { false, true })
        for (var priorities = 0; priorities < 8; priorities++)
        {
            var profiles = order.Select((profile, index) => profile with
            {
                Priority = 1 + ((priorities >> index) & 1),
                ExtraUsage = extra,
            }).ToList();
            var values = new[] { a, b, c };
            var limits = new Dictionary<string, ProfileLimits>(StringComparer.Ordinal);
            for (var i = 0; i < profiles.Count; i++)
                if (values[i] is double usage) limits[profiles[i].Name] = L(usage);
            var policy = new Policy(new HopperConfig { Profiles = profiles, AutoMove = true }, limits, 1000);

            foreach (var current in profiles)
            {
                if (policy.Pick(profiles, excluding: current.Name) is not { } target) continue;
                cases++;
                var next = policy.Evaluate(target, profiles, false) switch
                {
                    Decision.Suggest suggest => suggest.To,
                    Decision.AutoMove move => move.To,
                    _ => null,
                };
                if (next is not null && next != current.Name)
                    examples.Add($"usage [{string.Join(", ", values)}] extra={extra} priorities={priorities} current={current.Name}, picked {target.Name}, then moved to {next}");
            }
        }
        Assert.True(cases > 1000);
        Assert.True(examples.Count == 0, $"{examples.Count} counterexamples of {cases}\n{string.Join("\n", examples.Take(3))}");
    }

    [Fact]
    public void TestOwnSuggestThresholdMovesEarlier()
    {
        var policy = PolicyFor(new() { ["a"] = L(75), ["b"] = L(10), ["c"] = L(10) });
        Assert.Equal(new Decision.None(), policy.Evaluate(order[0], order, false));
        var changed = order[0] with { SuggestThreshold = 70, HardThreshold = 90 };
        var profiles = new List<Profile> { changed, order[1], order[2] };
        policy = policy with { Config = policy.Config with { Profiles = profiles } };
        Assert.Equal(new Decision.Suggest("b", 75), policy.Evaluate(changed, profiles, false));
    }

    [Fact]
    public void TestTargetIsMeasuredAgainstItsOwnThreshold()
    {
        var profiles = new List<Profile> { order[0], order[1] with { SuggestThreshold = 50, HardThreshold = 55 }, order[2] };
        var policy = new Policy(new HopperConfig { Profiles = profiles }, new() { ["a"] = L(90), ["b"] = L(60), ["c"] = L(10) }, 1000);
        Assert.Equal(new Decision.Suggest("c", 90), policy.Evaluate(profiles[0], profiles, false));
    }
}

public sealed class PriorityTests
{
    private readonly List<Profile> order = [P("or", Gateway.OpenRouter), P("c3") with { Priority = 2 }, P("c1"), P("c2")];
    private Policy Make(Dictionary<string, ProfileLimits> limits, bool auto = true) =>
        new(new HopperConfig { Profiles = order, AutoMove = auto }, limits, 0);

    [Fact]
    public void TestPickFollowsPriorityLevels()
    {
        Assert.Equal("c1", Make([]).Pick(order)?.Name);
        Assert.Equal("c2", Make(new() { ["c1"] = L(98) }).Pick(order)?.Name);
        Assert.Equal("c3", Make(new() { ["c1"] = L(98), ["c2"] = L(99) }).Pick(order)?.Name);
        Assert.Equal("or", Make(new() { ["c1"] = L(98), ["c2"] = L(99), ["c3"] = L(97) }).Pick(order)?.Name);
    }

    [Fact]
    public void TestEqualPrioritiesDoNotTradePlacesBeforeALimit()
    {
        Assert.Equal("c2", Make([]).Pick(order, current: "c2")?.Name);
        Assert.Equal("c2", Make(new() { ["c2"] = L(92) }).Pick(order, current: "c2")?.Name);
        Assert.Equal("c1", Make(new() { ["c2"] = L(97) }).Pick(order, current: "c2")?.Name);
        Assert.Equal(new Decision.None(), Make([]).Evaluate(order[3], order, false));
    }

    [Fact]
    public void TestABetterPriorityThatFreesUpIsMovedBackTo()
    {
        var oneFull = new Dictionary<string, ProfileLimits> { ["c1"] = L(98) };
        var twoFull = new Dictionary<string, ProfileLimits> { ["c1"] = L(98), ["c2"] = L(98) };
        Assert.Equal(new Decision.AutoMove("c2", 0), Make(oneFull).Evaluate(order[1], order, false));
        Assert.Equal(new Decision.None(), Make(twoFull).Evaluate(order[1], order, false));
        Assert.Equal("c1", Make([]).Pick(order, current: "c3")?.Name);
        Assert.Equal(new Decision.AutoMove("c2", 0), Make(oneFull).Evaluate(order[0], order, false));
        Assert.Equal(new Decision.AutoMove("c3", 0), Make(twoFull).Evaluate(order[0], order, false));
        Assert.Equal(new Decision.Suggest("c2", 0), Make(oneFull, auto: false).Evaluate(order[0], order, false));
    }

    [Fact]
    public void TestPriorityIsConfigurableAndOldConfigsKeepTheirMeaning()
    {
        var mixed = new HopperConfig { Profiles = [P("or", Gateway.OpenRouter) with { Priority = 1 }, P("c1")] };
        Assert.Equal("or", new Policy(mixed, [], 0).Pick(mixed.Profiles)?.Name);
        var old = HopperConfig.Decode("""{"profiles":[{"name":"a","dir":"/a","exportConfigDir":true}]}"""u8.ToArray());
        var profile = Assert.Single(old.Profiles);
        Assert.Null(profile.Priority);
        Assert.Equal(1, new Policy(old, [], 0).Priority(profile));
    }
}

public sealed class ExtraUsageTests
{
    private static List<Profile> Profiles() =>
        [P("a") with { ExtraUsage = true, ExtraPriority = 5 }, P("b") with { ExtraUsage = true, ExtraPriority = 6 }, P("c")];
    private static Dictionary<string, ProfileLimits> Full() => new() { ["a"] = L(98), ["b"] = L(98), ["c"] = L(98) };
    private static Policy Make(List<Profile> profiles, Dictionary<string, ProfileLimits> limits, bool auto = true,
        Dictionary<string, double>? spent = null) =>
        new(new HopperConfig { Profiles = profiles, AutoMove = auto }, limits, 0, spent);

    [Fact]
    public void TestOrderOfUsePlansFirstThenExtraByPriority()
    {
        var profiles = Profiles();
        Assert.Equal("a", Make(profiles, []).Pick(profiles)?.Name);
        Assert.Equal("b", Make(profiles, new() { ["a"] = L(98) }).Pick(profiles)?.Name);
        Assert.Equal("c", Make(profiles, new() { ["a"] = L(98), ["b"] = L(98) }).Pick(profiles)?.Name);
        Assert.Equal(new Slot(profiles[0], true), Make(profiles, Full()).PickSlot(profiles));
        Assert.Equal(new Slot(profiles[1], true), Make(profiles, Full(), spent: new() { ["a"] = 100 }).PickSlot(profiles));
        Assert.Null(Make(profiles, Full(), spent: new() { ["a"] = 100, ["b"] = 100 }).Pick(profiles));
        Assert.Equal(["a", "b", "c", "a+", "b+"], Make(profiles, []).UseOrder(profiles)
            .Select(pair => pair.Slot.Name + (pair.Slot.Extra ? "+" : "")));
    }

    [Fact]
    public void TestOnExtraOnlyWhenThePlanIsSpent()
    {
        var profiles = Profiles();
        Assert.False(Make(profiles, new() { ["a"] = L(96) }).OnExtra(profiles[0]));
        foreach (var percent in new[] { 97, 98, 99.9 })
        {
            var policy = Make(profiles, new() { ["a"] = L(percent) });
            Assert.True(policy.ExtraRoom(profiles[0]));
            Assert.False(policy.OnExtra(profiles[0]));
        }
        Assert.True(Make(profiles, new() { ["a"] = L(100) }).OnExtra(profiles[0]));
        Assert.False(Make(profiles, new() { ["c"] = L(100) }).OnExtra(profiles[2]));
    }

    [Fact]
    public void TestExtraPriorityCanBeReordered()
    {
        var profiles = Profiles();
        profiles[1] = profiles[1] with { ExtraPriority = 2 };
        Assert.Equal("c", Make(profiles, new() { ["a"] = L(98), ["b"] = L(98) }).Pick(profiles)?.Name);
        Assert.Equal(new Slot(profiles[1], true), Make(profiles, Full()).PickSlot(profiles));
    }

    [Fact]
    public void TestStaysOnOwnExtraWhenItIsTheBestLeft()
    {
        var profiles = Profiles();
        var policy = Make(profiles, Full());
        Assert.Equal(new Decision.None(), policy.Evaluate(profiles[0], profiles, false));
        Assert.Equal(new Decision.None(), Make(profiles, Full(), auto: false).Evaluate(profiles[0], profiles, false));
        Assert.False(policy.IsUrgent(new Decision.None(), profiles[0]));
    }

    [Fact]
    public void TestMovesToBetterExtraOrBackToAPlan()
    {
        var profiles = Profiles();
        var limits = new Dictionary<string, ProfileLimits> { ["a"] = L(98), ["b"] = L(98) };
        Assert.Equal(new Decision.AutoMove("a", 98), Make(profiles, Full()).Evaluate(profiles[1], profiles, false));
        Assert.Equal(new Decision.AutoMove("c", 98), Make(profiles, limits).Evaluate(profiles[0], profiles, false));
        Assert.Equal(new Decision.Suggest("c", 98), Make(profiles, limits, auto: false).Evaluate(profiles[0], profiles, false));
    }

    [Fact]
    public void TestFullProfileWithoutExtraGoesToExtraElsewhere()
    {
        var profiles = Profiles();
        Assert.Equal(new Decision.AutoMove("a", 98), Make(profiles, Full()).Evaluate(profiles[2], profiles, false));
        Assert.Equal(new Decision.Park(98), Make(profiles, Full(), auto: false).Evaluate(profiles[2], profiles, false));
    }

    [Fact]
    public void TestNotAllowedParksEvenWithGlobalParkOff()
    {
        var a = P("a") with { ExtraUsage = false };
        var b = P("b");
        List<Profile> profiles = [a, b];
        var policy = new Policy(new HopperConfig { Profiles = profiles, ParkBeforePaid = false }, Full(), 0);
        Assert.False(policy.AllowsExtra(a));
        Assert.True(policy.AllowsExtra(b));
        Assert.Equal(new Decision.Park(98), policy.Evaluate(a, profiles, false));
        Assert.Equal(new Decision.None(), policy.Evaluate(b, profiles, false));
    }

    [Fact]
    public void TestOffEverywhereKeepsOldBehaviour()
    {
        List<Profile> profiles = [P("a"), P("b")];
        var policy = Make(profiles, Full());
        Assert.Null(policy.Pick(profiles));
        Assert.Equal(2, policy.UseOrder(profiles).Count);
        Assert.Equal(new Decision.Park(98), Make(profiles, Full(), auto: false).Evaluate(profiles[0], profiles, false));
    }

    [Fact]
    public void TestPausedOrGatewayHasNoExtra()
    {
        var profiles = Profiles();
        profiles[0] = profiles[0] with { PausedUntil = Profile.PausedForever };
        Assert.Equal(new Slot(profiles[1], true), Make(profiles, Full()).PickSlot(profiles));
        var gateway = P("g", Gateway.OpenRouter) with { ExtraUsage = true };
        Assert.False(Make([gateway], []).AllowsExtra(gateway));
    }

    [Fact]
    public void TestOldConfigsDecode()
    {
        var old = HopperConfig.Decode("""{"profiles":[{"name":"a","dir":"/a","exportConfigDir":true}]}"""u8.ToArray());
        var profile = Assert.Single(old.Profiles);
        Assert.Null(profile.ExtraUsage);
        Assert.Equal(Policy.DefaultExtraPriority, new Policy(old, [], 0).ExtraPriority(profile));
    }
}

public sealed class WeeklyHoldTests
{
    private readonly List<Profile> order = [P("a"), P("b")];

    private Policy Make(Dictionary<string, ProfileLimits> limits, double block = 90,
        Dictionary<string, double>? own = null, bool auto = false) =>
        new(new HopperConfig
        {
            Profiles = order.Select(profile => own?.TryGetValue(profile.Name, out var threshold) == true
                ? profile with { WeeklyBlockThreshold = threshold }
                : profile).ToList(),
            WeeklyBlockThreshold = block,
            AutoMove = auto,
        }, limits, 1000);

    [Fact]
    public void TestBelowAtAboveThreshold()
    {
        Assert.Null(Make(new() { ["a"] = L(week: 89, resets: 5000) }).WeeklyHold("a"));
        Assert.Equal(90, Make(new() { ["a"] = L(week: 90, resets: 5000) }).WeeklyHold("a")?.Percent);
        Assert.Equal(5000, Make(new() { ["a"] = L(week: 95, resets: 5000) }).WeeklyHold("a")?.ResetsAt);
        Assert.Equal("a", Make(new() { ["a"] = L(week: 79, resets: 5000) }, block: 80).Pick(order)?.Name);
        Assert.Equal("b", Make(new() { ["a"] = L(week: 80, resets: 5000) }, block: 80).Pick(order)?.Name);
        Assert.Equal("b", Make(new() { ["a"] = L(week: 84, resets: 5000) }, block: 80).Pick(order)?.Name);
    }

    [Fact]
    public void TestResetPassedAndNoSampleAreNotHeld()
    {
        var ended = Make(new() { ["a"] = L(week: 99, resets: 500) });
        Assert.Null(ended.WeeklyHold("a"));
        Assert.Equal("a", ended.Pick(order)?.Name);
        Assert.Null(Make([]).WeeklyHold("a"));
        Assert.Null(Make(new() { ["a"] = L(99, resets: 5000) }).WeeklyHold("a"));
    }

    [Fact]
    public void TestOffByDefaultAndAt100()
    {
        Assert.Equal(100, new HopperConfig().WeeklyBlockThreshold);
        Assert.Null(new HopperConfig().WeeklyBlock("a"));
        Assert.Null(Make(new() { ["a"] = L(week: 99, resets: 5000) }, block: 100).WeeklyHold("a"));
        var limits = new Dictionary<string, ProfileLimits> { ["a"] = L(week: 80, resets: 5000) };
        Assert.Equal("a", Make(limits, block: 100).Pick(order)?.Name);
        Assert.Equal("b", Make(limits, block: 70).Pick(order)?.Name);
    }

    [Fact]
    public void TestProfileOverride()
    {
        var limits = new Dictionary<string, ProfileLimits> { ["a"] = L(week: 92, resets: 5000), ["b"] = L(week: 92, resets: 5000) };
        var policy = Make(limits, own: new() { ["a"] = 95, ["b"] = 100 });
        Assert.Null(policy.WeeklyHold("a"));
        Assert.Null(policy.WeeklyHold("b"));
        policy = Make(limits, block: 100, own: new() { ["a"] = 80 });
        Assert.NotNull(policy.WeeklyHold("a"));
        Assert.Null(policy.WeeklyHold("b"));
    }

    [Fact(SkipExceptions = [typeof(NotImplementedException)])]
    public void TestPanelFallbackSkipsAHeldProfile()
    {
        var full = Make(new() { ["a"] = L(10, 92, 5000), ["b"] = L(100, 10, 5000) });
        Assert.Null(full.Pick(order));
        Assert.Equal("b", PanelWrapper.Pick(order, full, null)?.Name);
        var both = Make(new() { ["a"] = L(10, 92, 5000), ["b"] = L(10, 95, 5000) });
        Assert.Equal("a", PanelWrapper.Pick(order, both, null)?.Name);
        Assert.Equal("b", PanelWrapper.Pick(order, Make(new() { ["a"] = L(10, 92, 5000) }), null)?.Name);
    }

    [Fact]
    public void TestHeldProfileIsNotSuggestedAsMoveTarget()
    {
        var limits = new Dictionary<string, ProfileLimits> { ["a"] = L(90, 10, 5000), ["b"] = L(10, 80, 5000) };
        Assert.Equal(new Decision.None(), Make(limits, 70).Evaluate(order[0], order, false));
        Assert.Equal(new Decision.Suggest("b", 90), Make(limits, 100).Evaluate(order[0], order, false));
    }

    [Fact]
    public void TestAutoMoveSkipsHeld()
    {
        var limits = new Dictionary<string, ProfileLimits> { ["a"] = L(99, 10, 5000), ["b"] = L(10, 80, 5000) };
        Assert.Equal(new Decision.AutoMove("b", 99), Make(limits, 100, auto: true).Evaluate(order[0], order, false));
        Assert.NotEqual(new Decision.AutoMove("b", 99), Make(limits, 70, auto: true).Evaluate(order[0], order, false));
    }

    [Fact]
    public void TestAllHeldPicksNothingAndWaitsForFirstWeeklyReset()
    {
        var policy = Make(new() { ["a"] = L(week: 95, resets: 7000), ["b"] = L(week: 91, resets: 6000) });
        Assert.Null(policy.Pick(order));
        Assert.Equal("b", policy.NextRoom(order)?.Profile.Name);
        Assert.Equal(6000, policy.NextRoom(order)?.At);
    }

    [Fact]
    public void TestHoldNoteWording()
    {
        var policy = Make(new() { ["a"] = L(week: 92, resets: 5000) });
        Assert.StartsWith("Held: weekly 92% ≥ 90% · resets ", policy.HoldNote("a"));
        Assert.Null(policy.HoldNote("b"));
    }
}

public sealed class SignedOutPolicyTests
{
    private readonly List<Profile> order = [P("a"), P("b"), P("key", Gateway.Anthropic)];
    private Policy Make(Dictionary<string, ProfileLimits> limits, HashSet<string> signedOut, bool manual = false) =>
        new(new HopperConfig { Profiles = order, GatewayUse = manual ? "manual" : "last" }, limits, 1000, signedOut: signedOut);

    [Fact]
    public void TestANotLoggedInProfileIsNeverPicked()
    {
        var limits = new Dictionary<string, ProfileLimits> { ["a"] = L(99) };
        Assert.Equal("b", Make(limits, []).Pick(order[..2])?.Name);
        Assert.Null(Make(limits, ["b"]).Pick(order[..2]));
        Assert.Equal("b", Make([], ["a"]).Pick(order[..2])?.Name);
    }

    [Fact]
    public void TestNoResetWaitsForANotLoggedInProfile()
    {
        Assert.Equal("a", Make(new() { ["a"] = L(99, resets: 5000) }, ["b"]).NextRoom(order[..2])?.Profile.Name);
        Assert.Null(Make([], ["a", "b"]).NextRoom(order[..2]));
    }

    [Fact]
    public void TestManualGatewayStaysClosedWhenTheOnlyRoomyClaudeProfileIsNotLoggedIn()
    {
        var limits = new Dictionary<string, ProfileLimits> { ["a"] = L(99) };
        Assert.Null(Make(limits, ["b"], manual: true).Pick(order));
        Assert.Equal("key", Make(limits, ["b"]).Pick(order)?.Name);
    }

    [Fact]
    public void TestNoSuggestionPointsAtANotLoggedInProfile()
    {
        var policy = Make(new() { ["a"] = L(90) }, ["b"]);
        policy.Config.AutoMove = true;
        Assert.Equal(new Decision.None(), policy.Evaluate(order[0], order[..2], false));
    }
}

internal static class PolicyFixtures
{
    internal static Profile P(string name, string? kind = null) => new(name, Path.Combine("profiles", name), true, kind: kind);
    internal static ProfileLimits L(double? five = null, double? week = null, double? resets = null) =>
        new(five is double fivePercent ? new LimitWindow(fivePercent, resets) : null,
            week is double weekPercent ? new LimitWindow(weekPercent, resets) : null, 0);
}
