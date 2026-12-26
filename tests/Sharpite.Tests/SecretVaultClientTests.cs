using System.Security.Cryptography;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises client key isolation and snapshot compatibility.</summary>
public sealed class SecretVaultClientTests
{
    /// <summary>Clients keep signing keys separate from legacy values and persist only after save.</summary>
    [Fact]
    public void KeysAreIsolatedAndLegacyNamesSurviveUpgrade()
    {
        var directory = Directory.CreateTempSubdirectory("sharpite-vault-clients-");
        try
        {
            var path = Path.Combine(directory.FullName, "vault.dat");
            using (var original = SecretVault.Create(path, "password"u8))
            {
                original.Set("\0k\0first\0key", "old public value"u8);
                original.Save();
                Assert.Equal("SPVAULT1", System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(path), 0, 8));
            }
            byte[] publicKey;
            using (var vault = SecretVault.Open(path, "password"u8))
            {
                var first = vault.CreateClient("first");
                var second = vault.CreateClient("second");
                first.GenerateSigningKey("key");
                second.GenerateSigningKey("key");
                first.Set("token", "client value"u8);
                Assert.Null(second.Get("token"));
                Assert.Null(first.Get("key"));
                publicKey = first.GetSigningPublicKey("key");
                Assert.NotEqual(publicKey, second.GetSigningPublicKey("key"));
                using var verifier = ECDsa.Create();
                verifier.ImportSubjectPublicKeyInfo(publicKey, out _);
                Assert.True(verifier.VerifyData("message"u8, first.Sign("key", "message"u8.ToArray()), HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
                Assert.Equal("old public value"u8.ToArray(), vault.Get("\0k\0first\0key"));
                Assert.Null(vault.Get("first/key"));
                vault.Save();
                Assert.Equal("SPVAULT2", System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(path), 0, 8));
                vault.Lock();
                Assert.Throws<InvalidOperationException>(() => first.Sign("key", []));
            }
            using var reopened = SecretVault.Open(path, "password"u8);
            Assert.Equal(publicKey, reopened.OpenClient("first").GetSigningPublicKey("key"));
            Assert.Equal("client value"u8.ToArray(), reopened.OpenClient("first").Get("token"));
            Assert.Equal("old public value"u8.ToArray(), reopened.Get("\0k\0first\0key"));
            Assert.Throws<InvalidOperationException>(() => reopened.OpenClient("missing"));
            Assert.Throws<InvalidOperationException>(() => reopened.CreateClient("first"));
        }
        finally { directory.Delete(recursive: true); }
    }

    /// <summary>Unsaved upgrades do not replace the original snapshot.</summary>
    [Fact]
    public void UnsavedClientDoesNotChangeLegacySnapshot()
    {
        var directory = Directory.CreateTempSubdirectory("sharpite-vault-clients-");
        try
        {
            var path = Path.Combine(directory.FullName, "vault.dat");
            using (var vault = SecretVault.Create(path, "password"u8)) { vault.Set("old", "value"u8); vault.Save(); vault.CreateClient("unsaved"); }
            using var reopened = SecretVault.Open(path, "password"u8);
            Assert.Equal("value"u8.ToArray(), reopened.Get("old"));
            Assert.Throws<InvalidOperationException>(() => reopened.OpenClient("unsaved"));
            Assert.Equal("SPVAULT1", System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(path), 0, 8));
        }
        finally { directory.Delete(recursive: true); }
    }
}
