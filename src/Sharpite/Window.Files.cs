using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Sharpite;

public sealed partial class SharpiteBuilder
{
    internal readonly Dictionary<string, FileRoot> FileRoots = new(StringComparer.Ordinal);

    /// <summary>Registers an existing app-controlled directory for scoped filesystem access.</summary>
    /// <param name="name">A lowercase name of up to 64 ASCII letters, digits or hyphens, beginning with a letter or digit.</param>
    /// <param name="directory">The absolute local path to the directory.</param>
    /// <returns>This builder.</returns>
    public SharpiteBuilder AddFileRoot(string name, string directory)
    {
        ValidateFileRootName(name);
        var physical = DesktopOpener.ConfiguredPath(DesktopOpener.Normalize(directory));
        if (!Directory.Exists(physical)) throw new DirectoryNotFoundException("The configured file root must exist.");
        FileRoots.Add(name, new(physical));
        return this;
    }

    internal static void ValidateFileRootName(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (name.Length > 64 || name[0] == '-' || name.Any(ch => ch is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-')))
            throw new ArgumentException("Supply a lowercase file-root name beginning with a letter or digit.", nameof(name));
    }
}

public sealed partial class WindowOptions
{
    internal readonly Dictionary<string, FileRootAccess> FileRootGrants = new(StringComparer.Ordinal);

    /// <summary>Grants the local document filesystem operations within a named file root.</summary>
    /// <param name="name">A root registered with <see cref="SharpiteBuilder.AddFileRoot"/>.</param>
    /// <param name="access">The operations the window may perform. Repeated grants accumulate.</param>
    /// <returns>These options.</returns>
    public WindowOptions AllowFileRoot(string name, FileRootAccess access)
    {
        SharpiteBuilder.ValidateFileRootName(name);
        ValidateFileAccess(access);
        FileRootGrants[name] = FileRootGrants.GetValueOrDefault(name) | access;
        return this;
    }

    internal static void ValidateFileAccess(FileRootAccess access)
    {
        if (access == 0 || (access & ~(FileRootAccess.ReadWrite | FileRootAccess.Delete | FileRootAccess.Watch)) != 0)
            throw new ArgumentOutOfRangeException(nameof(access));
    }

    internal bool FileAssetsAllowed { get; private set; }

    /// <summary>Allows a local document to create webview asset URLs for its readable filesystem paths.</summary>
    /// <returns>These options.</returns>
    public WindowOptions AllowFileAssets()
    {
        FileAssetsAllowed = true;
        return this;
    }
}

public sealed partial class SharpiteApp
{
    private readonly Dictionary<string, FileRoot> fileRoots;
    internal readonly SemaphoreSlim FileMutations = new(1, 1);
    internal FileRoot? FindFileRoot(string name) => fileRoots.GetValueOrDefault(name);
}

public sealed partial class Window
{
    private bool PermitsFiles => IsLocalDesktopPage && (Options.FileRootGrants.Count > 0 || Options.PickerFileAccess != 0);

    private Export? ResolveFiles(DesktopMethod method, Document sender)
    {
        if ((method.Name is "fs.assetUrl" or "fs.revokeAssetUrl") && !Options.FileAssetsAllowed) return null;
        var access = FileAccessFor(method.Name);
        if (!PermitsFiles || (access != 0 && !Options.FileRootGrants.Values.Any(grant => (grant & access) == access) &&
            !sender.PickedFiles.Allows(access))) return null;
        if (method.Name == DesktopMethod.FileOpen || method.Name.StartsWith("fs.handle", StringComparison.Ordinal))
            return ResolveFileHandle(method, sender);
        return new(null, true, (_, args, token) => method.Stream || method.BinaryIndex >= 0 || method.Name == "fs.readFile"
            ? throw new ArgumentException("Invalid filesystem invocation.")
            : ExecuteFiles(method, sender, args, null, default, token))
        {
            BinaryIndex = method.BinaryIndex,
            InvokeOptional = (_, args, omitted, token) => ExecuteFiles(method, sender, args, omitted, default, token),
            InvokeInput = method.BinaryIndex >= 0
                ? (_, args, omitted, input, token) => ExecuteFiles(method, sender, args, omitted, input, token) : null,
            InvokeBinary = method.Name == "fs.readFile" ? (_, args, omitted, _, token) => ReadFile(method, sender, args, omitted, token) : null,
            InvokeStream = method.Stream ? (_, args, omitted, _, token) => StreamFiles(method, sender, args, omitted, token) : null
        };
    }

    private static FileRootAccess FileAccessFor(string name) => name switch
    {
        "fs.roots" or DesktopMethod.FileOpen or "fs.handleSeek" or "fs.revokeAssetUrl" => 0,
        "fs.stat" or "fs.readDir" or "fs.readFile" or "fs.readTextFile" or "fs.readChunks" or "fs.assetUrl" or
            "fs.handleRead" or "fs.handleStat" => FileRootAccess.Read,
        DesktopMethod.FileWatch => FileRootAccess.Read | FileRootAccess.Watch,
        "fs.copyFile" => FileRootAccess.ReadWrite,
        "fs.rename" => FileRootAccess.Write | FileRootAccess.Delete,
        "fs.remove" => FileRootAccess.Delete,
        _ => FileRootAccess.Write
    };

    private async ValueTask<BinaryResult> ReadFile(DesktopMethod method, Document sender, JsonElement args, string? omitted, CancellationToken token)
    {
        method.SuppliedCount(args.GetArrayLength(), omitted);
        var root = await FileRootFor(sender, Text(args[0]), FileRootAccess.Read, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return new(await FileRoot.Read(root.Resolve(Text(args[1])), sender.BinaryResultLimit, token).ConfigureAwait(false));
    }

    private async IAsyncEnumerable<BindingValue> StreamFiles(DesktopMethod method, Document sender, JsonElement args,
        string? omitted, [EnumeratorCancellation] CancellationToken token)
    {
        int count = method.SuppliedCount(args.GetArrayLength(), omitted);
        var watching = method.Name == DesktopMethod.FileWatch;
        var root = await FileRootFor(sender, Text(args[0]), FileAccessFor(method.Name), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (watching)
        {
            var targets = FileWatchPaths(args[1]).Select(path => root.Resolve(path, allowRoot: true))
                .DistinctBy(path => path.Relative, FileRoot.PathComparer).ToArray();
            FileWatchOptions options = count <= 2 ? new() : args[2].ValueKind switch
            {
                JsonValueKind.True or JsonValueKind.False => new FileWatchOptions(Recursive: args[2].GetBoolean()),
                JsonValueKind.Object => args[2].Deserialize(DesktopJson.Default.FileWatchOptions)!,
                _ => throw new ArgumentException("Expected watch options.")
            };
            if (options.DebounceMs is < 0 or > 30_000) throw new FileRootLimitException();
            sender.ReserveFileWatches(targets.Length);
            try
            {
                await foreach (var item in FileRootWatcher.Watch(root, targets, options, token).ConfigureAwait(false))
                    yield return new(JsonSerializer.SerializeToElement(item, DesktopJson.Default.FileRootChange));
            }
            finally { sender.ReleaseFileWatches(targets.Length); }
        }
        else await foreach (var chunk in FileRoot.ReadChunks(root.Resolve(Text(args[1])), token).ConfigureAwait(false)) yield return chunk;
    }

    private static IEnumerable<string> FileWatchPaths(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            yield return Text(value);
            yield break;
        }
        if (value.GetArrayLength() is < 1 or > FileRootWatcher.MaxTargets) throw new FileRootLimitException();
        foreach (var item in value.EnumerateArray()) yield return Text(item);
    }

    private async ValueTask<JsonElement> ExecuteFiles(DesktopMethod method, Document sender, JsonElement args, string? omitted,
        BinaryInput input, CancellationToken token)
    {
        int count = method.SuppliedCount(args.GetArrayLength(), omitted);
        if (method.Name == "fs.revokeAssetUrl")
        {
            var removed = await app.OnUiAsync(() =>
            {
                CheckFileSender(sender, token);
                return Uri.TryCreate(Text(args[0]), UriKind.Absolute, out var uri) && FileAssets.Matches(uri) &&
                    FileAssets.Token(uri) is { } id && sender.FileAssets.Remove(id);
            }).ConfigureAwait(false);
            return JsonSerializer.SerializeToElement(removed, BridgeJson.Default.Boolean);
        }
        if (method.Name == "fs.roots")
        {
            var roots = await app.OnUiAsync(() =>
            {
                CheckFileSender(sender, token);
                return Options.FileRootGrants.Keys.Where(name => app.FindFileRoot(name) is not null).Order(StringComparer.Ordinal).ToArray();
            }).ConfigureAwait(false);
            return JsonSerializer.SerializeToElement(roots, BridgeJson.Default.StringArray);
        }

        var root = await FileRootFor(sender, Text(args[0]), FileAccessFor(method.Name), token).ConfigureAwait(false);
        var relative = Text(args[1]);
        token.ThrowIfCancellationRequested();
        if (method.Name == "fs.assetUrl")
        {
            var path = root.Resolve(relative);
            path.RequireFile();
            var id = await app.OnUiAsync(() =>
            {
                CheckFileSender(sender, token);
                return sender.FileAssets.Create(root, path.Relative);
            }).ConfigureAwait(false);
            return JsonSerializer.SerializeToElement(FileAssetOrigin + "/" + id, BridgeJson.Default.String);
        }
        if (method.Name == "fs.stat")
        {
            var stat = FileRoot.Stat(root.Resolve(relative, allowRoot: true));
            return stat is null ? JsonSerializer.SerializeToElement((string?)null, BridgeJson.Default.String)
                : JsonSerializer.SerializeToElement(stat, DesktopJson.Default.FileRootEntry);
        }
        if (method.Name == "fs.readDir")
        {
            var directory = root.Resolve(relative, allowRoot: true);
            root.CheckDirectoryAccess(directory);
            return JsonSerializer.SerializeToElement(FileRoot.List(directory, token), DesktopJson.Default.FileRootEntryArray);
        }
        if (method.Name == "fs.readTextFile")
        {
            var bytes = await FileRoot.Read(root.Resolve(relative), BinaryAssets.MaxInline, token).ConfigureAwait(false);
            return JsonSerializer.SerializeToElement(DecodeText(bytes), BridgeJson.Default.String);
        }

        await app.FileMutations.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var path = root.Resolve(relative);
            token.ThrowIfCancellationRequested();
            switch (method.Name)
            {
                case "fs.writeFile":
                case "fs.writeTextFile":
                    var data = method.BinaryIndex >= 0 ? input.Bytes : EncodeText(Text(args[2]));
                    await FileRoot.Write(path, data, count > 3 ? WriteMode(Text(args[3])) : FileWriteMode.Replace, token).ConfigureAwait(false);
                    break;
                case "fs.mkdir":
                    if (root.IsSingleFile) throw new FileRootAccessException();
                    FileRoot.CreateDirectory(path, count > 2 && args[2].GetBoolean());
                    break;
                case "fs.truncate":
                    var length = count > 2 ? FilePosition(args[2].GetInt64()) : 0;
                    await using (var file = FileRoot.OpenFile(path, FileAccess.Write, FileCreateMode.Existing))
                        file.SetLength(length);
                    break;
                case "fs.copyFile":
                    await FileRoot.Copy(path, root.Resolve(Text(args[2])), count > 3 && args[3].GetBoolean(), token).ConfigureAwait(false);
                    break;
                case "fs.rename":
                    if (path.Directory && !root.Recursive) throw new FileRootAccessException();
                    if (path.Directory && PersistedFileScopes.IsStorageAncestor(app.Info.Id, path.Absolute))
                        throw new FileRootAccessException();
                    FileRoot.Rename(path, root.Resolve(Text(args[2])));
                    break;
                case "fs.remove":
                    var recursive = count > 2 && args[2].GetBoolean();
                    if (path.Directory && recursive) root.CheckDirectoryAccess(path, includeDescendants: true);
                    if (path.Directory && recursive && PersistedFileScopes.IsStorageAncestor(app.Info.Id, path.Absolute))
                        throw new FileRootAccessException();
                    return JsonSerializer.SerializeToElement(FileRoot.Remove(path, recursive, token), BridgeJson.Default.Boolean);
                default: throw new InvalidOperationException("Unknown filesystem operation.");
            }
            return JsonSerializer.SerializeToElement((string?)null, BridgeJson.Default.String);
        }
        finally { app.FileMutations.Release(); }
    }

    private Task<FileRoot> FileRootFor(Document sender, string name, FileRootAccess access, CancellationToken token) => app.OnUiAsync(() =>
    {
        CheckFileSender(sender, token);
        if (Options.FileRootGrants.TryGetValue(name, out var grant) && (grant & access) == access && app.FindFileRoot(name) is { } root)
            return root;
        return sender.PickedFiles.Find(name, access) ?? throw new FileRootAccessException();
    });

    private void CheckFileSender(Document sender, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (document != sender || !PermitsFiles) throw new OperationCanceledException();
    }

    private static string Text(JsonElement value) => value.GetString() ?? throw new ArgumentException("Expected text.");

    private static FileWriteMode WriteMode(string value) => value switch
    {
        "replace" => FileWriteMode.Replace,
        "create" => FileWriteMode.Create,
        "append" => FileWriteMode.Append,
        _ => throw new ArgumentException("Unknown file write mode.")
    };

    private static byte[] EncodeText(string text)
    {
        if (text.Length > BinaryAssets.MaxInline || FileRoot.Utf8.GetByteCount(text) > BinaryAssets.MaxInline)
            throw new BinaryLimitException();
        return FileRoot.Utf8.GetBytes(text);
    }

    private static string DecodeText(byte[] bytes) => FileRoot.Utf8.GetString(bytes.AsSpan().StartsWith("\ufeff"u8)
        ? bytes.AsSpan(3) : bytes);
}
