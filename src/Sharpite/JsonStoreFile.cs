using System.Text.Json;

namespace Sharpite;

internal static class JsonStoreFile
{
    private const int MaxFileSize = 1024 * 1024;
    private const int MaxDepth = 64;

    internal static void ValidateKey(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (key.Length > 256) throw new ArgumentOutOfRangeException(nameof(key));
    }

    internal static Dictionary<string, JsonElement>? Load(string path, StoreCodec? codec = null)
    {
        if (!File.Exists(path)) return null;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > MaxFileSize) throw new InvalidDataException("Settings file is too large.");
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = stream.Read(chunk, 0, chunk.Length)) != 0)
        {
            if (buffer.Length + read > MaxFileSize) throw new InvalidDataException("Settings file is too large.");
            buffer.Write(chunk, 0, read);
        }
        var bytes = Transform(buffer.ToArray(), codec?.Decode);
        try { return Parse(bytes); }
        catch (JsonException) when (codec is not null) { throw new InvalidDataException("Store codec returned invalid JSON."); }
    }

    private static Dictionary<string, JsonElement> Parse(byte[] bytes)
    {
        // The original stream-based reader accepted a UTF-8 byte order mark.
        var offset = bytes.AsSpan().StartsWith(System.Text.Encoding.UTF8.Preamble) ? 3 : 0;
        using var document = JsonDocument.Parse(bytes.AsMemory(offset), new JsonDocumentOptions { MaxDepth = MaxDepth });
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("Settings must be a JSON object.");
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (string.IsNullOrWhiteSpace(property.Name) || property.Name.Length > 256 || !values.TryAdd(property.Name, property.Value.Clone()))
                throw new JsonException("Settings contain an invalid or duplicate key.");
        }
        return values;
    }

    internal static byte[] Encode(IReadOnlyDictionary<string, JsonElement> values, StoreCodec? codec = null)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { MaxDepth = MaxDepth }))
        {
            writer.WriteStartObject();
            foreach (var (key, value) in values) { writer.WritePropertyName(key); value.WriteTo(writer); }
            writer.WriteEndObject();
        }
        if (buffer.Length > MaxFileSize) throw new InvalidDataException("Settings file would be too large.");
        return Transform(buffer.ToArray(), codec?.Encode);
    }

    private static byte[] Transform(byte[] input, Func<ReadOnlyMemory<byte>, byte[]>? transform)
    {
        if (transform is null) return input;
        byte[] output;
        try { output = transform(input) ?? throw new InvalidDataException(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { throw new InvalidDataException("Store codec failed."); }
        if (output.Length > MaxFileSize) throw new InvalidDataException("Store codec output is too large.");
        return (byte[])output.Clone();
    }

    internal static void Save(string path, byte[] bytes, bool userOnly = false)
    {
        var directory = Path.GetDirectoryName(path)!;
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (userOnly && !OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        else Directory.CreateDirectory(directory);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var stream = new FileStream(temporary, options);
        try
        {
            using (stream) stream.Write(bytes);
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
