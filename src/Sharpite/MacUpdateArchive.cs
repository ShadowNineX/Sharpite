using System.Formats.Tar;
using System.IO.Compression;
using System.Text;

namespace Sharpite;

internal static class MacUpdateArchive
{
    private const int MaximumEntries = 100_000;
    private const long MaximumExpandedBytes = 16L * 1024 * 1024 * 1024;
    private const UnixFileMode UnsafeModes = UnixFileMode.SetUser | UnixFileMode.SetGroup | UnixFileMode.StickyBit |
        // Unsafe mode mask removes writable bits from extracted files.
        UnixFileMode.GroupWrite | UnixFileMode.OtherWrite; // sonda-ignore: cs/world-permissions

    internal static async Task<string> ExtractAsync(Stream input, string staging, CancellationToken token)
    {
        await using var gzip = new GZipStream(input, CompressionMode.Decompress, leaveOpen: true);
        await using var archive = new TarReader(gzip, leaveOpen: true);
        var entries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var links = new Dictionary<string, string>(StringComparer.Ordinal);
        var modes = new List<(string Path, UnixFileMode Mode)>();
        string? bundle = null;
        long expanded = 0;
        while (await archive.GetNextEntryAsync(cancellationToken: token).ConfigureAwait(false) is { } entry)
        {
            if (entry is PaxGlobalExtendedAttributesTarEntry) continue;
            var name = entry.EntryType == TarEntryType.Directory ? entry.Name.TrimEnd('/') : entry.Name;
            var parts = SplitPath(name);
            if (parts.Length > 64 || parts.Any(part => part is "." or "..") ||
                !parts[0].EndsWith(".app", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("A macOS update must contain a single .app bundle.");
            bundle ??= Path.Combine(staging, parts[0]);
            if (!string.Equals(bundle, Path.Combine(staging, parts[0]), StringComparison.Ordinal))
                throw new InvalidDataException("The update archive contains more than one .app bundle.");
            if (!entries.Add(name.Normalize(NormalizationForm.FormC)) || entries.Count > MaximumEntries)
                throw new InvalidDataException("The update archive has duplicate entries or too many paths.");
            // TarEntry.Length is a signed long, defensively reject a negative archive size.
            if (entry.Length < 0 || entry.Length > MaximumExpandedBytes - expanded) // sonda-ignore: cs/collection-size-sign
                throw new InvalidDataException("The expanded update archive exceeds 16 GiB.");
            expanded += entry.Length;

            var path = Path.GetFullPath(Path.Combine(staging, name));
            var mode = entry.Mode & ~UnsafeModes;
            if (parts.Length == 1 && entry.EntryType != TarEntryType.Directory)
                throw new InvalidDataException("The update archive bundle root must be a directory.");
            if (entry.EntryType == TarEntryType.Directory)
            {
                Directory.CreateDirectory(path);
                modes.Add((path, mode | UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute));
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                switch (entry.EntryType)
                {
                    case TarEntryType.RegularFile:
                    case TarEntryType.V7RegularFile:
                        await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            if (entry.DataStream is { } data) await data.CopyToAsync(file, token).ConfigureAwait(false);
                        }
                        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, mode);
                        break;
                    case TarEntryType.SymbolicLink:
                        _ = SplitPath(entry.LinkName);
                        links.Add(path, entry.LinkName);
                        break;
                    default:
                        throw new InvalidDataException("The update archive contains an unsupported file type.");
                }
            }
        }

        if (bundle is null || !Directory.Exists(bundle))
            throw new InvalidDataException("The update archive does not contain a .app bundle.");
        // Create links after all directories and files. No regular entry is ever written through an archive link.
        var linkTargets = links.ToDictionary(link => link.Key.Normalize(NormalizationForm.FormC), link => (link.Key, link.Value),
            StringComparer.OrdinalIgnoreCase);
        foreach (var (path, target) in links)
        {
            token.ThrowIfCancellationRequested();
            if (Path.Exists(path)) throw new InvalidDataException("An update archive link would replace an existing path.");
            var remaining = 40;
            var resolved = Resolve(Path.GetDirectoryName(path)!, target, bundle, linkTargets, ref remaining);
            if (!Path.Exists(resolved)) throw new InvalidDataException("An update archive link has a missing target.");
        }
        foreach (var (path, target) in links) File.CreateSymbolicLink(path, target);
        if (!OperatingSystem.IsWindows())
            foreach (var (path, mode) in modes) File.SetUnixFileMode(path, mode);
        return bundle;
    }

    private static string[] SplitPath(string path)
    {
        if (path.Length is 0 or > 4096 || Path.IsPathRooted(path) || path.Contains('\\') || path.Contains(':') ||
            path.Any(char.IsControl))
            throw new InvalidDataException("Invalid path in macOS update archive.");
        var parts = path.Split('/');
        if (parts.Any(string.IsNullOrEmpty)) throw new InvalidDataException("Invalid path in macOS update archive.");
        return parts;
    }

    private static string Resolve(string directory, string target, string bundle,
        IReadOnlyDictionary<string, (string Path, string Target)> links, ref int remaining)
    {
        foreach (var part in target.Split('/'))
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (directory == bundle) throw new InvalidDataException("An update archive link escapes the .app bundle.");
                directory = Path.GetDirectoryName(directory)!;
                continue;
            }
            var path = Path.Combine(directory, part);
            if (links.TryGetValue(path.Normalize(NormalizationForm.FormC), out var link))
            {
                if (!string.Equals(path, link.Path, StringComparison.Ordinal))
                    throw new InvalidDataException("An update archive link uses an ambiguous target name.");
                if (--remaining < 0) throw new InvalidDataException("An update archive contains a cyclic or excessive link chain.");
                directory = Resolve(directory, link.Target, bundle, links, ref remaining);
            }
            else
            {
                if (!Path.Exists(path)) throw new InvalidDataException("An update archive link has a missing target.");
                directory = path;
            }
        }
        return directory;
    }
}
