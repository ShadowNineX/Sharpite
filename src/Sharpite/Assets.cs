using System.IO.Compression;
using System.Reflection;
using System.Text;

namespace Sharpite;

internal sealed record Asset(int Status, string Mime, byte[] Bytes)
{
    internal string? Headers { get; init; }
    internal AssetBody? Body { get; init; }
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
        ".wav" => "audio/wav",
        ".flac" => "audio/flac",
        ".ogg" or ".oga" => "audio/ogg",
        ".ogv" => "video/ogg",
        ".mp4" => "video/mp4",
        ".webm" => "video/webm",
        ".pdf" => "application/pdf",
        ".txt" => "text/plain",
        _ => "application/octet-stream"
    };
}

internal interface IComponentAssets
{
    byte[]? Read(string key);
}

internal sealed class AssetStore : IDisposable
{
    private readonly ZipArchive? archive;
    private readonly HashSet<string> allowed;
    private readonly string? directory;
    private readonly bool spa;
    private readonly DevelopmentAssetProxy? developmentProxy;
    public string? DevelopmentRoot { get; }
    public Uri? DevServer { get; }
    internal const string IndexFile = ".sharpite-assets";

    public static AssetStore Load(bool proxyDevelopmentAssets)
    {
        return Load(Assembly.GetEntryAssembly()!, proxyDevelopmentAssets, embeddedOnly: false);
    }

    internal static AssetStore LoadEmbedded(Assembly entry) => Load(entry, false, embeddedOnly: true);

    private static AssetStore Load(Assembly entry, bool proxyDevelopmentAssets, bool embeddedOnly)
    {
        using var config = entry.GetManifestResourceStream("Sharpite.Settings") ??
            throw new InvalidOperationException("Missing Sharpite build assets. Import Sharpite.targets in the app project.");
        using var reader = new StreamReader(config);
        var lines = reader.ReadToEnd().Split('\n');
        if (lines.Length < 4) throw new InvalidDataException("Invalid Sharpite asset settings.");
        if (embeddedOnly && lines[0] != "Embedded")
            throw new InvalidOperationException("The embedded webview requires packaged frontend assets.");
        var root = !embeddedOnly && lines[3] == "true" ? Environment.GetEnvironmentVariable("SHARPITE_DEV_ROOT") : null;
        return new AssetStore(entry.GetManifestResourceStream("Sharpite.Assets"),
            AppContext.BaseDirectory, lines[0], lines[1], lines[2] == "true", root,
            root is null ? null : Environment.GetEnvironmentVariable("SHARPITE_DEV_URL"), proxyDevelopmentAssets);
    }

    internal AssetStore(Stream? embedded, string basePath, string mode, string contract, bool spa,
        string? developmentRoot = null, string? serverUrl = null, bool proxyDevelopmentAssets = false)
    {
        this.spa = spa;
        if (developmentRoot is not null)
        {
            DevelopmentRoot = Path.GetFullPath(developmentRoot);
            if (serverUrl is not null)
            {
                var server = new Uri(serverUrl);
                if (server.Scheme != "http" || server.Host != "127.0.0.1" || server.IsDefaultPort ||
                    server.UserInfo.Length != 0 || server.PathAndQuery != "/" || server.Fragment.Length != 0)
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
        if (proxyDevelopmentAssets && DevServer is { } upstream) developmentProxy = new(upstream);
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
        if (!Valid(key)) return null;
        try
        {
            if (DevelopmentRoot is not null && DevServer is null && !key.StartsWith("sharpite/", StringComparison.Ordinal))
                return FrontendFiles.IsAsset(key) ? File.ReadAllBytes(Resolve(DevelopmentRoot, key)) : null;
            if (!allowed.Contains(key)) return null;
            if (directory is not null) return File.ReadAllBytes(Resolve(directory, key));
            lock (archive!)
            {
                using var stream = archive.GetEntry(key)!.Open();
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                return buffer.ToArray();
            }
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal Asset Serve(Uri uri, IComponentAssets? fallback = null)
    {
        var key = Uri.UnescapeDataString(uri.AbsolutePath[1..]);
        if (key.Length == 0 || key.EndsWith('/')) key += "index.html";
        if (!Valid(key)) return Asset.Missing;
        var data = Read(key) ?? fallback?.Read(key);
        if (data is null && !Path.HasExtension(key))
        {
            var index = key + "/index.html";
            data = Read(index) ?? (spa ? Read("index.html") : null);
            key = index;
        }
        return data is null ? Asset.Missing : new(200, Asset.ContentType(key), data);
    }
    internal Task<HttpResponseMessage>? ForwardDevelopmentAsset(HttpRequestMessage request, Uri appOrigin, CancellationToken token) =>
        developmentProxy?.ForwardAsync(request, appOrigin, token);

    public void Dispose()
    {
        developmentProxy?.Dispose();
        if (archive is not null) lock (archive) archive.Dispose();
    }
}
