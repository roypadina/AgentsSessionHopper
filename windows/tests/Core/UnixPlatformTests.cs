using System.Text;
using SessionHopper.Platform;

namespace SessionHopper.Tests;

/// <summary>The system layer the parity run stands on. It is never shipped, so these run on a Mac only.</summary>
public sealed class UnixPlatformTests : IDisposable
{
    private static readonly IProcesses P = Os.Processes;
    private static readonly IFiles F = Os.Files;
    private readonly string _t;

    public UnixPlatformTests()
    {
        // First: a skipped test is never disposed.
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "the Mac's system layer");
        _t = Directory.CreateTempSubdirectory("hopper-unix-").FullName;
    }

    public void Dispose() => TestFolders.Remove(_t);

    private string At(string name) => Path.Combine(_t, name);
    private static byte[] B(string s) => Encoding.UTF8.GetBytes(s);
    private static readonly Dictionary<string, string> Env = new() { ["PATH"] = "/usr/bin:/bin", ["X"] = "a b=c" };
    private string Text(string name) => File.ReadAllText(At(name));

    private ITerminalChild Sh(string script) => P.StartInTerminal("/bin/sh", ["-c", script], Env, supervised: true);
    private static string Run(string exe, string[] args, string input = "", string? folder = null, Dictionary<string, string>? env = null)
    {
        using var c = P.StartHidden(exe, args, env ?? Env, folder);
        c.Input.Write(B(input));
        c.Input.Dispose();
        var text = new StreamReader(c.Output).ReadToEnd();
        Assert.NotNull(c.Wait(Patience.Span(10)));
        return text;
    }

    private void Until(Func<bool> done, string what)
    {
        for (var end = Environment.TickCount64 + (long)(Patience.Of(10) * 1000); !done(); Thread.Sleep(10)) Assert.True(Environment.TickCount64 < end, what);
    }

    // MARK: Files

    [Fact]
    public void AFileIsReplacedInOneStepAndKeepsItsMode()
    {
        F.Replace(At("a/b.json"), B("one"));
        Assert.Equal("one", Encoding.UTF8.GetString(F.Read(At("a/b.json"))!));
        Assert.Equal("644", Run("/usr/bin/stat", ["-f", "%Lp", At("a/b.json")]).Trim());
        Run("/bin/chmod", ["600", At("a/b.json")]);
        F.Replace(At("a/b.json"), B("two"));
        Assert.Equal("600", Run("/usr/bin/stat", ["-f", "%Lp", At("a/b.json")]).Trim());
        Assert.Equal(["b.json"], Directory.GetFiles(At("a")).Select(Path.GetFileName));
        Assert.Equal(3, F.Size(At("a/b.json")));
        Assert.InRange(F.Modified(At("a/b.json"))!.Value, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 1);

        // Foundation's atomic write puts a file where a link was and leaves the target alone.
        File.CreateSymbolicLink(At("a/link"), At("a/b.json"));
        F.Replace(At("a/link"), B("three"));
        Assert.Null(F.LinkTarget(At("a/link")));
        Assert.Equal("two", Text("a/b.json"));
    }

    [Fact]
    public void WhatIsMissingIsNullAndWhatCannotBeReadIsAnError()
    {
        Assert.Null(F.Read(At("none")));
        Assert.Null(F.Read(At("none/none")));
        Assert.Null(F.Size(At("none")));
        Assert.Null(F.Modified(At("none")));
        Assert.False(F.Exists(At("none")));
        F.Remove(At("none"));
        Assert.False(F.Take(At("none"), At("x")));
        F.Replace(At("shut"), B("x"));
        Run("/bin/chmod", ["000", At("shut")]);
        Assert.Throws<IOException>(() => F.Read(At("shut")));
        Directory.CreateDirectory(At("folder"));
        Assert.Throws<IOException>(() => F.Remove(At("folder")));
        File.CreateSymbolicLink(At("dangling"), At("none"));
        Assert.False(F.Exists(At("dangling")));
        F.Remove(At("dangling"));
        Assert.Null(F.LinkTarget(At("dangling")));
    }

    [Fact]
    public void OnlyOneCanTake()
    {
        F.Replace(At("wake"), B("text"));
        var won = 0;
        Parallel.For(0, 8, _ => { if (F.Take(At("wake"), At("woke"))) Interlocked.Increment(ref won); });
        Assert.Equal(1, won);
        Assert.Equal("text", Text("woke"));
    }

    [Fact]
    public void ManyWritersAppendWholeLines()
    {
        var line = new string('x', 300);
        Parallel.For(0, 8, i => { for (var n = 0; n < 200; n++) F.Append(At("log"), B($"{i} {n} {line}\n")); });
        var lines = File.ReadAllLines(At("log"));
        Assert.Equal(1600, lines.Length);
        Assert.Equal(1600, lines.Distinct().Count());
        Assert.All(lines, l => Assert.EndsWith(" " + line, l));
    }

    /// <summary>A program that is just being started holds copies of our open files for a moment, and with them a lock that is only closed.</summary>
    [Fact]
    public void ALockThatWasLetGoIsFreeWhileOthersStartPrograms()
    {
        var done = false;
        var others = Enumerable.Range(0, 4).Select(_ => new Thread(() =>
        {
            while (!Volatile.Read(ref done)) using (var p = System.Diagnostics.Process.Start("/usr/bin/true")) p.WaitForExit();
        })).ToList();
        others.ForEach(t => t.Start());
        var refused = 0;
        for (var i = 0; i < 20_000; i++)
            using (var held = F.TryLock(At(".lock"))) if (held is null) refused++;
        Volatile.Write(ref done, true);
        others.ForEach(t => t.Join());
        Assert.Equal(0, refused);
    }

    [Fact]
    public void ALockIsHeldByOneAndEndsWithItsHolder()
    {
        using (F.Lock(At("l/.lock")))
        {
            Assert.Null(F.TryLock(At("l/.lock")));
            // A child that lives on must not keep it.
            P.StartDetached("/bin/sleep", ["5"], Env);
        }
        using (var again = F.TryLock(At("l/.lock"))) Assert.NotNull(again);

        using var other = P.StartHidden("/usr/bin/perl", ["-e", "use Fcntl ':flock'; $|=1; open F,'>>',$ARGV[0]; flock(F,LOCK_EX); print \"x\"; sleep 60", At("l/.lock")], Env, null);
        Assert.Equal('x', other.Output.ReadByte());
        Assert.Null(F.TryLock(At("l/.lock")));
        other.Kill();
        Assert.Equal(137, other.Wait(Patience.Span(10)));
        using (F.Lock(At("l/.lock"))) { }
    }

    [Fact]
    public void LinksAreFollowedNamedAndRemoved()
    {
        Directory.CreateDirectory(At("real/projects"));
        Directory.CreateDirectory(At("p"));
        F.LinkFolder(At("p/projects"), At("real/projects"));
        F.Replace(At("p/projects/f"), B("x"));
        Assert.Equal(At("real/projects"), F.LinkTarget(At("p/projects")));
        Assert.Null(F.LinkTarget(At("real/projects")));
        Assert.True(F.Same(At("p/projects"), At("real/projects")));
        Assert.False(F.Same(At("p"), At("real")));
        Assert.False(F.Same(At("none"), At("none")));
        Assert.Equal(F.Resolve(At("real/projects")), F.Resolve(At("p/projects")));
        Assert.Equal(F.Resolve(At("real/projects")) + "/not/there", F.Resolve(At("p/projects/not/there")));
        Directory.CreateSymbolicLink(At("p/relative"), "../real");
        Assert.Equal(At("real"), F.LinkTarget(At("p/relative")));
        Assert.Throws<IOException>(() => F.LinkFolder(At("p/projects"), At("real")));
        F.Remove(At("p/projects"));
        Assert.True(File.Exists(At("real/projects/f")));
    }

    [Fact]
    public void SecretsArePrivateFiles()
    {
        Assert.Null(F.ReadSecret(At("s"), "a"));
        F.StoreSecret(At("s"), "a", "made-up");
        F.StoreSecret(At("s"), "a", "made-up-2");
        Assert.Equal("made-up-2", F.ReadSecret(At("s"), "a"));
        Assert.Equal("700 600", Run("/bin/sh", ["-c", "echo $(stat -f %Lp s) $(stat -f %Lp s/a)"], folder: _t).Trim());
        Assert.Empty(F.OthersWithAccess(At("s/a"))!);
        Assert.DoesNotContain("made-up", F.SecretPlace(At("s"), "a"));
        Run("/bin/chmod", ["644", At("s/a")]);
        Assert.Equal(["group", "others"], F.OthersWithAccess(At("s/a")));
        Assert.Throws<HopperException>(() => F.ReadSecret(At("s"), "a"));
        F.DeleteSecret(At("s"), "a");
        F.DeleteSecret(At("s"), "a");
        Assert.Null(F.ReadSecret(At("s"), "a"));
        Assert.Throws<HopperException>(() => F.StoreSecret(At("s"), "../a", "x"));
        Assert.Null(F.OthersWithAccess(At("none")));
    }

    // MARK: Processes

    [Fact]
    public void AHiddenChildGetsItsArgumentsItsVariablesAndItsFolder()
    {
        Assert.Equal("[a b][][c\"'\\][\u05e9]", Run("/usr/bin/printf", ["[%s]", "a b", "", "c\"'\\", "\u05e9"]));
        Assert.Equal("a b=c", Run("/bin/sh", ["-c", "printf %s \"$X\""]));
        Assert.Equal("", Run("/bin/sh", ["-c", "printf %s \"$HOME\""]));
        Assert.Equal(F.Resolve(_t), Run("/bin/pwd", ["-P"], folder: _t).Trim());
        var big = new string('y', 300_000);
        Assert.Equal(big, Run("/bin/cat", [], big[..60_000]) + big[60_000..]);
        using var c = P.StartHidden("/bin/sh", ["-c", "echo oops >&2; exit 3"], null, null);
        Assert.Equal("oops\n", new StreamReader(c.Error).ReadToEnd());
        Assert.Equal(3, c.Wait());
        Assert.True(c.HasExited);
    }

    [Fact]
    public void AProgramThatCannotStartSaysSo()
    {
        var none = At("none");
        Assert.Equal($"cannot start {none}: No such file or directory", Assert.Throws<HopperException>(() => P.StartHidden(none, [], Env, null)).Message);
        Assert.Equal($"cannot start {none}: No such file or directory", Assert.Throws<HopperException>(() => P.StartInTerminal(none, [], Env, true)).Message);
        P.StartDetached(none, [], Env);
    }

    [Fact]
    public void KillAlsoEndsWhatTheChildStarted()
    {
        using var c = P.StartHidden("/bin/sh", ["-c", "sleep 60 & echo $!; wait"], Env, null);
        var pid = int.Parse(new StreamReader(c.Output).ReadLine()!);
        Assert.True(P.IsAlive(pid));
        Assert.Null(c.Wait(TimeSpan.FromMilliseconds(50)));
        c.Kill();
        Assert.Equal(137, c.Wait());
        Until(() => !P.IsAlive(pid), "the child's child lives on");
    }

    [Fact]
    public void WritingToAChildThatIsGoneFailsAndDoesNotEndUs()
    {
        using var c = P.StartHidden("/usr/bin/true", [], Env, null);
        c.Wait();
        Assert.Throws<IOException>(() => c.Input.Write(new byte[200_000]));
    }

    [Fact]
    public void ATerminalChildSharesOurGroupAndHasItsExitCode()
    {
        var c = Sh($"ps -o pgid= -p $$ > '{At("group")}'; printf %s \"$X\" > '{At("x")}'; exit 7");
        Assert.NotNull(c.StartTime);
        Assert.Equal(7, c.Reap(block: true));
        Assert.Equal(7, c.Reap(block: false));
        Assert.Equal(Run("/bin/ps", ["-o", "pgid=", "-p", $"{Environment.ProcessId}"]).Trim(), Text("group").Trim());
        Assert.Equal("a b=c", Text("x"));

        var sleeper = P.StartInTerminal("/bin/sleep", ["60"], Env, true);
        Assert.Null(sleeper.Reap(block: false));
        sleeper.Terminate();
        Assert.Equal(143, sleeper.Reap(block: true));
        sleeper.Terminate();   // its id may be somebody else's by now: nothing is sent
        var stubborn = Sh($"trap '' TERM; touch '{At("up")}'; while :; do sleep 0.05; done");
        Until(() => File.Exists(At("up")), "it never came up");
        stubborn.Terminate();
        Thread.Sleep(200);
        Assert.Null(stubborn.Reap(block: false));
        stubborn.Kill();
        Assert.Equal(137, stubborn.Reap(block: true));
    }

    [Fact]
    public void WhoRunsAndSinceWhen()
    {
        var me = Environment.ProcessId;
        Assert.True(P.IsAlive(me));
        Assert.True(P.IsAlive(me, P.StartTime(me)));
        Assert.False(P.IsAlive(me, P.StartTime(me) - 1));
        Assert.True(P.IsAlive(1));
        Assert.False(P.IsAlive(0));
        Assert.False(P.IsAlive(-1));
        Assert.Null(P.StartTime(0));
        Assert.Contains(P.All(), p => p.Pid == me && p.Parent > 0 && p.Command.Contains("SessionHopper.Core.Tests"));
        Assert.True(P.Footprint() > 1_000_000);
        Assert.Null(P.Footprint(int.MaxValue));
        Assert.True(P.WatchParent()());
    }

    [Fact]
    public void AProgramIsLookedUpInOrder()
    {
        foreach (var d in new[] { "one", "two" }) F.Replace(At($"{d}/tool"), B("#!/bin/sh\n"));
        var path = $"{At("one")}::{At("two")}";
        Assert.Null(P.Which("tool", path));
        Run("/bin/chmod", ["755", At("two/tool")]);
        Assert.Equal(At("two/tool"), P.Which("tool", path));
        Run("/bin/chmod", ["755", At("one/tool")]);
        Assert.Equal(At("one/tool"), P.Which("tool", path));
        Assert.Equal(At("two/tool"), P.Which("tool", path, p => p.Contains("/one/")));
        Assert.Equal(At("one/tool"), P.Which(At("one/tool"), null));
        Assert.Null(P.Which(At("none"), path));
        Assert.Equal("/bin/sh", P.Which("sh", null));
        var (exe, args) = P.UserShell("printf %s \"$X\"", Env);
        Assert.Equal("a b=c", Run(exe, args));
    }

    // MARK: Signals

    [Fact]
    public void SignalsGoToTheChildAndNeverEndUs()
    {
        var me = Environment.ProcessId;
        var asked = 0;
        using (var signals = P.TakeSignals(() => Interlocked.Increment(ref asked)))
        {
            UnixNative.kill(me, UnixNative.SIGINT);   // Ctrl-C belongs to the child, which gets it from the terminal
            UnixNative.kill(me, UnixNative.SIGQUIT);
            // What we ignore, the child does not.
            Assert.Equal(130, Sh("kill -INT $$; exit 0").Reap(block: true));

            var c = Sh($"trap 'echo hup >> \"{At("got")}\"; exit 5' HUP; trap 'echo term >> \"{At("got")}\"; exit 6' TERM; touch '{At("up")}'; while :; do sleep 0.05; done");
            signals.Child = c;
            Until(() => File.Exists(At("up")), "it never came up");
            UnixNative.kill(me, UnixNative.SIGHUP);
            Assert.Equal(5, c.Reap(block: true));
            Assert.Equal("hup\n", Text("got"));
            Until(() => asked == 1, "nobody was told");

            // One that starts after the signal gets it too.
            var late = P.StartInTerminal("/bin/sleep", ["60"], Env, true);
            signals.Child = late;
            Assert.Equal(129, late.Reap(block: true));
            signals.Child = null;
            UnixNative.kill(me, UnixNative.SIGTERM);
            Thread.Sleep(200);
            Assert.Equal(1, asked);
            signals.Waiting = true;
            signals.Waiting = false;
            UnixNative.kill(me, UnixNative.SIGINT);
        }
        using (P.TakeSignals(() => Interlocked.Increment(ref asked)))
        {
            UnixNative.kill(me, UnixNative.SIGTERM);
            Until(() => asked == 2, "the second one is deaf");
        }
    }

    [Fact]
    public void CtrlCAsksUsToEndWhileWeOnlyWait()
    {
        var asked = 0;
        using var signals = P.TakeSignals(() => Interlocked.Increment(ref asked));
        UnixNative.kill(Environment.ProcessId, UnixNative.SIGINT);
        Thread.Sleep(200);
        Assert.Equal(0, asked);
        signals.Waiting = true;
        UnixNative.kill(Environment.ProcessId, UnixNative.SIGINT);
        Until(() => asked == 1, "nobody was told");
    }
}
