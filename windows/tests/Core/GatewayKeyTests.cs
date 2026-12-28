using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using SessionHopper.Platform;

namespace SessionHopper.Tests;

/// <summary>
/// The key part of GatewayTests.swift. Not here: testLinuxReadsSystemdCredentialThenDefaultFile, since this engine is for Windows and has
/// neither systemd credentials nor a default key file.
/// </summary>
public sealed class GatewayKeyTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "ash-keys-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly HopperEnvironment env;

    public GatewayKeyTests()
    {
        Directory.CreateDirectory(root);
        env = new(Path.Combine(root, "home"), Path.Combine(root, "state"), "sessionhopper");
    }

    public void Dispose() => TestFolders.Remove(root);

    private static Profile Gateway_(string name = "or", string? keyFile = null) =>
        new(name, "/p/base", false, kind: Gateway.OpenRouter, keyFile: keyFile);

    [Fact]
    public void TestKeyFileMustBePrivate()
    {
        var file = Path.Combine(root, "k", "or.key");
        var p = Gateway_(keyFile: file);
        Assert.Contains("no key file", Assert.Throws<HopperException>(() => Gateway.Key(p, env)).Message);
        Assert.Equal(env.Tilde(file), Gateway.StoreKey("sk-or-v1-abc\n", p, env));
        Assert.Equal("sk-or-v1-abc", Gateway.Key(p, env));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal([], Os.Files.OthersWithAccess(file)!);
            var rights = new FileInfo(file).GetAccessControl();
            rights.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Read, AccessControlType.Allow));
            new FileInfo(file).SetAccessControl(rights);
        }
        else
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }
        var refused = Assert.Throws<HopperException>(() => Gateway.Key(p, env)).Message;
        Assert.DoesNotContain("sk-or-v1-abc", refused);
        Assert.Throws<HopperException>(() => Gateway.StoreKey("not a key; rm -rf", p, env));

        // The message names the command that puts it right.
        var fix = refused[refused.IndexOf(OperatingSystem.IsWindows() ? "icacls" : "chmod", StringComparison.Ordinal)..].TrimEnd(')');
        var shell = OperatingSystem.IsWindows() ? new ProcessStartInfo("cmd.exe", $"/d /s /c \"{fix}\"") : new ProcessStartInfo("/bin/sh", ["-c", fix]);
        shell.RedirectStandardOutput = true;
        using (var run = Process.Start(shell)!) { run.StandardOutput.ReadToEnd(); run.WaitForExit(); }
        Assert.Equal("sk-or-v1-abc", Gateway.Key(p, env));
    }

    /// <summary>A key file in a folder others can open is private all the same.</summary>
    [Fact]
    public void AKeyFileInAnOpenFolderIsPrivate()
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "open"));
        if (OperatingSystem.IsWindows())
        {
            var rights = folder.GetAccessControl();
            rights.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.Modify, InheritanceFlags.ObjectInherit, 0, AccessControlType.Allow));
            folder.SetAccessControl(rights);
        }
        var p = Gateway_(keyFile: Path.Combine(folder.FullName, "or.key"));
        Gateway.StoreKey("first", p, env);
        Gateway.StoreKey("second", p, env);
        Assert.Equal("second", Gateway.Key(p, env));
        Assert.Single(folder.GetFiles());
        Gateway.DeleteKey(p, env);
        Gateway.DeleteKey(p, env);
        Assert.Empty(folder.GetFiles());
    }

    [Fact]
    public void WithoutAKeyFileTheKeyGoesToTheSecretStore()
    {
        Profile a = Gateway_("a"), b = Gateway_("b");
        var missing = Assert.Throws<HopperException>(() => Gateway.Key(a, env)).Message;
        Assert.Equal($"a: no key in the {Words.Keychain}. Add it: sessionhopper profiles key a < keyfile", missing);
        Assert.Equal(Gateway.KeySource(a, env), Gateway.StoreKey("  made-up-a\n", a, env));
        Assert.Equal("made-up-a", Gateway.Key(a, env));
        // Never another profile's key.
        Assert.Throws<HopperException>(() => Gateway.Key(b, env));
        Gateway.StoreKey("made-up-b", b, env);
        Gateway.DeleteKey(a, env);
        Gateway.DeleteKey(a, env);
        Assert.Throws<HopperException>(() => Gateway.Key(a, env));
        Assert.Equal("made-up-b", Gateway.Key(b, env));
        Assert.Contains(Path.Combine(env.Paths.Root, "secrets", "b"), Gateway.KeySource(b, env));
        Assert.DoesNotContain("made-up", Gateway.KeySource(b, env));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \n")]
    [InlineData("a b")]
    [InlineData("a\nb")]
    [InlineData("ключ")]
    public void WhatIsNoKeyIsNotStored(string text)
    {
        Assert.Throws<HopperException>(() => Gateway.StoreKey(text, Gateway_(), env));
        Assert.Throws<HopperException>(() => Gateway.StoreKey(new string('a', 513), Gateway_(), env));
        Assert.False(Directory.Exists(env.Paths.Root));
    }

    [Fact]
    public void AnEmptyKeyFileIsNoKey()
    {
        var file = Path.Combine(root, "or.key");
        Gateway.WritePrivate("\n"u8.ToArray(), file);
        Assert.Equal($"{file} is empty", Assert.Throws<HopperException>(() => Gateway.ReadKeyFile(file)).Message);
    }
}
