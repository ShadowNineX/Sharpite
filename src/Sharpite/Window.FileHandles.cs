using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Sharpite;

internal sealed record FileOpenOptions(string? Access, string? Create, bool Truncate, bool Append);

internal sealed class ScopedFileHandle(FileStream file, string name, FileRoot root, bool append) : IAsyncDisposable
{
    private readonly SemaphoreSlim operations = new(1, 1);
    private bool closed;
    internal FileRoot Root => root;
    internal bool Append => append;

    internal async ValueTask<T> Use<T>(FileAccess access, Func<FileStream, ValueTask<T>> action, CancellationToken token)
    {
        await operations.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            root.EnsureAccessible();
            if (closed || (access & FileAccess.Read) != 0 && !file.CanRead || (access & FileAccess.Write) != 0 && !file.CanWrite)
                throw new FileRootAccessException();
            return await action(file).ConfigureAwait(false);
        }
        finally { operations.Release(); }
    }

    internal FileRootEntry Stat() => new(name, "file", Window.FilePosition(file.Length), File.GetLastWriteTimeUtc(file.SafeFileHandle));

    public async ValueTask DisposeAsync()
    {
        await operations.WaitAsync().ConfigureAwait(false);
        try
        {
            closed = true;
            await file.DisposeAsync().ConfigureAwait(false);
        }
        finally { operations.Release(); }
    }
}

public sealed partial class Window
{
    private const int MaxFileHandles = 16;
    private const long MaxFilePosition = 9_007_199_254_740_991;

    private Export ResolveFileHandle(DesktopMethod method, Document sender) => new(null, true, (_, args, token) =>
        method.Name is DesktopMethod.FileOpen or "fs.handleRead" or "fs.handleWrite"
            ? throw new ArgumentException("Invalid file-handle invocation.")
            : ExecuteFileHandle(method, sender, args, null, default, token))
    {
        BinaryIndex = method.BinaryIndex,
        InvokeOptional = (_, args, omitted, token) => ExecuteFileHandle(method, sender, args, omitted, default, token),
        InvokeInput = method.BinaryIndex >= 0
            ? (_, args, omitted, input, token) => ExecuteFileHandle(method, sender, args, omitted, input, token) : null,
        InvokeBinary = method.Name == "fs.handleRead" ? (_, args, omitted, _, token) => ReadFileHandle(method, sender, args, omitted, token) : null,
        InvokeStream = method.Name == DesktopMethod.FileOpen ? (_, args, omitted, _, token) => OpenFileHandle(method, sender, args, omitted, token) : null
    };

    private async IAsyncEnumerable<BindingValue> OpenFileHandle(DesktopMethod method, Document sender, JsonElement args,
        string? omitted, [EnumeratorCancellation] CancellationToken token)
    {
        method.SuppliedCount(args.GetArrayLength(), omitted);
        var options = args[2].Deserialize(DesktopJson.Default.FileOpenOptions) ?? throw new ArgumentException("Expected file options.");
        var access = options.Access switch
        {
            null when options.Append => FileAccess.Write,
            null or "read" => FileAccess.Read,
            "write" => FileAccess.Write,
            "readWrite" => FileAccess.ReadWrite,
            _ => throw new ArgumentException("Unknown file access mode.")
        };
        var create = options.Create switch
        {
            null => FileCreateMode.Existing,
            "ifMissing" => FileCreateMode.IfMissing,
            "exclusive" => FileCreateMode.Exclusive,
            _ => throw new ArgumentException("Unknown file creation mode.")
        };
        if (access == FileAccess.Read && (create != FileCreateMode.Existing || options.Truncate || options.Append) ||
            options.Append && options.Truncate)
            throw new FileRootAccessException();
        var grant = access switch
        {
            FileAccess.Read => FileRootAccess.Read,
            FileAccess.Write => FileRootAccess.Write,
            _ => FileRootAccess.ReadWrite
        };
        var root = await FileRootFor(sender, Text(args[0]), grant, token).ConfigureAwait(false);
        var id = Guid.NewGuid().ToString("N");
        ScopedFileHandle handle;
        await app.FileMutations.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            if (sender.FileHandles.Count >= MaxFileHandles) throw new FileRootLimitException();
            var path = root.Resolve(Text(args[1]));
            token.ThrowIfCancellationRequested();
            var file = FileRoot.OpenFile(path, access, create, append: options.Append);
            try
            {
                if (options.Truncate) file.SetLength(0);
                handle = new(file, Path.GetFileName(path.Absolute), root, options.Append);
                if (!sender.FileHandles.TryAdd(id, handle)) throw new InvalidOperationException("File handle identifier in use.");
            }
            catch { await file.DisposeAsync().ConfigureAwait(false); throw; }
        }
        finally { app.FileMutations.Release(); }

