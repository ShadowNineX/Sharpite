# File metadata

With a read grant, `fs.stat(root, path)` returns metadata for a file or directory, or `null` if it does not exist. `fs.readDir` returns the same fields for each entry. The existing `name`, `kind`, `size`, and `modified` fields remain available. Directories report a size of zero.

The additional fields are `accessed` (last access time), `created` (creation time), `readOnly`, and `unixMode`. Times are UTC ISO 8601 strings; the new fields can be `null` when unavailable. Creation time is `null` on Linux because the .NET creation-time fallback may represent a different timestamp. `unixMode` is a numeric mask of Unix permission and special bits, not the full native `st_mode`; it is `null` on Windows. The read-only attribute is a filesystem attribute, not a guarantee that the current user can or cannot write: ACLs and other permissions also apply. Access times may be stale or disabled by the filesystem.

```ts
const info = await fs.stat('documents', 'report.txt');
if (info && info.kind === 'file') {
  console.log(info.size, info.modified, info.accessed, info.readOnly);
}
```

Root and picker grants still restrict which paths can be inspected. Symbolic links and other reparse points are rejected; listing omits them. File-handle `stat()` reports its existing fields from the open handle, with the additional fields currently `null`. These checks do not provide isolation from a separate local process racing filesystem changes.
