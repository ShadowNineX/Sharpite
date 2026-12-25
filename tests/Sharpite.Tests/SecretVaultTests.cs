using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises encrypted vault snapshots using synthetic values.</summary>
public sealed class SecretVaultTests
{
    /// <summary>Save persists copied values, while lock discards later changes and releases the snapshot.</summary>
    [Fact]
    public void SaveAndLockPreserveOnlyCommittedValues()
    {
        var directory = Directory.CreateTempSubdirectory("sharpite-vault-test-");
        try
        {
            var path = Path.Combine(directory.FullName, "vault.dat");
            byte[] password = "synthetic test password"u8.ToArray();
            byte[] value = "synthetic value"u8.ToArray();
            using var vault = SecretVault.Create(path, password);
            vault.Set("entry", value); value[0] = 0;
            var copy = vault.Get("entry")!; copy[0] = 0;
            Assert.Equal("synthetic value", Encoding.UTF8.GetString(vault.Get("entry")!));
            vault.Save();
            Assert.DoesNotContain("synthetic value", Encoding.UTF8.GetString(File.ReadAllBytes(path)));
            vault.Set("entry", "unsaved"u8);
            vault.Lock();
            Assert.True(vault.IsLocked);
            Assert.Throws<InvalidOperationException>(() => vault.Get("entry"));
            using var reopened = SecretVault.Open(path, password);
            Assert.Equal("synthetic value", Encoding.UTF8.GetString(reopened.Get("entry")!));
            Assert.True(reopened.Remove("entry"));
            Assert.False(reopened.Remove("missing"));
            reopened.Save(); reopened.Lock();
            using var empty = SecretVault.Open(path, password);
            Assert.Null(empty.Get("entry"));
        }
        finally { directory.Delete(recursive: true); }
    }

    /// <summary>The snapshot bound applies before mutating entries and is reclaimed on deletion.</summary>
    [Fact]
    public void BoundsBufferedEntriesAndPreservesEarlierValues()
    {
        var directory = Directory.CreateTempSubdirectory("sharpite-vault-test-");
        try
        {
            var path = Path.Combine(directory.FullName, "vault.dat");
            using var vault = SecretVault.Create(path, "synthetic"u8);
            byte[] data = new byte[1024 * 1024];
            for (var index = 0; index < 15; index++) vault.Set("entry" + index, data);
            vault.Set("早安", "old"u8);
            Assert.Throws<InvalidOperationException>(() => vault.Set("早安", data));
            Assert.Equal("old"u8.ToArray(), vault.Get("早安"));
            Assert.True(vault.Remove("entry1"));
            vault.Set("早安", data);
            data[0] = 1;
            vault.Save();
            vault.Lock();
            using var reopened = SecretVault.Open(path, "synthetic"u8);
            Assert.Equal(0, reopened.Get("早安")![0]);
        }
        finally { directory.Delete(recursive: true); }
    }

    /// <summary>Wrong passwords and modified authenticated snapshots cannot be opened.</summary>
    [Fact]
    public void RejectsWrongPasswordAndTampering()
    {
        var directory = Directory.CreateTempSubdirectory("sharpite-vault-test-");
        try
        {
            var path = Path.Combine(directory.FullName, "vault.dat");
            using (var vault = SecretVault.Create(path, "password one"u8)) { vault.Set("a", "value"u8); vault.Save(); }
            Assert.ThrowsAny<CryptographicException>(() => SecretVault.Open(path, "password two"u8));
            var bytes = File.ReadAllBytes(path); bytes[^1] ^= 1; File.WriteAllBytes(path, bytes);
            Assert.ThrowsAny<CryptographicException>(() => SecretVault.Open(path, "password one"u8));
        }
        finally { directory.Delete(recursive: true); }
    }

    /// <summary>One cooperative owner holds the snapshot, and creating never replaces an existing vault.</summary>
    [Fact]
    public void PreventsConcurrentOwnerAndOverwrite()
    {
        var directory = Directory.CreateTempSubdirectory("sharpite-vault-test-");
        try
        {
            var path = Path.Combine(directory.FullName, "vault.dat");
            using var vault = SecretVault.Create(path, "synthetic"u8);
            Assert.ThrowsAny<IOException>(() => SecretVault.Open(path, "synthetic"u8));
            vault.Lock();
            Assert.ThrowsAny<IOException>(() => SecretVault.Create(path, "synthetic"u8));
            using var reopened = SecretVault.Open(path, "synthetic"u8);
            Assert.Null(reopened.Get("missing"));
        }
        finally { directory.Delete(recursive: true); }
    }
}
