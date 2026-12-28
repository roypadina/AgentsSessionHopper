using System.Diagnostics;
using SessionHopper.Tests.Bench;

namespace SessionHopper.Tests;

/// <summary>What Windows does with files that several processes use at once: the ground <c>FILES.md</c> stands on.</summary>
public class FileTests
{
    [WindowsFact]
    public void Eight_processes_append_and_nothing_is_lost()
    {
        using var t = new TestFolder();
        const int writers = 8, lines = 2000;
        var clock = Stopwatch.StartNew();
        var all = Enumerable.Range(0, writers).Select(i => new PipedProcess(TestFolder.Self, ["bench", "append", t["shared.jsonl"], "w" + i, lines.ToString()], t.Environ(), t.Work, t.Job)).ToList();
        foreach (var p in all) Assert.Equal(0, p.Process.Wait(Patience.Of(40)));
        all.ForEach(p => p.Dispose());
        var next = new int[writers];
        foreach (var line in File.ReadAllLines(t["shared.jsonl"]))
        {
            var parts = line.Split(' ');
            var (who, n) = (int.Parse(parts[0][1..]), int.Parse(parts[1]));
            Assert.Equal(next[who]++, n);
            Assert.Equal(n % 700 + 1, parts[2].Length);
        }
        Assert.All(next, n => Assert.Equal(lines, n));
        TestFolder.Note($"{writers} x {lines} lines in {clock.ElapsedMilliseconds} ms");
    }

    [WindowsFact]
    public void Replace_under_constant_readers()
    {
        using var t = new TestFolder();
        var file = t["state.json"];
        File.WriteAllText(file, new string('a', 4000));
        int reads = 0, torn = 0, written = 0, busy = 0, denied = 0, missing = 0, lost = 0;
        var why = "";
        var clock = Stopwatch.StartNew();
        bool Going() => clock.Elapsed.TotalSeconds < 3 || Volatile.Read(ref written) <= 100 && clock.Elapsed.TotalSeconds < Patience.Of(10);
        var threads = Enumerable.Range(0, 4).Select(_ => new Thread(() =>
        {
            while (Going())
            {
                try
                {
                    using var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    var s = new StreamReader(f).ReadToEnd();
                    Interlocked.Increment(ref reads);
                    if (s.Length != 4000 || s.Any(c => c != s[0])) Interlocked.Increment(ref torn);
                }
                // Rare but real: opened in the very moment of a replace, the old file answers "access denied". A reader has to try again.
                catch (UnauthorizedAccessException) { Interlocked.Increment(ref denied); }
                // On a busy computer the old file goes up to half a second before the new one has its name. The app waits for that: AFileThatIsJustBeingReplacedIsNotMissing.
                catch (FileNotFoundException) { Interlocked.Increment(ref missing); }
                catch (IOException e) { Interlocked.Increment(ref lost); why = $"{e.HResult:X8} {e.Message}"; }
            }
        })).Concat(Enumerable.Range(0, 3).Select(w => new Thread(() =>
        {
            for (var n = 0; Going(); n++)
            {
                File.WriteAllText(file + w, new string((char)('b' + n % 20), 4000));
                while (Win32.Replace(file + w, file) != 0) { Interlocked.Increment(ref busy); Thread.Sleep(1); }
                Interlocked.Increment(ref written);
            }
        }))).ToList();
        threads.ForEach(x => x.Start());
        threads.ForEach(x => x.Join());
        TestFolder.Note($"{written} written, {busy} tried again; {reads} read, {torn} torn, {denied} denied, {missing} not found, {lost} busy {why}");
        Assert.Equal(0, torn);
        Assert.Equal(0, lost);
        Assert.True(File.Exists(file));
        Assert.True(written > 100, $"{written} written");
        Assert.True(denied < reads / 100);
    }

    [WindowsFact]
    public void A_reader_that_allows_no_deletion_blocks_a_replace_until_it_closes()
    {
        using var t = new TestFolder();
        File.WriteAllText(t["state"], "old");
        File.WriteAllText(t["new"], "new");
        using (new FileStream(t["state"], FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var error = Win32.Replace(t["new"], t["state"]);
            TestFolder.Note($"error {error} for a replace, {Assert.ThrowsAny<IOException>(() => File.Delete(t["state"])).HResult & 0xffff} for a delete");
            Assert.NotEqual(0, error);
            Assert.True(File.Exists(t["new"]));
        }
        Assert.Equal(0, Win32.Replace(t["new"], t["state"]));
        Assert.Equal("new", File.ReadAllText(t["state"]));
    }

    [WindowsFact]
    public void Removing_a_folder_leaves_what_its_junctions_point_at()
    {
        using var t = new TestFolder();
        Directory.CreateDirectory(t["real"]);
        File.WriteAllText(Path.Combine(t["real"], "keep"), "");
        Directory.CreateDirectory(t["profile"]);
        TestFolder.Link(Path.Combine(t["profile"], "projects"), t["real"]);
        Assert.True(File.Exists(Path.Combine(t["profile"], "projects", "keep")));
        TestFolders.Remove(t["profile"]);
        Assert.False(Directory.Exists(t["profile"]));
        Assert.True(File.Exists(Path.Combine(t["real"], "keep")));
    }

    /// <summary>The bench's own promise: nothing starts with the user's own folders or a real token.</summary>
    [WindowsFact]
    public void Nothing_starts_in_an_unsafe_environment()
    {
        using var t = new TestFolder();
        void Refused(string name, string? value)
        {
            var e = t.Environ();
            if (value == null) e.Remove(name); else e[name] = value;
            Assert.Throws<InvalidOperationException>(() => Win32.Start(TestFolder.Self, ["bench", "none"], e, t.Work));
        }
        Refused("USERPROFILE", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        Refused("CLAUDE_CONFIG_DIR", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude"));
        Refused("ANTHROPIC_BASE_URL", null);
        Refused("ANTHROPIC_AUTH_TOKEN", "something-real");
        Refused("DISABLE_UPDATES", null);
        Refused("HTTPS_PROXY", null);
        File.Delete(Path.Combine(t.DefaultProfile, "settings.json"));
        Refused("BENCH_LAUNCH", "1");
    }
}
