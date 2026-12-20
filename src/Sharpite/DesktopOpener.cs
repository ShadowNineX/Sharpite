using System.Text;

namespace Sharpite;

/// <summary>Desktop actions a local page can perform on a granted path.</summary>
[Flags]
public enum OpenerAccess
{
    /// <summary>Open a file or directory with its default application.</summary>
    Open = 1,
    /// <summary>Select an item in the desktop file manager.</summary>
    Reveal = 2
}

internal sealed class OpenerAccessException : Exception;

internal sealed record OpenerRule(string Path, string PhysicalPath, OpenerAccess Access, bool Descendants, bool Allowed)
{
    internal static OpenerRule Create(string path, OpenerAccess access, bool descendants, bool allowed)
    {
        if (access == 0 || (access & ~(OpenerAccess.Open | OpenerAccess.Reveal)) != 0)
            throw new ArgumentOutOfRangeException(nameof(access));
        var normalized = DesktopOpener.Normalize(path);
        return new(normalized, DesktopOpener.ConfiguredPath(normalized), access, descendants, allowed);
    }

    internal string? Locate(string path)
    {
        if (Matches(PhysicalPath, path, StringComparison.Ordinal)) return path;
        if (!Matches(Path, path, StringComparison.Ordinal)) return null;
        return path.Length == Path.Length ? PhysicalPath
            : System.IO.Path.Join(PhysicalPath, path.AsSpan(Path.Length).TrimStart(System.IO.Path.DirectorySeparatorChar));
    }

    internal bool Denies(string path)
    {
        var normalized = path.Normalize(NormalizationForm.FormC);
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return Matches(Path.Normalize(NormalizationForm.FormC), normalized, comparison) ||
            Matches(PhysicalPath.Normalize(NormalizationForm.FormC), normalized, comparison);
    }

    private bool Matches(string root, string candidate, StringComparison comparison) => candidate.Equals(root, comparison) ||
        Descendants && candidate.StartsWith(root, comparison) &&
        (System.IO.Path.EndsInDirectorySeparator(root) || candidate.Length > root.Length && candidate[root.Length] == System.IO.Path.DirectorySeparatorChar);
}

internal static class DesktopOpener
{
    internal const int MaxSelection = 64;

    internal static string Normalize(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Length > 4096 || path.Any(char.IsControl) || !Path.IsPathFullyQualified(path))
            throw new ArgumentException("Supply an absolute local path.", nameof(path));

        if (!OperatingSystem.IsWindows()) return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!char.IsAsciiLetter(path[0]) || path[1] != ':' || path.AsSpan(2).Contains(':'))
            throw new ArgumentException("Supply a drive-qualified file or directory path.", nameof(path));
        path = path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        foreach (var part in path[3..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            if (part is "." or "..") continue;
            var stem = part.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
            if (part[^1] is ' ' or '.' || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                stem is "AUX" or "CON" or "NUL" or "PRN" or "CONIN$" or "CONOUT$" ||
                stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
                    "0123456789¹²³".Contains(stem[3]))
                throw new ArgumentException("Unsupported Windows path component.", nameof(path));
        }
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return char.ToUpperInvariant(full[0]) + full[1..];
    }

    // Resolve links already present in an app-owned grant when it is configured. A
    // later link in a requested path cannot retarget that grant.
    internal static string ConfiguredPath(string path)
    {
        for (int links = 0; links < 32; links++)
        {
            var root = Path.GetPathRoot(path)!;
            string[] parts = Components(path, root);
            var current = root;
            bool redirected = false;
            for (int index = 0; index < parts.Length; index++)
            {
                current = Path.Join(current, parts[index]);
                if (!TryAttributes(current, out var attributes)) return ExpandExistingPrefix(current, parts[(index + 1)..]);
                if (!attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                var target = (attributes.HasFlag(FileAttributes.Directory) ? Directory.ResolveLinkTarget(current, returnFinalTarget: false)
                    : File.ResolveLinkTarget(current, returnFinalTarget: false))
                    ?? throw new ArgumentException("The configured path contains an unsupported filesystem link.", nameof(path));
                path = Normalize(Path.Combine(target.FullName, Path.Combine(parts[(index + 1)..])));
                redirected = true;
                break;
            }
            if (!redirected) return LongPath(path);
        }
        throw new ArgumentException("The configured path contains too many filesystem links.", nameof(path));
    }

    private static string ExpandExistingPrefix(string missing, string[] suffix) => Normalize(
        Path.Combine(LongPath(Path.GetDirectoryName(missing)!), Path.GetFileName(missing), Path.Combine(suffix)));

    internal static string? Authorize(string path, OpenerAccess access, OpenerRule[] rules)
    {
        var requested = Normalize(path);
        var allow = rules.Where(rule => rule.Allowed && (rule.Access & access) != 0)
            .OrderByDescending(rule => rule.Path.Length)
            .Select(rule => (Rule: rule, Target: rule.Locate(requested))).FirstOrDefault(candidate => candidate.Target is not null);
        if (allow.Target is null || IsDenied(requested) || IsDenied(allow.Target)) throw new OpenerAccessException();
        if (!CheckPath(allow.Target, allow.Rule.Descendants ? allow.Rule.PhysicalPath : null)) return null;

        var actual = LongPath(allow.Target);
        if (allow.Rule.Locate(actual) is null || IsDenied(actual)) throw new OpenerAccessException();
        return actual;

        bool IsDenied(string value) => rules.Any(rule => !rule.Allowed && (rule.Access & access) != 0 && rule.Denies(value));
    }

    internal static bool CheckPath(string path, string? directoryScope)
    {
        var root = Path.GetPathRoot(path)!;
        var current = root;
        foreach (var name in Components(path, root))
        {
            current = Path.Join(current, name);
            if (!TryAttributes(current, out var attributes)) return false;
            if (attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.Device) ||
                current == directoryScope && !attributes.HasFlag(FileAttributes.Directory)) throw new OpenerAccessException();
        }
        return true;
    }

    private static string[] Components(string path, string root) => path[root.Length..].Split(Path.DirectorySeparatorChar,
        StringSplitOptions.RemoveEmptyEntries);

    internal static bool TryAttributes(string path, out FileAttributes attributes)
    {
        try { attributes = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { attributes = default; return false; }
        catch (DirectoryNotFoundException) { attributes = default; return false; }
    }

    internal static string LongPath(string path) => OperatingSystem.IsWindowsVersionAtLeast(10)
        ? Normalize(WindowsShell.LongPath(path)) : path;

    internal static bool Open(string path)
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10)) return WindowsShell.OpenDefault(path);
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        return Native.sp_open_path(path) != 0;
    }

    internal static string[] Selection(string[] paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Length is < 1 or > MaxSelection) throw new ArgumentOutOfRangeException(nameof(paths));
        return paths.Select(Normalize).Distinct(StringComparer.Ordinal).ToArray();
    }

    internal static bool Reveal(string[] paths)
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10)) return WindowsShell.Reveal(paths);
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        return Native.sp_reveal_paths(paths.Length, paths) != 0;
    }
}
