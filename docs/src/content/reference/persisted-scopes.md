# Manage persisted file selections

An app may explicitly remember its own chosen paths for a named window when it has enabled `PersistPickedFileSelections()` and the matching `AllowPickedFiles`, `AllowPickedFolders` or `AllowSaveFiles` policy. These backend methods require a running app.

```csharp
var id = await window.RememberSelectionAsync(path, SavedSelectionKind.Folder,
    FileRootAccess.Read, recursive: true, cancellationToken);
var entries = await window.GetRememberedSelectionsAsync(cancellationToken);
await window.ForgetRememberedSelectionAsync(id, cancellationToken);
```

The requested access and recursion are intersected with the current window policy before storing. A path must be absolute and pass the same canonicalization, existence and link checks as a native picker selection. Save destinations follow the existing save-file checks. Listing is backend-only and includes unavailable entries with no effective access. Stored records are bound to the app and window identity, and a later restore checks the current policy and path again.

Forgetting also revokes active scoped roots and asset URLs in the current document and cancels associated work. Pages cannot submit paths to these backend methods; the existing local-document restore API may expose only the opaque scoped selection permitted by the window policy. A stored path is not a permanent file identity: replacement or changes on disk can make it unavailable or change the file at that path.
