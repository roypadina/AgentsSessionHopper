using System.Collections.Concurrent;

namespace SessionHopper.App.Tests;

/// <summary>Looking at the state folder, what runs by itself, and how the work and its answers cross threads.</summary>
public sealed class AppModelTests
{
    [Fact]
    public void TestALookWithoutNewsTellsNothing()
    {
        using var w = Samples.World();
        var told = 0;
        w.Model.PropertyChanged += (_, _) => told++;
        w.Outside.Now += 2;
        w.Model.Refresh();
        Assert.Equal(0, told);
        w.SetLimits("work", 89);
        w.Model.Refresh();
        Assert.Equal(1, told);
        w.Outside.Now += 60;  // times are shown in minutes
        w.Model.Refresh();
        Assert.Equal(2, told);
    }

    /// <summary>What a passing second changes without any file: a pause that ends, a window that resets.</summary>
    [Fact]
    public void TestTheEndOfAPauseIsNews()
    {
        using var w = Samples.World();
        w.Store(c => c.Profile("spare")!.PausedUntil = w.Outside.Now + 10);
        w.Model.Refresh();
        Assert.Equal(Severity.Paused, w.Model.SeverityOf("spare"));
        var told = 0;
        w.Model.PropertyChanged += (_, _) => told++;
        w.Outside.Now += 11;
        w.Model.Refresh();
        Assert.Equal((1, Severity.Unknown), (told, w.Model.SeverityOf("spare")));
    }

    [Fact]
    public void TestAfterTheStartItLooksByItself()
    {
        using var w = Samples.World();
        w.App.Start();
        Assert.Contains("show Welcome", w.Outside.Did);
        // Warm-up is on, so its tick comes first and the stale refresh leaves it alone until the next round.
        Assert.Equal(["tick"], w.Engine.Calls);
        w.SetLimits("work", 91);
        w.Outside.Advance(2);
        Assert.Equal(91, w.Model.Snapshot.Percent("work"));
        w.Outside.Advance(60);
        Assert.Equal(["tick", "tick"], w.Engine.Calls);
        w.Engine.Calls.Clear();
        w.Outside.Advance(600);
        Assert.Equal(10, w.Engine.Calls.Count(c => c == "tick"));
        w.App.Stop();
        Assert.Equal(0, w.Outside.Timers);
    }

    [Fact]
    public void TestAChangedFileShowsWithinASecond()
    {
        using var w = Samples.World();
        w.App.Start();
        var watch = Assert.Single(w.Outside.Watches);
        w.SetLimits("work", 91);
        for (var i = 0; i < 5; i++) watch.Changed();
        w.Outside.Advance(0.3);
        Assert.Equal(91, w.Model.Snapshot.Percent("work"));
    }

    [Fact]
    public void TestAWatcherThatDiesIsStartedAgain()
    {
        using var w = Samples.World();
        w.App.Start();
        w.Outside.WatchFails = true;
        w.Outside.Watches[0].Died();
        w.Outside.Advance(2);
        Assert.Single(w.Outside.Watches);
        w.Outside.WatchFails = false;
        w.Outside.Advance(10);
        Assert.Equal(2, w.Outside.Watches.Count);
        w.Outside.Tell(SystemMoment.Wake);
        Assert.Equal(3, w.Outside.Watches.Count);
    }

    /// <summary>The real watcher: a change in a folder below, and none for a lock.</summary>
    [Fact]
    public async Task TestFolderWatchTells()
    {
        var root = Directory.CreateTempSubdirectory("hopper-watch-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "sessions"));
            var changed = new TaskCompletionSource();
            using (((IOutside)new FakeOutsideWithRealWatch()).Watch(root, () => changed.TrySetResult(), () => { }))
            {
                FileIO.Write("{}", Path.Combine(root, "sessions", "a.json"));
                await changed.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
            }
        }
        finally { SessionHopper.Tests.TestFolders.Remove(root); }
    }

    private sealed class FakeOutsideWithRealWatch : IOutside
    {
        event Action<SystemMoment>? IOutside.Happened { add { } remove { } }
        event Action? IOutside.ShortcutPressed { add { } remove { } }
        public void KeepAwake(bool on) { }
        public SignInStart SignInStart => SignInStart.Off;
        public void SetSignInStart(bool on) { }
        public void OpenSignInSettings() { }
        public bool SetShortcut(string shortcut) => true;
        public void OpenLink(string url) { }
        public void ShowFile(string path) { }
        public void Copy(string text) { }
        public void Show(AppWindow window) { }
        public void TogglePanel() { }
        public void Quit() { }
        public void PlayAlert() { }
        public void Announce(string text) { }
        public double? ScreenRoom => 1000;
    }

