namespace Sharpite.Cli;

internal static class FrontendDirectory
{
    internal static string Resolve(string project, string? value)
    {
        var path = Path.GetFullPath(string.IsNullOrWhiteSpace(value) ? "frontend" : value, project);
        var relative = Path.GetRelativePath(project, path);
        if (relative is "." or ".." || Path.IsPathRooted(relative) || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException("SharpiteFrontendDirectory must point to a dedicated folder inside the project.");
        return path;
    }
}
