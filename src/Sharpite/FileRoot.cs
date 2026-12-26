using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Sharpite;

/// <summary>Filesystem operations available to a local document in a named file root.</summary>
[Flags]
public enum FileRootAccess
{
    /// <summary>Read file contents, metadata and directory entries.</summary>
    Read = 1,
    /// <summary>Create or update files and directories.</summary>
    Write = 2,
    /// <summary>Remove items. Renaming requires both Write and Delete.</summary>
    Delete = 4,
    /// <summary>Observe changes. A watch also requires Read.</summary>
    Watch = 8,
    /// <summary>Read, create and update items without removing or watching them.</summary>
    ReadWrite = Read | Write
}

internal sealed class FileRootAccessException : Exception;
internal sealed class FileRootLimitException : Exception;
internal sealed record FileRootEntry(string Name, string Kind, long Size, DateTimeOffset Modified,
    DateTimeOffset? Accessed = null, DateTimeOffset? Created = null, bool? ReadOnly = null, int? UnixMode = null);
internal sealed record FileRootChange(string Kind, string Path, string? OldPath = null);
internal enum FileWriteMode { Replace, Create, Append }
internal enum FileCreateMode { Existing, IfMissing, Exclusive }

internal readonly record struct FileRootPath(string Absolute, string Relative, FileAttributes? Attributes)
{
    internal bool Exists => Attributes.HasValue;
    internal bool Directory => Attributes?.HasFlag(FileAttributes.Directory) == true;

    internal void RequireFile()
    {
        if (!Exists) throw new FileNotFoundException();
        if (Directory) throw new IOException("Expected a file.");
    }

    internal void RequireDirectory()
    {
        if (!Exists) throw new DirectoryNotFoundException();
        if (!Directory) throw new IOException("Expected a directory.");
    }
}

internal sealed class FileRoot(string directory, string? selectedFile = null, bool recursive = true, CancellationToken lifetime = default)
{
    internal const int ChunkSize = 64 * 1024;
    private const int NativeAppendAccess = 4;
    internal static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private const int ListLimit = 4096;
    private const string TemporaryPrefix = ".sharpite-file-";
    internal static readonly UTF8Encoding Utf8 = new(false, true);
    internal bool IsSingleFile => selectedFile is not null;
    internal bool Recursive => recursive;
    internal CancellationToken Lifetime { get; } = lifetime;
    private readonly bool internalDirectory = directory.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
        .Any(IsTemporary);

    internal void EnsureAccessible()
    {
        if (internalDirectory || Lifetime.IsCancellationRequested) throw new FileRootAccessException();
    }

    internal static string[] RelativeParts(string path, bool allowRoot)
    {
        if (path.Length == 0 && allowRoot) return [];
        if (path.Length > 4096 || path.AsSpan().ContainsAny('\\', ':') || path.Any(char.IsControl)) throw new FileRootAccessException();
        var segments = path.Split('/');
        if (segments.Any(name => name is "" or "." or ".." || IsTemporary(name))) throw new FileRootAccessException();
        return segments;
    }

    internal static bool IsTemporary(string name) => name.StartsWith(TemporaryPrefix, StringComparison.OrdinalIgnoreCase);

    internal FileRootPath Resolve(string relative, bool allowRoot = false)
    {
        EnsureAccessible();
        var parts = RelativeParts(relative, allowRoot);
        if ((selectedFile is not null && !string.Equals(relative, selectedFile, StringComparison.Ordinal)) ||
            (!recursive && parts.Length > 1))
            throw new FileRootAccessException();
        if (!DesktopOpener.CheckPath(directory, directory)) throw new DirectoryNotFoundException();
        // Validate the full name before looking it up. In particular, Win32 can
        // otherwise normalize an alternate stream or DOS device on access.
        _ = DesktopOpener.Normalize(Path.Join(directory, Path.Join(parts)));
        var current = directory;
        FileAttributes? attributes = FileAttributes.Directory;
        for (int i = 0; i < parts.Length; i++)
        {
            if (attributes is { } parent && !parent.HasFlag(FileAttributes.Directory)) throw new DirectoryNotFoundException();
            current = Path.Join(current, parts[i]);
            if (!DesktopOpener.TryAttributes(current, out var found))
            {
                attributes = null;
                continue;
            }
            CheckAttributes(found);
            attributes = found;
            current = DesktopOpener.LongPath(current);
            _ = RelativeParts(RelativeToRoot(current), allowRoot: false);
        }
        var result = new FileRootPath(current, RelativeToRoot(current), attributes);
        if (selectedFile is not null && (result.Directory || !PathComparer.Equals(selectedFile, result.Relative)))
            throw new FileRootAccessException();
        return result;
    }

