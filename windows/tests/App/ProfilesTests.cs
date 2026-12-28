namespace SessionHopper.App.Tests;

public sealed class ProfilesPageTests
{
    [Fact]
    public void TestRows()
    {
        using var w = Samples.World();
        var p = w.App.Settings.Profiles;
        Assert.Equal(["Personal", "work", "spare", "openrouter"], p.Rows.Select(r => r.Title));
        Assert.Equal($"work · {w.Env.Tilde(w.Home(".claude-work"))}", p.Rows[1].Detail);
        Assert.Equal("openrouter · OpenRouter · pay per use", p.Rows[3].Detail);
        Assert.Equal(("me@example.com", null, "Priority 10: lower is preferred"), (p.Rows[0].Email, p.Rows[2].Email, p.Rows[3].PriorityTip));
        Assert.All(p.Rows, r => Assert.Null(r.Login));  // not asked yet
    }

    [Fact]
    public async Task TestLogins()
    {
        using var w = Samples.World();
        var p = w.App.Settings.Profiles;
        (w.Engine.Logins["personal"], w.Engine.Logins["work"], w.Engine.Logins["openrouter"]) = (true, false, false);
        w.Outside.HoldWork = true;
        var check = p.CheckLogins.Run();
        Assert.Equal(("Checking…", false), (p.CheckLogins.Title, p.CheckLogins.Enabled));
        w.Outside.Release();
        await check;
        Assert.Equal(["Logged in", "Log in…", null, "No key"], p.Rows.Select(r => r.Login?.Text));
        Assert.Equal((true, false), (p.Rows[1].Login!.CanLogIn, p.Rows[3].Login!.CanLogIn));
        Assert.EndsWith("sessionhopper profiles key openrouter", p.Rows[3].Login!.Tip);
        foreach (var item in p.LoginMenu("work")) item.Run!();
        Assert.Equal(["login work", $"copy {Profiles.LoginCommand(w.Stored.Profile("work")!, w.Env.Tilde)}"], w.Outside.Did);
        w.Outside.Refuses = "cannot start sessionhopper";
        p.LoginMenu("work")[0].Run!();
        Assert.Equal("cannot start sessionhopper", p.Problem);
    }

    [Fact]
    public async Task TestOrderAndPriority()
    {
        using var w = Samples.World();
        var p = w.App.Settings.Profiles;
        string[] Names() => [.. w.Stored.Profiles.Select(x => x.Name)];
        await p.Place("openrouter", 0);
        Assert.Equal(["openrouter", "personal", "work", "spare"], Names());
        await p.Move("openrouter", 1);
        await p.Move("personal", -1);  // it is the first already
        Assert.Equal(["personal", "openrouter", "work", "spare"], Names());
        var menu = p.RowMenu("personal", () => { }, () => { });
        Assert.Equal(["Rename…", "Move Up", "Move Down", "-", "Remove from List…"], menu.Select(m => m.Title));
        Assert.Equal((false, true), (menu[1].Enabled, menu[2].Enabled));

        var priority = p.Priority("openrouter");
        Assert.Equal(("Default (10)", 0), (priority.Options[0].Text, priority.Value));
        Assert.Equal((2, "Default (1)"), (p.Priority("spare").Value, p.Priority("spare").Options[0].Text));
        await priority.Set(3);
        Assert.Equal(3, w.Stored.Profile("openrouter")!.Priority);
        await priority.Set(0);
        Assert.Null(w.Stored.Profile("openrouter")!.Priority);
        Assert.Equal("unknown profile 'gone'", (await p.Move("gone", 1)).Problem);
    }

    /// <summary>Two quick Alt+Up: the list keeps the first step while it is being stored.</summary>
    [Fact]
    public void TestTheNewOrderShowsWhileItIsStored()
    {
        using var w = Samples.World();
        var p = w.App.Settings.Profiles;
        string[] Shown() => [.. p.Rows.Select(r => r.Name)];
        w.Outside.HoldWork = true;
        _ = p.Place("openrouter", 2);
        Assert.Equal(["personal", "work", "openrouter", "spare"], Shown());
        _ = p.Place("openrouter", 1);
        _ = p.Place("spare", 0);
        string[] wanted = ["spare", "personal", "openrouter", "work"];
        Assert.Equal(wanted, Shown());
        p.PropertyChanged += (_, _) => Assert.Equal(wanted, Shown());
        w.Outside.Release();
        Assert.Equal(wanted, w.Stored.Profiles.Select(x => x.Name));
    }

