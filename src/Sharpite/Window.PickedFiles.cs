using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sharpite;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ScopedFolderDialogOptions : FolderDialogOptions
{
    public bool Recursive { get; init; }
}

internal sealed record PickedFile(string Root, string Path, string Name, string Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PersistentId = null);

internal sealed record PreparedFileSelection(FileSelection Selection, string Relative, string Name)
{
    internal bool IsFolder => Selection.Kind == FileSelectionKind.Folder;
    internal FileRoot OpenRoot(CancellationToken lifetime) => IsFolder
        ? new(Selection.AbsolutePath, recursive: Selection.Recursive, lifetime: lifetime)
        : new(Path.GetDirectoryName(Selection.AbsolutePath)!, selectedFile: Relative, lifetime: lifetime);
}

// Used on the document dispatcher. Selection paths come only from the native dialog.
internal sealed class PickedFileScopes
{
    private sealed record Grant(FileRoot Root, FileRootAccess Access, PickedFile Pick, CancellationTokenSource? Lifetime);
    private readonly Dictionary<string, Grant> grants = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Absolute, FileRootAccess Access, bool Folder, bool Recursive, string? PersistentId), PickedFile> issued = new();

    internal bool Allows(FileRootAccess access) => grants.Values.Any(scope => (scope.Access & access) == access);

    internal FileRoot? Find(string id, FileRootAccess access) =>
        grants.TryGetValue(id, out var scope) && (scope.Access & access) == access ? scope.Root : null;

    internal CancellationToken Lifetime(string id) => grants.TryGetValue(id, out var scope) ? scope.Root.Lifetime : default;

    internal PickedFile[] Add(string[] paths, FileRootAccess access, DialogKind kind, bool recursive) =>
        Prepare(paths, access, kind, recursive).Select(item => Add(item)).ToArray();

    internal PickedFile Add(PreparedFileSelection item, string? persistentId = null)
    {
        var selection = item.Selection;
        var key = (selection.AbsolutePath, selection.Access, item.IsFolder, selection.Recursive, persistentId);
        if (issued.TryGetValue(key, out var existing)) return existing;
        var id = "selection:" + Guid.NewGuid().ToString("N");
        var lifetime = persistentId is null ? null : new CancellationTokenSource();
        var pick = new PickedFile(id, item.Relative, item.Name, item.IsFolder ? "directory" : "file", persistentId);
        grants.Add(id, new(item.OpenRoot(lifetime?.Token ?? default), selection.Access, pick, lifetime));
        issued.Add(key, pick);
        return pick;
    }

    internal Task Revoke(string id, Action<FileRoot> revokeAssets)
    {
        var retired = grants.Values.Where(grant => grant.Pick.PersistentId == id).ToArray();
        foreach (var grant in retired)
        {
            grants.Remove(grant.Pick.Root);
            revokeAssets(grant.Root);
        }
        foreach (var entry in issued.Where(entry => entry.Key.PersistentId == id).ToArray()) issued.Remove(entry.Key);
        return Task.WhenAll(retired.Select(grant => CancelAsync(grant.Lifetime!)));

        static async Task CancelAsync(CancellationTokenSource lifetime)
        {
            using (lifetime) await lifetime.CancelAsync().ConfigureAwait(false);
        }
    }

    internal void Clear()
    {
        foreach (var grant in grants.Values) grant.Lifetime?.Dispose();
        grants.Clear();
        issued.Clear();
    }

    internal static PreparedFileSelection[] Prepare(string[] paths, FileRootAccess access, DialogKind kind, bool recursive)
    {
        // Validate the entire selection before granting any of its entries.
        var selectionKind = kind.IsFolder() ? FileSelectionKind.Folder :
            kind == DialogKind.SaveFile ? FileSelectionKind.Save : FileSelectionKind.File;
        return paths.Select(path => Prepare(path, access, selectionKind, recursive)).ToArray();
    }

    internal static PreparedFileSelection? Restore(FileSelection entry, WindowOptions options)
    {
        var recursiveAccess = entry.Access & options.RecursivePickedFolderAccess;
        var recursive = entry.Recursive && recursiveAccess != 0;
        var access = entry.Access & (entry.Kind switch
        {
            FileSelectionKind.Folder => recursive ? recursiveAccess : options.PickedFolderAccess,
            FileSelectionKind.Save => options.SaveFileAccess,
            _ => options.PickedFileAccess
        });
        if (access == 0 || entry.Kind == FileSelectionKind.Save && (access & FileRootAccess.Write) == 0) return null;
        try
        {
            var prepared = Prepare(entry.AbsolutePath, access, entry.Kind, recursive);
            return FileRoot.PathComparer.Equals(entry.AbsolutePath, prepared.Selection.AbsolutePath) ? prepared : null;
        }
        catch (Exception ex) when (ex is IOException or FileRootAccessException or UnauthorizedAccessException
            or ArgumentException or OpenerAccessException) { return null; }
    }

    internal static string DisplayName(string path) => Path.GetFileName(path) is { Length: > 0 } name ? name : "Selected folder";

    private static PreparedFileSelection Prepare(string selection, FileRootAccess access, FileSelectionKind kind, bool recursive)
    {
        var absolute = DesktopOpener.Normalize(selection);
        if (kind == FileSelectionKind.Folder)
        {
            absolute = DesktopOpener.ConfiguredPath(absolute);
            var directory = new FileRoot(absolute, recursive: recursive);
            directory.Resolve("", allowRoot: true).RequireDirectory();
            return new(new(absolute, kind, access, recursive), "", DisplayName(absolute));
        }

        var parent = Path.GetDirectoryName(absolute) ?? throw new FileRootAccessException();
        parent = DesktopOpener.ConfiguredPath(parent);
        var file = new FileRoot(parent).Resolve(Path.GetFileName(absolute));
        if (file.Directory) throw new FileRootAccessException();
        if (kind != FileSelectionKind.Save) file.RequireFile();
        return new(new(file.Absolute, kind, access, false), file.Relative, file.Relative);
    }
}

