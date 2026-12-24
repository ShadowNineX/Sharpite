using System.Text.RegularExpressions;

namespace Sharpite.Cli;

internal sealed record FileAssociation(string Name, string MimeType, string[] Extensions,
    string? TypeIdentifier = null, string Role = "Viewer")
{
    internal static void ValidateAll(FileAssociation[]? associations)
    {
        HashSet<string> extensions = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> mimeTypes = new(StringComparer.OrdinalIgnoreCase);
        foreach (var association in associations ?? [])
        {
            if (association is null) throw new ArgumentException("Each file association must be an object.");
            LinuxPackageFiles.ValidateLine(association.Name, "file association name");
            if (!IsMimeType(association.MimeType) || !mimeTypes.Add(association.MimeType))
                throw new ArgumentException("Each file association needs a unique MIME type such as application/vnd.example.document.");
            if (association.Extensions.Length == 0 || association.Extensions.Any(extension =>
                extension is null || !AssociationExtension.IsValid(extension) || !extensions.Add(extension)))
                throw new ArgumentException("Use one or more unique file extensions without a leading dot or wildcard.");
            if (association.TypeIdentifier is { } identifier &&
                !Regex.IsMatch(identifier, @"\A[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)+\z", RegexOptions.NonBacktracking))
                throw new ArgumentException("Use a reverse-DNS file association typeIdentifier.");
            if (association.Role is not ("Viewer" or "Editor"))
                throw new ArgumentException("Use Viewer or Editor for the file association role.");
        }
    }

    internal static bool IsMimeType(string value) =>
        Regex.IsMatch(value, @"\A[a-zA-Z0-9][a-zA-Z0-9.+_-]*/[a-zA-Z0-9][a-zA-Z0-9.+_-]*\z", RegexOptions.NonBacktracking);

    internal string GetTypeIdentifier(string bundleIdentifier) =>
        TypeIdentifier ?? $"{bundleIdentifier}.{Extensions[0].ToLowerInvariant()}";
}
