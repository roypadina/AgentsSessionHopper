using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;
using SessionHopper.Platform;
using SessionHopper.Tests.Bench;

namespace SessionHopper.Tests;

/// <summary>
/// The program in a folder of its own, its names in PATH, and sessions that run from it while it is replaced or taken away. PATH is a scratch
/// registry key, the shells' files are in the test folder.
/// </summary>
[SupportedOSPlatform("windows")]
public class ScenarioInstallTests
{
    private sealed class Installed : IDisposable
    {
        private readonly string keyName = @"Software\ash-test-" + Guid.NewGuid().ToString("N")[..8];
        private readonly RegistryKey key;
        public Stage S { get; }
        public string App => Path.GetDirectoryName(S.T.Program)!;
        public string Shim => Path.Combine(App, "shim", "claude.exe");
        public string Command => Path.Combine(App, "shim", "sessionhopper.exe");
        public string Rc => Path.Combine(S.T.Home, ".bashrc");

        public Installed(string scenario)
        {
            S = new Stage(scenario, mark: ScenarioPlaceTests.Odd);
            ScenarioPlaceTests.OwnProgram(S.T);
            // The program of the user, in a folder that comes with a later PATH entry.
            Directory.CreateDirectory(S.T["own"]);
            foreach (var f in Directory.GetFiles(Path.GetDirectoryName(TestFolder.FakeClaude)!)) File.Copy(f, S.T["own\\" + Path.GetFileName(f)]);
            key = Registry.CurrentUser.CreateSubKey(keyName);
            key.CreateSubKey("user").Dispose();
            using (var machine = key.CreateSubKey("machine")) machine.SetValue("Path", @"%SystemRoot%\system32", RegistryValueKind.ExpandString);
            WindowsShellSetup.WriteValue(key, "user", "Path", RawValue.Of($@"%NOT_SET%\bin;{S.T["own"]};", RawValue.ExpandingText));
            File.WriteAllText(Rc, "alias ll='ls -l'\n");
        }

        public ShellPlaces Places => ShellPlaces.OnRegistry(key, "user", key, "machine") with
        {
            Program = S.T.Program, StateDir = S.T["state"], PathExt = ".COM;.EXE;.BAT;.CMD", PowerShells = [], BashHome = S.T.Home,
        };

        /// <summary>The PATH of a new terminal, as Windows puts it together.</summary>
        public string NewPath => Places.MachinePath + ";" + Places.ReadPath()!.Expanded;

        /// <summary>A session as a user starts it in a Command Prompt that was opened after the setup: only the name, found in PATH.</summary>
        public PseudoConsole Prompt(params string[] line)
        {
            var vars = Engine.Settings(S.T, "", [("SESSIONHOPPER_KILL_GRACE", "3"), ("SESSIONHOPPER_POLL", "0.05"), ("PATH", NewPath)]).Item2;
            return new PseudoConsole(S.T, Path.Combine(Environment.SystemDirectory, "cmd.exe"), ["/d", "/c", .. line], vars);
        }

        public LiveSession Only(PseudoConsole console, params string[] not)
        {
            LiveSession? found = null;
            S.T.Until("the session", () => (found = Sessions.Live(S.Env.Paths).FirstOrDefault(x => !not.Contains(x.Id) && x.Record.Child != 0)) != null, 25, console);
            return found!;
        }