    /// <summary>With real threads: the work is off the windows' thread, what it tells comes on it, and changes of one file never cross.</summary>
    [Fact]
    public async Task TestWorkIsOffTheWindowsThreadAndItsNewsOnIt()
    {
        var root = Directory.CreateTempSubdirectory("hopper-threads-").FullName;
        using var ui = new RealUi();
        try
        {
            var env = new HopperEnvironment(Path.Combine(root, "home"), Path.Combine(root, "state"), "/none/sessionhopper", claudeBin: Path.Combine(root, "no-claude"));
            Directory.CreateDirectory(env.Home);
            var engine = new FakeEngine();
            var app = await ui.Run(() => new HopperApp(env, new FakeOutsideWithRealWatch(), ui, engine));
            var wrong = 0;
            app.Model.PropertyChanged += (_, _) => { if (!ui.IsHere) Interlocked.Increment(ref wrong); };
            app.Panel.PropertyChanged += (_, _) => { if (!ui.IsHere) Interlocked.Increment(ref wrong); };
            await ui.Run(() => { app.Start(); return 0; });

            var changes = await ui.Run(() => Enumerable.Range(0, 40).Select(i => i % 2 == 0
                ? app.Model.Update(c => c.GuardIdleMinutes = 2 + i) : app.Model.Update(c => c.Profiles.Add(new Profile($"p{i}", "/x", true)))).ToArray());
            Assert.All(await Task.WhenAll(changes), o => Assert.True(o.Worked, o.Problem));
            var stored = HopperConfig.Load(env.Paths);
            Assert.Equal((40, 20), (stored.GuardIdleMinutes, stored.Profiles.Count));
            await ui.Run(() => { app.Model.CheckLogins(); return 0; });

            // From another program: the watcher finds it, well before anybody would press something.
            new HopperConfig { SuggestThreshold = 77 }.Save(env.Paths);
            for (var i = 0; i < 200 && await ui.Run(() => app.Model.Config.SuggestThreshold) != 77; i++) await Task.Delay(50, TestContext.Current.CancellationToken);
            Assert.Equal(77, await ui.Run(() => app.Model.Config.SuggestThreshold));
            await ui.Run(() => { app.Stop(); return 0; });
            Assert.Equal(0, wrong);
        }
        finally { SessionHopper.Tests.TestFolders.Remove(root); }
    }

    private sealed class SlowShare : Engine
    {
        internal readonly ManualResetEventSlim Began = new(), GoOn = new();
        internal bool Finished { get; private set; }

        public override List<string> Share(Profile profile, Profile first, bool dryRun)
        {
            Began.Set();
            GoOn.Wait(TimeSpan.FromSeconds(20));
            Finished = true;
            return [];
        }
    }

    /// <summary>With real threads: the end waits for a share that copies and for the changes in the queue, and starts nothing new.</summary>
    [Fact]
    public async Task TestTheEndWaitsForWhatRuns()
    {
        var root = Directory.CreateTempSubdirectory("hopper-end-").FullName;
        using var ui = new RealUi();
        try
        {
            var env = new HopperEnvironment(Path.Combine(root, "home"), Path.Combine(root, "state"), "/none/sessionhopper", claudeBin: Path.Combine(root, "no-claude"));
            Directory.CreateDirectory(env.Home);
            new HopperConfig { Profiles = [new("one", "/one", true), new("two", "/two", true)] }.Save(env.Paths);
            var engine = new SlowShare();
            var app = await ui.Run(() => new HopperApp(env, new FakeOutsideWithRealWatch(), ui, engine));
            await await ui.Run(() => app.Model.Update(c => c.GuardIdleMinutes = 5));
            var late = await ui.Run(() =>
            {
                _ = app.Setup.ShareRows[0].Share.Run();
                for (var i = 0; i < 20; i++) app.Model.Update(c => c.GuardIdleMinutes++);
                app.Stop();
                app.Model.Refresh();
                return app.Model.Update(c => c.GuardIdleMinutes = 99);
            });
            Assert.Equal("AgentsSessionHopper is closing.", (await late).Problem);
            Assert.True(engine.Began.Wait(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken));
            Assert.False(app.WaitForWork(TimeSpan.FromMilliseconds(100)));
            engine.GoOn.Set();
            Assert.True(app.WaitForWork(TimeSpan.FromSeconds(20)));
            Assert.True(engine.Finished);
            Assert.Equal(25, HopperConfig.Load(env.Paths).GuardIdleMinutes);
        }
        finally { SessionHopper.Tests.TestFolders.Remove(root); }
    }

    private sealed class RealUi : IUiThread, IDisposable
    {
        private readonly BlockingCollection<Action> posted = [];
        private readonly Thread thread;

