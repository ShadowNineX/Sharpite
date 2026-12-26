using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Sharpite;

/// <summary>A password-protected, explicitly saved store of named byte values.</summary>
/// <remarks>Each unlocked instance holds an exclusive cooperative lock on its snapshot. Dispose or lock it when finished.</remarks>
public sealed partial class SecretVault : IDisposable
{
    private const int Iterations = 600_000;
    private const int HeaderSize = 8 + 16 + 12;
    private const int TagSize = 16;
    private const int MaxSnapshot = 16 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static ReadOnlySpan<byte> Magic => "SPVAULT1"u8;
    private static ReadOnlySpan<byte> MagicV2 => "SPVAULT2"u8;
    private readonly object gate = new();
    private readonly string path;
    private readonly FileStream ownership;
    private readonly byte[] key;
    private readonly byte[] salt;
    private readonly Dictionary<string, byte[]> values;
    private Dictionary<string, byte[]> protectedValues = new(StringComparer.Ordinal);
    private int encodedLength;
    private int protectedLength = sizeof(int);
    private bool locked;
    private bool version2;

    private SecretVault(string path, FileStream ownership, byte[] key, byte[] salt, Dictionary<string, byte[]> values)
    {
        (this.path, this.ownership, this.key, this.salt, this.values) = (path, ownership, key, salt, values);
        encodedLength = sizeof(int) + values.Sum(entry => 8 + Utf8.GetByteCount(entry.Key) + entry.Value.Length);
    }

    /// <summary>Creates a new encrypted snapshot; the path must not already exist. The password bytes remain owned by the caller.</summary>
    public static SecretVault Create(string path, ReadOnlySpan<byte> password)
    {
        ValidatePassword(password);
        var fullPath = Path.GetFullPath(path);
        var ownership = Acquire(fullPath);
        SecretVault? vault = null;
        try
        {
            if (Path.Exists(fullPath)) throw new IOException("Vault snapshot already exists.");
            var salt = RandomNumberGenerator.GetBytes(16);
            var key = Derive(password, salt);
            vault = new(fullPath, ownership, key, salt, new(StringComparer.Ordinal));
            vault.WriteSnapshot(overwrite: false);
            return vault;
        }
        catch { if (vault is not null) vault.Dispose(); else ownership.Dispose(); throw; }
    }