public sealed partial class WindowOptions
{
    internal FileRootAccess PickedFileAccess, PickedFolderAccess, RecursivePickedFolderAccess, SaveFileAccess;
    internal FileRootAccess PickerFileAccess => PickedFileAccess | PickedFolderAccess | SaveFileAccess;
    internal bool PickedScopesPersist { get; private set; }

    /// <summary>Remembers scoped native picker selections for this named local window across app launches.</summary>
    /// <returns>These options.</returns>
    public WindowOptions PersistPickedFileSelections()
    {
        PickedScopesPersist = true;
        return this;
    }

    /// <summary>Grants the requested operations on existing files explicitly selected through a scoped native picker.</summary>
    /// <param name="access">The operations a local document can perform on a selected file.</param>
    /// <returns>These options.</returns>
    public WindowOptions AllowPickedFiles(FileRootAccess access = FileRootAccess.Read)
    {
        ValidateFileAccess(access);
        PickedFileAccess |= access;
        return this;
    }

    /// <summary>Grants the requested operations in folders explicitly selected through a scoped native picker.</summary>
    /// <param name="access">The operations a local document can perform in the selected folder.</param>
    /// <param name="allowRecursive">Allows the local document to request these operations throughout the selected folder tree.</param>
    /// <returns>These options.</returns>
    public WindowOptions AllowPickedFolders(FileRootAccess access = FileRootAccess.Read, bool allowRecursive = false)
    {
        ValidateFileAccess(access);
        PickedFolderAccess |= access;
        if (allowRecursive) RecursivePickedFolderAccess |= access;
        return this;
    }

    /// <summary>Grants write access to a destination explicitly selected through a scoped native save dialog.</summary>
    /// <param name="access">The operations allowed on the selected destination. Write is required.</param>
    /// <returns>These options.</returns>
    public WindowOptions AllowSaveFiles(FileRootAccess access = FileRootAccess.Write)
    {
        ValidateFileAccess(access);
        if ((access & FileRootAccess.Write) == 0) throw new ArgumentOutOfRangeException(nameof(access));
        SaveFileAccess |= access;
        return this;
    }
}

