using System.Diagnostics;
using System.Text.Json.Nodes;
using SessionHopper.FakeApi;

namespace SessionHopper.Tests.Bench;

/// <summary>
/// One test's world under the temp folder: a user folder, profiles, a project, the fake API, and a job that holds every process of the test.
/// Its name has a space, as many real user folders have. Disposing it ends the processes and removes it.
/// </summary>
internal sealed class TestFolder : IDisposable
{
    public const string Marker = "ash-test-folder";

    /// <summary>The real program, or null: then the tests that need it are skipped.</summary>
    public static readonly string? Claude = new[]
    {
        Environment.GetEnvironmentVariable("ASH_BENCH_CLAUDE"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "claude.exe"),
    }.FirstOrDefault(File.Exists);

    public static string Self => Environment.ProcessPath!;
    public static string FakeClaude => Path.Combine(AppContext.BaseDirectory, "fakeclaude", "claude.exe");

    private readonly List<IDisposable> owned = [];

    public string Root { get; }
    public string Home => Path.Combine(Root, "home");
    public string DefaultProfile => Path.Combine(Home, ".claude");
    public string Work => Path.Combine(Root, "work");
    public Server Api { get; } = new();
    public nint Job { get; } = Win32.Job();

    /// <summary>The <c>sessionhopper.exe</c> of this test, where it needs one in a place of its own.</summary>
    public string Program { get; set; } = Engine.Built;

    /// <param name="mark">Stands in the names of all its folders: characters that some program may stumble over.</param>
    public TestFolder(string mark = "")
    {
        Root = Path.Combine(Path.GetTempPath(), $"ash bench {mark}{Guid.NewGuid().ToString("N")[..8]}");
        foreach (var d in new[] { Work, Path.Combine(Root, "tmp"), Path.Combine(Home, "AppData", "Roaming"), Path.Combine(Home, "AppData", "Local") }) Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(Root, Marker), "");
        // A repository of its own: otherwise Claude Code looks for project files in every folder above, up to the real user's.
        foreach (var d in new[] { "objects", "refs" }) Directory.CreateDirectory(Path.Combine(Work, ".git", d));
        File.WriteAllText(Path.Combine(Work, ".git", "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(Work, ".git", "config"), "[core]\n\trepositoryformatversion = 0\n\tbare = false\n");
        Prepare(DefaultProfile, Path.Combine(Home, ".claude.json"));
        Directory.CreateDirectory(Path.Combine(DefaultProfile, "projects"));
    }

    public string this[string name] => Path.Combine(Root, name);

    /// <summary>Another profile. Its conversations are the default profile's, through a junction, unless <paramref name="shared"/> is false.</summary>
    public string Profile(string name, bool shared = true)
    {
        var dir = Path.Combine(Home, ".claude-" + name);
        Prepare(dir, Path.Combine(dir, ".claude.json"));
        if (shared) Link(Path.Combine(dir, "projects"), Path.Combine(DefaultProfile, "projects"));
        return dir;
    }

    private void Prepare(string dir, string state)
    {
        Directory.CreateDirectory(dir);
        var real = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).Replace('\\', '/');
        File.WriteAllText(Path.Combine(dir, "settings.json"), new JsonObject
        {
            ["disableDeepLinkRegistration"] = "disable",
            ["permissions"] = new JsonObject { ["allow"] = new JsonArray("Bash", "Bash(*)") },
            // It asks the model before every command, and offers itself in a dialog.
            ["disableAutoMode"] = "disable",
            ["claudeMdExcludes"] = new JsonArray(real + "/CLAUDE.md", real + "/CLAUDE.local.md", real + "/.claude/**"),
        }.ToJsonString());
        File.WriteAllText(state, new JsonObject
        {
            ["hasCompletedOnboarding"] = true, ["theme"] = "dark", ["numStartups"] = 5,
            ["projects"] = new JsonObject
            {
                [Work.Replace('\\', '/')] = new JsonObject { ["hasTrustDialogAccepted"] = true, ["hasCompletedProjectOnboarding"] = true },
            },
        }.ToJsonString());
    }

    /// <summary>A junction. Made by cmd's own command: the engine's code for it is what gets tested.</summary>
    public static void Link(string link, string target)
    {
        using var p = Process.Start(new ProcessStartInfo("cmd.exe") { ArgumentList = { "/d", "/c", "mklink", "/J", link, target }, RedirectStandardOutput = true, CreateNoWindow = true })!;
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new IOException("no junction at " + link);
    }

