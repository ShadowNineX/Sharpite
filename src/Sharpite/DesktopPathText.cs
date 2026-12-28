namespace Sharpite;

/// <summary>Lexical path operations for a selected desktop syntax. Results confer no filesystem authority.</summary>
internal static class DesktopPathText
{
    internal const int MaxCharacters = 65_536;
    internal const int MaxParts = 256;

    private enum RootKind { Relative, Rooted, Absolute, DriveRelative }

    private readonly record struct Parsed(string Root, RootKind Kind, string[] Components, bool Trailing)
    {
        internal bool Anchored => Kind is RootKind.Rooted or RootKind.Absolute;
    }

    internal static string Separator(bool windows) => windows ? "\\" : "/";

    internal static string Delimiter(bool windows) => windows ? ";" : ":";

    internal static bool IsAbsolute(string path, bool windows)
    {
        Validate(path);
        if (!windows) return path.StartsWith('/');
        try { return ParseValidated(path, windows).Kind == RootKind.Absolute; }
        catch (ArgumentException) { return false; }
    }

    // Join keeps the first root. A later separator-led segment contributes its components,
    // and a later drive or UNC volume is rejected rather than embedded in a Windows name.
    internal static string Join(IReadOnlyList<string> paths, bool windows)
    {
        CheckBudget(paths);
        Parsed? first = null;
        List<string> components = [];
        foreach (var path in paths)
        {
            if (path.Length == 0) continue;
            var next = Parse(path, windows);
            EnsureComposable(next);
            if (first is not null && windows && next.Kind == RootKind.Absolute)
                throw new ArgumentException("Only the first joined segment can specify a Windows volume.", nameof(paths));
            first ??= next;
            Append(components, next.Components, first.Value.Anchored);
        }
        return Render(first?.Root ?? "", components, windows, trailing: false);
    }

    // Resolve uses an explicit fully qualified base. A later absolute path replaces it.
    // A Windows root-relative segment keeps the most recent drive or UNC share.
    internal static string Resolve(string basePath, IReadOnlyList<string> paths, bool windows)
    {
        ArgumentNullException.ThrowIfNull(basePath);
        CheckBudget(paths, basePath.Length);
        var current = Parse(basePath, windows);
        if (current.Kind != RootKind.Absolute)
            throw new ArgumentException("Supply a fully qualified base path.", nameof(basePath));

        string root = current.Root;
        List<string> components = [];
        Append(components, current.Components, anchored: true);
        foreach (var path in paths)
        {
            var next = Parse(path, windows);
            EnsureComposable(next);
            if (next.Anchored)
            {
                components.Clear();
                if (next.Kind == RootKind.Absolute) root = next.Root;
            }
            Append(components, next.Components, anchored: true);
        }
        return Render(root, components, windows, trailing: false);
    }

    // Normalize preserves unresolved parents in a relative path and one trailing
    // separator when supplied. Parents never cross a root or a UNC share.
    internal static string Normalize(string path, bool windows)
    {
        var parsed = Parse(path, windows);
        EnsureComposable(parsed);
        List<string> components = [];
        Append(components, parsed.Components, parsed.Anchored);
        return Render(parsed.Root, components, windows, parsed.Trailing);
    }

    internal static string? DirectoryName(string path, bool windows)
    {
        var parsed = Parse(path, windows);
        if (parsed.Components.Length == 0) return null;
        return parsed.Root + string.Join(Separator(windows), parsed.Components, 0, parsed.Components.Length - 1);
    }

    internal static string? BaseName(string path, string? suffix, bool windows)
    {
        Validate(path);
        if (suffix is not null)
        {
            Validate(suffix);
            if (path.Length + suffix.Length > MaxCharacters)
                throw new ArgumentException("Path and suffix exceed the text length limit.", nameof(suffix));
        }
        var components = ParseValidated(path, windows).Components;
        if (components.Length == 0 || components[^1] == "..") return null;
        var name = components[^1];
        return suffix is not null && name.EndsWith(suffix, StringComparison.Ordinal) ? name[..^suffix.Length] : name;
    }

