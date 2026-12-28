namespace SessionHopper.Platform;

/// <summary>
/// Files that several of our processes use at the same time. The rules per file are in <c>windows/FILES.md</c>.
/// A file somebody else has open is busy, not missing: every call tries again for a moment and then throws <see cref="IOException"/>.
/// </summary>
internal interface IFiles
{
    /// <summary>The content, or null when there is no such file.</summary>
    byte[]? Read(string path);

    /// <summary>Puts <paramref name="data"/> in place in one step; a reader sees the old content or the new one. Makes the folder.</summary>
    void Replace(string path, ReadOnlySpan<byte> data);

    /// <summary>One piece at the end of a shared log. Pieces of several processes never mix or overwrite each other. Makes the folder.</summary>
    void Append(string path, ReadOnlySpan<byte> data);

    /// <summary>Removes a file or a link. Missing is fine. A folder link is removed itself, never what it points to; a real folder is refused.</summary>
    void Remove(string path);

    /// <summary>
    /// Renames within a folder, over an existing file; of several processes exactly one gets true. A bare rename does not promise that
    /// on Windows: two programs that both opened the file before can both rename it. False when <paramref name="from"/> is gone.
    /// </summary>
    bool Take(string from, string to);

    bool Exists(string path);
    long? Size(string path);

    /// <summary>Last change in seconds since 1970, asked from the file itself: a folder listing can lag behind an open file.</summary>
    double? Modified(string path);

    /// <summary>A lock between processes, held until disposed. The system lets go of it when the holder dies.</summary>
    IDisposable Lock(string path);

    /// <summary>The same, or null when somebody holds it.</summary>
    IDisposable? TryLock(string path);

    /// <summary>Where a link points, or null when <paramref name="path"/> is not a link. Junctions and symbolic links both count.</summary>
    string? LinkTarget(string path);

    /// <summary>Links a folder. On Windows a junction, on a local NTFS drive only. The parent exists, <paramref name="at"/> does not.</summary>
    void LinkFolder(string at, string target);

    /// <summary>The path with every link followed, in the file system's own spelling.</summary>
    string Resolve(string path);

    /// <summary>Both exist and are the same file or folder.</summary>
    bool Same(string a, string b);

    /// <summary>Makes a folder only this user, the system and the administrators can open. An existing folder keeps its rights.</summary>
    void MakePrivateFolder(string path);

    /// <summary>Who else than this user, the system and the administrators can read or change <paramref name="path"/>. Null: cannot tell.</summary>
    IReadOnlyList<string>? OthersWithAccess(string path);

    /// <summary>A secret kept for this user, or null. Throws <see cref="HopperException"/> when it is there and cannot be read.</summary>
    string? ReadSecret(string folder, string name);

    void StoreSecret(string folder, string name, string value);
    void DeleteSecret(string folder, string name);

    /// <summary>Where the secret is, in words for a message. Never the secret.</summary>
    string SecretPlace(string folder, string name);
}