        internal RealUi()
        {
            thread = new Thread(() => { foreach (var action in posted.GetConsumingEnumerable()) action(); }) { IsBackground = true };
            thread.Start();
        }

        internal bool IsHere => Thread.CurrentThread == thread;
        public void Post(Action action) { if (!posted.IsAddingCompleted) posted.Add(action); }

        internal Task<T> Run<T>(Func<T> job)
        {
            var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            posted.Add(() => { try { done.SetResult(job()); } catch (Exception e) { done.SetException(e); } });
            return done.Task;
        }

        public void Dispose()
        {
            posted.CompleteAdding();
            thread.Join(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public void TestAfterWakingTheCommandRunsOnceAndWarmUpCatchesUp()
    {
        using var w = Samples.World();
        w.App.Start();
        w.Engine.Calls.Clear();
        w.Outside.Advance(1);
        w.Outside.Tell(SystemMoment.Wake);
        w.Outside.Tell(SystemMoment.Wake);  // Windows can say it twice
        w.Outside.Advance(9);
        Assert.Empty(w.Engine.Calls);
        w.Outside.Advance(2);
        Assert.Equal(["on wake"], w.Engine.Calls);
        w.Outside.Advance(5);
        Assert.Equal(["on wake", "tick"], w.Engine.Calls);
        w.Outside.Tell(SystemMoment.SessionEnding);
        Assert.Equal(0, w.Outside.Timers);
    }

    /// <summary>The PC wakes by itself (Windows says 18), and the user comes later (7).</summary>
    [Fact]
    public void TestOneWakeRunsTheCommandOnce()
    {
        using var w = Samples.World();
        w.App.Start();
        w.Engine.Calls.Clear();
        void Wakes(int times)
        {
            w.Outside.Advance(60);
            Assert.Equal(times, w.Engine.Calls.Count(c => c == "on wake"));
        }
        w.Outside.Tell(SystemMoment.Sleep);
        w.Outside.Tell(SystemMoment.Wake);
        Wakes(1);
        w.Outside.Tell(SystemMoment.Wake);
        Wakes(1);
        w.Outside.Tell(SystemMoment.Sleep);
        w.Outside.Tell(SystemMoment.Wake);
        Wakes(2);
    }

    [Fact]
    public void TestAwakeOnlyWhileASendIsDue()
    {
        using var w = Samples.World();
        w.Engine.Tick = new() { AwakeUntil = w.Outside.Now + 600 };
        w.Model.TickWarmup();
        Assert.True(w.Outside.Awake);
        w.Engine.Tick = new();
        w.Model.TickWarmup();
        Assert.False(w.Outside.Awake);
        w.Engine.Tick = new() { AwakeUntil = w.Outside.Now + 600 };
        w.Model.TickWarmup();
        _ = w.App.Settings.Warmup.Enabled.Set(false);
        w.Model.TickWarmup();
        Assert.False(w.Outside.Awake);
        Assert.Equal(3, w.Engine.Calls.Count);  // off: no tick
    }

    /// <summary>Nobody pressed anything, so the panel says it, until it works again.</summary>
    [Fact]
    public void TestWhatFailsByItselfShowsInThePanel()
    {
        using var w = Samples.World();
        w.Engine.TickFails = new IOException("disk full");
        w.Model.TickWarmup();
        Assert.Equal("disk full", w.App.Panel.Banner);
        w.Engine.TickFails = null;
        w.Model.TickWarmup();
        Assert.Null(w.App.Panel.Banner);
    }

    /// <summary>Refresh and warm-up never overlap, and an automatic refresh is not tried again before 6 hours.</summary>
    [Fact]
    public async Task TestAutomaticRefreshOnlyForOldSamples()
    {
        using var w = Samples.World();
        w.Store(c => c.Warmup.Enabled = false);
        w.SetLimits("work", 50, age: 7 * 3600);
        w.Model.Refresh();
        w.Engine.RefreshFailures["spare"] = "spare: not logged in";
        Assert.True((await w.Model.RefreshUsage(onlyStale: true)).Worked);  // nobody asked, so nobody is told
        Assert.Equal(["refresh work", "refresh spare"], w.Engine.Calls);
        await w.Model.RefreshUsage(onlyStale: true);
        Assert.Equal(2, w.Engine.Calls.Count);

        w.Outside.HoldWork = true;
        var refresh = w.Model.RefreshUsage();
        w.Store(c => c.Warmup.Enabled = true);
        w.Model.TickWarmup();
        w.Outside.Release();
        await refresh;
        Assert.DoesNotContain("tick", w.Engine.Calls);
    }

    [Fact]
    public async Task TestSpendIsAskedForWhenItIsOnAndNotTooOften()
    {
        using var w = Samples.World();
        w.Model.RefreshSpend(force: true);
        Assert.Empty(w.Engine.Calls);
        w.Engine.Spend = new(new() { ["openrouter"] = Spend.OpenRouterLine(1, 2) }, [], []);
        await w.App.Settings.General.ShowSpend.Set(true);
        Assert.Equal(["spend openrouter"], w.Engine.Calls);
        w.Model.RefreshSpend(force: true);
        Assert.Single(w.Engine.Calls);  // 60 s between two, also when pressed
        // A passing failure keeps the last number, another one drops it.
        w.Outside.Now += 61;
        w.Engine.Spend = new([], ["openrouter"], ["openrouter: try again later (HTTP 503)"]);
        w.Model.RefreshSpend(force: true);
        Assert.Equal("$2.00", w.Model.SpendLines["openrouter"].Amount);
        w.Outside.Now += 61;
        w.Engine.Spend = new([], [], ["openrouter: key rejected (HTTP 401)"]);
        w.Model.RefreshSpend(force: true);
        Assert.Empty(w.Model.SpendLines);
        // Turned off while a check runs: its answer does not show.
        w.Outside.Now += 61;
        w.Outside.HoldWork = true;
        w.Model.RefreshSpend(force: true);
        var off = w.App.Settings.General.ShowSpend.Set(false);
        w.Outside.Release();
        await off;
        Assert.Null(w.Model.SpendCheckedAt);
    }

    [Fact]
    public async Task TestCheckingLogins()
    {
        using var w = Samples.World();
        (w.Engine.Logins["personal"], w.Engine.Logins["work"], w.Engine.Logins["openrouter"]) = (true, false, false);
        Assert.True((await w.Model.CheckLogins()).Worked);
        Assert.Equal([("openrouter", false), ("personal", true), ("work", false)], w.Model.LoggedIn.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => (p.Key, p.Value)));
        w.Engine.Found = false;
        Assert.Equal("claude not found on PATH", (await w.Model.CheckLogins()).Problem);
    }

    /// <summary>A state folder that cannot be read: the last good look stays, and the panel says why.</summary>
    [Fact]
    public void TestAnUnreadableStateSaysSo()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the way to make it unreadable is a Unix one");
        using var w = Samples.World();
#pragma warning disable CA1416 // skipped on Windows
        File.SetUnixFileMode(w.Env.Paths.Config, UnixFileMode.None);
        w.Model.Refresh();
        Assert.NotNull(w.App.Panel.Banner);
        Assert.Equal(4, w.App.Panel.Profiles.Count);
        File.SetUnixFileMode(w.Env.Paths.Config, UnixFileMode.UserRead | UnixFileMode.UserWrite);
#pragma warning restore CA1416
        w.Model.Refresh();
        Assert.Null(w.App.Panel.Banner);
    }

