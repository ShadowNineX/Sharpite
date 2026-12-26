# Desktop paths

`app.Paths` returns standard locations for the current desktop user. The desktop bridge exposes the same values through `paths.get` when the app grants that capability. Missing or unsupported locations are `null`. Looking them up does not create directories or grant filesystem access.

`Home`, `Desktop`, `Documents`, `Pictures`, `Downloads`, `Music`, `Videos`, `AppData`, `LocalAppData` and `Temp` retain their existing meanings. In particular, `AppData` is the user-wide root.

The additional `Cache`, `Config`, `Data` and `LocalData` roots use the XDG cache, config and data homes on Linux, Application Support and Caches on macOS, and roaming or local application data on Windows. Linux XDG environment values must be absolute. Otherwise the standard home-relative fallback is used. `Runtime` is the absolute `XDG_RUNTIME_DIR` on Linux and is unavailable on macOS and Windows. `Executable` is the Linux user binary directory, while `Fonts` is available on Linux and macOS. `Public` and `Templates` use the configured platform directories where supported. Templates are unavailable on macOS.

`AppConfig`, `AppSpecificData`, `AppLocalData` and `AppCache` append `Sharpite/<storage key>` to their corresponding roots. `AppLog` appends `logs` to `AppLocalData`, except on macOS where it uses `~/Library/Logs/Sharpite/<storage key>`. The stable storage key is derived from the app identity and keeps path separators out of the app component. These are suggested locations and do not imply that they exist, are private, or can be written. Changing the application ID changes the locations. This layout deliberately differs from Tauri's literal bundle identifier.

The framework's packaged assets can be embedded and do not necessarily have a filesystem resource directory. No generic resource or sidecar path is inferred here. For upstream platform conventions, see [Tauri's PathResolver reference](https://docs.rs/tauri/latest/tauri/path/struct.PathResolver.html).