    [Fact]
    public void TestARefusedOrderGoesBack()
    {
        using var w = Samples.World();
        var p = w.App.Settings.Profiles;
        string[] Shown() => [.. p.Rows.Select(r => r.Name)];
        w.Store(c => c.Profiles.RemoveAll(x => x.Name == "openrouter"));
        w.Outside.HoldWork = true;
        _ = p.Place("openrouter", 0);
        Assert.Equal("openrouter", Shown()[0]);
        w.Outside.Release();
        Assert.Equal(["personal", "work", "spare"], Shown());
        Assert.Equal("unknown profile 'openrouter'", p.Problem);
    }

    [Fact]
    public async Task TestRemoving()
    {
        using var w = Samples.World();
        var p = w.App.Settings.Profiles;
        Assert.Equal(("Remove Personal from the list?", "Its folder and login stay on disk; add it again with Import."), (p.RemoveTitle("personal"), p.RemoveText("personal")));
        Assert.Equal($"Its key stays in the {Words.Keychain}.", p.RemoveText("openrouter"));
        Assert.False(p.HasFound);
        await p.Remove("work");
        Assert.Null(w.Stored.Profile("work"));
        Assert.True(Directory.Exists(w.Home(".claude-work")));
    }

    /// <summary>One whose name is taken, letter case aside, stays out: the files kept per profile would be the same ones.</summary>
    [Fact]
    public async Task TestImportLeavesTakenNamesOut()
    {
        using var w = Samples.World();
        foreach (var dir in new[] { ".claude-new", ".claude-other" }) Directory.CreateDirectory(w.Home(dir, "projects"));
        w.Store(c => c.Profiles.Add(new("NEW", w.Home("elsewhere"), true)));
        w.Model.Refresh();
        var p = w.App.Settings.Profiles;
        Assert.Equal("Import 2 Found (new, other)", p.Import.Title);
        Assert.Equal("profile 'NEW' exists", (await p.Import.Run()).Problem);
        Assert.Equal("profile 'NEW' exists", p.Problem);
        Assert.NotNull(w.Stored.Profile("other"));
        Assert.Null(w.Stored.Profile("new"));
    }

    /// <summary>A key or token kept from an earlier profile of that name goes when one is added, and the page says so. A folder that is imported keeps it.</summary>
    [Fact]
    public async Task TestAnOldTokenOfThatNameGoes()
    {
        using var w = Samples.World();
        var old = Path.Combine(w.Env.Paths.Root, "secrets", "new");
        FileIO.Write("an old token", old);
        Directory.CreateDirectory(w.Home(".claude-new", "projects"));
        w.Model.Refresh();
        var p = w.App.Settings.Profiles;
        Assert.True((await p.Import.Run()).Worked);
        Assert.True(File.Exists(old));
        Assert.Null(p.Problem);

        old = Path.Combine(w.Env.Paths.Root, "secrets", "client");
        FileIO.Write("an old token", old);
        var a = p.Add();
        await a.Name.Set("client");
        Assert.True((await a.Buttons.Single(b => b.Title == "Create").Run()).Worked);
        Assert.False(File.Exists(old));
        Assert.Contains("still stored for client", a.Problem);
        Assert.NotNull(a.CreatedText);
    }

    /// <summary>The same folder written in another way is not offered again.</summary>
    [Fact]
    public void TestAListedFolderIsNotFoundAgain()
    {
        using var w = Samples.World();
        Directory.CreateDirectory(w.Home(".claude-new", "projects"));
        w.Store(c => c.Profiles.Add(new("mine", w.Home(".claude-new") + Path.DirectorySeparatorChar, true)));
        w.Model.Refresh();
        Assert.Empty(w.Model.Discovered);
    }

    [Fact]
    public async Task TestRenaming()
    {
        using var w = Samples.World();
        var r = w.App.Settings.Profiles.Rename("work");
        var closed = 0;
        r.Finished += () => closed++;
        Assert.Equal(("Rename work", "work", ""), (r.Title, r.Hint, r.Text));
        r.Set(" personal ");
        await r.Rename.Run();
        Assert.Equal(("\"personal\" is already another profile's name or label.", 0), (r.Problem, closed));
        r.Set("Office");
        Assert.Null(r.Problem);
        await r.Rename.Run();
        Assert.Equal(("Office", 1), (w.Stored.Profile("work")!.Label, closed));
        r = w.App.Settings.Profiles.Rename("work");
        Assert.Equal(("Rename Office", "Office"), (r.Title, r.Text));
        r.Set("");
        await r.Rename.Run();
        Assert.Null(w.Stored.Profile("work")!.Label);
    }
}

