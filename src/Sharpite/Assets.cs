using System.IO.Compression;
using System.Reflection;
using System.Text;

namespace Sharpite;

internal sealed record Asset(int Status, string Mime, byte[] Bytes)
{
    internal static readonly Asset Missing = new(404, "text/plain", "Resource not found"u8.ToArray());
    internal static string ContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".html" or ".htm" => "text/html",
        ".js" or ".mjs" => "text/javascript",
        ".css" => "text/css",
        ".json" => "application/json",
        ".wasm" => "application/wasm",
        ".svg" => "image/svg+xml",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".avif" => "image/avif",
        ".ico" => "image/x-icon",
        ".gif" => "image/gif",
        ".woff" => "font/woff",
        ".woff2" => "font/woff2",
        ".ttf" => "font/ttf",
        ".mp3" => "audio/mpeg",
        ".mp4" => "video/mp4",
        ".webm" => "video/webm",
        ".txt" => "text/plain",
        _ => "application/octet-stream"
    };
}

internal sealed class AssetStore : IDisposable
{
    private readonly ZipArchive? archive;
    private readonly HashSet<string> allowed;
    private readonly string? directory;
    private readonly bool spa;
    public string? DevelopmentRoot { get; }
    public Uri? DevServer { get; }
    internal const string IndexFile = ".sharpite-assets";

    public static AssetStore Load()
    {
        var entry = Assembly.GetEntryAssembly()!;
        using var config = entry.GetManifestResourceStream("Sharpite.Settings") ??
            throw new InvalidOperationException("Missing Sharpite build assets. Import Sharpite.targets in the app project.");
        using var reader = new StreamReader(config);
        var lines = reader.ReadToEnd().Split('\n');
        if (lines.Length < 4) throw new InvalidDataException("Invalid Sharpite asset settings.");
        return new AssetStore(entry.GetManifestResourceStream("Sharpite.Assets"),
            AppContext.BaseDirectory, lines[0], lines[1], lines[2] == "true", lines[3] == "true");
    }

    internal AssetStore(Stream? embedded, string basePath, string mode, string contract, bool spa, bool development)
    {
        this.spa = spa;
        if (development && Environment.GetEnvironmentVariable("SHARPITE_DEV_ROOT") is { } dev)
        {
            DevelopmentRoot = Path.GetFullPath(dev);
            if (Environment.GetEnvironmentVariable("SHARPITE_DEV_URL") is { } url)
            {
                var server = new Uri(url);
                if (server.Scheme != "http" || server.Host != "127.0.0.1" || server.IsDefaultPort)
                    throw new InvalidDataException("The Vite server must be on the session's loopback port.");
                DevServer = server;
            }
        }
        if (mode == "Embedded")
        {
            archive = new ZipArchive(embedded ?? throw new InvalidDataException("Missing embedded assets."), ZipArchiveMode.Read);
            allowed = archive.Entries.Select(e => e.FullName).ToHashSet(StringComparer.Ordinal);
        }
        else if (mode == "External")
        {
            directory = Path.Combine(basePath, "frontend");
            var manifest = File.ReadAllLines(Resolve(directory, IndexFile));
            if (manifest.Length == 0 || manifest[0] != contract)
                throw new InvalidDataException("The external frontend contract does not match this host. Republish the frontend.");
            allowed = manifest.Skip(1).ToHashSet(StringComparer.Ordinal);
            if (allowed.Any(path => !Valid(path) || path == IndexFile))
                throw new InvalidDataException("Invalid external asset name.");
        }
        else throw new InvalidDataException($"Unknown asset mode '{mode}'.");
        if (DevServer is null && Read("index.html") is null)
            throw new FileNotFoundException("Missing frontend/index.html. Republish the app assets.");
    }

    private static bool Valid(string path) => path.Length > 0 && !path.Contains('\\') &&
        !path.Contains(':') && !path.Contains('\0') && !path.Split('/').Any(s => s is "" or "." or "..");

    private static string Resolve(string root, string key)
    {
        if (!Valid(key)) throw new InvalidDataException("Invalid asset path.");
        var file = root;
        foreach (var part in new[] { "" }.Concat(key.Split('/')))
        {
            if (part != "") file = Path.Combine(file, part);
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Asset links are not allowed.");
        }
        return file;
    }

    internal byte[]? Read(string key)
    {
        if (!Valid(key) || !allowed.Contains(key)) return null;
        try
        {
            if (DevelopmentRoot is not null && !key.StartsWith("sharpite/", StringComparison.Ordinal)
                && File.Exists(Path.Combine(DevelopmentRoot, key)))
                return File.ReadAllBytes(Resolve(DevelopmentRoot, key));
            if (directory is not null) return File.ReadAllBytes(Resolve(directory, key));
            using var stream = archive!.GetEntry(key)!.Open();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            return buffer.ToArray();
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal Asset Serve(Uri uri, Func<string, byte[]?>? fallback = null)
    {
        var key = Uri.UnescapeDataString(uri.AbsolutePath[1..]);
        if (key.Length == 0 || key.EndsWith('/')) key += "index.html";
        if (!Valid(key)) return Asset.Missing;
        var data = Read(key) ?? fallback?.Invoke(key);
        if (data is null && !Path.HasExtension(key))
        {
            var index = key + "/index.html";
            data = Read(index) ?? (spa ? Read("index.html") : null);
            key = index;
        }
        return data is null ? Asset.Missing : new(200, Asset.ContentType(key), data);
    }
    public void Dispose() => archive?.Dispose();
}
