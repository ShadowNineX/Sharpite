using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Sharpite.Cli;

internal sealed class LinuxPackageAssets(string packageKind, string rootKind, string[]? reservedRootEntries = null)
{
    private const int AtCurrentDirectory = -100, NoFollow = 0x100, ByHandle = 0x1000, Missing = 2;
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

    [SupportedOSPlatform("linux")]
    internal void Stage(string root, string configDirectory, IReadOnlyDictionary<string, string?>? files,
        CancellationToken token)
    {
        if (files is null || files.Count == 0) return;

        // TMPDIR may be a symlink. Compare custom sources against the actual staging root.
        root = BundleFiles.ResolveDirectory(root);
        var destinations = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, relativeSource) in files)
        {
            token.ThrowIfCancellationRequested();
            var relative = path.StartsWith('/') ? path[1..] : path;
            var segments = relative.Split('/');
            if (segments.Any(segment => segment.Length == 0 || segment is "." or ".." ||
                segment.Contains('\\') || segment.Contains(':') || segment.Any(char.IsControl)))
                throw new ArgumentException($"Use {rootKind} path with ordinary '/'-separated components in files: '{path}'.");
            if (reservedRootEntries is not null && Array.IndexOf(reservedRootEntries, segments[0]) >= 0)
                throw new ArgumentException($"{packageKind} files destination '{path}' is reserved for package metadata.");
            if (!destinations.Add(relative))
                throw new ArgumentException($"Duplicate {packageKind} files destination '{path}'.");
            if (string.IsNullOrWhiteSpace(relativeSource))
                throw new ArgumentException($"Set a source path for {packageKind} files destination '{path}'.");

            var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(relativeSource, configDirectory));
            BundleFiles.RequireOutside(source, root);
            for (var parent = Path.GetDirectoryName(source); parent is not null; parent = Path.GetDirectoryName(parent))
                if ((ReadMode(parent) & TypeMask) != DirectoryType)
                    throw new InvalidDataException($"Expected an {packageKind} files source directory without links at '{parent}'.");

            var targetParent = root;
            foreach (var segment in segments.AsSpan(0, segments.Length - 1))
            {
                targetParent = Path.Combine(targetParent, segment);
                RequireDirectory(targetParent);
            }
            CopyEntry(source, Path.Combine(targetParent, segments[^1]), token);
        }
    }

    [SupportedOSPlatform("linux")]
    private void CopyEntry(string source, string destination, CancellationToken token)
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
            throw new InvalidDataException($"Expected a regular {packageKind} files source or directory without links at '{source}'.");
        if (ReadMode(destination) is not null)
            throw new IOException($"{packageKind} files destination conflicts with an existing entry: '{destination}'.");
        File.Copy(source, destination);
        File.SetUnixFileMode(destination, FileMode | ((UnixFileMode)regularMode & ExecuteMode));
    }

    private void RequireDirectory(string path)
    {
        var mode = ReadMode(path);
        if (mode is null)
            Directory.CreateDirectory(path);
        else if ((mode & TypeMask) != DirectoryType)
            throw new IOException($"{packageKind} files destination conflicts with an existing entry: '{path}'.");
    }

    private ushort? ReadMode(string path) => ReadMode(path, packageKind, null);

    internal static bool IsRegularFile(string path, string kind, SafeFileHandle? handle) =>
        (ReadMode(path, kind, handle) & TypeMask) == RegularType;

    private static ushort? ReadMode(string path, string kind, SafeFileHandle? handle)
    {
        FileStatus status;
        int result, error;
        var retained = false;
        try
        {
            // statx takes an int descriptor. Keep the handle alive until the call returns.
            handle?.DangerousAddRef(ref retained);
            result = handle is null ? Stat(AtCurrentDirectory, path, NoFollow, TypeAndMode, out status)
                : Stat(handle.DangerousGetHandle().ToInt32(), "", ByHandle, TypeAndMode, out status); // sonda-ignore: cs/dangerous-get-handle
            error = Marshal.GetLastPInvokeError();
        }
        finally
        {
            if (retained) handle!.DangerousRelease();
        }
        if (result == 0)
        {
            if ((status.Mask & TypeAndMode) == TypeAndMode) return status.Mode;
            throw new IOException($"Could not determine the {kind} files type at '{path}'.");
        }

        if (error == Missing) return null;
        throw new IOException($"Could not read the {kind} files entry at '{path}'.", new Win32Exception(error));
    }
}