public sealed class AddProfileTests
{
    [Fact]
    public async Task TestClaudeAccount()
    {
        using var w = Samples.World();
        var a = w.App.Settings.Profiles.Add();
        var closed = 0;
        a.Finished += () => closed++;
        Press Button(string title) => a.Buttons.Single(b => b.Title == title);
        Assert.Equal(["Claude account", "OpenRouter key (pay per use)", "Anthropic API key (pay per use)", "Other gateway, e.g. LiteLLM for an OpenAI key (pay per use)"], a.Kind.Options.Select(o => o.Text));
        Assert.Equal((false, $"Folder: {w.Env.Tilde(w.Home(".claude-<name>"))}"), (Button("Create").Enabled, a.Folder));
        await a.Name.Set("two words");
        Assert.False(Button("Create").Enabled);
        await a.Name.Set("WORK");
        Assert.Equal("profile 'work' exists", (await Button("Create").Run()).Problem);
        Assert.Equal("profile 'work' exists", a.Problem);
        await a.Name.Set("client");
        FileIO.Write("rules", w.Home(".claude", "CLAUDE.md"));
        await a.Share!.Set(false);
        Assert.True((await Button("Create").Run()).Worked);
        Assert.Equal(w.Home(".claude-client"), w.Stored.Profile("client")!.Dir);
        Assert.True(Directory.Exists(w.Home(".claude-client", "projects")));
        Assert.False(File.Exists(w.Home(".claude-client", "CLAUDE.md")));  // not shared
        Assert.Empty(a.Groups);
        Assert.StartsWith($"Created {w.Env.Tilde(w.Home(".claude-client"))}. Now log it in", a.CreatedText);
        Assert.Equal(["Open in Terminal", "Copy command", "Done"], a.Buttons.Select(b => b.Title));
        await Button("Open in Terminal").Run();
        await Button("Copy command").Run();
        Assert.Equal(["login client", $"copy {a.LoginCommand}"], w.Outside.Did);
        w.Engine.Logins["client"] = true;
        await Button("Done").Run();
        Assert.Equal(1, closed);
        Assert.True(w.Model.LoggedIn["client"]);
    }

    [Fact]
    public async Task TestKeys()
    {
        using var w = Samples.World();
        var a = w.App.Settings.Profiles.Add();
        var closed = 0;
        a.Finished += () => closed++;
        await a.Kind.Set((int)ProfileKind.OpenRouter);
        Assert.Equal(("openrouter", "anthropic/claude-opus-5", true, "Model names on OpenRouter"), (a.KeyName.Text, a.Opus.Text, a.Long, a.ModelNamesTitle));
        Assert.Null(a.Folder);
        await a.Kind.Set((int)ProfileKind.Anthropic);
        Assert.Equal(("anthropic", "", false, "sk-ant-api03-…"), (a.KeyName.Text, a.Opus.Text, a.Long, a.Key.Hint));
        await a.GetKey!.Run();
        Assert.Equal(["link https://platform.claude.com/settings/keys"], w.Outside.Did);
        await a.KeyName.Set("litellm");
        await a.Kind.Set((int)ProfileKind.Gateway);
        Assert.Equal("litellm", a.KeyName.Text);  // a name of the user's own stays
        Assert.Null(a.GetKey);
        Assert.Equal(["Name", "Gateway URL", "API key", "Credit resets"], a.Groups[1].Lines.Select(l => l.Title));

        var add = a.Buttons[1];
        await a.Key.Set("key-1");
        Assert.False(add.Enabled);
        await a.Url.Set(" http://localhost:4000 ");
        Assert.True(add.Enabled);
        await a.Opus.Set("gpt-x");
        await a.Resets.Set(2);
        w.Engine.Logins["litellm"] = true;
        Assert.True((await add.Run()).Worked);
        var stored = w.Stored.Profile("litellm")!;
        Assert.Equal(("gateway", "http://localhost:4000", "monthly", w.Home(".claude")), (stored.Kind, stored.BaseURL, stored.Resets, stored.Dir));
        Assert.Equal(new Dictionary<string, string> { ["opus"] = "gpt-x" }, stored.Models);
        Assert.Equal("key-1", Gateway.Key(stored, w.Env));
        Assert.Equal((1, true), (closed, w.Model.LoggedIn["litellm"]));
    }

