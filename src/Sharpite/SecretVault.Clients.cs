using System.Security.Cryptography;

namespace Sharpite;

public sealed partial class SecretVault
{
    private void SetCore(string name, ReadOnlySpan<byte> value, int nameLength)
    {
        values.TryGetValue(name, out var previous);
        if (values.Count >= 100_000 && previous is null) throw new InvalidOperationException("Vault has too many entries.");
        int length = encodedLength + value.Length + (previous is null ? 8 + nameLength : -previous.Length);
        if (length + (version2 ? protectedLength : 0) > MaxSnapshot - HeaderSize - TagSize) throw new InvalidOperationException("Vault snapshot is too large.");
        values[name] = value.ToArray();
        if (previous is not null) CryptographicOperations.ZeroMemory(previous);
        encodedLength = length;
    }

    /// <summary>Creates a named client in memory. Save the vault to persist it.</summary>
    public SecretVaultClient CreateClient(string name)
    {
        ValidateClientName(name);
        lock (gate)
        {
            CheckUnlocked();
            var marker = "c\0" + name;
            if (protectedValues.ContainsKey(marker)) throw new InvalidOperationException("Vault client already exists.");
            SetProtected(marker, []);
            return new(this, name);
        }
    }

    /// <summary>Loads an existing named client.</summary>
    public SecretVaultClient OpenClient(string name)
    {
        ValidateClientName(name);
        lock (gate) { CheckUnlocked(); RequireClient(name); return new(this, name); }
    }

    private static void ValidateClientName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Contains('\0') || Utf8.GetByteCount(name) > 400) throw new ArgumentException("Invalid vault client or record name.", nameof(name));
    }

    private void RequireClient(string name)
    {
        if (!protectedValues.ContainsKey("c\0" + name)) throw new InvalidOperationException("Vault client does not exist.");
    }

    private void SetProtected(string name, ReadOnlySpan<byte> value)
    {
        var nameLength = Utf8.GetByteCount(name);
        if (nameLength > 1024 || value.Length > 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(value));
        protectedValues.TryGetValue(name, out var previous);
        if (protectedValues.Count >= 100_000 && previous is null) throw new InvalidOperationException("Vault has too many protected entries.");
        var length = protectedLength + value.Length + (previous is null ? 8 + nameLength : -previous.Length);
        if (encodedLength + length > MaxSnapshot - HeaderSize - TagSize) throw new InvalidOperationException("Vault snapshot is too large.");
        protectedValues[name] = value.ToArray();
        if (previous is not null) CryptographicOperations.ZeroMemory(previous);
        protectedLength = length;
        version2 = true;
    }

    internal void GenerateClientKey(string client, string name)
    {
        ValidateClientName(name);
        lock (gate)
        {
            CheckUnlocked(); RequireClient(client);
            var record = "k\0" + client + "\0" + name;
            if (protectedValues.ContainsKey(record)) throw new InvalidOperationException("Key already exists.");
            using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var secret = ecdsa.ExportPkcs8PrivateKey();
            try { SetProtected(record, secret); } finally { CryptographicOperations.ZeroMemory(secret); }
        }
    }

    internal void SetClientValue(string client, string name, ReadOnlySpan<byte> value)
    {
        ValidateClientName(name);
        lock (gate) { CheckUnlocked(); RequireClient(client); SetProtected("v\0" + client + "\0" + name, value); }
    }

    internal byte[]? GetClientValue(string client, string name)
    {
        ValidateClientName(name);
        lock (gate)
        {
            CheckUnlocked(); RequireClient(client);
            return protectedValues.TryGetValue("v\0" + client + "\0" + name, out var value) ? value.ToArray() : null;
        }
    }

    internal bool RemoveClientRecord(string client, string name, bool key)
    {
        ValidateClientName(name);
        lock (gate)
        {
            CheckUnlocked(); RequireClient(client);
            var record = (key ? "k\0" : "v\0") + client + "\0" + name;
            if (!protectedValues.Remove(record, out var value)) return false;
            protectedLength -= 8 + Utf8.GetByteCount(record) + value.Length;
            CryptographicOperations.ZeroMemory(value);
            return true;
        }
    }

    internal byte[] UseClientKey(string client, string name, byte[]? data)
    {
        ValidateClientName(name);
        lock (gate)
        {
            CheckUnlocked(); RequireClient(client);
            if (!protectedValues.TryGetValue("k\0" + client + "\0" + name, out var secret)) throw new InvalidOperationException("Key does not exist.");
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportPkcs8PrivateKey(secret, out var read);
            if (read != secret.Length) throw new InvalidDataException("Invalid protected key.");
            return data is null ? ecdsa.ExportSubjectPublicKeyInfo() :
                ecdsa.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
    }
}

/// <summary>A named backend-only vault client with non-exportable signing-key operations.</summary>
public sealed class SecretVaultClient
{
    private readonly SecretVault vault;
    private readonly string name;
    internal SecretVaultClient(SecretVault vault, string name) => (this.vault, this.name) = (vault, name);
    /// <summary>Stores a readable value within this client. Save the vault to persist it.</summary>
    /// <param name="key">The record name.</param>
    /// <param name="value">Bytes to copy.</param>
    public void Set(string key, ReadOnlySpan<byte> value) => vault.SetClientValue(name, key, value);
    /// <summary>Returns a copy of a client value, or null if absent. The caller should clear the returned bytes.</summary>
    /// <param name="key">The record name.</param>
    /// <returns>A copy of the value, or null.</returns>
    public byte[]? Get(string key) => vault.GetClientValue(name, key);
    /// <summary>Removes a client value in memory.</summary>
    /// <param name="key">The record name.</param>
    /// <returns>Whether a value was removed.</returns>
    public bool Remove(string key) => vault.RemoveClientRecord(name, key, false);
    /// <summary>Removes a protected signing key in memory.</summary>
    /// <param name="key">The key name.</param>
    /// <returns>Whether a key was removed.</returns>
    public bool RemoveSigningKey(string key) => vault.RemoveClientRecord(name, key, true);
    /// <summary>Generates a new P-256 signing key without exporting its private bytes.</summary>
    /// <param name="key">A unique key name within this client.</param>
    public void GenerateSigningKey(string key) => vault.GenerateClientKey(name, key);
    /// <summary>Exports a signing key's public SubjectPublicKeyInfo bytes.</summary>
    /// <param name="key">The key name.</param>
    /// <returns>The public key.</returns>
    public byte[] GetSigningPublicKey(string key) => vault.UseClientKey(name, key, null);
    /// <summary>Signs data using P-256 and SHA-256, with a fixed-width P1363 signature.</summary>
    /// <param name="key">The key name.</param>
    /// <param name="data">The bytes to sign.</param>
    /// <returns>The signature.</returns>
    public byte[] Sign(string key, byte[] data) { ArgumentNullException.ThrowIfNull(data); return vault.UseClientKey(name, key, data); }
}
