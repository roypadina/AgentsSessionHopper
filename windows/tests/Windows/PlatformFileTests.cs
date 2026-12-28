using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using SessionHopper.Platform;

namespace SessionHopper.Tests;

/// <summary>
/// <see cref="WindowsFiles"/>: files several processes use at once, links, rights, secrets. The test program itself is also every other
/// process: <see cref="OtherProcess"/> does the job named in ASH_FILES_JOB.
/// ASH_FILES_OTHER_DRIVE: a folder that may be made on another NTFS drive, for the links across drives.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class PlatformFileTests : IDisposable
{
    private const string Only = "Windows only", NoJob = "only as another test's process", NoDrive = "set ASH_FILES_OTHER_DRIVE";
    public static bool OnWindows => OperatingSystem.IsWindows();
    public static bool HasJob => OnWindows && Job is not null;
    public static bool HasOtherDrive => OnWindows && OtherDrive is not null;
    private static string? Job => Environment.GetEnvironmentVariable("ASH_FILES_JOB");
    private static string? OtherDrive => Environment.GetEnvironmentVariable("ASH_FILES_OTHER_DRIVE");

    private readonly WindowsFiles files = OnWindows ? new() : null!;
    private readonly string root = Path.Combine(Path.GetTempPath(), "ash files " + Guid.NewGuid().ToString("N")[..8]);
    private readonly List<Process> started = [];

    // Not in the other processes: one that is killed would leave it behind.
    public PlatformFileTests() { if (Job is null) Directory.CreateDirectory(root); }

    public void Dispose()
    {
        foreach (var p in started) { if (!p.HasExited) p.Kill(); p.WaitForExit(); p.Dispose(); }
        if (Job is null) TestFolders.Remove(root);
    }

    private string P(params string[] names) => Path.Combine([root, .. names]);
    private static byte[] B(string text) => Encoding.UTF8.GetBytes(text);
    private string? Text(string path) => files.Read(path) is { } b ? Encoding.UTF8.GetString(b) : null;
    private static void Note(string text) => TestContext.Current.TestOutputHelper?.WriteLine(text);
    private string[] Leftovers() => [.. Directory.EnumerateFiles(root, "*.tmp", SearchOption.AllDirectories)];

    /// <summary>Opened as programs do that know nothing of us: nobody may delete or rename it meanwhile.</summary>
    private static FileStream Foreign(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
    private static FileStream Friendly(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static (Exception? Error, long Ms) Timed(Action action)
    {
        var clock = Stopwatch.StartNew();
        var error = Record.Exception(action);
        return (error, clock.ElapsedMilliseconds);
    }

    // Other processes

    [Fact(Skip = NoJob, SkipUnless = nameof(HasJob))]
    public void OtherProcess()
    {
        var job = Job!.Split('|');
        var (dir, me, count) = (job[1], int.Parse(job[2]), int.Parse(job[3]));
        string At(string name) => Path.Combine(dir, name);
        files.Replace(At($"ready{me}"), []);
        while (!files.Exists(At("go"))) Thread.Sleep(1);
        switch (job[0])
        {
            case "append":
                for (var i = 0; i < count; i++) files.Append(At("log"), B($"{me} {i} {new string('x', i % 700)}\n"));
                break;
            case "append-locked":
                for (var i = 0; i < count; i++) { using (files.Lock(At(".lock"))) files.Append(At("log"), B($"{me} {i} \n")); }
                break;
            case "prune":
                for (var i = 0; i < count; i++) { using (files.Lock(At(".lock"))) files.Replace(At("log"), files.Read(At("log")) ?? []); }
                break;
            case "count":
                for (var i = 0; i < count; i++)
                {
                    using var held = files.Lock(At(".lock"));
                    files.Replace(At("number"), B($"{int.Parse(Text(At("number"))!) + 1}"));
                }
                break;
            case "take":
                var won = Enumerable.Range(0, count).Where(i => files.Take(At($"{i}.wake"), At($"{i}.woke"))).ToList();
                files.Replace(At($"won{me}"), B(string.Join(' ', won)));
                break;
            case "read":
                for (var i = 0; i < count; i++) { files.Read(At($"{i}.wake")); files.Read(At($"{i}.woke")); }
                break;
            case "hold":
                using (files.Lock(At(".lock"))) { files.Replace(At("held"), []); Thread.Sleep(Timeout.Infinite); }
                break;
        }
    }

    private Process Start(string job, int me, int count)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var a in new[] { "--filter-method", $"{typeof(PlatformFileTests).FullName}.{nameof(OtherProcess)}", "--progress", "off" }) info.ArgumentList.Add(a);
        info.Environment["ASH_FILES_JOB"] = $"{job}|{root}|{me}|{count}";
        var p = Process.Start(info)!;
        p.OutputDataReceived += (_, _) => { };
        p.BeginOutputReadLine();
        started.Add(p);
        return p;
    }

    /// <summary>Starts them, lets them go at the same moment and waits. Milliseconds from there to the end.</summary>
    private long Race(params (string Job, int Count)[] jobs)
    {
        var all = jobs.Select((j, i) => Start(j.Job, i, j.Count)).ToList();
        WaitFor(() => jobs.Select((_, i) => P($"ready{i}")).All(File.Exists));
        var clock = Stopwatch.StartNew();
        files.Replace(P("go"), []);
        // Every step is written through to the disk: 12 to 20 s for all.
        foreach (var p in all) { Assert.True(p.WaitForExit(Patience.Span(45))); Assert.Equal(0, p.ExitCode); }
        return clock.ElapsedMilliseconds;
    }

    private static void WaitFor(Func<bool> done)
    {
        var clock = Stopwatch.StartNew();
        while (!done()) { Assert.True(clock.Elapsed.TotalSeconds < Patience.Of(30), $"waited {Patience.Of(30)} s"); Thread.Sleep(5); }
    }

    /// <summary>Every writer's lines are there, whole and in its own order.</summary>
    private void AssertLog(int writers, int count, bool padded)
    {
        var next = new int[writers];
        var lines = Text(P("log"))!.Split('\n');
        Assert.Equal("", lines[^1]);
        foreach (var line in lines[..^1])
        {
            var part = line.Split(' ');
            var (who, n) = (int.Parse(part[0]), int.Parse(part[1]));
            Assert.Equal(next[who]++, n);
            Assert.Equal(padded ? n % 700 : 0, part[2].Length);
        }
        Assert.All(next, n => Assert.Equal(count, n));
    }

    [Fact(Skip = Only, SkipUnless = nameof(OnWindows))]
    public void EightProcessesAppendAndNothingIsLost()
    {
        var ms = Race([.. Enumerable.Repeat(("append", 2000), 8)]);
        AssertLog(8, 2000, padded: true);
        Note($"8 x 2000 lines in {ms} ms, all there and whole");
    }

    [Fact(Skip = Only, SkipUnless = nameof(OnWindows))]
    public void PruningUnderTheLockLosesNoLine()
    {
        var ms = Race([.. Enumerable.Repeat(("append-locked", 300), 6), ("prune", 200), ("prune", 200)]);
        AssertLog(6, 300, padded: false);
        Note($"6 x 300 lines against 2 x 200 rewrites in {ms} ms, all there");
    }

    [Fact(Skip = Only, SkipUnless = nameof(OnWindows))]
    public void TheLockLetsOneProcessInAtATime()
    {
        files.Replace(P("number"), B("0"));
        var ms = Race([.. Enumerable.Repeat(("count", 200), 8)]);
        Assert.Equal("1600", Text(P("number")));
        Note($"8 x 200 additions in {ms} ms: 1600");
    }

    [Fact(Skip = Only, SkipUnless = nameof(OnWindows))]
    public void OnlyOneProcessTakesAFile()
    {
        const int count = 500;
        for (var i = 0; i < count; i++) files.Replace(P($"{i}.wake"), B($"{i}"));
        var ms = Race([.. Enumerable.Repeat(("take", count), 8), ("read", count), ("read", count)]);
        var won = Enumerable.Range(0, 8).Select(i => Text(P($"won{i}"))!.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToList()).ToList();
        Assert.Equal(Enumerable.Range(0, count), won.SelectMany(w => w).Order());
        for (var i = 0; i < count; i++) { Assert.False(files.Exists(P($"{i}.wake"))); Assert.Equal($"{i}", Text(P($"{i}.woke"))); }
        Note($"{count} files, 8 takers and 2 readers in {ms} ms, each taken once: {string.Join(' ', won.Select(w => w.Count))}");
    }

    [Fact(Skip = Only, SkipUnless = nameof(OnWindows))]
    public void TheLockOfAKilledProcessIsFree()
    {
        var times = new List<long>();
        for (var i = 0; i < 3; i++)
        {
            files.Remove(P("held"));
            files.Replace(P("go"), []);
            var holder = Start("hold", i, 0);
            WaitFor(() => files.Exists(P("held")));
            Assert.Null(files.TryLock(P(".lock")));
            // One that waits gets it too, not only one that asks again.
            var got = 0L;
            var waiting = InBackground(() => { using (files.Lock(P(".lock"))) got = Stopwatch.GetTimestamp(); });
            Assert.False(waiting.Join(100));
            var killed = Stopwatch.GetTimestamp();
            holder.Kill();
            Assert.True(waiting.Join(Patience.Span(5)));
            times.Add((long)Stopwatch.GetElapsedTime(killed, got).TotalMilliseconds);
            using var again = files.TryLock(P(".lock"));
            Assert.NotNull(again);
        }
        Assert.True(files.Exists(P(".lock")));
        Note($"free after the kill: {string.Join(", ", times)} ms");
    }

    // Locks

    [Fact(Skip = Only, SkipUnless = nameof(OnWindows))]
    public void ALockIsHeldUntilDisposed()
    {
        var path = P("new", ".lock");
        using (files.Lock(path)) Assert.Null(files.TryLock(path));
        using (Assert.IsType<IDisposable>(files.TryLock(path), exactMatch: false)) { }
        // A scanner that has the file open is no holder.
        using (Foreign(path)) using (var held = files.TryLock(path)) Assert.NotNull(held);
        using (files.Lock(path)) Assert.ThrowsAny<IOException>(() => files.Remove(path));
    }

    // Replace

    [Fact(Skip = Only, SkipUnless = nameof(OnWindows))]
    public void ReadersSeeTheOldFileOrTheNewOne()
    {
        var path = P("state");
        files.Replace(path, B(new string('a', 4000)));
        int reads = 0, writes = 0, bad = 0;
        var slowest = 0L;
        var clock = Stopwatch.StartNew();
        // Five seconds, and on a slow disk until there is something to judge.
        bool Enough() => Volatile.Read(ref writes) > 100 && Volatile.Read(ref reads) > 100;
        bool Going() => clock.Elapsed.TotalSeconds < 5 || !Enough() && clock.Elapsed.TotalSeconds < Patience.Of(15);
        void Asker() { while (Going()) { if (!files.Exists(path) || files.Size(path) != 4000 || files.Modified(path) is null) Interlocked.Increment(ref bad); Interlocked.Increment(ref reads); } }
        void Reader() { while (Going()) { var t = Text(path); if (t is null || t.Length != 4000 || t.Any(c => c != t[0])) Interlocked.Increment(ref bad); Interlocked.Increment(ref reads); } }
        void Writer() { for (var n = 0; Going(); n++) { var (e, ms) = Timed(() => files.Replace(path, B(new string((char)('b' + n % 20), 4000)))); if (e is not null) Interlocked.Increment(ref bad); InterlockedMax(ref slowest, ms); Interlocked.Increment(ref writes); } }
        Together([Reader, Reader, Reader, Reader, Asker, Asker, Writer, Writer, Writer]);
        Assert.Equal(0, bad);
        Assert.True(Enough(), $"{writes} replaced, {reads} read");
        Assert.Empty(Leftovers());
        Note($"{writes} replaced, {reads} read in {clock.Elapsed.TotalSeconds:0} s, 0 torn, 0 missing, 0 failed; slowest replace {slowest} ms");
    }

    /// <summary>
    /// What a busy computer does by itself now and then: Windows takes the old file away, and the new one gets its name up to half a second later.
    /// </summary>
    [Fact(Skip = Only, SkipUnless = nameof(OnWindows))]
    public void AFileThatIsJustBeingReplacedIsNotMissing()
    {
        foreach (var ask in new Func<string, bool>[] { p => Text(p) == "new", files.Exists, p => files.Size(p) == 3, p => files.Modified(p) is not null })
        {
            var path = P("state " + Guid.NewGuid().ToString("N")[..6]);
            var temp = P($".{Path.GetFileName(path)}.123-abc.tmp");
            File.WriteAllText(temp, "new");
            var other = InBackground(() => { Thread.Sleep(300); File.Move(temp, path); });
            Assert.True(ask(path));
            other.Join();
        }
        // One that a killed program left is no reason to wait.
        var left = P(".gone.123-abc.tmp");
        File.WriteAllText(left, "x");
        File.SetLastWriteTimeUtc(left, DateTime.UtcNow.AddMinutes(-1));
        var clock = Stopwatch.StartNew();
        Assert.Null(Text(P("gone")));
        Assert.False(files.Exists(P("gone")));
        Assert.True(clock.ElapsedMilliseconds < 300);
        File.Delete(left);
    }

    [Fact(Skip = Only, SkipUnless = nameof(OnWindows))]
    public void ReplaceGetsPastReadersThatForbidDeleting()
    {
        var path = P("state");
        files.Replace(path, B("start"));
        int reads = 0, writes = 0, failed = 0;
        var slowest = 0L;
        var clock = Stopwatch.StartNew();
        bool Going() => clock.Elapsed.TotalSeconds < 5;
        void Reader() { while (Going()) { try { using var f = Foreign(path); f.ReadByte(); Interlocked.Increment(ref reads); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } Thread.Sleep(1); } }
        void Writer() { while (Going()) { var (e, ms) = Timed(() => files.Replace(path, B("next"))); if (e is not null) Interlocked.Increment(ref failed); InterlockedMax(ref slowest, ms); Interlocked.Increment(ref writes); } }
        Together([Reader, Reader, Writer]);
        Assert.Equal(0, failed);
        Assert.Empty(Leftovers());
        Note($"{writes} replaced, {reads} foreign reads in 5 s, 0 failed; slowest replace {slowest} ms");
    }

    private static void InterlockedMax(ref long max, long value)
    {
        for (var seen = Volatile.Read(ref max); value > seen; seen = Volatile.Read(ref max)) Interlocked.CompareExchange(ref max, value, seen);
    }

    private static void Together(Action[] parts)
    {
        foreach (var t in parts.Select(InBackground).ToList()) t.Join();
    }

    private static Thread InBackground(Action part)
    {
        var thread = new Thread(() => part()) { IsBackground = true };
        thread.Start();
        return thread;
    }

    [Fact(Skip = Only, SkipUnless = nameof(OnWindows))]
    public void EveryStepWaitsForAForeignReaderAndThenGivesUp()
    {
        var steps = new (string Name, Action<string> Do)[]
        {
            ("replace", p => files.Replace(p, B("new"))), ("take over", p => files.Take(P("from"), p)), ("take", p => files.Take(p, P("to"))), ("remove", files.Remove),
        };
        foreach (var (name, step) in steps)
        {
            var path = P("busy");
            files.Replace(path, B("old"));
            files.Replace(P("from"), B("from"));
            var reader = Foreign(path);
            var (error, ms) = Timed(() => step(path));
            Assert.IsType<IOException>(error);
            Assert.InRange(ms, 1900, 4000);
            Assert.Equal("old", Text(path));
            Assert.Equal("from", Text(P("from")));
            var close = InBackground(() => { Thread.Sleep(300); reader.Dispose(); });
            var (late, waited) = Timed(() => step(path));
            close.Join();
            Assert.Null(late);
            Assert.NotEqual("old", Text(path));
            Assert.Empty(Leftovers());
            Note($"{name}: gave up after {ms} ms, passed {waited} ms after a reader of 300 ms");
        }
    }

    [Fact(Skip = Only, SkipUnless = nameof(OnWindows))]
    public void WhatCannotBeReplacedIsAnErrorAtOnce()
    {
        files.Replace(P("fixed"), B("old"));
        File.SetAttributes(P("fixed"), FileAttributes.ReadOnly);
        Directory.CreateDirectory(P("folder"));

        // In this folder new files may be made, but none that is there may be deleted or replaced.
        Directory.CreateDirectory(P("closed"));
        File.WriteAllText(P("closed", "file"), "old");
        var me = WindowsIdentity.GetCurrent().User!;
        SetRights(P("closed", "file"), new(me, FileSystemRights.Read, AccessControlType.Allow));
        SetRights(P("closed"), new(me, FileSystemRights.ReadAndExecute | FileSystemRights.CreateFiles, AccessControlType.Allow));
        try
        {
            foreach (var path in new[] { P("fixed"), P("folder"), P("closed", "file") })
            {
                var (error, ms) = Timed(() => files.Replace(path, B("new")));
                Note($"{Path.GetFileName(path)}: {ms} ms, {error?.Message.Replace(root, "…")}");
                Assert.IsType<UnauthorizedAccessException>(error);
                // The last one is refused only when it is replaced, and there a reader could be in the way.
                Assert.True(ms < (path == P("closed", "file") ? 4000 : 1000));
            }
        }
        finally { SetRights(P("closed"), new(me, FileSystemRights.FullControl, InheritanceFlags.ObjectInherit, 0, AccessControlType.Allow)); }
        Assert.Equal("old", File.ReadAllText(P("fixed")));
        Assert.Equal("old", File.ReadAllText(P("closed", "file")));
        Assert.Empty(Leftovers());
    }

    private static void SetRights(string path, FileSystemAccessRule rule)
    {
        FileSystemSecurity s = Directory.Exists(path) ? new DirectorySecurity() : new FileSecurity();
        s.SetAccessRuleProtection(true, false);
        s.AddAccessRule(rule);
        if (s is DirectorySecurity d) new DirectoryInfo(path).SetAccessControl(d); else new FileInfo(path).SetAccessControl((FileSecurity)s);
    }

    /// <summary>Without "AI": Windows sets that mark only when rights were passed on again later, and it decides nothing.</summary>
    private static string Sddl(string path)
    {
        FileSystemSecurity s = Directory.Exists(path) ? new DirectorySecurity(path, AccessControlSections.Access) : new FileSecurity(path, AccessControlSections.Access);
        return s.GetSecurityDescriptorSddlForm(AccessControlSections.Access).Replace("AI(", "(");
    }

    [Fact(Skip = Only, SkipUnless = nameof(OnWindows))]
    public void ReplaceKeepsTheRightsOfTheFile()
    {
        var plain = P("plain");
        files.Replace(plain, B("1"));
        File.WriteAllText(P("other"), "");
        Assert.Equal(Sddl(P("other")), Sddl(plain));
        var before = Sddl(plain);
        files.Replace(plain, B("2"));
        Assert.Equal(before, Sddl(plain));

        // One entry of its own beside what the folder passes on.
        var info = new FileInfo(plain);
        var rights = info.GetAccessControl();
        rights.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.BuiltinGuestsSid, null), FileSystemRights.Read, AccessControlType.Deny));
        info.SetAccessControl(rights);
        before = Sddl(plain);
        files.Replace(plain, B("3"));
        Assert.Equal(before, Sddl(plain));
        Note($"own entry: {before}");

        // Closed to all but this user.
        SetRights(plain, new(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl, AccessControlType.Allow));
        before = Sddl(plain);
        files.Replace(plain, B("4"));
        Assert.Equal(before, Sddl(plain));
        Assert.Equal("4", Text(plain));
        Note($"closed: {before}");

        // Moved here from another folder: it has only entries of its own, and what this folder passes on would open it further.
        Directory.CreateDirectory(P("from"));
        SetRights(P("from"), new(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl, AccessControlType.Allow));
        File.WriteAllText(P("from", "file"), "");
        File.Move(P("from", "file"), P("moved"));
        before = Sddl(P("moved"));
        Assert.DoesNotContain(";ID;", before);
        files.Replace(P("moved"), B("5"));
        Assert.Equal(before, Sddl(P("moved")));
        Assert.Equal("5", Text(P("moved")));
        Note($"moved here: {before}");
    }

    // Read and look

    [Fact(Skip = Only, SkipUnless = nameof(OnWindows))]
    public void MissingIsNullAndBusyIsNot()
    {
        foreach (var path in new[] { P("no"), P("no", "folder", "file"), P("wild*card"), "" })
        {
            Assert.False(files.Exists(path));
            Assert.Null(files.Size(path));
            Assert.Null(files.Modified(path));
            Assert.Null(files.LinkTarget(path));
            Assert.Null(files.Read(path));
        }
        files.Remove(P("no", "folder", "file"));
        Assert.False(files.Take(P("no"), P("to")));
        Assert.False(files.Take(P("no", "folder"), P("to")));

        files.Replace(P("empty"), []);
        Assert.Equal([], files.Read(P("empty"))!);
        Assert.Equal(0, files.Size(P("empty")));
        Assert.True(files.Exists(root));
        Assert.Null(files.Size(root));

        files.Replace(P("busy"), B("text"));
        var alone = new FileStream(P("busy"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.True(files.Exists(P("busy")));
        Assert.Equal(4, files.Size(P("busy")));
        var (error, ms) = Timed(() => files.Read(P("busy")));
        Assert.IsType<IOException>(error);
        Assert.InRange(ms, 1900, 4000);
        var close = InBackground(() => { Thread.Sleep(300); alone.Dispose(); });
        Assert.Equal("text", Text(P("busy")));
        close.Join();
    }

    [Fact(Skip = Only, SkipUnless = nameof(OnWindows))]
    public void AFileThatIsBeingDeletedIsGone()
    {
        var path = P("going");
        files.Replace(path, B("old"));
        var reader = Friendly(path);
        // The older way of deleting: the name stays taken until the last one closes.
        new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.DeleteOnClose).Dispose();
        var held = Directory.EnumerateFiles(root).Any();
        Assert.Null(files.Read(path));
        Assert.False(files.Exists(path));
        Assert.False(files.Take(path, P("to")));
        files.Remove(path);
        var close = InBackground(() => { Thread.Sleep(300); reader.Dispose(); });
        files.Replace(path, B("new"));
        close.Join();
        Assert.Equal("new", Text(path));
        Note($"name still listed while deleted: {held}");
    }

    [Fact(Skip = Only, SkipUnless = nameof(OnWindows))]
    public void TheChangeTimeOfAFileSomebodyStillWritesIsRight()
    {
        var path = P("transcript");
        using var writer = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 0);
        writer.Write(B("one"));
        Thread.Sleep(1200);
        writer.Write(B("two"));
        var listed = (new DirectoryInfo(root).EnumerateFiles().Single().LastWriteTimeUtc - DateTime.UnixEpoch).TotalSeconds;
        var now = (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds;
        Assert.InRange(files.Modified(path)!.Value, now - 0.5, now + 0.1);
        Assert.Equal(6, files.Size(path));
        Note($"age from the file {now - files.Modified(path):F2} s, from the listing {now - listed:F2} s");
    }

    // Remove and take

    [Fact(Skip = Only, SkipUnless = nameof(OnWindows))]
    public void AnOpenReaderStopsNeitherRemoveNorTake()
    {
        files.Replace(P("flag"), B("one"));
        using (var reader = Friendly(P("flag")))
        {
            files.Remove(P("flag"));
            Assert.False(File.Exists(P("flag")));
            files.Replace(P("flag"), B("two"));
            Assert.Equal("one", new StreamReader(reader).ReadToEnd());
        }
        files.Replace(P("taken"), B("older"));
        using var source = Friendly(P("flag"));
        using var target = Friendly(P("taken"));
        Assert.True(files.Take(P("flag"), P("taken")));
        Assert.False(files.Take(P("flag"), P("taken")));
        Assert.Equal("two", Text(P("taken")));
        Assert.Equal("older", new StreamReader(target).ReadToEnd());
    }

    [Fact(Skip = Only, SkipUnless = nameof(OnWindows))]
    public void TakeAgainstAWriterNeverSeesOneTwice()
    {
        var clock = Stopwatch.StartNew();
        var written = 0;
        var done = false;
        var seen = new List<int>();
        void Writer() { while (clock.Elapsed.TotalSeconds < 3) files.Replace(P("pending"), B($"{++written}")); Volatile.Write(ref done, true); }
        void Taker()
        {
            while (true)
            {
                var last = Volatile.Read(ref done);
                if (files.Take(P("pending"), P("taken"))) seen.Add(int.Parse(Text(P("taken"))!));
                else if (last) return;
            }
        }
        Together([Writer, Taker]);
        Assert.Equal(written, seen[^1]);
        Assert.Equal(seen.Distinct().Order(), seen);
        Note($"{written} written, {seen.Count} taken, none twice, the last one arrived");
    }

    [Fact(Skip = Only, SkipUnless = nameof(OnWindows))]
    public void RemoveTakesALinkAndNeverAFolder()
    {
        Directory.CreateDirectory(P("real"));
        File.WriteAllText(P("real", "keep"), "x");
        Directory.CreateDirectory(P("bare"));
        Assert.Throws<IOException>(() => files.Remove(P("real")));
        Assert.Throws<IOException>(() => files.Remove(P("bare")));
        Assert.True(Directory.Exists(P("bare")));

        files.LinkFolder(P("junction"), P("real"));
        Directory.CreateSymbolicLink(P("symbolic"), P("real"));
        File.CreateSymbolicLink(P("file link"), P("real", "keep"));
        Directory.CreateDirectory(P("gone"));
        files.LinkFolder(P("dangling"), P("gone"));
        Directory.Delete(P("gone"));
        Assert.False(files.Exists(P("dangling")));
        foreach (var link in new[] { "junction", "symbolic", "file link", "dangling" })
        {
            Assert.NotNull(files.LinkTarget(P(link)));
            files.Remove(P(link));
            Assert.Null(files.LinkTarget(P(link)));
        }
        Assert.Equal(["bare", "real"], Directory.EnumerateFileSystemEntries(root).Select(Path.GetFileName).Order());
        Assert.Equal("x", File.ReadAllText(P("real", "keep")));
    }

    // Links

    [Fact(Skip = Only, SkipUnless = nameof(OnWindows))]
    public void AJunctionLeadsToItsFolder()
    {
        var target = P("Shared projects שיתוף");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "a"), "x");
        files.LinkFolder(P("projects"), target);
        Assert.Equal("x", File.ReadAllText(P("projects", "a")));
        Assert.Equal(target, files.LinkTarget(P("projects")));
        Assert.True(files.Same(P("projects"), target));
        Assert.True(files.Same(P("PROJECTS", "A"), Path.Combine(target, "a")));
        Assert.False(files.Same(P("projects"), root));
        Assert.False(files.Same(P("projects"), P("no")));
        Assert.Null(files.LinkTarget(target));
        // Written in another case, through the link, and for a part that is not there yet.
        var real = files.Resolve(target);
        Assert.EndsWith(@"\Shared projects שיתוף", real);
        Assert.Equal(real, files.Resolve(P("PROJECTS").ToLowerInvariant()));
        Assert.Equal(real, files.Resolve(P("projects") + @"\"));
        Assert.Equal(real + @"\new\file", files.Resolve(P("projects", "new", "file")));
        // A link to a link.
        files.LinkFolder(P("second"), P("projects"));
        Assert.Equal(real, files.Resolve(P("second")));
        Note($"cmd says: {Run("cmd.exe", "/d", "/c", "dir", "/al", root).Split('\n').First(l => l.Contains("projects")).Trim()}");
    }

    [Fact(Skip = Only, SkipUnless = nameof(OnWindows))]
    public void ShortNamesAreTheSameFolder()
    {
        Directory.CreateDirectory(P("a rather long name"));
        var list = Run("cmd.exe", "/d", "/c", "dir", "/x", root);
        var cut = list.Split('\n').First(l => l.Contains("a rather long name")).Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(w => w.Contains('~'));
        Assert.SkipWhen(cut is null, "this drive makes no short names");
        Assert.True(files.Same(P(cut!), P("a rather long name")));
        Assert.Equal(files.Resolve(P("a rather long name")), files.Resolve(P(cut!)));
    }

    [Fact(Skip = Only, SkipUnless = nameof(OnWindows))]
    public void AJunctionThatCannotWorkIsRefused()
    {
        Directory.CreateDirectory(P("real", "inner"));
        File.WriteAllText(P("file"), "");
        files.LinkFolder(P("other way in"), P("real"));
        var share = @"\\localhost\" + root[0] + "$" + root[2..];
        var refused = new List<(string At, string Target)>
        {
            (P("at"), P("no")), (P("at"), P("file")), (P("real", "at"), P("real")), (P("real", "inner", "at"), P("REAL")), (P("other way in", "at"), P("real")),
        };
        if (Directory.Exists(share)) refused.Add((P("at"), Path.Combine(share, "real")));
        foreach (var (at, target) in refused)
        {
            var e = Assert.Throws<HopperException>(() => files.LinkFolder(at, target));
            Note(e.Message.Replace(root, "…"));
            Assert.False(Path.Exists(at));
        }
        Note($"network path tried: {Directory.Exists(share)}");
        // Something is there already: untouched.
        Directory.CreateDirectory(P("empty"));
        Assert.Throws<IOException>(() => files.LinkFolder(P("empty"), P("real")));
        Assert.Throws<IOException>(() => files.LinkFolder(P("other way in"), P("real")));
        Assert.Null(files.LinkTarget(P("empty")));
        Assert.True(Directory.Exists(P("empty")));
        Assert.Equal(P("real"), files.LinkTarget(P("other way in")));
    }

    [Fact(Skip = NoDrive, SkipUnless = nameof(HasOtherDrive))]
    public void AJunctionReachesAnotherDrive()
    {
        var there = OtherDrive!;
        Assert.False(Path.Exists(there), "the folder on the other drive must be new");
        Directory.CreateDirectory(there);
        try
        {
            File.WriteAllText(Path.Combine(there, "a"), "x");
            files.LinkFolder(P("across"), there);
            Assert.Equal("x", File.ReadAllText(P("across", "a")));
            Assert.Equal(there, files.Resolve(P("across")), ignoreCase: true);
            Assert.True(files.Same(P("across"), there));
            files.Replace(P("across", "b"), B("y"));
            Assert.True(files.Take(P("across", "b"), P("across", "c")));
            files.Remove(P("across"));
            Assert.Equal("y", File.ReadAllText(Path.Combine(there, "c")));
        }
        finally { TestFolders.Remove(there); }
    }

    [Fact(Skip = Only, SkipUnless = nameof(OnWindows))]
    public void LongPathsWork()
    {
        var folder = P([.. Enumerable.Repeat(new string('d', 60), 5)]);
        var file = Path.Combine(folder, "state");
        Assert.True(file.Length > 300);
        files.Replace(file, B("1"));
        files.Replace(file, B("2"));
        files.Append(file, B("3"));
        Assert.Equal("23", Text(file));
        using (files.Lock(Path.Combine(folder, ".lock"))) { }
        Assert.True(files.Take(file, file + "2"));
        var target = Path.Combine(folder, "target");
        Directory.CreateDirectory(target);
        files.LinkFolder(Path.Combine(folder, "link"), target);
        Assert.True(files.Same(Path.Combine(folder, "link"), target));
        files.Remove(Path.Combine(folder, "link"));
        files.MakePrivateFolder(Path.Combine(folder, "private"));
        Assert.Equal([], files.OthersWithAccess(Path.Combine(folder, "private"))!);
        files.StoreSecret(Path.Combine(folder, "private"), "n", "made-up");
        Assert.Equal("made-up", files.ReadSecret(Path.Combine(folder, "private"), "n"));
    }

    /// <summary>A file system without the newer calls must still work. A network path to this PC is the only other one a test can count on.</summary>
    [Fact(Skip = Only, SkipUnless = nameof(OnWindows))]
    public void ANetworkPathWorks()
    {
        var share = @"\\localhost\" + root[0] + "$" + root[2..];
        Assert.SkipUnless(Directory.Exists(share), "no way to this PC over the network");
        var file = Path.Combine(share, "state");
        files.Replace(file, B("1"));
        files.Replace(file, B("2"));
        files.Append(file, B("3"));
        Assert.True(files.Take(file, file + "2"));
        Assert.Equal("23", Text(P("state2")));
        using (files.Lock(Path.Combine(share, ".lock"))) Assert.Null(files.TryLock(P(".lock")));
        files.Remove(file + "2");
        Assert.False(files.Exists(P("state2")));
        Assert.True(files.Same(share, share.ToUpperInvariant()));
        Assert.StartsWith(@"\\", files.Resolve(share));
        Assert.Empty(Leftovers());
    }

    // Rights

    [Fact(Skip = Only, SkipUnless = nameof(OnWindows))]
    public void APrivateFolderIsClosedToOthers()
    {
        var me = WindowsIdentity.GetCurrent().User!;
        Directory.CreateDirectory(P("open"));
        Note($"ordinary folder: {string.Join(", ", files.OthersWithAccess(P("open"))!)}");
        files.MakePrivateFolder(P("new", "private"));
        Note($"private folder: {Sddl(P("new", "private"))}");
        Assert.Equal([], files.OthersWithAccess(P("new", "private"))!);
        Assert.Equal(me, new DirectoryInfo(P("new", "private")).GetAccessControl().GetOwner(typeof(SecurityIdentifier)));
        // What is made in it later is closed as well.
        files.Replace(P("new", "private", "sub", "file"), B("x"));
        Assert.Equal([], files.OthersWithAccess(P("new", "private", "sub", "file"))!);
        Note($"file in it: {Sddl(P("new", "private", "sub", "file"))}");

        var before = Sddl(P("open"));
        files.MakePrivateFolder(P("open"));
        Assert.Equal(before, Sddl(P("open")));
        var (_, ms) = Timed(() => { for (var i = 0; i < 1000; i++) files.MakePrivateFolder(P("open")); });
        Note($"1000 times for a folder that is there: {ms} ms");
        Assert.Null(files.OthersWithAccess(P("no")));
    }

    [Fact(Skip = Only, SkipUnless = nameof(OnWindows))]
    public void EverybodyElseIsNamed()
    {
        files.MakePrivateFolder(P("private"));
        var gone = new SecurityIdentifier("S-1-5-21-1111111111-222222222-333333333-4444");
        var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        void Allow(string path, SecurityIdentifier who, FileSystemRights what, InheritanceFlags inherit = 0)
        {
            var info = new DirectoryInfo(path);
            var s = info.GetAccessControl();
            s.AddAccessRule(new(who, what, inherit, 0, AccessControlType.Allow));
            info.SetAccessControl(s);
        }
        // Only to walk through, or to see the attributes: neither reads nor changes anything.
        Allow(P("private"), everyone, FileSystemRights.Traverse | FileSystemRights.ReadAttributes);
        Assert.Equal([], files.OthersWithAccess(P("private"))!);
        Allow(P("private"), gone, FileSystemRights.Read, InheritanceFlags.ObjectInherit | InheritanceFlags.ContainerInherit);
        Allow(P("private"), everyone, FileSystemRights.ChangePermissions);
        Assert.Equal([gone.Value, everyone.Translate(typeof(NTAccount)).Value], files.OthersWithAccess(P("private"))!.Order(StringComparer.Ordinal).Reverse());
        // Passed on to what is inside.
        files.Replace(P("private", "file"), B("x"));
        Assert.Equal([gone.Value], files.OthersWithAccess(P("private", "file"))!);
        // Through a link: the rights of what it points to.
        File.CreateSymbolicLink(P("link"), P("private", "file"));
        Assert.Equal([gone.Value], files.OthersWithAccess(P("link"))!);
    }

    // Secrets

    [Fact(Skip = Only, SkipUnless = nameof(OnWindows))]
    public void ASecretIsKeptForThisUserUnderItsName()
    {
        const string secret = "made-up-secret-value-123";
        var folder = P("secrets");
        Assert.Null(files.ReadSecret(folder, "work"));
        files.StoreSecret(folder, "work", "older");
        files.StoreSecret(folder, "work", secret);
        files.StoreSecret(folder, ".ntfy", "שלום");
        Assert.True(secret == files.ReadSecret(folder, "work"));
        Assert.Equal("שלום", files.ReadSecret(folder, ".ntfy"));
        Assert.Equal([], files.OthersWithAccess(folder)!);
        Assert.Equal([], files.OthersWithAccess(Path.Combine(folder, "work"))!);
        var stored = File.ReadAllBytes(Path.Combine(folder, "work"));
        Assert.True(stored.AsSpan().IndexOf(B(secret)) < 0 && stored.AsSpan().IndexOf(Encoding.Unicode.GetBytes(secret)) < 0);

        // One file in the place of another, and a damaged one.
        File.Copy(Path.Combine(folder, "work"), Path.Combine(folder, "home"));
        stored[^20] ^= 1;
        File.WriteAllBytes(Path.Combine(folder, "broken"), stored);
        File.WriteAllBytes(Path.Combine(folder, "empty"), []);
        foreach (var name in new[] { "home", "broken", "empty" })
        {
            var e = Assert.Throws<HopperException>(() => files.ReadSecret(folder, name));
            Assert.Contains($"\"{name}\"", e.Message);
            Assert.Contains("Store it again", e.Message);
            Assert.DoesNotContain(secret, e.Message);
            Note(e.Message.Replace(root, "…"));
        }
        files.DeleteSecret(folder, "work");
        files.DeleteSecret(folder, "work");
        Assert.Null(files.ReadSecret(folder, "work"));
        Assert.Contains(Path.Combine(folder, "work"), files.SecretPlace(folder, "work"));
        Assert.Empty(Leftovers());
    }

    [Fact(Skip = Only, SkipUnless = nameof(OnWindows))]
    public void ANameThatIsNoFileNameIsRefused()
    {
        foreach (var name in new[] { "", ".", "..", "a/b", @"a\b", @"..\a", "a:b", "a b", "a.", "C:" })
        {
            Assert.Throws<HopperException>(() => files.StoreSecret(P("secrets"), name, "made-up"));
            Assert.Throws<HopperException>(() => files.ReadSecret(P("secrets"), name));
            Assert.Throws<HopperException>(() => files.DeleteSecret(P("secrets"), name));
        }
        Assert.False(Directory.Exists(P("secrets")));
    }

    private static string Run(string exe, params string[] args)
    {
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var a in args) info.ArgumentList.Add(a);
        using var p = Process.Start(info)!;
        var text = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return text;
    }
}