    public Dictionary<string, string> Environ(string? profile = null, string token = "fake-token") => SafeEnvironment.Make(Root, Api.Url, profile, token);

    /// <summary>
    /// The process a journal line speaks of, held on to until the test ends: an id alone may belong to somebody else a moment later, which
    /// did happen here.
    /// </summary>
    public NativeProcess Hold(JsonNode line)
    {
        var p = Win32.Hold((int)line["pid"]!) ?? throw new InvalidOperationException("already gone: " + line.ToJsonString());
        Owns(p);
        return p;
    }

    public void Owns(IDisposable d) { lock (owned) owned.Add(d); }

    public List<JsonObject> Read(string journal) => Journal.Read(this[journal]);

    /// <summary>The lines of <paramref name="journal"/> about <paramref name="what"/>.</summary>
    public List<JsonObject> Read(string journal, string what) => [.. Read(journal).Where(o => (string?)o["what"] == what)];

    /// <summary>Every process of this test that still runs: also those whose parent is gone, and those that left our own console.</summary>
    public (int Pid, string Name, int Parent)[] Running() =>
        [.. Win32.PidsIn(Job).Select(p => { var f = Win32.Facts(p); return (p, f.Name, f.Parent); }).Where(p => p.Name != "")];

    /// <summary>
    /// Waits for <paramref name="done"/>. Not in time: fails with what the test could see, since nobody was watching the screen.
    /// </summary>
    public void Until(string what, Func<bool> done, double seconds = 25, PseudoConsole? console = null)
    {
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            if (clock.Elapsed.TotalSeconds > Patience.Of(seconds))
                Assert.Fail($"after {Patience.Of(seconds)} s still waiting for: {what}\n{Report()}{(console == null ? "" : "\n--- screen\n" + console.Text)}");
            Thread.Sleep(40);
        }
    }

    public string Report()
    {
        var parts = new[] { "super.log", "bench-hooks.log", "tools.log" }.Where(f => File.Exists(this[f]))
            .Select(f => $"--- {f}\n{string.Join('\n', Read(f).Select(o => { o.Remove("input"); return o.ToJsonString(); }).TakeLast(25))}");
        return string.Join('\n', parts) + "\n--- api\n" + string.Join('\n', Api.Requests.TakeLast(12).Select(r => $"{r.At:HH:mm:ss.fff} {r.Method} {r.Path} {r.Messages} {r.Main}"))
            + "\n--- running\n" + string.Join('\n', Running().Select(p => $"{p.Pid} {p.Name} parent {p.Parent}"));
    }

    /// <summary>A fact worth keeping, not only a pass: shown with the test, and collected in the file ASH_BENCH_NOTES names.</summary>
    public static void Note(string text)
    {
        var test = TestContext.Current.TestMethod?.MethodName ?? "";
        TestContext.Current.TestOutputHelper?.WriteLine(text);
        if (Environment.GetEnvironmentVariable("ASH_BENCH_NOTES") is { Length: > 0 } file)
            Win32.Append(file, System.Text.Encoding.UTF8.GetBytes($"{test}: {text}\n"));
    }

    public void Dispose()
    {
        lock (owned) foreach (var d in owned) d.Dispose();
        Win32.TerminateJobObject(Job, 1);
        Win32.CloseHandle(Job);
        Api.Dispose();
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try { TestFolders.Remove(Root); return; }
            // A program that was just ended gives its files back a moment later.
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && clock.Elapsed.TotalSeconds < 10) { Thread.Sleep(100); }
        }
    }
}

/// <summary>A test that needs Windows.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute([System.Runtime.CompilerServices.CallerFilePath] string? file = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = -1) : base(file, line)
    {
        if (!OperatingSystem.IsWindows()) Skip = "Windows only";
    }
}

/// <summary>A test that needs the real <c>claude.exe</c>. It talks to the fake API only.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class ClaudeFactAttribute : FactAttribute
{
    public ClaudeFactAttribute([System.Runtime.CompilerServices.CallerFilePath] string? file = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = -1) : base(file, line)
    {
        if (!OperatingSystem.IsWindows()) Skip = "Windows only";
        else if (TestFolder.Claude == null) Skip = "no claude.exe on this computer";
    }
}
