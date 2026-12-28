using System.Globalization;
using SessionHopper.Tests;

namespace SessionHopper.App.Tests;

/// <summary>A whole app over a folder of its own, removed at the end.</summary>
public sealed class SampleWorld : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("hopper-app-").FullName;

    /// <param name="now">What the app takes for now.</param>
    internal SampleWorld(double now)
    {
        Outside = new FakeOutside { Now = now };
        // A path that is not there: no test ever starts the claude of this computer.
        Env = new HopperEnvironment(Path.Combine(root, "home"), Path.Combine(root, "state"), @"C:\Program Files\AgentsSessionHopper\sessionhopper.exe",
            claudeBin: Path.Combine(root, "no-claude"));
        Directory.CreateDirectory(Env.Home);
        App = new HopperApp(Env, Outside, new FakeUi(), Engine);
    }

    public HopperEnvironment Env { get; }
    public FakeOutside Outside { get; }
    public FakeEngine Engine { get; } = new();
    public HopperApp App { get; }
    public AppModel Model => App.Model;
    public HopperConfig Stored => HopperConfig.Load(Env.Paths);

    public string Home(params string[] parts) => Path.Combine([Env.Home, .. parts]);

    internal void Store(Action<HopperConfig> change)
    {
        var c = Stored;
        change(c);
        c.Save(Env.Paths);
    }

    /// <summary>A live session: this process stands for its supervisor.</summary>
    internal void AddSession(string id, string profile, string folder, bool busy = false, Suggestion? asks = null)
    {
        var files = Env.Paths.Session(id);
        FileIO.Encode(new SessionRecord(id, id, Environment.ProcessId, Environment.ProcessId, profile, folder, id), files.Record);
        if (busy) FileIO.Touch(files.Busy);
        if (asks is not null) FileIO.Encode(asks, files.Suggest);
    }

    internal void SetLimits(string profile, double? five, double? week = null, double fiveResets = 7200, double weekResets = 300_000, double age = 60)
    {
        var now = Outside.Now;
        LimitStore.Write(new ProfileLimits(five is double f ? new LimitWindow(f, now + fiveResets) : null, week is double w ? new LimitWindow(w, now + weekResets) : null, now - age),
            profile, Env.Paths);
    }

    public void Dispose()
    {
        App.Stop();
        TestFolders.Remove(root);
    }
}

/// <summary>
/// Made-up data for the tests and the pictures of every screen: the same as in <c>Tests/ScreenshotTests</c>, so that a picture stands beside the
/// Mac's. No real names, addresses or folders.
/// </summary>
public static class Samples
{
    /// <summary>A Friday morning at ten, wherever the test runs: times in texts are always the same.</summary>
    public static double Morning => new DateTimeOffset(new DateTime(2027, 1, 15, 10, 0, 0, DateTimeKind.Local)).ToUnixTimeSeconds();

    /// <summary>Nothing set up yet.</summary>
    public static SampleWorld Empty(double? now = null)
    {
        var world = new SampleWorld(now ?? Morning);
        world.Model.Refresh();
        return world;
    }

    /// <summary>Three Claude profiles and an API key, three live sessions of which two ask the same thing, four hand-offs, warm-up on.</summary>
    public static SampleWorld World(double? at = null)
    {
        var now = at ?? Morning;
        var world = new SampleWorld(now);
        foreach (var (dir, email) in new[] { (".claude", "me@example.com"), (".claude-work", "me@work.example.com"), (".claude-spare", null) })
        {
            Directory.CreateDirectory(world.Home(dir));
            if (email is not null) FileIO.Write("{\"oauthAccount\":{\"emailAddress\":\"" + email + "\"}}", world.Home(dir, ".claude.json"));
        }
        var paths = world.Env.Paths;
        new HopperConfig
        {
            Profiles =
            [
                new("personal", world.Home(".claude"), exportConfigDir: false, label: "Personal"),
                new("work", world.Home(".claude-work"), exportConfigDir: true),
                new("spare", world.Home(".claude-spare"), exportConfigDir: true, priority: 2) { ExtraUsage = true, Warmup = new WarmupSettings { Enabled = false } },
                new("openrouter", world.Home(".claude"), exportConfigDir: false, kind: Gateway.OpenRouter),
            ],
            // Warm-up on by default with a time until it has learned; spare turned off on its own.
            Warmup = new WarmupSettings { Enabled = true, Time = "07:00" },
        }.Save(paths);
        world.SetLimits("personal", 42, 61, age: 180);
        world.SetLimits("work", 88, 30, fiveResets: 5400, weekResets: 400_000);
        // Two sessions on work ask the same thing: one card.
        var ask = new Suggestion("work", "personal", 88, "threshold");
        world.AddSession(App, "work", world.Home("Code", "app"), busy: true, ask);
        world.AddSession(Site, "personal", world.Home("Code", "site"));
        world.AddSession(Api, "work", world.Home("Code", "api"), asks: ask);
        var ts = DateTimeOffset.UnixEpoch.AddSeconds(now - 3600).ToLocalTime().ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
        EventLog.Append(new HopperEvent("limit", "9", world.Home("Code", "api"), "spare", trigger: "limit", source: "hook", ts: ts), paths);
        EventLog.Append(new HopperEvent("switch", "9", world.Home("Code", "api"), "spare", "personal", "confirm", "menu", ts: ts), paths);
        EventLog.Append(new HopperEvent("suggest", "1", world.Home("Code", "app"), "work", "personal", "threshold", "engine", ts: ts), paths);
        EventLog.Append(new HopperEvent("park", "7", world.Home("Code", "docs"), "work", trigger: "park", source: "engine", ts: ts), paths);
        world.Model.Refresh();
        return world;
    }

