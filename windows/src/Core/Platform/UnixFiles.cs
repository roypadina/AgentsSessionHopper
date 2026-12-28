using System.Runtime.Versioning;
using static SessionHopper.Platform.UnixNative;

namespace SessionHopper.Platform;

[UnsupportedOSPlatform("windows")]
internal sealed unsafe class UnixFiles : IFiles
{
    private const int Private = 0b110_000_000, Shared = 0b110_100_100;
    private static int _count;

    public byte[]? Read(string path)
    {
        try { return File.ReadAllBytes(path); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (UnauthorizedAccessException e) { throw new IOException(e.Message, e); }
    }

    public void Replace(string path, ReadOnlySpan<byte> data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // An existing file keeps its mode, as with Foundation's atomic write. A link is replaced by the file, also as there.
        var mode = Shared;
        if (File.Exists(path) && LinkTarget(path) == null) mode = (int)File.GetUnixFileMode(path);
        WriteNew(path, data, mode);
    }

    /// <summary>A new file with <paramref name="mode"/> from its first moment, then renamed. The name starts with a dot: listings skip it.</summary>
    private static void WriteNew(string path, ReadOnlySpan<byte> data, int mode)
    {
        var tmp = Path.Combine(Path.GetDirectoryName(path)!, $".{Path.GetFileName(path)}.{Environment.ProcessId}-{Interlocked.Increment(ref _count)}.tmp");
        unlink(tmp);
        var fd = open(tmp, O_WRONLY | O_CREAT | O_EXCL | O_CLOEXEC, Private);
        if (fd < 0) throw new IOException($"cannot write {path}: {Error()}");
        try
        {
            try { WriteAll(fd, data, path); } finally { close(fd); }
            if (mode != Private) File.SetUnixFileMode(tmp, (UnixFileMode)mode);
            if (rename(tmp, path) != 0) throw new IOException($"cannot write {path}: {Error()}");
        }
        catch { unlink(tmp); throw; }
    }

    private static void WriteAll(int fd, ReadOnlySpan<byte> data, string path)
    {
        fixed (byte* p = data)
        {
            for (nint done = 0; done < data.Length;)
            {
                var n = write(fd, p + done, data.Length - done);
                if (n >= 0) done += n;
                else if (Errno != EINTR) throw new IOException($"cannot write {path}: {Error()}");
            }
        }
    }

    public void Append(string path, ReadOnlySpan<byte> data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // .NET's FileMode.Append only seeks to the end once. O_APPEND does it with every write, so writers never overwrite each other.
        var fd = open(path, O_WRONLY | O_APPEND | O_CREAT | O_CLOEXEC, Shared);
        if (fd < 0) throw new IOException($"cannot write {path}: {Error()}");
        try { WriteAll(fd, data, path); } finally { close(fd); }
    }

    public void Remove(string path)
    {
        if (unlink(path) != 0 && Errno is not (ENOENT or ENOTDIR)) throw new IOException($"cannot remove {path}: {Error()}");
    }

    public bool Take(string from, string to)
    {
        if (rename(from, to) == 0) return true;
        return Errno == ENOENT ? false : throw new IOException($"cannot rename {from}: {Error()}");
    }

    public bool Exists(string path) => access(path, F_OK) == 0;

    public long? Size(string path)
    {
        var f = new FileInfo(path);
        return f.Exists ? f.Length : null;
    }

    public double? Modified(string path)
    {
        var f = new FileInfo(path);
        if (!f.Exists && !Directory.Exists(path)) return null;
        return (f.LastWriteTimeUtc - DateTime.UnixEpoch).TotalSeconds;
    }

    public IDisposable Lock(string path) => Flock(path, wait: true)!;
    public IDisposable? TryLock(string path) => Flock(path, wait: false);

    private static Held? Flock(string path, bool wait)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Not a FileStream: .NET takes a lock of its own on every file it opens, and that is the same kind of lock.
        var fd = open(path, O_RDWR | O_CREAT | O_CLOEXEC, Private);
        if (fd < 0) throw new IOException($"cannot open {path}: {Error()}");
        while (flock(fd, LOCK_EX | (wait ? 0 : LOCK_NB)) != 0)
        {
            var e = Errno;
            if (e == EINTR) continue;
            var text = Error();
            close(fd);
            return e == EWOULDBLOCK ? null : throw new IOException($"cannot lock {path}: {text}");
        }
        return new Held(fd);
    }

    private sealed class Held(int fd) : IDisposable
    {
        private int _fd = fd;
        public void Dispose()
        {
            var f = Interlocked.Exchange(ref _fd, -1);
            if (f < 0) return;
            // Closing alone is not enough: a program that another thread is just starting holds a copy of it until it runs.
            flock(f, LOCK_UN);
            close(f);
        }
    }

    public string? LinkTarget(string path)
    {
        var buf = stackalloc byte[1024];
        var n = readlink(path, buf, 1024);
        if (n < 0) return null;
        // A target may be relative to the folder of the link.
        return Path.GetFullPath(System.Text.Encoding.UTF8.GetString(buf, (int)n), Path.GetDirectoryName(Path.GetFullPath(path)) ?? "/");
    }

    public void LinkFolder(string at, string target)
    {
        if (symlink(target, at) != 0) throw new IOException($"cannot link {at}: {Error()}");
    }

    public string Resolve(string path)
    {
        path = Path.GetFullPath(path);
        if (RealPath(path) is { } real) return real;
        // What does not exist yet has no links: resolve the part that does.
        return Path.GetDirectoryName(path) is { } parent ? Path.Combine(Resolve(parent), Path.GetFileName(path)) : path;
    }

    public bool Same(string a, string b) => RealPath(a) is { } x && x == RealPath(b);

    public void MakePrivateFolder(string path) => Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

    public IReadOnlyList<string>? OthersWithAccess(string path)
    {
        if (!Exists(path)) return null;
        var mode = (int)File.GetUnixFileMode(path);
        var who = new List<string>();
        if ((mode & 0b111_000) != 0) who.Add("group");
        if ((mode & 0b111) != 0) who.Add("others");
        return who;
    }

    // Secrets are private files here, never the Keychain: the real app's keys are there, and this program must not meet them.

    private static string SecretFile(string folder, string name) =>
        name.Length > 0 && name is not ("." or "..") && !name.Contains('/') ? Path.Combine(folder, name) : throw new HopperException($"'{name}' cannot name a secret");

    public string? ReadSecret(string folder, string name)
    {
        var file = SecretFile(folder, name);
        if (!Exists(file)) return null;
        if (OthersWithAccess(file) is not { Count: 0 }) throw new HopperException($"{file} must be private (chmod 600 {file})");
        try { return Read(file) is { } b ? System.Text.Encoding.UTF8.GetString(b) : null; }
        catch (IOException) { throw new HopperException($"cannot read {file}"); }
    }

    public void StoreSecret(string folder, string name, string value)
    {
        var file = SecretFile(folder, name);
        MakePrivateFolder(folder);
        WriteNew(file, System.Text.Encoding.UTF8.GetBytes(value), Private);
    }

    public void DeleteSecret(string folder, string name) => Remove(SecretFile(folder, name));
    public string SecretPlace(string folder, string name) => $"private file {SecretFile(folder, name)}";
}