    /// <summary>The first start with a config.json that cannot be read: the panel says why, and goes on by itself once it is correct.</summary>
    [Fact]
    public void TestTheFirstStartWithABrokenConfig()
    {
        using var w = new SampleWorld(Samples.Morning);
        FileIO.Write("{ broken", w.Env.Paths.Config);
        w.App.Start();
        Assert.Contains("config.json cannot be read (line 1)", w.App.Panel.Banner);
        Assert.False(w.App.Panel.Empty);
        Assert.Equal("{ broken", FileIO.ReadString(w.Env.Paths.Config));
        FileIO.Write("""{ "profiles": [] }""", w.Env.Paths.Config);
        w.Model.Refresh();
        Assert.Null(w.App.Panel.Banner);
        Assert.True(w.App.Panel.Empty);
    }

    /// <summary>The app's own choices are kept, and a broken file only means the defaults.</summary>
    [Fact]
    public async Task TestOwnSettingsAreStored()
    {
        using var w = Samples.World();
        await w.App.Settings.General.TrayUsage.Set((int)TrayMode.Chosen);
        await w.App.Settings.General.Notifications.Set(false);
        var stored = AppSettings.Load(w.Env.Paths);
        Assert.Equal((TrayMode.Chosen, false), (stored.TrayMode, stored.NotificationsEnabled));
        FileIO.Write("{ broken", AppSettings.File(w.Env.Paths));
        Assert.Equal(new AppSettings().TrayMode, AppSettings.Load(w.Env.Paths).TrayMode);
    }

    [Fact]
    public void TestTheWelcomeComesOnce()
    {
        using var w = Samples.Empty();
        w.App.Start();
        Assert.Equal(["show Welcome"], w.Outside.Did);
        Assert.True(AppSettings.Load(w.Env.Paths).DidShowWelcome);
        var outside = new FakeOutside { Now = w.Outside.Now };
        var again = new HopperApp(w.Env, outside, new FakeUi(), w.Engine);
        again.Start();
        Assert.Empty(outside.Did);
        again.Stop();
    }
}
