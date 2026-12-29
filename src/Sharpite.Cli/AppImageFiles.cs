using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Sharpite.Cli;

[SupportedOSPlatform("linux")]
internal static class AppImageFiles
{
    private const int AtCurrentDirectory = -100, NoFollow = 0x100, Missing = 2;
    private const uint TypeAndMode = 0x3;
    private const ushort TypeMask = 0xf000, DirectoryType = 0x4000, RegularType = 0x8000;
    // Output files are owner-writable and keep the source's ordinary execute bits.
    private const UnixFileMode FileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite |
        UnixFileMode.GroupRead | UnixFileMode.OtherRead; // sonda-ignore: cs/world-permissions
    private const UnixFileMode ExecuteMode = UnixFileMode.UserExecute |
        UnixFileMode.GroupExecute | UnixFileMode.OtherExecute; // sonda-ignore: cs/world-permissions

    // Linux UAPI statx is 256 bytes with fixed-width fields on both desktop architectures.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct FileStatus
    {
        [FieldOffset(0)] internal uint Mask;
        [FieldOffset(28)] internal ushort Mode;
    }

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Stat(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags, uint mask, out FileStatus status);

    internal static void Stage(string root, string configDirectory, IReadOnlyDictionary<string, string?>? files,
        CancellationToken token)
    {
        if (files is null) return;

        var destinations = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, relativeSource) in files)
        {
            token.ThrowIfCancellationRequested();
            var relative = path.StartsWith('/') ? path[1..] : path;
            var segments = relative.Split('/');
            if (segments.Any(segment => segment.Length == 0 || segment is "." or ".." ||
                segment.Contains('\\') || segment.Contains(':') || segment.Any(char.IsControl)))
                throw new ArgumentException($"Use an AppDir path with ordinary '/'-separated components in files: '{path}'.");
            if (!destinations.Add(relative))
                throw new ArgumentException($"Duplicate AppImage files destination '{path}'.");
            if (string.IsNullOrWhiteSpace(relativeSource))
                throw new ArgumentException($"Set a source path for AppImage files destination '{path}'.");

            var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(relativeSource, configDirectory));
            BundleFiles.RequireOutside(source, root);
            for (var parent = Path.GetDirectoryName(source); parent is not null; parent = Path.GetDirectoryName(parent))
                if ((ReadMode(parent) & TypeMask) != DirectoryType)
                    throw new InvalidDataException($"Expected an AppImage files source directory without links at '{parent}'.");

            var targetParent = root;
            foreach (var segment in segments.AsSpan(0, segments.Length - 1))
            {
                targetParent = Path.Combine(targetParent, segment);
                RequireDirectory(targetParent);
            }
            CopyEntry(source, Path.Combine(targetParent, segments[^1]), token);
        }
    }

    private static void CopyEntry(string source, string destination, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var mode = ReadMode(source);
        if ((mode & TypeMask) == DirectoryType)
        {
            RequireDirectory(destination);
            foreach (var entry in Directory.EnumerateFileSystemEntries(source))
                CopyEntry(entry, Path.Combine(destination, Path.GetFileName(entry)), token);
            return;
        }

        if (mode is not { } regularMode || (regularMode & TypeMask) != RegularType)
            throw new InvalidDataException($"Expected a regular AppImage files source or directory without links at '{source}'.");
        if (ReadMode(destination) is not null)
            throw new IOException($"AppImage files destination conflicts with an existing entry: '{destination}'.");
        File.Copy(source, destination);
        File.SetUnixFileMode(destination, FileMode | ((UnixFileMode)regularMode & ExecuteMode));
    }

    private static void RequireDirectory(string path)
    {
        var mode = ReadMode(path);
        if (mode is null)
            Directory.CreateDirectory(path);
        else if ((mode & TypeMask) != DirectoryType)
            throw new IOException($"AppImage files destination conflicts with an existing entry: '{path}'.");
    }

    private static ushort? ReadMode(string path)
    {
        if (Stat(AtCurrentDirectory, path, NoFollow, TypeAndMode, out var status) == 0)
        {
            if ((status.Mask & TypeAndMode) == TypeAndMode) return status.Mode;
            throw new IOException($"Could not determine the AppImage files type at '{path}'.");
        }

        var error = Marshal.GetLastPInvokeError();
        if (error == Missing) return null;
        throw new IOException($"Could not read the AppImage files entry at '{path}'.", new Win32Exception(error));
    }
}
