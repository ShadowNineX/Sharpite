using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Sharpite.Cli;

internal static class Packaging
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".html", ".htm", ".js", ".css", ".mjs", ".png", ".svg", ".jpg", ".jpeg", ".gif",
        ".webp", ".ico", ".avif", ".woff", ".woff2", ".ttf", ".json", ".txt", ".mp3",
        ".mp4", ".webm", ".wasm"
    };

    internal static async Task CreateAsync(string[] args, CancellationToken token)
    {
        if (args is not [var project, var output, var frontend, var mode, var spa, var debug,
            var obfuscate, var minify, var provider]) throw new ArgumentException("Expected asset build options.");
        if (mode is not ("Embedded" or "External")) throw new ArgumentException("SharpiteAssetMode must be Embedded or External.");
        if (frontend is not ("Html" or "Vite" or "Razor")) throw new ArgumentException("SharpiteFrontend must be Html, Vite or Razor.");

        var root = Path.Combine(project, "frontend");
        var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        var source = root;
        if (frontend == "Vite")
        {
            var bin = Path.Combine(root, "node_modules", "vite", "bin", "vite.js");
            if (!File.Exists(bin)) throw new FileNotFoundException("Run bun install inside frontend/ to install Vite.");
            var build = new ProcessStartInfo("node", [bin, "build"]) { WorkingDirectory = root };
            // Use an isolated output directory. Never clear or merge with the developer's existing dist folder.
            source = Path.Combine(output, "vite");
            build.ArgumentList.Add("--outDir");
            build.ArgumentList.Add(source);
            build.ArgumentList.Add("--emptyOutDir");
            build.Environment["SHARPITE_BINDINGS"] = output;
            build.Environment["SHARPITE_OBFUSCATE"] = obfuscate;
            build.Environment["SHARPITE_OBFUSCATOR_MODULE"] = provider;
            if (await Program.RunAsync(build, token) != 0) throw new InvalidOperationException("Vite build failed.");
        }
        if (!Directory.Exists(source)) throw new DirectoryNotFoundException($"Missing frontend directory {source}.");
        foreach (var path in Inputs(source))
        {
            var key = Path.GetRelativePath(source, path).Replace('\\', '/');
            var extension = Path.GetExtension(key);
            if (!Extensions.Contains(extension) || key.StartsWith("sharpite/", StringComparison.OrdinalIgnoreCase)) continue;
            var bytes = File.ReadAllBytes(path);
            if (obfuscate == "true" && frontend != "Vite" && extension is ".js" or ".mjs")
            {
                var tool = Path.Combine(Path.GetDirectoryName(provider)!, "transform.js");
                var transformed = Path.Combine(output, "obfuscated", key);
                Directory.CreateDirectory(Path.GetDirectoryName(transformed)!);
                if (await Program.RunAsync(new("node", [tool, path, transformed]) { WorkingDirectory = root }, token) != 0)
                    throw new InvalidOperationException("Obfuscation failed. Check the optional TypeScript installation in frontend/.");
                bytes = File.ReadAllBytes(transformed);
            }
            if (minify == "true" && extension is ".html" or ".css")
            {
                // Keep text nodes, CSS strings, preformatted blocks and inline scripts intact.
                var text = Encoding.UTF8.GetString(bytes).Trim();
                if (extension == ".html")
                    text = Regex.Replace(text, @"(?i)(</?(?:html|head|body)\b[^>]*>)\s+(?=<)", "$1");
                bytes = Encoding.UTF8.GetBytes(text);
            }
            files.Add(key, bytes);
        }
        if (!files.ContainsKey("index.html")) throw new FileNotFoundException($"Missing {source}/index.html.");
        var bindings = File.ReadAllBytes(Path.Combine(output, "bindings.js"));
        if (frontend != "Vite") files.Add("sharpite/bindings.js", bindings);
        var contract = "sharpite-1-" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(output, "bindings.d.ts"))));
        Write(Path.Combine(output, "settings.txt"), Encoding.UTF8.GetBytes($"{mode}\n{contract}\n{spa}\n{debug}\n"));
        if (mode == "External")
        {
            var folder = Path.Combine(output, "external");
            foreach (var (name, data) in files) Write(Path.Combine(folder, name), data);
            Write(Path.Combine(folder, ".sharpite-assets"), Encoding.UTF8.GetBytes(string.Join('\n', files.Keys.Prepend(contract))));
        }
        else
        {
            using var memory = new MemoryStream();
            using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, true))
                foreach (var (name, data) in files)
                {
                    var item = zip.CreateEntry(name, CompressionLevel.Fastest);
                    item.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
                    using var stream = item.Open();
                    stream.Write(data);
                }
            Write(Path.Combine(output, "frontend.zip"), memory.ToArray());
        }
    }

    private static IEnumerable<string> Inputs(string directory)
    {
        foreach (var path in Directory.EnumerateFileSystemEntries(directory))
        {
            var name = Path.GetFileName(path);
            if (name.StartsWith('.') || name is "node_modules" or "dist" or "bin" or "obj" or "package.json"
                or "package-lock.json" or "tsconfig.json" or "vite.config.js" or "vite.config.mjs") continue;
            var attributes = File.GetAttributes(path);
            if (attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException($"Refusing asset link {path}.");
            if (attributes.HasFlag(FileAttributes.Directory))
            {
                foreach (var child in Inputs(path)) yield return child;
            }
            else yield return path;
        }
    }

    private static void Write(string path, byte[] bytes)
    {
        if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }
}
