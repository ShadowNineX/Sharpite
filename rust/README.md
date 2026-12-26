# Sharpite desktop adapters

The three system webview adapters share a [Rust workspace](Cargo.toml). The managed host loads `sharpite_native.dll`, `libsharpite_native.so` or `libsharpite_native.dylib` from its runtime package. Applications installed from NuGet need no Rust tools or development headers.

## Source builds

Use stable Rust 1.93 or later and the [desktop prerequisites](../docs/contributors/building.md). From the repository root, `pwsh ./eng/build.ps1 -Test` builds the adapter, runs Rust tests and exercises the managed host. For a smaller Linux or macOS build, run these commands on the target operating system.

```sh
sh rust/build.sh artifacts/local-adapter
sh rust/test.sh unit
```

On Linux the build uses pkg-config and bindgen with the installed GTK 3, X11 and WebKitGTK 4.1 development headers. The generated system declarations live only under the Cargo target directory. The GTK adapter can host the system engine or supply a native window and Wayland drawing surface to the optional Chromium process. The [Wayland test](../eng/test-wayland.sh) runs the native input and painting fixture with a compositor and no X display.

On macOS the crate uses objc2 and links the system frameworks. To build the other architecture, install its Rust standard library and pass `aarch64-apple-darwin` or `x86_64-apple-darwin` as the second build argument. Run `sh rust/test.sh desktop` in a graphical session for the main-thread AppKit checks. Cross-compilation alone cannot qualify either architecture.

## Interface and ownership

[abi.rs](src/abi.rs) defines the common callback signatures, event and command values, layouts and limits. [file.rs](src/file.rs) owns the Unix file descriptor checks. Keep ABI 19 compatible with existing packages and the managed imports. New exports need tests for each applicable operating system. Enable `native-probes` only for the test executable.

The UI thread owns windows and platform registries. A host callback can synchronously close a window. Release registry borrows before calling the host and verify a window is still present before using it again. Asset streams own their context until the last read finishes. The host can cancel an active read. The GTK and WKWebView handlers verify the current document before routing page messages.

## Windows and Chromium

The Windows C# host owns HWNDs, menus, the message pump and desktop policy. After `dotnet restore Sharpite.slnx`, use `pwsh ./rust/build.ps1 -BuildTests` for WebView2, WinUI, the updater, MSI actions and native probes. The binding crate provides COM interfaces. The build links the pinned NuGet SDK’s static loader and takes its target browser version from the same package. WinUI projections come from the restored Windows App SDK metadata. Use `rustup target add i686-pc-windows-msvc` before an x86 build or `aarch64-pc-windows-msvc` for ARM64.

For distribution, `eng/pack.ps1 -RequireAllRuntimes` inspects both packaged copies of the CLI. Each must contain the three MSI checker DLLs with the expected PE architectures. The negative tests in [test-msi-resources.ps1](../eng/test-msi-resources.ps1) mutate copies in memory.

The [optional browser](chromium/Cargo.toml) has a separate lockfile so a system build avoids Chromium dependencies. Use [the packaging script](../eng/build-chromium.ps1) on an x64 Windows or Linux host. It checks the archive digest before extracting the CEF 156.0.35 SDK, and uses its bootstrap on Windows. The Rust bindings were generated from CEF 156.0.31 with the default CEF API selector (999999). The build checks both the stable 15600 hash and the actual generated layout hash for each target. The helper selects the bindings’ layout on the first CEF call, verifies the active API version, platform hash and exact runtime commit before initialization, and exits on a mismatch. The crate's `dox` feature disables its automatic runtime download. Keep sandboxing enabled and run [the Chromium suite](../eng/test-chromium.ps1) when changing this helper.

When updating CEF, compare `include/cef_api_versions.h` from the exact bindings SDK to the staged SDK before changing the pins in [build.rs](chromium/build.rs). The [156.0.31 minimal archive](https://cef-builds.spotifycdn.com/cef_binary_156.0.31%2Bge603d97%2Bchromium-156.0.8078.100_windows64_minimal.tar.bz2) has SHA-256 `c691636862b5f6bab05e76d77bd1b57799659552a25a5bc8b7eaa365de6e63fd`. Its header lists both Windows and Linux platform hashes. The corresponding hashes match 156.0.35 for these two specific builds. The [CEF versioning rules](https://github.com/chromiumembedded/cef/blob/master/docs/api_versioning.md) give no general compatibility guarantee for the default experimental selector.
