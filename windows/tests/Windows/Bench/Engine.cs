using System.Text.Json.Nodes;

namespace SessionHopper.Tests.Bench;

/// <summary>
/// A session under the real <c>sessionhopper.exe</c>, in a window nobody sees. Two profiles, <c>default</c> (its config folder variable is not
/// set) and <c>two</c>, each with a fake subscription of its own. The user's own hooks write down what they are told.
/// </summary>
internal sealed class Engine
{
    public const string TokenOne = "fake-oauth-one", TokenTwo = "fake-oauth-two";
    public static string Built => Path.Combine(AppContext.BaseDirectory, "engine", "sessionhopper.exe");

    private readonly TestFolder t;
    private readonly Dictionary<string, string> vars;
    private readonly HashSet<string> before;
    private string? id;

    public HopperEnvironment Env { get; }
    public PseudoConsole Console { get; }

    /// <param name="args">What the user types behind <c>sessionhopper</c>.</param>
    public Engine(TestFolder t, string claude, string[] args, params (string, string)[] more)
    {
        this.t = t;
        (Env, vars) = Settings(t, claude, more);
        before = [.. Sessions.Live(Env.Paths).Select(s => s.Id)];
        Console = new PseudoConsole(t, t.Program, args, vars);
    }

    /// <summary>Everything is named: the system's own answer for the state folder would be the real user's.</summary>
    internal static (HopperEnvironment, Dictionary<string, string>) Settings(TestFolder t, string claude, (string, string)[] more)
    {
        var vars = t.Environ();
        vars.Remove("ANTHROPIC_AUTH_TOKEN");
        vars["SESSIONHOPPER_HOME"] = t.Home;
        vars["SESSIONHOPPER_STATE_DIR"] = t["state"];
        vars["SESSIONHOPPER_CLAUDE_BIN"] = claude;
        vars["FAKE_CLAUDE_DIR"] = t.Root;
        foreach (var (key, value) in more) vars[key] = value;
        return (new HopperEnvironment(t.Home, t["state"], t.Program, claude, vars: vars), vars);
    }

    /// <summary>The two profiles, before the first start. <paramref name="stop"/>: arguments of one more Stop hook of the user (<c>bench …</c>).</summary>
    public static HopperEnvironment Prepare(TestFolder t, Action<HopperConfig>? change = null, params string[] stop)
    {
        var (env, _) = Settings(t, "claude", []);
        var config = new HopperConfig { Profiles = [new Profile("default", t.DefaultProfile, false), new Profile("two", t.Profile("two"), true)] };
        change?.Invoke(config);
        config.Save(env.Paths);
        Gateway.StoreKey(TokenOne, config.Profiles[0], env);
        Gateway.StoreKey(TokenTwo, config.Profiles[1], env);
        foreach (var profile in config.Profiles)
        {
            var file = Path.Combine(profile.Dir, "settings.json");
            var settings = (JsonObject)JsonNode.Parse(File.ReadAllText(file))!;
            var hooks = new JsonObject();
            JsonObject Hook(params string[] args) => new() { ["type"] = "command", ["command"] = TestFolder.Self, ["args"] = new JsonArray([.. args.Prepend("bench").Select(a => (JsonNode)a)]) };
            foreach (var e in new[] { "SessionStart", "UserPromptSubmit", "Stop", "StopFailure", "SessionEnd" })
            {
                var list = new JsonArray(Hook("hook"));
                if (e == "Stop" && stop.Length > 0) list.Add((JsonNode)Hook(stop));
                hooks[e] = new JsonArray(new JsonObject { ["hooks"] = list });
            }
            settings["hooks"] = hooks;
            File.WriteAllText(file, settings.ToJsonString());
        }
        return env;
    }

    /// <summary>The session this engine runs. Known once Claude Code was started, or once it is parked.</summary>
    public string Id
    {
        get
        {
            if (id == null) Until("the session's record", () => (id = Sessions.Live(Env.Paths).FirstOrDefault(s => !before.Contains(s.Id) && s.Record.Pid == Console.Program.Pid)?.Id) != null);
            return id!;
        }
    }

    public SessionFiles Files => Env.Paths.Session(Id);
    public SessionRecord? Record => FileIO.Decode<SessionRecord>(Files.Record);
    public List<HopperEvent> Events(string type) => [.. EventLog.Read(Env.Paths).Where(e => e.Type == type)];
    public int Hooks(string name) => t.Read("bench-hooks.log", name).Count;

    /// <summary>What a session left in the state folder.</summary>
    public string[] Left() => [.. Directory.GetFiles(Env.Paths.SessionsDir, Id + ".*").Select(f => Path.GetFileName(f)!)];

    /// <summary>Another <c>sessionhopper</c>, as an agent or a second window runs it.</summary>
    public (int Code, string Text) Run(params string[] args)
    {
        using var p = new PipedProcess(t.Program, args, vars, t.Work, t.Job);
        p.CloseInput();
        var code = p.Process.Wait(Patience.Of(30)) ?? throw new TimeoutException("sessionhopper " + string.Join(' ', args));
        p.Drained();
        return (code, string.Join('\n', p.Output.Concat(p.Error)));
    }

    public void Switch(params string[] args)
    {
        var (code, text) = Run(["switch", .. args, "--session", Id]);
        Assert.True(code == 0, text);
    }

    public void Until(string what, Func<bool> done, double seconds = 30)
    {
        try { t.Until(what, done, seconds, Console); }
        catch (Xunit.Sdk.XunitException e)
        {
            var log = string.Join('\n', EventLog.Read(Env.Paths).Select(x => $"{x.Ts} {x.Type} {x.From} -> {x.To} {x.Trigger} {x.Detail}"));
            throw new InvalidOperationException($"{e.Message}\n--- events\n{log}\n--- session files\n{string.Join(' ', Directory.Exists(Env.Paths.SessionsDir) ? Directory.GetFiles(Env.Paths.SessionsDir).Select(Path.GetFileName) : [])}\n--- seen\n{(Console.Seen is { Length: > 3000 } s ? s[^3000..] : Console.Seen)}");
        }
    }

    public void UntilHooks(string name, int count, double seconds = 30) => Until($"{count} x {name}", () => Hooks(name) >= count, seconds);

    /// <summary>Claude Code runs on <paramref name="profile"/> and has reported in.</summary>
    public void UntilOn(string profile) => Until($"claude on {profile}", () => Record is { Child: > 0 } r && r.Profile == profile && File.Exists(Files.Started));

    /// <summary>A prompt typed once Claude Code shows its input line.</summary>
    public void Type(string text)
    {
        Thread.Sleep(1200);
        Console.Type(text);
    }

    /// <summary>Ctrl-C twice, as a user ends Claude Code. The exit code of the engine.</summary>
    public int? Quit()
    {
        Thread.Sleep(500);
        Console.Send("\u0003");
        Thread.Sleep(400);
        Console.Send("\u0003");
        Until("the end", () => Console.Program.HasExited, 15);
        return Console.Program.ExitCode;
    }
}
