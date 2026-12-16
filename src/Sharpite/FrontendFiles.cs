namespace Sharpite;

// Linked into the CLI so live reload and publishing use the same file policy.
internal static class FrontendFiles
{
    private static readonly HashSet<string> Excluded = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", "dist", "bin", "obj", "package.json", "package-lock.json",
        "tsconfig.json", "jsconfig.json", "vite.config.js", "vite.config.mjs"
    };

    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".html", ".htm", ".js", ".css", ".mjs", ".png", ".svg", ".jpg", ".jpeg", ".gif",
        ".webp", ".ico", ".avif", ".woff", ".woff2", ".ttf", ".json", ".txt", ".mp3",
        ".mp4", ".webm", ".wasm"
    };

    internal static bool Skip(string name) => name.StartsWith('.') || Excluded.Contains(name);

    internal static bool IsAsset(string key) =>
        !key.StartsWith("sharpite/", StringComparison.OrdinalIgnoreCase) &&
        Extensions.Contains(Path.GetExtension(key)) && !key.Split('/').Any(Skip);
}
