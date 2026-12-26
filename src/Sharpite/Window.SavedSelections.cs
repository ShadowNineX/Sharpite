namespace Sharpite;

/// <summary>Describes the kind of app-chosen path stored for a window.</summary>
public enum SavedSelectionKind
{
    /// <summary>An existing file.</summary>
    File,
    /// <summary>An existing folder.</summary>
    Folder,
    /// <summary>A file destination for saving.</summary>
    Save
}

/// <summary>A stored app or picker selection and its effective current permissions.</summary>
/// <param name="Id">The opaque persistence identifier.</param>
/// <param name="Path">The absolute path, visible only to backend code.</param>
/// <param name="Kind">The kind of path.</param>
/// <param name="Access">The effective access under the window's current policy, or none when unavailable.</param>
/// <param name="Recursive">Whether the effective folder access includes descendants.</param>
/// <param name="Available">Whether this selection can currently be restored.</param>
public sealed record SavedSelectionInfo(string Id, string Path, SavedSelectionKind Kind,
    FileRootAccess Access, bool Recursive, bool Available);

public sealed partial class Window
{
    private void CheckSelectionOwner()
    {
        if (!Options.PickedScopesPersist)
            throw new InvalidOperationException("Enable persisted selections for this window.");
        if (!app.TryGetWindow(Name, out var current) || current != this)
            throw new InvalidOperationException("Saved selections require the current open window.");
    }

    /// <summary>Persists a path explicitly chosen by trusted app code for this window.</summary>
    /// <param name="path">The absolute file, folder or save destination.</param>
    /// <param name="kind">The type of selection.</param>
    /// <param name="access">Requested access, intersected with the current window policy.</param>
    /// <param name="recursive">Requests recursive access for a folder.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The opaque persistent identifier.</returns>
    /// <remarks>Persistence and matching picker grants must already be enabled. Pages receive no path through this API;
    /// they may restore the resulting scoped selection only under their existing local-document policy.</remarks>
    public async Task<string> RememberSelectionAsync(string path, SavedSelectionKind kind, FileRootAccess access,
        bool recursive = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("Supply an absolute path.", nameof(path));
        WindowOptions.ValidateFileAccess(access);
        if (!Enum.IsDefined(kind) || recursive && kind != SavedSelectionKind.Folder ||
            kind == SavedSelectionKind.Save && (access & FileRootAccess.Write) == 0)
            throw new ArgumentException("Invalid saved selection kind or access.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, app.Stopping);
        var token = lifetime.Token;
        await pickedScopeGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            CheckSelectionOwner();
            token.ThrowIfCancellationRequested();
            var prepared = PrepareAppSelection(path, kind, access, recursive, Options);
            return SelectionStore().Remember([prepared.Selection], token)[0];
        }
        finally { pickedScopeGate.Release(); }
    }

    internal static PreparedFileSelection PrepareAppSelection(string path, SavedSelectionKind kind, FileRootAccess access,
        bool recursive, WindowOptions options)
    {
        var dialog = kind switch { SavedSelectionKind.File => DialogKind.OpenFile,
            SavedSelectionKind.Folder => DialogKind.OpenFolder, SavedSelectionKind.Save => DialogKind.SaveFile,
            _ => throw new ArgumentOutOfRangeException(nameof(kind)) };
        var selection = PickedFileScopes.Prepare([path], access, dialog, recursive)[0].Selection;
        return PickedFileScopes.Restore(selection, options) ?? throw new FileRootAccessException();
    }

    /// <summary>Lists this window's stored selections and permissions under its current policy.</summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Backend-only selection details, including unavailable paths.</returns>
    public async Task<IReadOnlyList<SavedSelectionInfo>> GetRememberedSelectionsAsync(CancellationToken cancellationToken = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, app.Stopping);
        var token = lifetime.Token;
        await pickedScopeGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            CheckSelectionOwner();
            var records = SelectionStore().Read(token);
            return records.Select(entry =>
            {
                token.ThrowIfCancellationRequested();
                var effective = PickedFileScopes.Restore(entry.Value, Options)?.Selection;
                var kind = entry.Value.Kind switch { FileSelectionKind.File => SavedSelectionKind.File,
                    FileSelectionKind.Folder => SavedSelectionKind.Folder, _ => SavedSelectionKind.Save };
                return new SavedSelectionInfo(entry.Key, entry.Value.AbsolutePath, kind,
                    effective?.Access ?? default, effective?.Recursive ?? false, effective is not null);
            }).ToArray();
        }
        finally { pickedScopeGate.Release(); }
    }

    /// <summary>Forgets a selection and revokes its active document grants and assets.</summary>
    /// <param name="id">The opaque persistence identifier.</param>
    /// <param name="cancellationToken">Cancels before the selection is removed.</param>
    /// <returns>Whether a stored selection was removed.</returns>
    public async Task<bool> ForgetRememberedSelectionAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, app.Stopping);
        var token = lifetime.Token;
        await pickedScopeGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            CheckSelectionOwner();
            var removed = SelectionStore().Forget(id, token);
            // Once removed, always finish revoking the active document even if the caller cancels.
            var revoke = await app.OnUiAsync(() =>
            {
                var active = document;
                return active is null ? Task.CompletedTask : active.PickedFiles.Revoke(id, active.FileAssets.Revoke);
            }).ConfigureAwait(false);
            await revoke.ConfigureAwait(false);
            return removed;
        }
        finally { pickedScopeGate.Release(); }
    }
}
