using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SessionHopper.Platform;

internal sealed unsafe partial class WindowsFiles
{
    private const uint GenericRead = 0x80000000, GenericWrite = 0x40000000, Delete = 0x00010000, Synchronize = 0x00100000, ReadControl = 0x00020000, WriteDac = 0x00040000,
        ReadAttributes = 0x80, AppendData = 0x4;
    private const uint ShareRead = 1, ShareWrite = 2, ShareAll = 7;
    private const uint OpenExisting = 3, OpenAlways = 4;
    /// <summary>Without it a folder cannot be opened.</summary>
    private const uint BackupSemantics = 0x02000000;
    /// <summary>The link, not what it points to.</summary>
    private const uint OpenItself = 0x00200000 | BackupSemantics;
    private const uint OwnerInformation = 1, DaclInformation = 4;
    private const uint LockFailAtOnce = 1, LockExclusive = 2;

    private const int FileNotFound = 2, PathNotFound = 3, AccessDenied = 5, SharingViolation = 32, LockViolation = 33, DiskFull = 112,
        InvalidName = 123, AlreadyExists = 183, DeleteIsPending = 303, IoPending = 997, Mapped = 1224;

    private static bool Busy(int error) => error is SharingViolation or LockViolation or DeleteIsPending or Mapped;

    /// <summary>The file system or this Windows does not know the call.</summary>
    private static bool Unknown(int error) => error is 1 or 50 or 87;

    // FILE_INFO_BY_HANDLE_CLASS, and the flags of its rename and delete calls.
    private const int FileRenameInfo = 3, FileDispositionInfo = 4, FileAttributeTagInfo = 9, FileIdInfo = 18, FileDispositionInfoEx = 21,
        FileRenameInfoEx = 22;
    private const uint DeleteFile = 1, ReplaceIfExists = 1, PosixSemantics = 2;
    // FILE_RENAME_INFO in a 64-bit process.
    private const int LengthOffset = 16, NameOffset = 20;

    private const long UnixEpoch = 116444736000000000;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct FileInformation
    {
        internal FileAttributes Attributes;
        internal long Created, Accessed, Written;
        internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TagInformation { internal FileAttributes Attributes; internal uint Tag; }

    [StructLayout(LayoutKind.Sequential)]
    private record struct FileIdentity(ulong Volume, ulong Low, ulong High);

    private static FileInformation Info(SafeFileHandle handle)
    {
        FileInformation info;
        return GetFileInformationByHandle(handle, &info) ? info : throw Failed(Marshal.GetLastPInvokeError(), "read", "file information");
    }

    private static bool IsFolder(SafeFileHandle handle) => (Info(handle).Attributes & FileAttributes.Directory) != 0;

    /// <summary>
    /// Junctions and symbolic links stand for another name, and their tag says so. Folders of OneDrive carry a tag too and are real folders.
    /// </summary>
    private static bool IsLink(SafeFileHandle handle)
    {
        TagInformation info;
        if (!GetFileInformationByHandleEx(handle, FileAttributeTagInfo, &info, sizeof(TagInformation))) return false;
        return (info.Attributes & FileAttributes.ReparsePoint) != 0 && (info.Tag & 0x20000000) != 0;
    }

    /// <summary>
    /// Right after a call that failed with "access denied": the file is deleted and only lives on for those who have it open. Windows gives
    /// both the same error; only the status behind it differs.
    /// </summary>
    private static bool DeletePending() => RtlGetLastNtStatus() == 0xC0000056;

    [LibraryImport("ntdll")]
    private static partial uint RtlGetLastNtStatus();

    [LibraryImport("kernel32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint mode, uint flags, nint template);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WriteFile(SafeFileHandle file, byte* data, int length, out int written, nint overlapped);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileInformationByHandle(SafeFileHandle file, int kind, void* data, int length);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(SafeFileHandle file, FileInformation* info);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, void* data, int length);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool LockFileEx(SafeFileHandle file, uint flags, uint reserved, uint low, uint high, NativeOverlapped* place);

    [LibraryImport("advapi32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetKernelObjectSecurity(SafeFileHandle file, uint what, byte* data, int length, out int needed);

    [LibraryImport("advapi32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetKernelObjectSecurity(SafeFileHandle file, uint what, byte* data);

    [LibraryImport("kernel32", SetLastError = true)]
    private static partial uint GetFinalPathNameByHandleW(SafeFileHandle file, char* path, uint length, uint flags);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumeInformationByHandleW(SafeFileHandle file, char* volume, int volumeLength, uint* serial, uint* longest,
        uint* flags, char* system, int systemLength);

    [LibraryImport("kernel32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateDirectoryW(string path, nint security);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle file, uint code, void* input, int inputLength, void* output, int outputLength,
        out int returned, nint overlapped);
}