    /// <summary>What is refused is said in the window, which stays open.</summary>
    [Fact]
    public async Task TestRefusedKeys()
    {
        using var w = Samples.World();
        var a = w.App.Settings.Profiles.Add();
        await a.Kind.Set((int)ProfileKind.OpenRouter);
        await a.Key.Set("sk-or-1");
        Assert.Equal("profile 'openrouter' exists", (await a.Buttons[1].Run()).Problem);
        await a.KeyName.Set("second");
        await a.Key.Set("not a key");
        Assert.StartsWith("that does not look like an API key", (await a.Buttons[1].Run()).Problem);
        Assert.StartsWith("that does not look like an API key", a.Problem);
        Assert.Null(w.Stored.Profile("second"));

        using var none = Samples.Empty();
        var b = none.App.Settings.Profiles.Add();
        await b.Kind.Set((int)ProfileKind.Anthropic);
        await b.Key.Set("sk-ant-1");
        Assert.Equal("add a Claude profile first", (await b.Buttons[1].Run()).Problem);
    }
}

public sealed class SetupTests
{
    [Fact]
    public async Task TestProfilesStep()
    {
        using var w = Samples.Empty();
        var s = w.App.Setup;
        Assert.Equal("No Claude Code profile found yet. Add one, or run `claude` once first.", s.NothingFound);
        Directory.CreateDirectory(w.Home(".claude"));
        s.WindowOpened();
        Assert.Null(s.NothingFound);
        Assert.Equal($"Found: default ({w.Env.Tilde(w.Home(".claude"))})", s.Found);
        w.Engine.Logins["default"] = false;
        await s.UseThese.Run();
        Assert.Null(s.Found);
        Assert.Equal(("default", "Log in…"), (s.ProfileRows[0].Title, s.ProfileRows[0].Login!.Text));
        Assert.Equal([1, 2, 3, 4, 5, 6], s.Steps.Select(x => x.Number));
    }

    [Fact]
    public async Task TestHistoryStep()
    {
        using var w = Samples.World();
        var s = w.App.Setup;
        var row = s.ShareRows[0];
        Assert.Equal(("work", "Share with Personal"), (row.Title, row.Share.Title));
        await row.Preview.Run();
        Assert.Equal(["work, would do:", "projects: linked"], s.History.Result);
        w.Outside.HoldWork = true;
        var sharing = row.Share.Run();
        Assert.True(s.History.Busy && !s.ShareRows[1].Share.Enabled);
        w.Outside.Release();
        await sharing;
        Assert.Equal(["work:", "projects: linked"], s.History.Result);
        w.Engine.ShareFails = "claude is running on work (pid 1). Quit those sessions first, then share.";
        Assert.False((await row.Share.Run()).Worked);
        Assert.Equal((w.Engine.ShareFails, 0), (s.History.Problem, s.History.Result.Count));
        Assert.Equal(["share work with personal (dry)", "share work with personal", "share work with personal"], w.Engine.Calls);
    }

    /// <summary>The user quits while a step changes files: the step is finished first. One that only looks is not waited for.</summary>
    [Fact]
    public void TestTheEndWaitsForStepsThatChangeFiles()
    {
        void Case(bool waits, string? call, Func<SetupModel, Press> press)
        {
            using var w = Samples.World();
            var s = w.App.Setup;
            w.Engine.Plan = Samples.Shell(on: call == "remove");
            s.WindowOpened();
            w.Engine.Calls.Clear();
            w.Outside.HoldWork = true;
            _ = press(s).Run();
            w.App.Stop();
            Assert.Equal(!waits, w.App.WaitForWork(TimeSpan.Zero));
            w.Outside.Release();
            Assert.True(w.App.WaitForWork(TimeSpan.Zero));
            if (call is not null) Assert.Equal([call], w.Engine.Calls);
            Assert.DoesNotContain(s.Steps, x => x.Busy);
        }
        Case(true, "share work with personal", s => s.ShareRows[0].Share);
        Case(false, "share work with personal (dry)", s => s.ShareRows[0].Preview);
        Case(true, "install", s => s.Shell.TurnOn);
        Case(true, "remove", s => s.Shell.TurnOff);
        Case(true, "shim", s => s.MakeTool);
        Case(false, null, s => s.RunChecks);
    }

