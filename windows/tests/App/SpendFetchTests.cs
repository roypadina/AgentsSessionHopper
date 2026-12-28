using System.Net;

namespace SessionHopper.App.Tests;

/// <summary>The spend requests against a made-up server: what is asked, with which key, and what a failure means.</summary>
public sealed class SpendFetchTests : IDisposable
{
    private readonly SampleWorld w = Samples.Empty();
    private readonly Server server = new();
    private static readonly DateTimeOffset Now = new(2027, 1, 15, 12, 30, 0, TimeSpan.Zero);

    public void Dispose() => w.Dispose();

    private sealed class Server : HttpMessageHandler
    {
        internal Dictionary<string, Func<HttpRequestMessage, HttpResponseMessage>> Answers { get; } = new(StringComparer.Ordinal);
        internal List<HttpRequestMessage> Asked { get; } = [];

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.Add(request);
            return Answers.TryGetValue(request.RequestUri!.GetLeftPart(UriPartial.Path), out var answer) ? answer(request) : throw new HttpRequestException("secret address");
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(Send(request, cancellationToken));

        internal void On(string url, string json, HttpStatusCode status = HttpStatusCode.OK) => Answers[url] = _ => new(status) { Content = new StringContent(json) };
    }

    private const string OpenRouter = "https://openrouter.ai/api/v1/key", Organization = "https://api.anthropic.com/v1/organizations/";

    private Profile Key(string name, string kind, string key)
    {
        var p = new Profile(name, w.Home(".claude"), false, kind);
        Gateway.StoreKey(key, p, w.Env);
        return p;
    }

    private SpendResult Run(params Profile[] profiles) => SpendFetch.Run(profiles, w.Env, Now, server);

    [Fact]
    public void TestOpenRouterWithItsOwnKey()
    {
        server.On(OpenRouter, """{"data":{"usage_daily":0.25,"usage_monthly":3.5}}""");
        var r = Run(Key("router", Gateway.OpenRouter, "sk-or-1"));
        Assert.Equal(new Spend.Line("$3.50", "this month · $0.25 today"), r.Lines["router"]);
        Assert.Empty(r.Errors);
        Assert.Equal("Bearer sk-or-1", server.Asked[0].Headers.GetValues("Authorization").Single());
        // A profile pointed at another host: its key never goes to openrouter.ai.
        server.Asked.Clear();
        Run(Key("other", Gateway.OpenRouter, "sk-or-2") with { BaseURL = "https://example.com" });
        Assert.Empty(server.Asked);
    }

    /// <summary>A passing failure keeps the last number, any other drops it; a redirect is not followed with the key.</summary>
    [Theory]
    [InlineData(401, "router: key rejected (HTTP 401)", false)]
    [InlineData(403, "router: key rejected (HTTP 403)", false)]
    [InlineData(404, "router: HTTP 404", false)]
    [InlineData(302, "router: HTTP 302", false)]
    [InlineData(429, "router: try again later (HTTP 429)", true)]
    [InlineData(503, "router: try again later (HTTP 503)", true)]
    public void TestFailures(int status, string says, bool keeps)
    {
        server.On(OpenRouter, "{}", (HttpStatusCode)status);
        var r = Run(Key("router", Gateway.OpenRouter, "sk-or-1"));
        Assert.Equal([says], r.Errors);
        Assert.Equal(keeps, r.Keep.Contains("router"));
        Assert.Empty(r.Lines);
    }

    [Fact]
    public void TestOfflineSaysSoWithoutTheAddress()
    {
        var r = Run(Key("router", Gateway.OpenRouter, "sk-or-1"));
        Assert.Equal(["router: no answer from the server"], r.Errors);
        Assert.Contains("router", r.Keep);
        server.On(OpenRouter, "<html>");
        Assert.Equal(["router: OpenRouter key: not a JSON object"], Run(Key("router", Gateway.OpenRouter, "sk-or-1")).Errors);
        Assert.StartsWith("none: none: no key", Run(new Profile("none", "/x", false, Gateway.OpenRouter)).Errors.Single());
    }

    /// <summary>Actual cost up to where the report is complete, then an estimate from tokens, page by page, matched to the profile's key.</summary>
    [Fact]
    public void TestAnthropicWithTheAdminKey()
    {
        var api = Key("api", Gateway.Anthropic, "sk-ant-api03-abcdWXYZ");
        var lost = Key("lost", Gateway.Anthropic, "sk-ant-api03-other");
        Assert.Equal(["Anthropic API profiles need an Admin key"], Run(api).Errors);
        Spend.StoreAdminKey("sk-ant-admin01-x", w.Env.Paths);
        server.Answers[Organization + "analytics/cost"] = request =>
        {
            var q = Uri.UnescapeDataString(request.RequestUri!.Query);
            Assert.Equal("analytics-usage-cost-2026-08-24", request.Headers.GetValues("anthropic-beta").Single());
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(q.Contains("limit=1&", StringComparison.Ordinal) || q.EndsWith("limit=1", StringComparison.Ordinal) ? """{"data":[],"data_refreshed_at":"2027-01-15T10:20:00Z"}"""
                    : q.Contains("page=two", StringComparison.Ordinal) ? """{"data":[{"cost":{"amount":"50"},"group":{"api_key_id":"k1"}}]}"""
                    : """{"data":[{"cost":{"amount":"100"},"group":{"api_key_id":"k1"}}],"has_more":true,"next_page":"two"}"""),
            };
        };
        server.On(Organization + "usage_report/messages", """{"data":[{"results":[{"api_key_id":"k1","model":"claude-opus-5-5","output_tokens":100000}]}]}""");
        server.On(Organization + "api_keys", """{"data":[{"id":"k1","partial_key_hint":"sk-ant-api03-a...XYZ"}],"last_id":"k1"}""");
        var r = Run(api, lost);
        Assert.Equal(new Spend.Line("$3.50", "last 30 days"), r.Lines["api"]);  // $1.50 of the report, $2 of tokens
        Assert.Equal(["lost: key not found in this Admin key's organization"], r.Errors);
        var report = Uri.UnescapeDataString(server.Asked[1].RequestUri!.Query);
        Assert.Contains("starting_at=2026-12-16T00:00:00Z", report);
        Assert.Contains("ending_at=2027-01-14T00:00:00Z", report);
        Assert.Contains("group_by[]=api_key_id", report);
        Assert.All(server.Asked, a => Assert.Equal("sk-ant-admin01-x", a.Headers.GetValues("x-api-key").Single()));
        Assert.All(server.Asked, a => Assert.Equal("api.anthropic.com", a.RequestUri!.Host));
    }

    [Fact]
    public void TestEndlessPagesStop()
    {
        var api = Key("api", Gateway.Anthropic, "sk-ant-api03-abcdWXYZ");
        Spend.StoreAdminKey("sk-ant-admin01-x", w.Env.Paths);
        server.On(Organization + "analytics/cost", """{"data":[]}""");
        server.On(Organization + "usage_report/messages", """{"data":[],"has_more":true,"next_page":"again"}""");
        Assert.Equal(["Anthropic: too many pages"], Run(api).Errors);
        Assert.Equal(11, server.Asked.Count);
    }
}
