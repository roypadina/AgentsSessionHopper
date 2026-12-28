using System.Text;

namespace SessionHopper.Tests;

public sealed class SpendTests
{
    [Fact]
    public void TestKeyMatchByHint()
    {
        (string Id, string? Hint)[] keys = [("apikey_A", "sk-ant-api03-abc...wxyz"), ("apikey_B", null), ("apikey_C", "sk-ant-api03-def...wxyz")];
        Assert.Equal("apikey_A", Spend.KeyID("sk-ant-api03-abcXXXXXXXXXXXXXXXwxyz", keys));
        Assert.Null(Spend.KeyID("sk-ant-api03-zzzXXXXXXXXXXXXXXXwxyz", keys));
        Assert.Null(Spend.KeyID("sk-ant-api03-abcXXXXXXXXXXXXXXXwxyz", [.. keys, ("apikey_D", "sk-ant-api03-abc...wxyz")]));
    }

    [Fact]
    public void TestCostCentsAndUsagePriced()
    {
        var cost = Spend.DecodeCost(Encoding.UTF8.GetBytes("""
            {"data":[{"group":{"api_key_id":"apikey_A"},"cost":{"currency":"USD","amount":"1234.5"}},
                     {"group":{"api_key_id":null},"cost":{"currency":"USD","amount":"100"}}],
             "has_more":true,"next_page":"page_X","data_refreshed_at":"2026-12-02T10:00:00Z"}
            """));
        Assert.Equal("apikey_A", cost.Rows[0].Key);
        Assert.Equal(12.345, cost.Rows[0].Usd, 9);
        Assert.Null(cost.Rows[1].Key);
        Assert.Equal("page_X", cost.Next);
        Assert.NotNull(cost.RefreshedAt);

        var usage = Spend.DecodeUsage(Encoding.UTF8.GetBytes("""
            {"data":[{"starting_at":"2026-12-02T10:00:00Z","ending_at":"2026-12-02T11:00:00Z","results":[
              {"api_key_id":"apikey_A","model":"claude-opus-5-5","speed":"standard","uncached_input_tokens":1000000,"output_tokens":1000000,
               "cache_read_input_tokens":0,"cache_creation":{"ephemeral_5m_input_tokens":0,"ephemeral_1h_input_tokens":0}},
              {"api_key_id":"apikey_A","model":"claude-opus-5-5","speed":"fast","uncached_input_tokens":1000000,"output_tokens":0}]}],
             "has_more":false,"next_page":null}
            """));
        Assert.Equal([24, 8], usage.Rows.Select(row => row.Usd));
        Assert.False(usage.HasMore);
    }

    [Fact]
    public void TestSplitNeverTrustsTheLastDay()
    {
        var now = Spend.ParseDate("2026-12-02T20:30:00Z")!.Value;
        var start = Spend.WindowStart(now);
        Assert.Equal("2026-11-02T00:00:00Z", Spend.Iso(start));
        Assert.Equal("2026-12-01T00:00:00Z", Spend.Iso(Spend.Split(Spend.ParseDate("2026-12-02T17:04:11Z"), start, now)));
        Assert.Equal("2026-11-30T09:00:00Z", Spend.Iso(Spend.Split(Spend.ParseDate("2026-11-30T09:40:00Z"), start, now)));
        Assert.Equal(start, Spend.Split(null, start, now));
    }

    [Fact]
    public void TestOpenRouterKeyAndText()
    {
        var usage = Spend.DecodeOpenRouterKey("""{"data":{"label":"x","usage":40.5,"usage_daily":1.25,"usage_weekly":3,"usage_monthly":12.5,"limit":null}}"""u8.ToArray());
        Assert.Equal(new Spend.Line("$12.50", "this month · $1.25 today"), Spend.OpenRouterLine(usage.Day, usage.Month));
        Assert.Equal(new Spend.Line("$5,504.71", "last 30 days"), Spend.AnthropicLine(5504.712));
        Assert.Throws<HopperException>(() => Spend.DecodeOpenRouterKey("""{"error":{"code":401}}"""u8.ToArray()));
    }

    [Fact]
    public void TestDecodeKeysKeepsTheCursorAndMaskedHints()
    {
        var page = Spend.DecodeKeys("""{"data":[{"id":"key_a","partial_key_hint":"abc...xyz"},{"id":"key_b"},{"partial_key_hint":"unused"}],"has_more":true,"last_id":"key_b"}"""u8.ToArray());
        Assert.Equal([("key_a", "abc...xyz"), ("key_b", null)], page.Keys);
        Assert.True(page.HasMore);
        Assert.Equal("key_b", page.Next);
    }
}
