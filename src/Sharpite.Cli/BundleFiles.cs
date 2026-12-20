using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sharpite.Cli;

internal static class BundleFiles
{
    internal static readonly JsonSerializerOptions ManifestJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };

    internal static string ResolveDestination(string source, string output, string extension)
    {
        var destination = Path.GetFullPath(output);
        if (!destination.EndsWith(extension, StringComparison.Ordinal))
            throw new ArgumentException($"The output filename must end with {extension}.");
        RequireOutside(source, destination);
        if (Path.Exists(destination)) throw new IOException($"Package already exists at '{destination}'.");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        return destination;
    }

    internal static void RequireOutside(string source, string destination)
    {
        var relativeOutput = Path.GetRelativePath(source, destination);
        if (!Path.IsPathRooted(relativeOutput) && relativeOutput != ".." &&
            !relativeOutput.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException("Write the package outside the input directory.");
    }

    internal static string ResolveDirectory(string path, int remainingLinks = 40)
    {
        if (remainingLinks == 0) throw new IOException("Too many directory links in the bundle path.");
        var info = new DirectoryInfo(path);
        if (info.Parent is null) return info.FullName;
        var parent = ResolveDirectory(info.Parent.FullName, remainingLinks);
        var child = new DirectoryInfo(Path.Combine(parent, info.Name));
        return child.LinkTarget is not null ? ResolveDirectory(child.ResolveLinkTarget(true)!.FullName, remainingLinks - 1) : child.FullName;
    }
}