    /// <summary>The ids of the three sessions, by their folder.</summary>
    public const string App = "1a2b3c4d-0000-0000-0000-000000000001", Site = "5e6f7a8b-0000-0000-0000-000000000002", Api = "3c4d5e6f-0000-0000-0000-000000000003";

    /// <summary>What a kind of alert most often looks like, as in the settings' "Preview".</summary>
    public static PopupItem Popup(AlertKind kind) => Popups.Sample(kind, Morning);

    /// <summary>Every case there is, and the longest texts, to look at in every shape.</summary>
    public static IReadOnlyList<(string Name, PopupItem Item)> AllPopups()
    {
        static string Same(string path) => path;
        PopupItem Test(string title) => Popups.Item(new AlertRecord("test", "*", title, "Alerts reach you here."), null, Morning);
        var folders = Enumerable.Range(1, 8).Select(i => $"~/Code/customer-integrations/service-{i}-with-a-long-name").ToArray();
        return
        [
            ("switch", Popup(AlertKind.Switched)),
            ("warmup", Popup(AlertKind.Warmup)),
            ("test", Test("AgentsSessionHopper test alert")),
            ("paid", Popup(AlertKind.Paid)),
            ("long", Test("Quarterly planning sync with the whole customer integrations team")),
            ("usage-warning", Popups.Item(Popups.SampleRecord(AlertKind.UsageWarning), 88, Morning)),
            ("ask-warning", Popup(AlertKind.UsageWarning)),
            ("ask-critical", Popup(AlertKind.UsageCritical)),
            ("ask-login", Popups.Item(Popups.SampleGroup(percent: 61, reason: "login"), Popups.SampleConfig, Same, Morning, Popups.SampleUsage(61, Morning))),
            ("ask-no-room", Popup(AlertKind.NoRoom)),
            ("worst", Popups.Item(Popups.SampleGroup("Engineering team account", "Personal backup account", 99, "limit",
                "Claude Code stopped: the weekly limit for Opus models was reached on this account", folders), new HopperConfig(), Same, Morning, _ => (99, null))),
        ];
    }

    /// <summary>A pop-up on its own, open or in its small form.</summary>
    public static SinglePopup Single(AlertKind kind, AlertStyle style, bool open = true) => new("sample", style, Popup(kind).Content, open);

    /// <summary>Several pop-ups as one card, the first closed row clicked open: three of them are the picture <c>popup-group.png</c>.</summary>
    public static GroupPopup Group(int count, bool clickFirst = true)
    {
        AlertKind[] kinds = [AlertKind.Switched, AlertKind.UsageWarning, AlertKind.NoRoom, AlertKind.Paid, AlertKind.Warmup, AlertKind.UsageCritical];
        var rows = Enumerable.Range(0, count).Select(i => Popup(kinds[i % kinds.Length])).Select((p, i) => new PopupBlockRow($"r{i}", p.Content, p.PinnedOpen)).Reverse().ToList();
        var state = new PopupBlockState();
        if (clickFirst && rows.Find(r => !r.Urgent) is { } first) state.Toggle(first);
        var shown = PopupBlockLayout.Shown(rows.ConvertAll(r => r.Content), 10_000);
        return new(PopupQueue.TitleOf(count), new(rows.Take(shown).Select(r => new GroupRow(r.Id, r.Content, state.IsOpen(r), true))), count - shown,
            PopupBlockLayout.Height(rows.ConvertAll(r => (r.Content, state.IsOpen(r))), shown));
    }

    /// <summary>What the wrapper would change on a PC, for the setup's third step.</summary>
    public static ShellPlan Shell(bool on = false) => new(on,
        on ? [] :
        [
            @"Makes C:\Program Files\AgentsSessionHopper\shim\claude.exe. It is AgentsSessionHopper itself under the name claude.",
            @"Puts the folder C:\Program Files\AgentsSessionHopper\shim first in your own PATH. The PATH of the whole PC stays as it is.",
        ],
        [
            new("Command Prompt", on ? "AgentsSessionHopper" : @"C:\Users\me\.local\bin\claude.exe", "AgentsSessionHopper", true,
                on ? "Command Prompt: claude starts AgentsSessionHopper." : @"Command Prompt: claude starts C:\Users\me\.local\bin\claude.exe now and AgentsSessionHopper afterwards."),
        ],
        on ? [] : ["Terminals you open afterwards see the change. Open ones and running sessions stay as they are.", "Turning it off puts all of this back exactly as it was before."]);
}
