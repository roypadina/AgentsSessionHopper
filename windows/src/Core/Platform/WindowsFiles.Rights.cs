using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace SessionHopper.Platform;

internal sealed unsafe partial class WindowsFiles
{
    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    private static SecurityIdentifier User()
    {
        using var me = WindowsIdentity.GetCurrent();
        return me.User!;
    }

    public void MakePrivateFolder(string path)
    {
        if (Directory.Exists(path)) return;
        // The rights come with the folder: there is no moment in which somebody else could open it.
        PrivateRights(new DirectorySecurity(), InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit).CreateDirectory(Path.GetFullPath(path));
    }

    /// <summary>This user, the system and the administrators, and nothing from the folder above.</summary>
    private static T PrivateRights<T>(T rights, InheritanceFlags inherit) where T : FileSystemSecurity
    {
        var user = User();
        rights.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var who in new[] { user, LocalSystem, Administrators })
            rights.AddAccessRule(new(who, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        // An elevated process would make the administrators the owner.
        rights.SetOwner(user);
        return rights;
    }

    /// <summary>
    /// The rights somebody gave this very file; the new file that replaces it must not open what was closed. Null: it has only what its
    /// folder passes on, and so will the new one.
    /// </summary>
    private static byte[]? OwnRights(string path)
    {
        byte[] stored;
        using (var handle = Find(path, ReadControl, flags: OpenItself))
        {
            if (handle is null || IsFolder(handle)) return null;
            stored = Rights(handle, DaclInformation);
        }
        var rights = new RawSecurityDescriptor(stored, 0);
        if ((rights.ControlFlags & ControlFlags.DiscretionaryAclProtected) == 0
            && rights.DiscretionaryAcl is { } entries && entries.Cast<GenericAce>().All(e => (e.AceFlags & AceFlags.Inherited) != 0)) return null;
        // Windows keeps the mark "takes part in inheritance" only when it is asked to in the same call.
        if ((rights.ControlFlags & ControlFlags.DiscretionaryAclAutoInherited) != 0) stored[3] |= (int)ControlFlags.DiscretionaryAclAutoInheritRequired >> 8;
        return stored;
    }

    /// <summary>Windows' own replacing mixes the rights of both files: here the ones that were there come back to the letter.</summary>
    internal static void WithItsRights(string path, Action replace)
    {
        var own = OwnRights(path);
        replace();
        if (own is null) return;
        using var handle = Find(path, WriteDac) ?? throw Failed(FileNotFound, "write", path);
        SetRights(handle, own, path);
    }

    private static void SetRights(SafeFileHandle handle, byte[] rights, string path)
    {
        fixed (byte* p = rights)
            if (!SetKernelObjectSecurity(handle, DaclInformation, p)) throw Failed(Marshal.GetLastPInvokeError(), "write", path);
    }

    private static byte[] Rights(SafeFileHandle handle, uint what)
    {
        GetKernelObjectSecurity(handle, what, null, 0, out var size);
        var data = new byte[size];
        fixed (byte* p = data)
            return GetKernelObjectSecurity(handle, what, p, size, out _) ? data : throw Failed(Marshal.GetLastPInvokeError(), "read", "file rights");
    }

    public IReadOnlyList<string>? OthersWithAccess(string path)
    {
        RawSecurityDescriptor rights;
        try
        {
            using var handle = Find(path, ReadControl, flags: BackupSemantics);
            if (handle is null) return null;
            rights = new(Rights(handle, OwnerInformation | DaclInformation), 0);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        // A drive that knows no rights, or a file open to all.
        if (rights.DiscretionaryAcl is null) return [NameOf(new(WellKnownSidType.WorldSid, null))];
        // The owner can always give himself every right.
        var who = new List<SecurityIdentifier?> { rights.Owner };
        // Entries that forbid something are not looked at: whom they stop is hard to tell, and naming one too many does no harm.
        foreach (var entry in rights.DiscretionaryAcl)
            if (entry is QualifiedAce { AceQualifier: AceQualifier.AccessAllowed } ace && (ace.AccessMask & ReadOrChange) != 0) who.Add(ace.SecurityIdentifier);
        var trusted = new[] { User(), LocalSystem, Administrators, new(WellKnownSidType.CreatorOwnerSid, null), new("S-1-3-4") };
        return [.. who.OfType<SecurityIdentifier>().Except(trusted).Select(NameOf)];
    }

    /// <summary>Read or write data, append, delete, delete children, change the rights or the owner, and the general forms of these.</summary>
    private const int ReadOrChange = 0x1 | 0x2 | 0x4 | 0x40 | 0x10000 | 0x40000 | 0x80000 | 0x10000000 | 0x40000000 | unchecked((int)0x80000000);

    private static string NameOf(SecurityIdentifier who)
    {
        try { return who.Translate(typeof(NTAccount)).Value; }
        // No such account any more, or its domain cannot be asked now.
        catch (SystemException) { return who.Value; }
    }

    /// <summary>The command that leaves <paramref name="path"/> to this user alone.</summary>
    internal static string MakePrivateCommand(string path, IReadOnlyList<string> others)
    {
        using var me = WindowsIdentity.GetCurrent();
        var remove = string.Concat(others.Select(o => o.StartsWith("S-1-", StringComparison.Ordinal) ? $" \"*{o}\"" : $" \"{o}\""));
        return $"icacls \"{path}\" /inheritance:r /grant:r \"{me.Name}:F\"" + (remove.Length > 0 ? " /remove" + remove : "");
    }
}