public sealed partial class Window
{
    private bool scopedPickerOpen;

    private Export? ResolveFilePicker(DesktopMethod method, Document sender)
    {
        var kind = method.Name switch
        {
            DesktopMethod.PickFileWithAccess => DialogKind.OpenFile,
            DesktopMethod.PickFilesWithAccess => DialogKind.OpenFiles,
            DesktopMethod.PickFolderWithAccess => DialogKind.OpenFolder,
            DesktopMethod.PickFoldersWithAccess => DialogKind.OpenFolders,
            DesktopMethod.SaveFileWithAccess => DialogKind.SaveFile,
            _ => throw new InvalidOperationException("Unknown scoped file picker.")
        };
        var access = kind switch
        {
            DialogKind.OpenFolder or DialogKind.OpenFolders => Options.PickedFolderAccess,
            DialogKind.SaveFile => Options.SaveFileAccess,
            _ => Options.PickedFileAccess
        };
        if (access == 0) return null;
        return new(null, true, (services, args, token) => Invoke(services, args, null, token)) { InvokeOptional = Invoke };

        async ValueTask<JsonElement> Invoke(IServiceProvider _, JsonElement args, string? omitted, CancellationToken token)
        {
            int count = method.SuppliedCount(args.GetArrayLength(), omitted);
            bool save = kind == DialogKind.SaveFile;
            int index = save ? 1 : 0;
            FolderDialogOptions? options = count <= index ? null : kind.IsFolder()
                ? args[index].Deserialize(DesktopJson.Default.ScopedFolderDialogOptions)
                : args[index].Deserialize(DesktopJson.Default.FileDialogOptions);
            var suggested = save ? DesktopInput.FileName(Text(args[0])) : "";
            var recursive = options is ScopedFolderDialogOptions { Recursive: true };
            var grant = recursive ? Options.RecursivePickedFolderAccess : access;
            if (grant == 0) throw new FileRootAccessException();

            var paths = await app.OnUiAsync(() =>
            {
                CheckPickerDocument();
                if (scopedPickerOpen) throw new InvalidOperationException("A scoped file picker is already open.");
                var title = kind switch
                {
                    DialogKind.OpenFolder => "Choose a folder",
                    DialogKind.OpenFolders => "Choose folders",
                    DialogKind.OpenFiles => "Open files",
                    DialogKind.SaveFile => "Save file",
                    _ => "Open file"
                };
                scopedPickerOpen = true;
                try
                {
                    var selected = Native.Dialog(Id, kind, title, suggested, options);
                    CheckPickerDocument();
                    return selected;
                }
                finally { scopedPickerOpen = false; }
            }).ConfigureAwait(false);
            var selection = PickedFileScopes.Prepare(paths, grant, kind, recursive);
            PickedFile[] picked;
            if (Options.PickedScopesPersist && selection.Length != 0)
            {
                await pickedScopeGate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    await app.DispatchAsync(CheckPickerDocument).ConfigureAwait(false);
                    var ids = SelectionStore().Remember(selection.Select(item => item.Selection).ToArray(), token);
                    picked = await AddSelections(ids).ConfigureAwait(false);
                }
                finally { pickedScopeGate.Release(); }
            }
            else picked = selection.Length == 0 ? [] : await AddSelections(null).ConfigureAwait(false);

            if (kind.IsMultiple()) return JsonSerializer.SerializeToElement(picked, DesktopJson.Default.PickedFileArray);
            return picked.Length == 0 ? JsonSerializer.SerializeToElement((string?)null, BridgeJson.Default.String)
                : JsonSerializer.SerializeToElement(picked.Single(), DesktopJson.Default.PickedFile);

            void CheckPickerDocument()
            {
                token.ThrowIfCancellationRequested();
                if (document != sender || !Permits(DesktopAccess.Dialogs)) throw new OperationCanceledException();
            }

            Task<PickedFile[]> AddSelections(string[]? ids) => app.OnUiAsync(() =>
            {
                CheckPickerDocument();
                return selection.Select((item, index) => sender.PickedFiles.Add(item, ids?[index])).ToArray();
            });
        }
    }
}