        /// <summary>The program's folder, the home folder's own files and PATH, by names, bytes and kinds.</summary>
        public string Picture()
        {
            var all = new StringBuilder();
            foreach (var f in Directory.EnumerateFileSystemEntries(App, "*", SearchOption.AllDirectories).Concat(Directory.GetFiles(S.T.Home)).Order(StringComparer.Ordinal))
                all.Append(f).Append(' ').Append(File.GetAttributes(f)).Append(' ').AppendLine(File.Exists(f) ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Shared(f))) : "folder");
            var path = Places.ReadPath()!;
            return all.Append(path.Kind).Append(' ').Append(Convert.ToHexString(path.Data)).ToString();
        }

        internal static byte[] Shared(string file)
        {
            using var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var data = new byte[f.Length];
            f.ReadExactly(data);
            return data;
        }

        public void Dispose()
        {
            S.Dispose();
            key.Dispose();
            Registry.CurrentUser.DeleteSubKeyTree(keyName, throwOnMissingSubKey: false);
        }
    }

    private const string TwoIdle = "launch 1\nboot\nprompt go\nstop\nmark idle\nlaunch 2\nboot\nusage 33\nmark l2";

    [WindowsFact]
    public void Installed_used_and_taken_away_again()
    {
        using var i = new Installed(TwoIdle);
        var s = i.S;
        var before = i.Picture();
        WindowsShellSetup.Install(i.Places);
        Assert.StartsWith(Path.GetDirectoryName(i.Shim) + ";", i.Places.ReadPath()!.String);
        Assert.Equal(["Command Prompt", "Git Bash"], WindowsShellSetup.NewShellFinds(i.Places).Select(f => f.Shell));
        Assert.All(WindowsShellSetup.NewShellFinds(i.Places), f => Assert.Equal(i.Shim, f.Path));

        var c = i.Prompt("claude", "do it");
        var id = i.Only(c).Id;
        s.T.Until("the first turn", () => s.Read("idle") != null, 25, c);
        Stage.Shown(c, "starting on default");
        // Our hooks name the program itself, not the name in PATH that would make it act as Claude Code.
        Assert.Equal(s.T.Program, s.Read($"env-{id[..8]}-1")!.Split('\n').First(l => l.StartsWith("SESSIONHOPPER_BIN=", StringComparison.Ordinal)).Split('=', 2)[1]);
        var move = i.Prompt("sessionhopper", "switch", "two", "--session", id);
        s.T.Until("the command's end", () => move.Program.HasExited, 15, move);
        Assert.Equal(0, move.Program.ExitCode);
        s.T.Until("the second launch", () => s.Read("l2") != null, 25, c);
        Assert.Equal(33, LimitStore.Read("two", s.Env.Paths)!.FiveHour!.UsedPercentage);
        Quit(s, c);

        // Everything of a command that is not a session goes to the user's own program as it is.
        var version = i.Prompt("claude", "--version");
        s.T.Until("the version", () => version.Program.HasExited, 15, version);
        Stage.Shown(version, "9.9.9 (stub)");

        Assert.Equal(["Everything is back exactly as it was before."], WindowsShellSetup.Remove(i.Places));
        Assert.Equal(before, i.Picture());
    }

    private static void Quit(Stage s, PseudoConsole c)
    {
        Thread.Sleep(500);
        c.Send("\u0003");
        Thread.Sleep(400);
        c.Send("\u0003");
        s.T.Until("the end", () => c.Program.HasExited, 15, c);
        Assert.True(c.Program.ExitCode == 0, $"code {c.Program.ExitCode}\n{c.Seen}");
    }

    /// <summary>Another build of the program: other sizes, other places inside the file.</summary>
    private static string Next => Path.Combine(AppContext.BaseDirectory, "engine-next", "sessionhopper.exe");

    /// <summary>
    /// As an update does it: the new file is complete before it gets the name, and the one in use makes room under another. A virus scanner may hold
    /// the new one for a moment; a hook that starts just then fails, and Claude Code goes on without it. Here that moment is waited out.
    /// </summary>
    private static void Replace(Installed i)
    {
        var program = i.S.T.Program;
        File.Copy(Next, program + ".new");
        File.Move(program, program + ".old");
        File.Move(program + ".new", program);
        WindowsShellSetup.PlaceShims(program);
        i.S.T.Until("the new one to start", () => Shell.Run(program, ["--version"], timeout: 10, env: Engine.Settings(i.S.T, "", []).Item2).Status == 0);
    }

    private static bool Ended(PseudoConsole c) => !c.Program.HasExited ? false : throw new InvalidOperationException($"a session ended, code {c.Program.ExitCode}\n{c.Seen}");

    [WindowsFact]
    public void Replaced_while_two_sessions_run_from_it()
    {
        Assert.SkipUnless(File.Exists(Next), "no second build here");
        using var i = new Installed("launch 1\nboot\nprompt go\nstop\nwait-file go 60\nprompt again\nusage 12\nwait-file finish 60\nstop\nlaunch 2\nboot\nusage 33");
        var s = i.S;
        WindowsShellSetup.Install(i.Places);
        var a = i.Prompt("claude");
        var ida = i.Only(a).Id;
        var b = i.Prompt("sessionhopper");
        var idb = i.Only(b, ida).Id;
        s.T.Until("both turns", () => (s.Read("hooks.log") ?? "").Split('\n').Count(l => l.EndsWith(" Stop", StringComparison.Ordinal)) == 2, 25, b);
        s.T.Until("the end of both turns", () => new[] { ida, idb }.All(x => !File.Exists(s.Env.Paths.Session(x).Busy)), 25, b);
        Stage.Quiet(0.5);
        Replace(i);
        Assert.Equal(Installed.Shared(Next), Installed.Shared(i.Shim));
        Assert.Equal(Installed.Shared(Next), Installed.Shared(i.Command));

        // The old ones go on, with hooks that are the new one, and move.
        s.Write("go");
        s.T.Until("both busy", () => new[] { ida, idb }.All(x => File.Exists(s.Env.Paths.Session(x).Busy)) || Ended(a) || Ended(b), 25, a);
        var all = i.Prompt("sessionhopper", "switch", "two", "--all");
        s.T.Until("the command", () => all.Program.HasExited, 15, all);
        Stage.Shown(all, "2 session(s) move to two when their turn ends.");
        s.Write("finish");
        s.T.Until("both second launches", () => new[] { ida, idb }.All(x => File.Exists(s.T[$"env-{x[..8]}-2"])), 25, a);
        s.T.Until("their usage", () => LimitStore.Read("two", s.Env.Paths)?.FiveHour?.UsedPercentage == 33, 25, a);
        // A new one beside them.
        var c = i.Prompt("claude", "--resume", ida);
        s.T.Until("the refusal", () => c.Program.HasExited, 15, c);
        Stage.Shown(c, "is open in another process");
        Thread.Sleep(1500);
        foreach (var x in new[] { a, b })
        {
            Quit(s, x);
            Stage.Shown(x, "session summary");
        }
        Assert.Empty(Directory.GetFiles(s.Env.Paths.SessionsDir));
        // Nobody uses the old files any more: the next look at the names removes them.
        File.Delete(s.T.Program + ".old");
        WindowsShellSetup.PlaceShims(s.T.Program);
        Assert.Equal(["claude.exe", "sessionhopper.exe"], Directory.GetFiles(Path.GetDirectoryName(i.Shim)!).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        s.NoHookFailed();
    }

    [WindowsFact]
    public void Taken_away_while_a_session_runs_from_it()
    {
        using var i = new Installed(TwoIdle);
        var s = i.S;
        var before = i.Picture();
        WindowsShellSetup.Install(i.Places);
        var c = i.Prompt("claude");
        var id = i.Only(c).Id;
        s.T.Until("the first turn", () => s.Read("idle") != null, 25, c);
        string said;
        try { said = string.Join(' ', WindowsShellSetup.Remove(i.Places)); }
        catch (HopperException e) { said = e.Message; }
        TestFolder.Note("while a session runs: " + said.Replace(s.T.Root, "…"));
        // PATH and the shells are back already, and the session does not notice.
        Assert.Equal($@"%NOT_SET%\bin;{s.T["own"]};", i.Places.ReadPath()!.String);
        Control.RequestMove(id, "two", now: false, "app", s.Env);
        s.T.Until("the second launch", () => s.Read("l2") != null, 25, c);
        Quit(s, c);
        Stage.Shown(c, "session summary");
        if (i.Picture() != before) Assert.Equal(["Everything is back exactly as it was before."], WindowsShellSetup.Remove(i.Places));
        Assert.Equal(before, i.Picture());
        Assert.False(File.Exists(Path.Combine(s.T["state"], "shell-setup.json")));
    }
}
