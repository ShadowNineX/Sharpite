# Desktop paths

`app.Paths` returns standard locations for the current desktop user. The desktop bridge exposes the same values through `paths.get` when the app grants that capability. Missing or unsupported locations are `null`. Looking them up does not create directories or grant filesystem access.

`Home`, `Desktop`, `Documents`, `Pictures`, `Downloads`, `Music`, `Videos`, `AppData`, `LocalAppData` and `Temp` retain their existing meanings. In particular, `AppData` is the user-wide root.

The additional `Cache`, `Config`, `Data` and `LocalData` roots use the XDG cache, config and data homes on Linux, Application Support and Caches on macOS, and roaming or local application data on Windows. Linux XDG environment values must be absolute. Otherwise the standard home-relative fallback is used. `Runtime` is the absolute `XDG_RUNTIME_DIR` on Linux and is unavailable on macOS and Windows. `Executable` is the Linux user binary directory, while `Fonts` is available on Linux and macOS. `Public` and `Templates` use the configured platform directories where supported. Templates are unavailable on macOS.

`AppConfig`, `AppSpecificData`, `AppLocalData` and `AppCache` append `Sharpite/<storage key>` to their corresponding roots. `AppLog` appends `logs` to `AppLocalData`, except on macOS where it uses `~/Library/Logs/Sharpite/<storage key>`. The stable storage key is derived from the app identity and keeps path separators out of the app component. These are suggested locations and do not imply that they exist, are private, or can be written. Changing the application ID changes the locations. This layout deliberately differs from Tauri's literal bundle identifier.

For on-disk files included with the app, [resolve a packaged resource](../desktop/desktop-api.md#resolve-packaged-resources). Embedded frontend assets are served through the app's webview origin.

## Work with path strings

Use the C# `DesktopPath` class or the `desktop.paths` methods from a local page with the `DesktopAccess.Paths` grant. They use Windows path syntax on Windows and POSIX path syntax on Linux and macOS.

```csharp
var relative = DesktopPath.Join("notes", "drafts", "..", "report.md");
var absolute = DesktopPath.Resolve(app.Paths.Resource, relative);
var name = DesktopPath.GetFileName(absolute, ".md");
```

```ts
const relative = await desktop.paths.join(['notes', 'drafts', '..', 'report.md']);
const absolute = await desktop.paths.resolve([relative], (await desktop.paths.get()).resource);
const name = await desktop.paths.basename(absolute, '.md');
```

| Frontend method | C# member | Behavior |
| --- | --- | --- |
| `resolve(paths, basePath?)` | `Resolve(basePath, paths)` | Applies path parts in order, using the process working directory when the frontend omits the absolute base. An absolute part replaces what came before it. |
| `join(paths)` | `Join(paths)` | Joins and normalizes path parts using the first nonempty part's root. On Windows, only that part can specify a drive or UNC share. |
| `normalize(path)` | `Normalize(path)` | Collapses redundant separators and dot components. Preserves unresolved leading `..` in relative paths. |
| `dirname(path)` | `GetDirectoryName(path)` | Returns the parent, an empty string for a single relative name, or `null` for a root or empty path. |
| `extname(path)` | `GetExtension(path)` | Returns the final extension without the dot, or `null` when absent. A trailing dot has an empty extension. |
| `basename(path, suffix?)` | `GetFileName(path, suffix)` | Returns the final component with an optional case-sensitive suffix removed, or `null` if there is no final component. |
| `isAbsolute(path)` | `IsAbsolute(path)` | Reports whether a path in supported syntax includes its complete root. |
| `separator()`, `delimiter()` | `Separator`, `Delimiter` | Return the directory separator and the separator for lists such as `PATH`. |

These are lexical operations. They do not read directories or resolve symlinks. Use an independently granted [filesystem root](../desktop/desktop-api.md#work-with-files-in-a-named-root) for file access. Composition rejects Windows device paths and drive-relative paths such as `C:notes`. A root-relative Windows part can use the current drive or UNC share from the preceding path. The limit is 256 parts and 65,536 UTF-16 code units per operation. [Tauri Path API](https://v2.tauri.app/reference/javascript/api/namespacepath/).

## Find a packaged sidecar

Set `SharpiteSidecarDirectory` to the directory containing the helper executable. The build and publish targets copy it under `sidecars/` beside the app's managed files. In a macOS application bundle this is `Contents/MacOS/sidecars`.

```csharp
var helper = app.ResolveSidecar("catalog-info");
```

```ts
const helper = await desktop.paths.resolveSidecar('catalog-info');
```

Supply one file name. Both calls add `.exe` on Windows and accept a name written with the Windows suffix. The frontend call requires `DesktopAccess.Paths` on the local window. The result is a path string, even if the packaged file is absent. [Register the command](../desktop/desktop-api.md#run-a-registered-command) and grant shell access separately when the page needs to run it. [Tauri 2.13.1 sidecar path resolver](https://docs.rs/tauri/2.13.1/tauri/path/struct.PathResolver.html#method.resolve_external_bin).