    /// <summary>Unlocks an existing snapshot. Incorrect passwords or modified snapshots fail authentication.</summary>
    public static SecretVault Open(string path, ReadOnlySpan<byte> password)
    {
        ValidatePassword(password);
        var fullPath = Path.GetFullPath(path);
        var ownership = Acquire(fullPath);
        byte[]? key = null;
        byte[]? plaintext = null;
        try
        {
            using var file = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            long size = file.Length;
            if (size < HeaderSize + TagSize || size > MaxSnapshot) throw new InvalidDataException("Invalid vault snapshot length.");
            var snapshot = new byte[(int)size]; file.ReadExactly(snapshot);
            var modern = snapshot.AsSpan(0, 8).SequenceEqual(MagicV2);
            if (!modern && !snapshot.AsSpan(0, 8).SequenceEqual(Magic)) throw new InvalidDataException("Unsupported vault snapshot format.");
            var salt = snapshot.AsSpan(8, 16).ToArray();
            key = Derive(password, salt);
            int length = snapshot.Length - HeaderSize - TagSize;
            plaintext = new byte[length];
            using (var cipher = new AesGcm(key, TagSize))
                cipher.Decrypt(snapshot.AsSpan(24, 12), snapshot.AsSpan(HeaderSize, length), snapshot.AsSpan(HeaderSize + length, TagSize), plaintext, snapshot.AsSpan(0, HeaderSize));
            ReadOnlySpan<byte> remaining = plaintext;
            var entries = Decode(ref remaining);
            Dictionary<string, byte[]>? protectedEntries = null;
            try
            {
                protectedEntries = modern ? Decode(ref remaining) : new(StringComparer.Ordinal);
                if (!remaining.IsEmpty) throw new InvalidDataException("Unexpected vault data.");
            }
            catch
            {
                foreach (var value in entries.Values) CryptographicOperations.ZeroMemory(value);
                if (protectedEntries is not null) foreach (var value in protectedEntries.Values) CryptographicOperations.ZeroMemory(value);
                throw;
            }
            var result = new SecretVault(fullPath, ownership, key, salt, entries);
            result.version2 = modern;
            result.protectedValues = protectedEntries;
            result.protectedLength = sizeof(int) + protectedEntries.Sum(entry => 8 + Utf8.GetByteCount(entry.Key) + entry.Value.Length);
            key = null;
            return result;
        }
        catch { ownership.Dispose(); throw; }
        finally
        {
            if (key is not null) CryptographicOperations.ZeroMemory(key);
            if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    /// <summary>Indicates whether this instance has been locked or disposed.</summary>
    public bool IsLocked { get { lock (gate) return locked; } }

    /// <summary>Stores a copy of a value in memory. Call <see cref="Save"/> to persist changes.</summary>
    public void Set(string name, ReadOnlySpan<byte> value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        int nameLength = Utf8.GetByteCount(name);
        if (nameLength > 1024) throw new ArgumentOutOfRangeException(nameof(name), "Vault entry name is too long.");
        if (value.Length > 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(value), "Vault entry is too large.");
        lock (gate)
        {
            CheckUnlocked();
            SetCore(name, value, nameLength);
        }
    }

    /// <summary>Returns a copy of a value, or null if absent. The caller owns and should clear the returned bytes.</summary>
    public byte[]? Get(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock (gate) { CheckUnlocked(); return values.TryGetValue(name, out var value) ? value.ToArray() : null; }
    }

    /// <summary>Removes an in-memory value. Call <see cref="Save"/> to persist the removal.</summary>
    public bool Remove(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock (gate)
        {
            CheckUnlocked();
            if (!values.Remove(name, out var value)) return false;
            encodedLength -= 8 + Utf8.GetByteCount(name) + value.Length;
            CryptographicOperations.ZeroMemory(value);
            return true;
        }
    }

    /// <summary>Encrypts and atomically replaces the snapshot with the current values.</summary>
    public void Save() { lock (gate) { CheckUnlocked(); WriteSnapshot(overwrite: true); } }

    /// <summary>Discards unsaved changes, clears owned secret buffers, and releases the snapshot lock.</summary>
    public void Lock()
    {
        lock (gate)
        {
            if (locked) return;
            locked = true;
            foreach (var value in values.Values) CryptographicOperations.ZeroMemory(value);
            foreach (var value in protectedValues.Values) CryptographicOperations.ZeroMemory(value);
            protectedValues.Clear();
            values.Clear(); CryptographicOperations.ZeroMemory(key); ownership.Dispose();
        }
    }

    /// <summary>Locks this instance and discards unsaved changes.</summary>
    public void Dispose() => Lock();

    private void CheckUnlocked() { if (locked) throw new InvalidOperationException("The vault is locked."); }
    private static void ValidatePassword(ReadOnlySpan<byte> password)
    {
        if (password.IsEmpty) throw new ArgumentException("A nonempty vault password is required.", nameof(password));
    }
    private static byte[] Derive(ReadOnlySpan<byte> password, byte[] salt) => Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
    private static FileStream Acquire(string path) => new(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    private void WriteSnapshot(bool overwrite)
    {
        var plaintext = new byte[encodedLength + (version2 ? protectedLength : 0)];
        try
        {
            Encode(values, plaintext.AsSpan(0, encodedLength));
            if (version2) Encode(protectedValues, plaintext.AsSpan(encodedLength));
            var snapshot = new byte[HeaderSize + plaintext.Length + TagSize];
            (version2 ? MagicV2 : Magic).CopyTo(snapshot); salt.CopyTo(snapshot, 8); RandomNumberGenerator.Fill(snapshot.AsSpan(24, 12));
            using (var cipher = new AesGcm(key, TagSize))
                cipher.Encrypt(snapshot.AsSpan(24, 12), plaintext, snapshot.AsSpan(HeaderSize, plaintext.Length), snapshot.AsSpan(HeaderSize + plaintext.Length, TagSize), snapshot.AsSpan(0, HeaderSize));
            var temp = Path.Combine(Path.GetDirectoryName(path)!, ".sharpite-vault-" + Guid.NewGuid().ToString("N"));
            try
            {
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using (var file = new FileStream(temp, options)) { file.Write(snapshot); file.Flush(flushToDisk: true); }
                File.Move(temp, path, overwrite);
            }
            finally { File.Delete(temp); }
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    private static void Encode(Dictionary<string, byte[]> entries, Span<byte> destination)
    {
        BinaryPrimitives.WriteInt32LittleEndian(destination, entries.Count);
        destination = destination[4..];
        foreach (var (name, value) in entries)
        {
            int length = Utf8.GetBytes(name, destination[4..]);
            BinaryPrimitives.WriteInt32LittleEndian(destination, length);
            destination = destination[(4 + length)..];
            BinaryPrimitives.WriteInt32LittleEndian(destination, value.Length);
            value.CopyTo(destination[4..]);
            destination = destination[(4 + value.Length)..];
        }
    }

    private static Dictionary<string, byte[]> Decode(ref ReadOnlySpan<byte> data)
    {
        var entries = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        try
        {
            int count = ReadLength(ref data, 100_000);
            for (int i = 0; i < count; i++)
            {
                int keyLength = ReadLength(ref data, 1024);
                if (keyLength == 0 || data.Length < keyLength) throw new InvalidDataException("Invalid vault entry.");
                var name = Utf8.GetString(data[..keyLength]); data = data[keyLength..];
                if (string.IsNullOrWhiteSpace(name)) throw new InvalidDataException("Invalid vault entry name.");
                int length = ReadLength(ref data, 1024 * 1024);
                if (data.Length < length || entries.ContainsKey(name)) throw new InvalidDataException("Invalid vault entry.");
                entries.Add(name, data[..length].ToArray());
                data = data[length..];
            }
            return entries;
        }
        catch { foreach (var value in entries.Values) CryptographicOperations.ZeroMemory(value); throw; }
    }

    private static int ReadLength(ref ReadOnlySpan<byte> data, int max)
    {
        if (data.Length < 4) throw new InvalidDataException("Incomplete vault data.");
        int length = BinaryPrimitives.ReadInt32LittleEndian(data); data = data[4..];
        if (length < 0 || length > max) throw new InvalidDataException("Invalid vault data length.");
        return length;
    }
}
