using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SessionHopper.Platform;

internal sealed unsafe partial class WindowsFiles
{
    public string? LinkTarget(string path)
    {
        // A target may be relative to the folder of the link.
        return path.Length > 0 && new FileInfo(path).LinkTarget is { } target ? Path.GetFullPath(target, FolderOf(path)) : null;
    }

    public void LinkFolder(string at, string target)
    {
        at = Path.TrimEndingDirectorySeparator(Path.GetFullPath(at));
        target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
        using (var folder = Look(target))
            if (folder is null || !IsFolder(folder)) throw new HopperException($"cannot link {at} to {target}: that is not a folder");
        foreach (var place in new[] { target, FolderOf(at) })
            if (!TakesLinks(place)) throw new HopperException($"cannot link {at} to {target}: {place} is not on a local NTFS drive");
        // Not Resolve(at): where a link already stands that would follow it.
        var link = Path.Combine(Resolve(FolderOf(at)), Path.GetFileName(at));
        var real = Path.TrimEndingDirectorySeparator(Resolve(target)) + '\\';
        if ((link + '\\').StartsWith(real, StringComparison.OrdinalIgnoreCase))
            throw new HopperException($"cannot link {at} to {target}: the link would lie inside its own target");

        // The call, unlike .NET's, fails when something is there already.
        if (!CreateDirectoryW(Native(at), 0)) throw Failed(Marshal.GetLastPInvokeError(), "link", at);
        try
        {
            MakeJunction(at, target);
            if (!Same(at, target)) throw new HopperException($"cannot link {at} to {target}: the new link leads elsewhere");
        }
        catch
        {
            // Not recursive, and through no link: what somebody put in there meanwhile stays.
            FileIO.Try(() => Directory.Delete(at, recursive: false));
            throw;
        }
    }

    private static void MakeJunction(string at, string target)
    {
        var there = @"\??\" + target;
        int thereSize = there.Length * sizeof(char), shownSize = target.Length * sizeof(char);
        // REPARSE_DATA_BUFFER: tag, length, 0, then offset and length of the real and of the shown name, then both names, each closed with a 0.
        const int header = 8, places = 8;
        var data = new byte[header + places + thereSize + 2 + shownSize + 2];
        BitConverter.TryWriteBytes(data.AsSpan(0), 0xA0000003);
        BitConverter.TryWriteBytes(data.AsSpan(4), checked((ushort)(data.Length - header)));
        BitConverter.TryWriteBytes(data.AsSpan(10), (ushort)thereSize);
        BitConverter.TryWriteBytes(data.AsSpan(12), (ushort)(thereSize + 2));
        BitConverter.TryWriteBytes(data.AsSpan(14), (ushort)shownSize);
        MemoryMarshal.AsBytes(there.AsSpan()).CopyTo(data.AsSpan(header + places));
        MemoryMarshal.AsBytes(target.AsSpan()).CopyTo(data.AsSpan(header + places + thereSize + 2));

        using var handle = Find(at, GenericWrite, flags: OpenItself) ?? throw Failed(FileNotFound, "link", at);
        const uint setReparsePoint = 0x000900A4;
        fixed (byte* bytes = data)
            if (!DeviceIoControl(handle, setReparsePoint, bytes, data.Length, null, 0, out _, 0)) throw Failed(Marshal.GetLastPInvokeError(), "link", at);
    }

    private static bool TakesLinks(string folder)
    {
        using var handle = Look(folder);
        if (handle is null || FinalPath(handle) is not { } path || path.StartsWith(@"\\", StringComparison.Ordinal)) return false;
        const int size = 64;
        var name = stackalloc char[size];
        return GetVolumeInformationByHandleW(handle, null, 0, null, null, null, name, size) && new string(name) is "NTFS" or "ReFS";
    }

    public string Resolve(string path)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        using (var handle = Look(path))
            if (handle is not null && FinalPath(handle) is { } real) return real;
        // What does not exist yet has no links: resolve the part that does.
        return Path.GetDirectoryName(path) is { } parent ? Path.Combine(Resolve(parent), Path.GetFileName(path)) : path;
    }

    private static string? FinalPath(SafeFileHandle handle)
    {
        const int longest = 32768;
        var buffer = new char[longest];
        uint length;
        fixed (char* p = buffer) length = GetFinalPathNameByHandleW(handle, p, longest, 0);
        if (length is 0 or >= longest) return null;
        var path = new string(buffer, 0, (int)length);
        return path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? @"\\" + path[8..]
            : path.StartsWith(@"\\?\", StringComparison.Ordinal) && path.Length > 5 && path[5] == ':' ? path[4..] : path;
    }

    public bool Same(string a, string b)
    {
        using var first = Look(a);
        using var second = Look(b);
        return first is not null && second is not null && Identity(first) == Identity(second);
    }

    private static FileIdentity Identity(SafeFileHandle handle)
    {
        FileIdentity id;
        if (GetFileInformationByHandleEx(handle, FileIdInfo, &id, sizeof(FileIdentity))) return id;
        // Network drives and FAT know only the shorter one.
        var info = Info(handle);
        return new(info.Volume, (ulong)info.IndexHigh << 32 | info.IndexLow, 0);
    }
}