    /// <summary>The wrapper: it says what it would change, then one button on and one off, and afterwards what is true.</summary>
    [Fact]
    public async Task TestShellStep()
    {
        using var w = Samples.World();
        var shell = w.App.Setup.Shell;
        w.Engine.Plan = Samples.Shell();
        Assert.Equal("Looking at your terminals…", shell.Status);
        Assert.False(shell.TurnOn.Enabled);
        w.App.Setup.WindowOpened();
        Assert.Equal(("Not set up", false, true, false), (shell.Status, shell.Done, shell.TurnOn.Enabled, shell.TurnOff.Enabled));
        Assert.Equal((2, 1, 2), (shell.Changes.Count, shell.Shells.Count, shell.Notes.Count));

        w.Engine.ShellFails = "your PATH was changed just now by somebody else; try again. Everything is back as it was.";
        Assert.Equal(w.Engine.ShellFails, (await shell.TurnOn.Run()).Problem);
        Assert.Equal((w.Engine.ShellFails, "Not set up"), (shell.Problem, shell.Status));
        w.Engine.ShellFails = null;
        Assert.True((await shell.TurnOn.Run()).Worked);
        Assert.Equal(("Set up", true, false, true), (shell.Status, shell.Done, shell.TurnOn.Enabled, shell.TurnOff.Enabled));
        Assert.Equal(["Command Prompt: claude starts AgentsSessionHopper."], shell.Result);
        Assert.Null(shell.Problem);

        // A shell installed since: the button comes back with other words.
        w.Engine.Plan = Samples.Shell(on: true) with { Changes = ["Adds one line to a file."] };
        await shell.LookAgain();
        Assert.Equal(("Add What Is Missing", true), (shell.TurnOn.Title, shell.TurnOn.Enabled));
        await shell.TurnOff.Run();
        Assert.Equal((false, "Everything is back as it was."), (shell.Done, shell.Result[0]));
    }

    [Fact]
    public async Task TestToolPluginAndChecks()
    {
        using var w = Samples.World();
        var s = w.App.Setup;
        s.WindowOpened();
        Assert.Equal(("Make the file", true, false), (s.MakeTool.Title, s.MakeTool.Enabled, s.Tools.Done));
        await s.MakeTool.Run();
        Assert.Equal(("Made", false, true), (s.MakeTool.Title, s.MakeTool.Enabled, s.Tools.Done));
        await s.CopyTool.Run();
        Assert.Equal($"copy {s.ToolPath}", w.Outside.Did[^1]);

        Assert.Equal("Claude Code did not say which profiles have it.", (await s.CheckPlugin.Run()).Problem);
        w.Engine.Plugins["work"] = true;
        await s.CheckPlugin.Run();
        Assert.Equal([false, true, false, false], s.PluginRows.Select(r => r.Has));
        w.Engine.PluginFails = "claude not found";
        Assert.Equal("claude not found", (await s.InstallPlugin.Run()).Problem);
        w.Engine.PluginFails = null;
        await s.InstallPlugin.Run();
        Assert.Equal(["personal: installed", "spare: installed", "openrouter: installed"], s.Plugin.Result);
        await s.InstallPlugin.Run();
        Assert.Equal(["The skill is in every profile."], s.Plugin.Result);
        Assert.All(s.PluginRows, r => Assert.True(r.Has));

        w.Engine.Checks = [new(Doctor.Level.Ok, "fine"), new(Doctor.Level.Info, "by the way"), new(Doctor.Level.Warn, "careful"), new(Doctor.Level.Fail, "broken")];
        await s.RunChecks.Run();
        Assert.Equal([new("✓ fine", false), new("· by the way", false), new("! careful", true), new("✗ broken", true)], s.CheckRows);
        var closed = 0;
        s.Finished += () => closed++;
        await s.Close.Run();
        Assert.Equal(1, closed);
    }

    [Fact]
    public async Task TestWelcome()
    {
        using var w = Samples.Empty();
        var m = w.App.Welcome;
        var closed = 0;
        m.Finished += () => closed++;
        await m.SetUp.Run();
        Assert.Equal((1, "show Setup"), (closed, w.Outside.Did[^1]));
        w.Outside.SignInStart = SignInStart.On;
        m.WindowActivated();
        Assert.True(m.OpenAtSignIn.On);
        await m.Close.Run();
        Assert.Equal(2, closed);
        w.Outside.Refuses = "no browser";
        await m.Support.Run();
        Assert.Equal("no browser", m.Problem);
    }
}
