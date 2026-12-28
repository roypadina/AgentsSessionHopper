using System.Text.Json.Nodes;

namespace SessionHopper.Tests;

public sealed class SnapshotTests
{
    [Fact]
    public void OneCardPerProfileAndQuestion()
    {
        static Suggestion Near(double percent) => new("work", "backup", percent, "threshold");
        var first = Near(90);
        var snapshot = new HopperSnapshot(new HopperConfig(), [], [
            Session("1", first), Session("2", Near(100)), Session("3", Near(100)),
            Session("4", new Suggestion("work", null, 100, "limit")),
            Session("5", new Suggestion("spare", "backup", 92, "threshold")),
            Session("6", Near(99) with { Dismissed = true }), Session("7", null),
        ], [], now: 0);

        var groups = snapshot.AttentionGroups;
        Assert.Equal(new[] { 3, 1, 1 }, groups.Select(group => group.Sessions.Count));
        Assert.Equal(100, groups[0].Suggestion.Percent);
        Assert.Equal("work|threshold|backup", groups[0].Id);
        Assert.Equal(90, first.Percent);
        Assert.NotSame(first, groups[0].Suggestion);
    }

    [Theory]
    [InlineData("""{"config":{},"limits":{},"sessions":[],"events":[],"now":0}""")]
    [InlineData("""{"config":{},"limits":{},"sessions":[],"events":[],"now":0,"emails":null,"names":null,"signedOut":null}""")]
    public void OlderSnapshotsDefaultTheOptionalCollections(string json)
    {
        var snapshot = ReadingVectorTests.Decode<HopperSnapshot>(JsonNode.Parse(json))!;
        Assert.Empty(snapshot.Emails);
        Assert.Empty(snapshot.Names);
        Assert.Empty(snapshot.SignedOut);
        Assert.Null(snapshot.WorstLivePercent);
    }

    [Fact]
    public void SnapshotNamesLiveSessionsFromTheirTranscript()
    {
        using var box = new ReadingSandbox();
        var env = box.Env();
        var config = new HopperConfig
        {
            Profiles = [new Profile("a", Path.Combine(box.Home, ".claude"), exportConfigDir: false)],
        };
        config.Save(env.Paths);
        const string id = "aaaaaaaa-0000-4000-8000-0000000000f7"; // its own: titles are cached by id for the whole program
        box.Write($"home/.claude/projects/-x/{id}.jsonl", """
            {"type":"user","message":{"content":"hi"}}
            {"type":"custom-title","customTitle":"fix-the-tests"}
            """ + "\n");
        FileIO.Encode(new SessionRecord(id, id, Environment.ProcessId, 0, "a", "/sample", "t"), env.Paths.Session(id).Record);
        Assert.Equal("fix-the-tests", HopperSnapshot.Load(env.Paths, box.Home).Names[id]);
    }

    private static LiveSession Session(string id, Suggestion? suggestion) => new(
        new SessionRecord(id, id, 1, 2, suggestion?.From ?? "other", "/sample/" + id, id),
        busy: false, held: false, suggestion: suggestion);
}
