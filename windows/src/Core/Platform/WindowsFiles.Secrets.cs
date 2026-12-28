using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;

namespace SessionHopper.Platform;

/// <summary>Secrets: one file each, encrypted by Windows for this user (DPAPI). The name goes into the encryption, so a file cannot stand in for another.</summary>
internal sealed unsafe partial class WindowsFiles
{
    public string? ReadSecret(string folder, string name)
    {
        var file = SecretFile(folder, name);
        byte[]? stored;
        try { stored = Read(file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new HopperException($"cannot read the stored secret \"{name}\": {e.Message}"); }
        if (stored is null) return null;
        if (Crypt(stored, name, encrypt: false, out _) is not { } plain)
            throw new HopperException($"the stored secret \"{name}\" cannot be decrypted: it belongs to another Windows user or PC, or {file} is damaged. Store it again");
        var text = Encoding.UTF8.GetString(plain);
        CryptographicOperations.ZeroMemory(plain);
        return text;
    }

    public void StoreSecret(string folder, string name, string value)
    {
        var file = SecretFile(folder, name);
        var plain = Encoding.UTF8.GetBytes(value);
        var data = Crypt(plain, name, encrypt: true, out var error);
        CryptographicOperations.ZeroMemory(plain);
        if (data is null) throw new HopperException($"cannot encrypt the secret \"{name}\": {Marshal.GetPInvokeErrorMessage(error)}");
        ReplacePrivate(file, data);
    }

    public void DeleteSecret(string folder, string name) => Remove(SecretFile(folder, name));

    public string SecretPlace(string folder, string name) => $"{Words.Keychain} ({SecretFile(folder, name)})";

    private static string SecretFile(string folder, string name)
    {
        var file = Path.Combine(Path.GetFullPath(folder), name);
        // Windows cuts dots at the end and turns `nul` and the like into devices: then the full path is another one.
        if (name.Length == 0 || !name.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.') || Path.GetFullPath(file) != file)
            throw new HopperException($"\"{name}\" cannot name a secret");
        return file;
    }

    private static byte[]? Crypt(byte[] input, string name, bool encrypt, out int error)
    {
        const uint noQuestions = 1;
        fixed (byte* data = input, extra = Encoding.UTF8.GetBytes(name))
        {
            Blob source = new(input.Length, data), entropy = new(Encoding.UTF8.GetByteCount(name), extra), result;
            var ok = encrypt ? CryptProtectData(&source, 0, &entropy, 0, 0, noQuestions, &result) : CryptUnprotectData(&source, 0, &entropy, 0, 0, noQuestions, &result);
            error = ok ? 0 : Marshal.GetLastPInvokeError();
            if (!ok) return null;
            var output = new Span<byte>(result.Data, result.Size);
            var copy = output.ToArray();
            CryptographicOperations.ZeroMemory(output);
            Marshal.FreeHGlobal((nint)result.Data);
            return copy;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Blob(int size, byte* data)
    {
        internal readonly int Size = size;
        internal readonly byte* Data = data;
    }

    [LibraryImport("crypt32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptProtectData(Blob* data, nint about, Blob* entropy, nint reserved, nint prompt, uint flags, Blob* result);

    [LibraryImport("crypt32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptUnprotectData(Blob* data, nint about, Blob* entropy, nint reserved, nint prompt, uint flags, Blob* result);
}
