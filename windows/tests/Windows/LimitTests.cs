using System.Diagnostics;
using System.Text.Json.Nodes;
using SessionHopper.Tests.Bench;

namespace SessionHopper.Tests;

/// <summary>A turn that ends because of the account, and what Claude Code says about its use.</summary>
public class LimitTests
{
    /// <summary>A subscription's token instead of the plain one.</summary>
    private static Dictionary<string, string> Subscription(TestFolder t)
    {
        var e = t.Environ();
        e.Remove("ANTHROPIC_AUTH_TOKEN");
        e["CLAUDE_CODE_OAUTH_TOKEN"] = "fake-oauth-token";
        return e;
    }

    private static void Fails(string prompt, string error, bool subscription)
    {
        using var t = new TestFolder();
        var s = new Session(t, Session.Real(t, prompt), subscription ? Subscription(t) : null);
        s.UntilHook("StopFailure", 1, 40);
        var hook = s.Hook("StopFailure", 1)!;
        var input = (JsonObject)hook["input"]!.DeepClone();
        foreach (var k in new[] { "session_id", "transcript_path", "cwd", "hook_event_name" }) input.Remove(k);
        TestFolder.Note($"{(subscription ? "subscription" : "plain token")}: {t.Api.Turns.Count} tries; {input.ToJsonString()}");
        Assert.Equal(error, (string?)hook["error"]);
        Assert.Null(s.Hook("Stop", 1));
    }

    [ClaudeFact] public void Limit_stop_with_a_plain_token() => Fails("[[limit]] go", "rate_limit", false);
    [ClaudeFact] public void Limit_stop_with_a_subscription() => Fails("[[limit]] go", "rate_limit", true);
    [ClaudeFact] public void Sign_in_failure() => Fails("[[auth]] go", "authentication_failed", false);

    [ClaudeFact]
    public void The_status_line_hears_the_use_of_a_subscription()
    {
        using var t = new TestFolder();
        var s = new Session(t, Session.Real(t, "go"), Subscription(t));
        s.UntilHook("Stop", 1);
        s.Until("rate_limits", () => t.Read("status.log").Any(o => o["input"]!["rate_limits"] != null), 10);
        var limits = t.Read("status.log").Last(o => o["input"]!["rate_limits"] != null)["input"]!["rate_limits"]!;
        TestFolder.Note($"{limits.ToJsonString()}; outside addresses asked for: {string.Join(' ', t.Api.Refused.Distinct())}");
        Assert.Equal(42, (double)limits["five_hour"]!["used_percentage"]!, 3);
        Assert.Equal(t.Api.ResetsAt, (double)limits["five_hour"]!["resets_at"]!, 0);
        Assert.Equal(17, (double)limits["seven_day"]!["used_percentage"]!, 3);
    }

    [ClaudeFact]
    public void After_a_limit_stop_the_other_account_goes_on()
    {
        using var t = new TestFolder();
        t.Api.PerToken["fake-one"] = "limit";
        var s = new Session(t, Session.Real(t, "the work", "", t.Profile("two")) with { Tokens = ["fake-one", "fake-two"] });
        s.UntilHook("StopFailure", 1, 40);
        s.Order("break");
        s.UntilHook("SessionStart", 2);
        Thread.Sleep(1200);
        s.Console.Type("go on");
        s.UntilHook("Stop", 2);
        Assert.Contains("the work", t.Api.Turns[^1].Body);
    }

    [ClaudeFact]
    public void Sign_in_status_of_an_empty_profile()
    {
        using var t = new TestFolder();
        var e = t.Environ(t.Profile("empty"));
        e.Remove("ANTHROPIC_AUTH_TOKEN");
        var clock = Stopwatch.StartNew();
        using var p = new PipedProcess(TestFolder.Claude!, ["auth", "status"], e, t.Work, t.Job);
        Assert.Equal(1, p.Process.Wait(Patience.Of(15)));
        p.Drained();
        TestFolder.Note($"{clock.ElapsedMilliseconds} ms: {string.Concat(p.Output).Replace(" ", "")}");
        Assert.Contains("\"loggedIn\":false", string.Concat(p.Output).Replace(" ", ""));
    }
}
