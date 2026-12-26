# Sharpite desktop adapters

The Linux and macOS system webviews use one Rust crate. The existing managed host loads `libsharpite_native.so` or `libsharpite_native.dylib` from its runtime package. An application installed from NuGet does not need Cargo, libclang or the system headers.

## Source builds

Use stable Rust 1.93 or later and the [desktop prerequisites](../../docs/contributors/building.md). From the repository root, `pwsh ./eng/build.ps1 -Test` builds the adapter, runs Rust tests and exercises the managed host. For a smaller build, run these commands on the target operating system.

```sh
sh native/rust/build.sh artifacts/local-adapter
sh native/rust/test.sh unit
```

On Linux the build uses pkg-config and bindgen with the installed GTK 3, X11 and WebKitGTK 4.1 development headers. The generated system declarations live only under the Cargo target directory. The GTK adapter can host the system engine or supply a native window and Wayland drawing surface to the optional Chromium process. The [Wayland test](../../eng/test-wayland.sh) runs the native input and painting fixture with a compositor and no X display.

On macOS the crate uses objc2 and links the system frameworks. To build the other architecture, install its Rust standard library and pass `aarch64-apple-darwin` or `x86_64-apple-darwin` as the second build argument. Run `sh native/rust/test.sh desktop` in a graphical session for the main-thread AppKit checks. Cross-compilation alone cannot qualify either architecture.

## Interface and ownership

[abi.rs](src/abi.rs) defines the common callback signatures, event and command values, layouts and limits. [file.rs](src/file.rs) owns the Unix file descriptor checks. Keep ABI 19 compatible with existing packages and the managed imports. New exports need tests for each applicable operating system. Enable `native-probes` only for the test executable.

The UI thread owns windows and platform registries. A host callback can synchronously close a window. Release registry borrows before calling the host and verify a window is still present before using it again. Asset streams own their context until the last read finishes. The host can cancel an active read. The GTK and WKWebView handlers verify the current document before routing page messages.

The managed Windows host stays in C#. The native Windows helpers and optional Chromium process have separate build entry points during the migration. The existing Linux and macOS `build.sh` paths delegate to this crate.
