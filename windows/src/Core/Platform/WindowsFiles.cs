using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using Microsoft.Win32.SafeHandles;

namespace SessionHopper.Platform;

/// <summary>
/// Files, links, rights and secrets on Windows. Everything works on open handles: a handle names one file, a path can mean another one
/// a moment later. Our own handles let others read, write, rename and delete meanwhile, except where a comment says why not.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class WindowsFiles : IFiles
{
    public byte[]? Read(string path)
    {
        for (var wait = new Patience(); ;)
        {
            using var handle = Find(path, GenericRead);
            if (handle is null) return null;
            try
            {
                using var file = new FileStream(handle, FileAccess.Read, 0);
                var data = new MemoryStream((int)Math.Min(file.Length, Array.MaxLength));
                file.CopyTo(data);
                return data.Length == data.Capacity ? data.GetBuffer() : data.ToArray();
            }
            catch (IOException e) when (Code(e) == LockViolation && wait.Again()) { }
        }
    }

    public void Replace(string path, ReadOnlySpan<byte> data) => Put(path, data, OwnRights(path));

    /// <summary>The same for a file that only this user, the system and the administrators may open, from its first moment. Makes such a folder.</summary>
    internal void ReplacePrivate(string path, ReadOnlySpan<byte> data)
    {
        MakePrivateFolder(FolderOf(path));
        Put(path, data, null, PrivateRights(new FileSecurity(), InheritanceFlags.None));
    }

    /// <param name="own">The rights of the file that is replaced, taken over to the letter.</param>
    private static void Put(string path, ReadOnlySpan<byte> data, byte[]? own, FileSecurity? rights = null)
    {
        // A new file always gets what its folder passes on as well. So it starts closed, and gets the exact rights before it takes the name.
        if (own is not null) rights = PrivateRights(new FileSecurity(), InheritanceFlags.None);
        var folder = FolderOf(path);
        Directory.CreateDirectory(folder);
        var temp = Path.Combine(folder, $".{Path.GetFileName(path)}.{Environment.ProcessId}-{Random.Shared.Next():x}.tmp");
        var placed = false;
        try
        {
            // Nobody else can open it while it is written. On the disk before the rename, so a power cut cannot leave an empty file in place.
            using (var file = rights is null
                ? new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 0, FileOptions.WriteThrough)
                : new FileInfo(temp).Create(FileMode.CreateNew, FileSystemRights.WriteData, FileShare.None, 1, FileOptions.WriteThrough, rights))
                file.Write(data);
            using var handle = Find(temp, own is null ? Delete : Delete | WriteDac) ?? throw Failed(FileNotFound, "write", path);
            try
            {
                if (own is not null) SetRights(handle, own, path);
                Rename(handle, path, "write");
            }
            // By now its rights may forbid what this handle still can.
            catch { Discard(handle); throw; }
            placed = true;
        }
        finally
        {
            if (!placed) FileIO.Try(() => new WindowsFiles().Remove(temp));
        }
    }

    public void Append(string path, ReadOnlySpan<byte> data)
    {
        Directory.CreateDirectory(FolderOf(path));
        // With only the append right Windows puts every write at the end by itself. .NET's append mode seeks there once and then overwrites others.
        using var handle = Find(path, AppendData | Synchronize, mode: OpenAlways)!;
        fixed (byte* bytes = data)
        {
            if (!WriteFile(handle, bytes, data.Length, out var written, 0)) throw Failed(Marshal.GetLastPInvokeError(), "write", path);
            if (written != data.Length) throw Failed(DiskFull, "write", path);
        }
    }

    public void Remove(string path)
    {
        using var handle = Find(path, Delete | ReadAttributes, flags: OpenItself);
        if (handle is null) return;
        if (IsFolder(handle) && !IsLink(handle)) throw new IOException($"cannot remove {path}: it is a folder");
        if (Discard(handle) is not 0 and var error) throw Failed(error, "remove", path);
    }

    /// <summary>Deletes the file behind a handle with that right. 0, or the system's error.</summary>
    private static int Discard(SafeFileHandle handle)
    {
        // Windows' own way frees the name only when the last reader closes; this one at once.
        var how = DeleteFile | PosixSemantics;
        if (SetFileInformationByHandle(handle, FileDispositionInfoEx, &how, sizeof(uint))) return 0;
        var error = Marshal.GetLastPInvokeError();
        if (!Unknown(error)) return error;
        byte yes = 1;
        return SetFileInformationByHandle(handle, FileDispositionInfo, &yes, 1) ? 0 : Marshal.GetLastPInvokeError();
    }

    public bool Take(string from, string to)
    {
        // Not shared for deleting: two takers that both had it open would both rename it, and both would believe it is theirs.
        using var handle = Find(from, Delete, ShareRead | ShareWrite, OpenItself & ~BackupSemantics);
        if (handle is null) return false;
        Rename(handle, to, "rename");
        return true;
    }

    /// <summary>Gives the open file the name <paramref name="to"/>, over whatever has it, also while somebody reads that.</summary>
    private static void Rename(SafeFileHandle handle, string to, string what)
    {
        var name = Native(to);
        var size = NameOffset + (name.Length + 1) * sizeof(char);
        var info = (byte*)NativeMemory.AllocZeroed((nuint)size);
        try
        {
            *(int*)(info + LengthOffset) = name.Length * sizeof(char);
            name.CopyTo(new Span<char>(info + NameOffset, name.Length));
            var kind = FileRenameInfoEx;
            for (var wait = new Patience(); ;)
            {
                // The older call reads the first byte as "replace": the same buffer serves both.
                *(uint*)info = kind == FileRenameInfoEx ? ReplaceIfExists | PosixSemantics : ReplaceIfExists;
                if (SetFileInformationByHandle(handle, kind, info, size)) return;
                var error = Marshal.GetLastPInvokeError();
                if (kind == FileRenameInfoEx && Unknown(error)) { kind = FileRenameInfo; continue; }
                if (!(Busy(error) || (error == AccessDenied && TargetIsBusy(to))) || !wait.Again()) throw Failed(error, what, to);
            }
        }
        finally { NativeMemory.Free(info); }
    }

    /// <summary>
    /// Windows says "access denied" for a target somebody has open and for one we may not replace. Asking for the right to delete it
    /// tells them apart; a read-only file and a folder can be opened that way, yet not replaced.
    /// </summary>
    private static bool TargetIsBusy(string path)
    {
        using var handle = CreateFileW(Native(path), Delete | ReadAttributes, ShareAll, 0, OpenExisting, OpenItself, 0);
        if (!handle.IsInvalid) return (Info(handle).Attributes & (FileAttributes.ReadOnly | FileAttributes.Directory)) == 0;
        return Marshal.GetLastPInvokeError() != AccessDenied || DeletePending();
    }

    public bool Exists(string path)
    {
        using var handle = Look(path);
        return handle is not null;
    }

    public long? Size(string path)
    {
        using var handle = Look(path);
        return handle is not null && Info(handle) is var i && (i.Attributes & FileAttributes.Directory) == 0 ? (long)i.SizeHigh << 32 | i.SizeLow : null;
    }

    public double? Modified(string path)
    {
        using var handle = Look(path);
        return handle is null ? null : (Info(handle).Written - UnixEpoch) / 1e7;
    }

    public IDisposable Lock(string path) => Hold(path, wait: true)!;
    public IDisposable? TryLock(string path) => Hold(path, wait: false);

    /// <summary>
    /// A lock on the first byte, not a file opened for us alone: a virus scanner that looks at the file must not count as a holder.
    /// The handle is the lock. Not shared for deleting, so nobody can take the file away under it.
    /// </summary>
    private static SafeFileHandle? Hold(string path, bool wait)
    {
        Directory.CreateDirectory(FolderOf(path));
        var handle = Find(path, GenericRead | GenericWrite, ShareRead | ShareWrite, mode: OpenAlways)!;
        var place = new NativeOverlapped();
        if (LockFileEx(handle, LockExclusive | (wait ? 0 : LockFailAtOnce), 0, 1, 0, &place)) return handle;
        var error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        return error is LockViolation or IoPending ? null : throw Failed(error, "lock", path);
    }

    /// <summary>Opens a file. Busy: again for up to 2 seconds. Null: there is none.</summary>
    private static SafeFileHandle? Find(string path, uint access, uint share = ShareAll, uint flags = 0, uint mode = OpenExisting)
    {
        var name = Native(path);
        var denied = 0;
        var sure = false;
        for (var wait = new Patience(); ;)
        {
            var handle = CreateFileW(name, access, share, 0, mode, flags, 0);
            if (!handle.IsInvalid) return handle;
            var error = Marshal.GetLastPInvokeError();
            // Deleted, and somebody still has it open. While a file is being replaced it looks like that too, and the new one is there at once.
            var pending = error == AccessDenied && DeletePending();
            handle.Dispose();
            if (mode == OpenExisting && error == FileNotFound)
            {
                // Between the old file and the new one Windows can take a break when it is busy. No new one in sight: it may just have got its name.
                var coming = BeingReplaced(path);
                if (coming ? !wait.Again() : sure) return null;
                sure = !coming;
                continue;
            }
            if (mode == OpenExisting && error is PathNotFound or InvalidName) return null;
            // .NET can lose the status behind "access denied", so a refusal counts only when it stays.
            var again = error == AccessDenied ? denied++ < (pending ? 8 : 3) || (pending && mode != OpenExisting) : Busy(error);
            if (again && wait.Again()) continue;
            return pending && mode == OpenExisting ? null : throw Failed(error, "open", path);
        }
    }

    /// <summary>The file of a <see cref="Put"/> that is on its way to this name. An old one was left by a program that was ended.</summary>
    private static bool BeingReplaced(string path)
    {
        try
        {
            var recent = DateTime.UtcNow.AddSeconds(-5);
            return new DirectoryInfo(FolderOf(path)).EnumerateFiles($".{Path.GetFileName(path)}.*.tmp").Any(f => f.LastWriteTimeUtc > recent);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    /// <summary>Opens a file or folder only to ask about it, which is never busy. Null: missing, or hidden from us.</summary>
    private static SafeFileHandle? Look(string path)
    {
        try { return Find(path, ReadAttributes, flags: BackupSemantics); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private struct Patience()
    {
        private readonly long end = Environment.TickCount64 + 2000;
        private int pause = 1;

        /// <summary>Waits a little; false when the 2 seconds are over.</summary>
        internal bool Again()
        {
            if (Environment.TickCount64 >= end) return false;
            Thread.Sleep(pause);
            pause = Math.Min(pause * 2, 25);
            return true;
        }
    }

    private static string FolderOf(string path) => Path.GetDirectoryName(Path.GetFullPath(path)) ?? throw new IOException($"{path} is not a file");

    /// <summary>The form without the 260 character limit.</summary>
    private static string Native(string path)
    {
        if (path.Length == 0) return path;
        var full = Path.GetFullPath(path);
        return full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal) ? full
            : full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    private static int Code(IOException e) => e.HResult & 0xFFFF;

    private static Exception Failed(int error, string what, string path)
    {
        var text = $"cannot {what} {path}: {Marshal.GetPInvokeErrorMessage(error)}";
        return error == AccessDenied ? new UnauthorizedAccessException(text) : new IOException(text, unchecked((int)0x80070000) | error);
    }
}
