using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.Json.Serialization;

namespace Sharpite;

public sealed partial class SharpiteApp
{
    /// <summary>Gets the app's local persistent settings.</summary>
    public SettingsStore Settings { get; }
}

/// <summary>Stores JSON values in an application-specific local file.</summary>
/// <remarks>Operations are synchronized within this process. Invalid files cause an exception and are preserved.</remarks>
public sealed class SettingsStore
{
    private const int MaxFileSize = 1024 * 1024;
    private const int MaxDepth = 64;
    private static readonly ConcurrentDictionary<string, object> Locks = new(StringComparer.OrdinalIgnoreCase);
    private readonly string path;
    private readonly object gate;

    internal static SettingsStore ForApp(string appId) => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), "Sharpite",
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(appId))), "settings.json"));

    internal static SettingsStore ForPath(string path) => new(path);

    private SettingsStore(string path)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new DirectoryNotFoundException("The local application data directory is unavailable.");
        this.path = Path.GetFullPath(path);
        gate = Locks.GetOrAdd(this.path, static _ => new object());
    }

    /// <summary>Reads a value using source-generated JSON metadata, or returns default when absent.</summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <param name="key">The setting key.</param>
    /// <param name="typeInfo">JSON metadata for the value type.</param>
    /// <returns>The stored value, or default.</returns>
    public T? Read<T>(string key, JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        var value = ReadJson(key);
        return value is null ? default : value.Value.Deserialize(typeInfo);
    }

    /// <summary>Writes a value using source-generated JSON metadata.</summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <param name="key">The setting key.</param>
    /// <param name="value">The value to store.</param>
    /// <param name="typeInfo">JSON metadata for the value type.</param>
    public void Write<T>(string key, T value, JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        WriteJson(key, JsonSerializer.SerializeToElement(value, typeInfo));
    }

    /// <summary>Reads a string, or null when absent.</summary>
    /// <param name="key">The setting key.</param>
    /// <returns>The stored string.</returns>
    public string? ReadString(string key) => ReadJson(key)?.GetString();
    /// <summary>Writes a string.</summary>
    /// <param name="key">The setting key.</param>
    /// <param name="value">The value.</param>
    public void WriteString(string key, string? value) => Write(key, value, SettingsJsonContext.Default.String);
    /// <summary>Reads a Boolean, or null when absent.</summary>
    /// <param name="key">The setting key.</param>
    /// <returns>The stored Boolean.</returns>
    public bool? ReadBoolean(string key) => ReadJson(key)?.GetBoolean();
    /// <summary>Writes a Boolean.</summary>
    /// <param name="key">The setting key.</param>
    /// <param name="value">The value.</param>
    public void WriteBoolean(string key, bool value) => Write(key, value, SettingsJsonContext.Default.Boolean);
    /// <summary>Reads an integer, or null when absent.</summary>
    /// <param name="key">The setting key.</param>
    /// <returns>The stored integer.</returns>
    public int? ReadInt32(string key) => ReadJson(key)?.GetInt32();
    /// <summary>Writes an integer.</summary>
    /// <param name="key">The setting key.</param>
    /// <param name="value">The value.</param>
    public void WriteInt32(string key, int value) => Write(key, value, SettingsJsonContext.Default.Int32);

    /// <summary>Removes a setting if present.</summary>
    /// <param name="key">The setting key.</param>
    /// <returns>Whether a setting was removed.</returns>
    public bool Remove(string key)
    {
        ValidateKey(key);
        lock (gate) { var values = Load(); if (!values.Remove(key)) return false; Save(values); return true; }
    }

    /// <summary>Removes all settings, preserving an invalid file.</summary>
    public void Clear()
    {
        lock (gate) { var values = Load(); if (values.Count == 0) return; values.Clear(); Save(values); }
    }

    internal JsonElement? ReadJson(string key)
    {
        ValidateKey(key);
        lock (gate) { var values = Load(); return values.TryGetValue(key, out var value) ? value : null; }
    }

    internal void WriteJson(string key, JsonElement value)
    {
        ValidateKey(key);
        lock (gate) { var values = Load(); values[key] = value.Clone(); Save(values); }
    }

    private static void ValidateKey(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (key.Length > 256) throw new ArgumentOutOfRangeException(nameof(key));
    }

    private Dictionary<string, JsonElement> Load()
    {
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (!File.Exists(path)) return values;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > MaxFileSize) throw new InvalidDataException("Settings file is too large.");
        using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = MaxDepth });
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("Settings must be a JSON object.");
        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (string.IsNullOrWhiteSpace(property.Name) || property.Name.Length > 256 || !values.TryAdd(property.Name, property.Value.Clone()))
                throw new JsonException("Settings contain an invalid or duplicate key.");
        }
        return values;
    }

    private void Save(Dictionary<string, JsonElement> values)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { MaxDepth = MaxDepth }))
        {
            writer.WriteStartObject();
            foreach (var (key, value) in values) { writer.WritePropertyName(key); value.WriteTo(writer); }
            writer.WriteEndObject();
        }
        if (buffer.Length > MaxFileSize) throw new InvalidDataException("Settings file would be too large.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllBytes(temporary, buffer.ToArray()); File.Move(temporary, path, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}

[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(int))]
internal partial class SettingsJsonContext : JsonSerializerContext;
