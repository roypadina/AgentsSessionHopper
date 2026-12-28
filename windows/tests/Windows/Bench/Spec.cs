using System.Text.Json.Nodes;

namespace SessionHopper.Tests.Bench;

/// <summary>What a test asks of the small supervisors, as a file: a command line would be one more thing that can go wrong.</summary>
internal sealed record Spec
{
    public required string Claude { get; init; }

    /// <summary>The config folder of each launch in turn; empty = the default profile, whose variable is not set. The last one is used again.</summary>
    public required string[] Profiles { get; init; }
    public string[] Args { get; init; } = [];
    public string? Prompt { get; init; }
    public string? Session { get; init; }

    /// <summary>Its own process group, so that Ctrl-Break reaches it alone.</summary>
    public bool Group { get; init; } = true;

    /// <summary>Ctrl-C that reaches the supervisor is passed on as Ctrl-Break.</summary>
    public bool PassOn { get; init; } = true;

    /// <summary>After the window was closed: go on for this long, to see how much time Windows gives.</summary>
    public double Linger { get; init; }

    /// <summary>Fake token per launch, as <see cref="Profiles"/>; one that starts with <c>fake-oauth</c> is a subscription's. Empty: the one of the environment.</summary>
    public string[] Tokens { get; init; } = [];

    public string Save(TestFolder t)
    {
        static JsonArray List(string[] a) => new([.. a.Select(s => (JsonNode)s)]);
        var path = t["spec-" + Guid.NewGuid().ToString("N")[..6] + ".json"];
        File.WriteAllText(path, new JsonObject
        {
            ["claude"] = Claude, ["profiles"] = List(Profiles), ["args"] = List(Args), ["prompt"] = Prompt, ["session"] = Session, ["group"] = Group, ["passOn"] = PassOn,
            ["linger"] = Linger, ["tokens"] = List(Tokens),
        }.ToJsonString());
        return path;
    }

    public static Spec Load(string path)
    {
        var o = JsonNode.Parse(File.ReadAllText(path))!;
        string[] List(string key) => [.. o[key]!.AsArray().Select(n => (string)n!)];
        return new Spec
        {
            Claude = (string)o["claude"]!, Profiles = List("profiles"), Args = List("args"), Prompt = (string?)o["prompt"], Session = (string?)o["session"],
            Group = (bool)o["group"]!, PassOn = (bool)o["passOn"]!, Linger = (double)o["linger"]!, Tokens = List("tokens"),
        };
    }

    /// <summary>The environment of launch <paramref name="n"/>, counted from 1.</summary>
    public Dictionary<string, string> Environ(int n)
    {
        var e = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry v in Environment.GetEnvironmentVariables()) e[(string)v.Key] = (string)v.Value!;
        e.Remove("CLAUDE_CONFIG_DIR");
        var profile = Profiles[Math.Min(n, Profiles.Length) - 1];
        if (profile != "") e["CLAUDE_CONFIG_DIR"] = profile;
        if (Tokens.Length > 0)
        {
            var token = Tokens[Math.Min(n, Tokens.Length) - 1];
            e.Remove("ANTHROPIC_AUTH_TOKEN");
            e.Remove("CLAUDE_CODE_OAUTH_TOKEN");
            e[token.StartsWith("fake-oauth", StringComparison.Ordinal) ? "CLAUDE_CODE_OAUTH_TOKEN" : "ANTHROPIC_AUTH_TOKEN"] = token;
        }
        e["BENCH_LAUNCH"] = n.ToString();
        return e;
    }
}