    internal void CheckDirectoryAccess(FileRootPath path, bool includeDescendants = false)
    {
        if (IsSingleFile || !recursive && (includeDescendants || path.Relative.Length != 0))
            throw new FileRootAccessException();
    }

    internal string RelativeToRoot(string absolute)
    {
        var relative = Path.GetRelativePath(directory, absolute);
        if (relative == ".") return "";
        return OperatingSystem.IsWindows() ? relative.Replace('\\', '/') : relative;
    }

    internal static FileRootEntry? Stat(FileRootPath path)
    {
        if (!path.Exists) return null;
        var name = path.Relative.Length == 0 ? "" : Path.GetFileName(path.Absolute);
        FileSystemInfo info = path.Directory ? new DirectoryInfo(path.Absolute) : new FileInfo(path.Absolute);
        info.Refresh();
        if (!info.Exists) throw new FileNotFoundException();
        CheckAttributes(info.Attributes);
        return Entry(info, name);
    }

    private static FileRootEntry Entry(FileSystemInfo info, string name)
    {
        int? unixMode = OperatingSystem.IsWindows() ? null : (int)File.GetUnixFileMode(info.FullName);
        return new(name, info is DirectoryInfo ? "directory" : "file", info is FileInfo file ? file.Length : 0,
            info.LastWriteTimeUtc, info.LastAccessTimeUtc,
            OperatingSystem.IsLinux() ? null : info.CreationTimeUtc,
            info.Attributes.HasFlag(FileAttributes.ReadOnly), unixMode);
    }

