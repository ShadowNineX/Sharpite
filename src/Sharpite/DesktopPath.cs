namespace Sharpite;

/// <summary>Manipulates path strings using the current desktop operating system's path syntax.</summary>
/// <remarks>These operations do not inspect the filesystem or grant access to a path.</remarks>
public static class DesktopPath
{
    private static bool Windows => OperatingSystem.IsWindows();

    /// <summary>Gets the directory separator used for this platform.</summary>
    public static string Separator => DesktopPathText.Separator(Windows);

    /// <summary>Gets the separator used in platform path lists such as PATH.</summary>
    public static string Delimiter => DesktopPathText.Delimiter(Windows);

    /// <summary>Resolves paths against an explicit absolute base directory.</summary>
    /// <param name="basePath">The fully qualified base directory.</param>
    /// <param name="paths">Path strings to apply in order.</param>
    public static string Resolve(string basePath, params string[] paths) => DesktopPathText.Resolve(basePath, paths, Windows);

    /// <summary>Combines paths in order and normalizes their components.</summary>
    /// <param name="paths">Path strings to apply in order.</param>
    public static string Join(params string[] paths) => DesktopPathText.Join(paths, Windows);

    /// <summary>Collapses redundant separators and dot components in a path string.</summary>
    /// <param name="path">The path string to normalize.</param>
    public static string Normalize(string path) => DesktopPathText.Normalize(path, Windows);

    /// <summary>Gets the parent path, or null when the string does not have a parent.</summary>
    /// <param name="path">The path string to inspect.</param>
    public static string? GetDirectoryName(string path) => DesktopPathText.DirectoryName(path, Windows);

    /// <summary>Gets the final file extension without its leading dot, or null when there is no extension.</summary>
    /// <param name="path">The path string to inspect.</param>
    public static string? GetExtension(string path) => DesktopPathText.Extension(path, Windows);

    /// <summary>Gets the final path component, optionally removing an exact suffix.</summary>
    /// <param name="path">The path string to inspect.</param>
    /// <param name="suffix">The case-sensitive suffix to remove, including a dot if needed.</param>
    public static string? GetFileName(string path, string? suffix = null) => DesktopPathText.BaseName(path, suffix, Windows);

    /// <summary>Reports whether the path is fully qualified for the current desktop platform.</summary>
    /// <param name="path">The path string to inspect.</param>
    public static bool IsAbsolute(string path) => DesktopPathText.IsAbsolute(path, Windows);
}
