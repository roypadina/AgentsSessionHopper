using System.Text.Json.Nodes;
using SessionHopper.Tests.Bench;

namespace SessionHopper.Tests;

/// <summary>
/// Whole sessions with the fake Claude Code, which plays a scenario (the steps are in <c>FakeClaude/Program.cs</c>). The names of the tests are
/// those of the Mac's suite: same steps, same files, same texts. The default profile is <c>default</c>, the others share its conversations.
/// </summary>
internal sealed class Stage : IDisposable
{
    /// <summary>A first launch that is idle after one turn.</summary>
    public const string Idle = "launch 1\nboot\nprompt go\nstop\nmark idle\n";
    /// <summary>A first launch in the middle of a turn.</summary>
    public const string Mid = "launch 1\nboot\nprompt go\ntx tool_use\nmark mid\n";
    /// <summary>A second launch that comes up.</summary>
    public const string Second = "launch 2\nboot\nmark l2\n";

    public TestFolder T { get; }
    public HopperEnvironment Env { get; }

    /// <param name="more">Names of profiles beside <c>default</c> and <c>two</c>.</param>
    public Stage(string scenario, Action<HopperConfig>? change = null, string[]? more = null, string mark = "")
    {
        T = new TestFolder(mark);
        Env = Engine.Prepare(T, c =>
        {
            foreach (var name in more ?? []) c.Profiles.Add(new Profile(name, T.Profile(name), true));
            change?.Invoke(c);
        });
        Write("scenario", scenario);
    }

    public Engine Start(string[]? args = null, params (string, string)[] more) =>
        new(T, TestFolder.FakeClaude, args ?? [], [("SESSIONHOPPER_KILL_GRACE", "3"), ("SESSIONHOPPER_POLL", "0.05"), .. more]);

    public void Write(string name, string text = "") => File.WriteAllText(T[name], text);
    /// <summary>Also while the fake program writes to it.</summary>
    public string? Read(string name)
    {
        if (!File.Exists(T[name])) return null;
        using var file = new StreamReader(new FileStream(T[name], FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return file.ReadToEnd();
    }
    public void Limits(string profile, double five, double resets = 4102444800) =>
        LimitStore.Write(new ProfileLimits(new LimitWindow(five, resets), null, 0), profile, Env.Paths);

    /// <summary>Whole seconds from now on, as a limit resets.</summary>
    public static double In(int seconds) => Math.Floor(FileIO.Now()) + seconds;

    public void Marked(Engine e, string name, double seconds = 30) => e.Until("the mark " + name, () => File.Exists(T[name]) || Read("sync-lost") != null && Lost(), seconds);
    private bool Lost() => throw new InvalidOperationException("the scenario stopped: " + Read("sync-lost"));

    private static string S8(Engine e) => e.Id[..8];
    public int Launches(Engine e) => Directory.GetFiles(T.Root, $"argv-{S8(e)}-*").Count(f => !f.EndsWith(".new", StringComparison.Ordinal));
    public void Launched(Engine e, int n) => e.Until("launch " + n, () => Launches(e) >= n);
    public string[] Argv(Engine e, int n) => Read($"argv-{S8(e)}-{n}")!.Split('\0')[..^1];
    public Dictionary<string, string> Vars(Engine e, int n) =>
        Read($"env-{S8(e)}-{n}")!.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('=', 2)).ToDictionary(v => v[0], v => v[1]);
    public string Profile(Engine e, int n) => Vars(e, n)["SESSIONHOPPER_PROFILE"];
    public string[] Hooks(Engine e, int n) =>
        [.. (Read("hooks.log") ?? "").Split('\n').Where(l => l.StartsWith($"{S8(e)} {n} ", StringComparison.Ordinal)).Select(l => l.Split(' ', 3)[2])];
    public string[] Said(Engine e, int n, string hook) =>
        [.. Directory.GetFiles(T["hook-out.d"]).Where(f => Path.GetFileName(f).StartsWith($"{S8(e)}-{n}-", StringComparison.Ordinal) && f.Contains($"-{hook}-")).Order(StringComparer.Ordinal).Select(f => Read(Path.GetRelativePath(T.Root, f))!)];

    /// <summary>What there is of the session in the state folder, by ending.</summary>
    public static HashSet<string> Files(Engine e) => [.. e.Left().Select(f => f[(e.Id.Length + 1)..])];

    /// <summary>Time in which something must not happen.</summary>
    public static void Quiet(double seconds = 2) => Thread.Sleep(TimeSpan.FromSeconds(seconds));

    private string OwedOf(Engine e, int n)
    {
        var args = Argv(e, n);
        var at = Array.IndexOf(args, "--resume");
        Assert.True(at >= 0, string.Join(' ', args));
        Assert.Equal(e.Id, args[at + 1]);
        return args[^1].StartsWith("[sessionhopper] ", StringComparison.Ordinal) ? args[^1] : "";
    }

    /// <summary>Launch <paramref name="n"/> resumes and asks nothing of Claude Code.</summary>
    public void Silent(Engine e, int n, string profile)
    {
        Launched(e, n);
        Assert.Equal("", OwedOf(e, n));
        Assert.Equal(profile, Profile(e, n));
        Assert.Null(Read($"submitted-{S8(e)}-{n}"));
    }

    /// <summary>Launch <paramref name="n"/> resumes with a prompt that says <paramref name="why"/>, and its turn began.</summary>
    public void Resumed(Engine e, int n, string profile, string why)
    {
        e.Until("the turn of launch " + n, () => Read($"submitted-{S8(e)}-{n}") != null);
        var prompt = OwedOf(e, n);
        Assert.Contains(why, prompt);
        Assert.DoesNotContain("{", prompt);
        Assert.Equal(profile, Profile(e, n));
        Assert.Empty(e.Events("stalled"));
    }

    public const string Cut = "restarted Claude Code in the middle of your work", Limit = "stopped on a usage limit";

    /// <summary>The user leaves with Ctrl-C twice: the code is Claude Code's own, and nothing of the session stays behind.</summary>
    public void End(Engine e, int code = 0)
    {
        // Asked for now: its record is gone afterwards.
        _ = e.Id;
        var ended = e.Quit();
        Assert.True(ended == code, $"it ended with {ended}\n{e.Console.Seen}");
        Assert.Empty(e.Left());
        NoHookFailed();
    }

    /// <summary>Git Bash started many times at once warns of its own temp folder now and then; that is not ours.</summary>
    public void NoHookFailed() =>
        Assert.DoesNotContain((Read("hook-err") ?? "").Split('\n'), l => l != "" && !l.Contains("bash.exe: warning", StringComparison.Ordinal));

    /// <summary>The window showed this. What a program wrote last can arrive after the program itself is gone.</summary>
    public static void Shown(PseudoConsole console, string text)
    {
        for (var end = Environment.TickCount64 + 5000; Environment.TickCount64 < end && !console.Seen.Contains(text, StringComparison.Ordinal);) Thread.Sleep(40);
        Assert.Contains(text, console.Seen);
    }

    public JsonObject Status(Engine e, bool any = false)
    {
        var (code, text) = e.Run("status", "--json");
        Assert.Equal(0, code);
        return JsonNode.Parse(text)!["sessions"]!.AsArray().OfType<JsonObject>().First(s => any || (string?)s["record"]!["session"] == e.Id);
    }

    public void Dispose() => T.Dispose();
}