    internal static FileRootEntry[] List(FileRootPath path, CancellationToken token)
    {
        path.RequireDirectory();
        var entries = new List<FileRootEntry>();
        foreach (var item in new DirectoryInfo(path.Absolute).EnumerateFileSystemInfos())
        {
            token.ThrowIfCancellationRequested();
            if (IsTemporary(item.Name) || (item.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) continue;
            if (entries.Count == ListLimit) throw new FileRootLimitException();
            entries.Add(Entry(item, item.Name));
        }
        return entries.OrderBy(item => item.Name, StringComparer.Ordinal).ToArray();
    }

    private static FileStream OpenRead(FileRootPath path) =>
        OpenFile(path, FileAccess.Read, FileCreateMode.Existing, sequential: true);

    internal static FileStream OpenFile(FileRootPath path, FileAccess access, FileCreateMode create, bool sequential = false, bool append = false)
    {
        if (create == FileCreateMode.Existing) path.RequireFile();
        else if (path.Directory || path.Exists && create == FileCreateMode.Exclusive)
            throw new IOException("Destination already exists.");
        var bufferSize = sequential ? ChunkSize : 1;
        if (OperatingSystem.IsWindows())
        {
            if (append) return Native.OpenAppendFile(path.Absolute, access, create);
            var mode = create switch
            {
                FileCreateMode.IfMissing => FileMode.OpenOrCreate,
                FileCreateMode.Exclusive => FileMode.CreateNew,
                _ => FileMode.Open
            };
            var file = new FileStream(path.Absolute, mode, access, FileShare.ReadWrite | FileShare.Delete, bufferSize,
                FileOptions.Asynchronous | (sequential ? FileOptions.SequentialScan : FileOptions.None));
            if (access == FileAccess.Read || Native.IsSingleLinkFile(file.SafeFileHandle)) return file;
            file.Dispose();
            throw new IOException("Expected a regular file with one link.");
        }

        int descriptor = Native.sp_open_regular_file(path.Absolute, (int)access | (append ? NativeAppendAccess : 0), (int)create);
        if (descriptor < 0) throw new IOException("Could not open a regular file in the granted root.");
        var handle = new SafeFileHandle(descriptor, ownsHandle: true);
        try { return new FileStream(handle, access, bufferSize, isAsync: false); }
        catch { handle.Dispose(); throw; }
    }

    internal static async Task<byte[]> Read(FileRootPath path, int limit, CancellationToken token)
    {
        await using var file = OpenRead(path);
        var size = file.Length;
        if (size > limit) throw new BinaryLimitException();
        using var result = new MemoryStream((int)size);
        var buffer = new byte[ChunkSize];
        while (await file.ReadAsync(buffer, token).ConfigureAwait(false) is var length and > 0)
        {
            if (length > limit - result.Length) throw new BinaryLimitException();
            result.Write(buffer, 0, length);
        }
        return result.ToArray();
    }

    internal static void Seek(FileStream file, long position)
    {
        file.Position = position;
        // Synchronize the native offset for streams opened from a POSIX descriptor.
        if (!OperatingSystem.IsWindows()) _ = file.SafeFileHandle;
    }

    internal static async IAsyncEnumerable<BindingValue> ReadChunks(FileRootPath path, [EnumeratorCancellation] CancellationToken token)
    {
        await using var file = OpenRead(path);
        var buffer = new byte[ChunkSize];
        while (await file.ReadAsync(buffer, token).ConfigureAwait(false) is var length and > 0)
            yield return new(default, new BinaryResult(buffer.AsMemory(0, length)));
    }

    internal static Task Write(FileRootPath destination, ReadOnlyMemory<byte> data, FileWriteMode mode, CancellationToken token) =>
        Stage(destination, mode != FileWriteMode.Create, async stream =>
        {
            if (mode == FileWriteMode.Append && destination.Exists)
            {
                await using var prior = OpenRead(destination);
                await prior.CopyToAsync(stream, token).ConfigureAwait(false);
            }
            await stream.WriteAsync(data, token).ConfigureAwait(false);
        }, token);

    internal static Task Copy(FileRootPath source, FileRootPath destination, bool replace, CancellationToken token)
    {
        if (source.Absolute == destination.Absolute) throw new IOException("The destination must be a different file.");
        return Stage(destination, replace, async stream =>
        {
            await using var input = OpenRead(source);
            await input.CopyToAsync(stream, token).ConfigureAwait(false);
        }, token);
    }

    internal static Task WriteStream(FileRootPath destination, Stream source, bool replace, CancellationToken token) =>
        Stage(destination, replace, stream => source.CopyToAsync(stream, token), token);

    internal static void CheckWriteTarget(FileRootPath destination, bool replace)
    {
        if (destination.Directory || destination.Exists && !replace) throw new IOException("Destination already exists.");
    }

    private static async Task Stage(FileRootPath destination, bool replace, Func<FileStream, Task> write, CancellationToken token)
    {
        CheckWriteTarget(destination, replace);
        var staging = Path.Join(Path.GetDirectoryName(destination.Absolute)!, TemporaryPrefix + Guid.NewGuid().ToString("N"));
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        token.ThrowIfCancellationRequested();
        var stream = new FileStream(staging, options);
        bool committed = false;
        try
        {
            await using (stream.ConfigureAwait(false)) await write(stream).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (destination.Exists && OperatingSystem.IsWindows()) File.Replace(staging, destination.Absolute, null);
            else
            {
                if (destination.Exists && !OperatingSystem.IsWindows())
                    // Copy ordinary rwx permissions without inheriting set-id bits.
                    File.SetUnixFileMode(staging, File.GetUnixFileMode(destination.Absolute) & (UnixFileMode)0x1ff);
                File.Move(staging, destination.Absolute, overwrite: destination.Exists);
            }
            committed = true;
        }
        finally { if (!committed) File.Delete(staging); }
    }

    internal static void CreateDirectory(FileRootPath path, bool recursive)
    {
        if (!recursive && !Directory.Exists(Path.GetDirectoryName(path.Absolute))) throw new DirectoryNotFoundException();
        Directory.CreateDirectory(path.Absolute);
    }

    internal static void Rename(FileRootPath source, FileRootPath destination)
    {
        if (!source.Exists) throw new FileNotFoundException();
        if (destination.Exists) throw new IOException("Destination already exists.");
        if (source.Directory) Directory.Move(source.Absolute, destination.Absolute);
        else File.Move(source.Absolute, destination.Absolute);
    }

    internal static bool Remove(FileRootPath path, bool recursive, CancellationToken token)
    {
        if (!path.Exists) return false;
        if (path.Directory)
        {
            if (recursive) CheckTree(path.Absolute, token);
            token.ThrowIfCancellationRequested();
            Directory.Delete(path.Absolute, recursive);
        }
        else File.Delete(path.Absolute);
        return true;
    }

    internal static void CheckTree(string path, CancellationToken token)
    {
        var pending = new Stack<string>();
        pending.Push(path);
        while (pending.TryPop(out var directory))
        {
            foreach (var item in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                CheckAttributes(item.Attributes);
                if (item is DirectoryInfo) pending.Push(item.FullName);
            }
        }
    }

    private static void CheckAttributes(FileAttributes attributes)
    {
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) throw new FileRootAccessException();
    }
}