        try { yield return new(JsonSerializer.SerializeToElement(id, BridgeJson.Default.String)); }
        finally
        {
            try { await handle.DisposeAsync().ConfigureAwait(false); }
            finally { sender.FileHandles.TryRemove(id, out _); }
        }
    }

    private Task<ScopedFileHandle> FileHandleFor(Document sender, string id, CancellationToken token) => app.OnUiAsync(() =>
    {
        CheckFileSender(sender, token);
        if (id.Length != 32 || !sender.FileHandles.TryGetValue(id, out var handle)) throw new FileRootAccessException();
        handle.Root.EnsureAccessible();
        return handle;
    });

    private async ValueTask<BinaryResult> ReadFileHandle(DesktopMethod method, Document sender, JsonElement args, string? omitted,
        CancellationToken token)
    {
        method.SuppliedCount(args.GetArrayLength(), omitted);
        var length = args[1].GetInt32();
        if (length <= 0 || length > BinaryAssets.MaxInline) throw new BinaryLimitException();
        var handle = await FileHandleFor(sender, Text(args[0]), token).ConfigureAwait(false);
        return await handle.Use<BinaryResult>(FileAccess.Read, async file =>
        {
            var buffer = new byte[length];
            var read = await file.ReadAtLeastAsync(buffer, length, false, token).ConfigureAwait(false);
            return new(buffer.AsMemory(0, read));
        }, token).ConfigureAwait(false);
    }

    private async ValueTask<JsonElement> ExecuteFileHandle(DesktopMethod method, Document sender, JsonElement args,
        string? omitted, BinaryInput input, CancellationToken token)
    {
        method.SuppliedCount(args.GetArrayLength(), omitted);
        var handle = await FileHandleFor(sender, Text(args[0]), token).ConfigureAwait(false);
        if (method.Name == "fs.handleStat")
            return await handle.Use(FileAccess.Read, _ => ValueTask.FromResult(
                JsonSerializer.SerializeToElement(handle.Stat(), DesktopJson.Default.FileRootEntry)), token).ConfigureAwait(false);

        if (method.Name == "fs.handleSeek")
        {
            var offset = args[1].GetInt64();
            if (offset is < -MaxFilePosition or > MaxFilePosition) throw new FileRootLimitException();
            var origin = Text(args[2]);
            return await handle.Use(origin == "end" ? FileAccess.Read : 0, file =>
            {
                var start = origin switch
                {
                    "start" => 0,
                    "current" => FilePosition(file.Position),
                    "end" => FilePosition(file.Length),
                    _ => throw new ArgumentException("Unknown seek origin.")
                };
                FileRoot.Seek(file, FilePosition(start + offset));
                return ValueTask.FromResult(JsonSerializer.SerializeToElement(file.Position, DesktopJson.Default.Int64));
            }, token).ConfigureAwait(false);
        }

        return await handle.Use<JsonElement>(FileAccess.Write, async file =>
        {
            switch (method.Name)
            {
                case "fs.handleWrite":
                    var writePosition = handle.Append ? file.Length : file.Position;
                    if (input.Bytes.Length > BinaryAssets.MaxInline || writePosition > MaxFilePosition - input.Bytes.Length)
                        throw new BinaryLimitException();
                    if (handle.Append) await AppendFile(file, input.Bytes, token).ConfigureAwait(false);
                    else await file.WriteAsync(input.Bytes, token).ConfigureAwait(false);
                    break;
                case "fs.handleTruncate":
                    if (handle.Append) throw new FileRootAccessException();
                    var position = file.Position;
                    file.SetLength(FilePosition(args[1].GetInt64()));
                    file.Position = position;
                    break;
                default: throw new InvalidOperationException("Unknown file-handle operation.");
            }
            return JsonSerializer.SerializeToElement((string?)null, BridgeJson.Default.String);
        }, token).ConfigureAwait(false);
    }

    private static async ValueTask AppendFile(FileStream file, ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (bytes.IsEmpty) return;
        var readPosition = file.Position;
        try
        {
            if (OperatingSystem.IsWindows()) await file.WriteAsync(bytes, token).ConfigureAwait(false);
            else Native.WriteAppend(file.SafeFileHandle, bytes.Span);
        }
        finally { FileRoot.Seek(file, readPosition); }
    }

    internal static long FilePosition(long position) => position is >= 0 and <= MaxFilePosition
        ? position : throw new FileRootLimitException();
}