    // The extension excludes the dot. A lone leading dot has no extension.
    // A filename ending in a dot has an empty extension.
    internal static string? Extension(string path, bool windows)
    {
        var name = BaseName(path, suffix: null, windows);
        int dot = name?.LastIndexOf('.') ?? -1;
        return dot > 0 ? name![(dot + 1)..] : null;
    }

    private static Parsed Parse(string path, bool windows)
    {
        Validate(path);
        return ParseValidated(path, windows);
    }

    private static Parsed ParseValidated(string path, bool windows)
    {
        char separator = windows ? '\\' : '/';
        string text = windows ? path.Replace('/', '\\') : path;
        var kind = RootKind.Relative;
        string root = "";
        int start = 0;
        if (windows && text.StartsWith(@"\\", StringComparison.Ordinal))
        {
            int serverEnd = text.IndexOf('\\', 2);
            if (serverEnd < 0) throw InvalidWindowsRoot();
            int shareEnd = text.IndexOf('\\', serverEnd + 1);
            if (shareEnd < 0) shareEnd = text.Length;
            if (!ValidUncName(text.AsSpan(2, serverEnd - 2)) ||
                !ValidUncName(text.AsSpan(serverEnd + 1, shareEnd - serverEnd - 1)))
                throw InvalidWindowsRoot();
            root = text[..shareEnd] + separator;
            kind = RootKind.Absolute;
            start = shareEnd;
        }
        else if (windows && text.Length >= 2 && char.IsAsciiLetter(text[0]) && text[1] == ':')
        {
            bool absolute = text.Length >= 3 && text[2] == separator;
            start = absolute ? 3 : 2;
            root = text[..start];
            kind = absolute ? RootKind.Absolute : RootKind.DriveRelative;
        }
        else if (text.Length != 0 && text[0] == separator)
        {
            if (windows && text.StartsWith(@"\??\", StringComparison.Ordinal)) throw InvalidWindowsRoot();
            kind = windows ? RootKind.Rooted : RootKind.Absolute;
            root = separator.ToString();
            start = 1;
        }

        var remainder = text.AsSpan(start);
        if (windows && remainder.Contains(':')) throw InvalidWindowsRoot();
        var components = text[start..].Split(separator, StringSplitOptions.RemoveEmptyEntries);
        return new(root, kind, Array.FindAll(components, part => part != "."), text.EndsWith(separator));
    }

    private static bool ValidUncName(ReadOnlySpan<char> name) =>
        !name.IsEmpty && !name.SequenceEqual(".") && !name.SequenceEqual("..") &&
        !name.ContainsAny(":?*");

    private static ArgumentException InvalidWindowsRoot() =>
        new("Supply an ordinary Windows path with a complete UNC server and share when applicable.");

    private static void EnsureComposable(Parsed path)
    {
        if (path.Kind == RootKind.DriveRelative)
            throw new ArgumentException("Drive-relative Windows paths require per-drive working-directory state.");
    }

    private static void Append(List<string> result, string[] components, bool anchored)
    {
        foreach (var part in components)
        {
            if (part != "..") result.Add(part);
            else if (result.Count > 0 && result[^1] != "..") result.RemoveAt(result.Count - 1);
            else if (!anchored) result.Add(part);
        }
    }

    private static string Render(string root, List<string> components, bool windows, bool trailing)
    {
        var separator = Separator(windows);
        string result = root + string.Join(separator, components);
        if (result.Length == 0) result = ".";
        return trailing && !result.EndsWith(separator, StringComparison.Ordinal) ? result + separator : result;
    }

    private static void CheckBudget(IReadOnlyList<string> paths, int reserved = 0)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count > MaxParts) throw new ArgumentException("Too many path segments.", nameof(paths));
        long length = reserved;
        foreach (var path in paths)
        {
            ArgumentNullException.ThrowIfNull(path);
            length += path.Length;
            if (length > MaxCharacters) throw new ArgumentException("Paths exceed the text length limit.", nameof(paths));
        }
    }

    private static void Validate(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Length > MaxCharacters || path.Contains('\0'))
            throw new ArgumentException("Path text is too long or contains a NUL.", nameof(path));
    }
}
