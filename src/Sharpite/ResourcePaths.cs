namespace Sharpite;

/// <summary>Resolves paths inside the trusted packaged resource directory.</summary>
internal static class ResourcePaths
{
    internal static string Directory => GetDirectory(AppContext.BaseDirectory, OperatingSystem.IsMacOS());

    internal static string Resolve(string relative)
    {
        ArgumentException.ThrowIfNullOrEmpty(relative);
        if (relative.Any(char.IsControl) || Path.IsPathRooted(relative))
            throw new ArgumentException("Supply a relative resource path.", nameof(relative));

        var root = Directory;
        var path = Path.GetFullPath(Path.Combine(root, relative));
        var prefix = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(path, root, comparison) && !path.StartsWith(prefix, comparison))
            throw new ArgumentException("The resource path must remain inside the application resources directory.", nameof(relative));
        return path;
    }

    internal static string GetDirectory(string baseDirectory, bool macos)
    {
        baseDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory));
        if (!macos || Path.GetFileName(baseDirectory) != "MacOS") return baseDirectory;

        // A bundled macOS host runs from Contents/MacOS; packaged resources are siblings in Contents/Resources.
        var contents = Path.GetDirectoryName(baseDirectory);
        var bundle = contents is null ? null : Path.GetDirectoryName(contents);
        return contents is not null && Path.GetFileName(contents) == "Contents" &&
            bundle?.EndsWith(".app", StringComparison.OrdinalIgnoreCase) == true
            ? Path.Combine(contents, "Resources") : baseDirectory;
    }
}
