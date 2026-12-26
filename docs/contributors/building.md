# Build and test Sharpite

Start here to work on the framework or run the samples. To build your own app, start with the [NuGet templates](../src/content/getting-started/development.md).

## Prerequisites

Install the .NET 11 SDK selected by [global.json](../../global.json), PowerShell 7.3 or later, Node.js 24 and Bun 1.4.5. Run the scripts from the checkout root. The default System backend uses the browser supplied by the platform.

| Platform | Requirements |
| --- | --- |
| Windows x64 | Rust with the MSVC x64 target, Visual Studio x64 build tools, a Windows SDK and WebView2 Evergreen |
| Windows ARM64 | ARM64 .NET and PowerShell, Rust with the MSVC ARM64 target, Visual Studio ARM64 build tools, the Windows 11 SDK, and WebView2 Evergreen. |
| Ubuntu x64 and ARM64 | Rust and Cargo, `build-essential pkg-config libclang-dev libgtk-3-dev libwebkit2gtk-4.1-dev libx11-dev libxtst-dev` and a graphical session. |
| macOS | Rust and Cargo with Xcode command line tools. CI builds Intel and Apple Silicon adapters. See the [runtime qualification workflow](testing.md#platform-qualification) for interactive tests. |

Sharpite builds all three desktop system webviews from [one Rust workspace](../../rust/README.md). Use stable Rust 1.93 or later for source builds. Apps using NuGet consume a compiled library and need no Rust tools.

For the optional browser build, see [Compile the Chromium helper](#compile-the-chromium-helper). A managed System app built from the HTML or Razor template doesn't need the frontend tools once the packages are built.

Release packing requires x64 and ARM64 adapters for all three desktop operating systems, plus Windows x86. `eng/pack.ps1 -RequireAllRuntimes` checks the Windows PE and Linux ELF architectures inside the package. Run `pwsh ./eng/test-packages.ps1 -SmokeSystem` in a graphical session to launch a starter from the local candidate feed and verify the host architecture and both permission outcomes. The earlier `-SmokeWindowsSystem` spelling remains available. On Linux, run `dbus-run-session -- bash eng/test-wayland.sh --system-only` after `eng/build.ps1 -PublishTests` to exercise WebKitGTK under headless Weston without downloading Chromium.

Restore the locked WebView2 and Windows App SDK packages before compiling the Windows helpers. The Rust build links the WebView2 static loader and generates WinUI bindings from the restored metadata. At runtime the modern tray menu requires Windows App Runtime 2. Sharpite falls back to the classic menu when that runtime is unavailable and uses the classic menu on Windows 10.

On an x64 Windows build host with the Visual Studio ARM64 cross compiler and SDK libraries installed, run `rustup target add aarch64-pc-windows-msvc`, `dotnet restore src/Sharpite/Sharpite.csproj` and `pwsh ./rust/build.ps1 -Architecture arm64` to stage the adapter under `artifacts/native/win-arm64`. Use a native Windows ARM64 host for desktop smoke tests. [Visual Studio on Arm](https://learn.microsoft.com/visualstudio/install/visual-studio-on-arm-devices).

## Run a sample

```powershell
pwsh ./eng/build.ps1
dotnet run --project samples/Sharpite.Demo -- --no-tray
```

With a tray, closing the main window can hide it. Choose **Exit demo** from the tray to quit. Run one of the following projects at a time.

| Project | What to try |
| --- | --- |
| [Sharpite.Demo](../../samples/Sharpite.Demo) | Call C# from HTML, send a typed event and ask JavaScript for selected text. |
| [Sharpite.ViteDemo](../../samples/Sharpite.ViteDemo) | Edit the TypeScript frontend while the development server runs. |
| [Sharpite.RazorDemo](../../samples/Sharpite.RazorDemo) | Click an interactive Razor counter. |
| [Sharpite.RazorInteropDemo](../../samples/Sharpite.RazorInteropDemo) | Mount React, Vue and Svelte inside Razor and Razor inside each framework. |

To try a [custom title bar](../src/content/getting-started/development.md#custom-windows) and a translucent background on Windows or Linux, run the HTML app with the System backend.

```powershell
dotnet run --project samples/Sharpite.Demo -- --borderless --transparent --no-tray
```

## Compile the Chromium helper

Rebuild and restage the helper whenever you update Sharpite. The host checks the helper protocol on startup. Version 2 requires local viewer navigation checks and a close acknowledgement for each browser on both platforms.

Build the [normal desktop prerequisites](../../README.md#run-the-demos-from-source) first. Use a graphical session on the target architecture. The first Chromium build downloads the pinned [CEF minimal distribution](https://cef-builds.spotifycdn.com/index.html), verifies its SHA-256 digest and compiles the Rust helper against CEF’s versioned C API. Incremental builds reuse the verified archive in `artifacts/cef`. Install CMake for the bindings’ build dependencies. Append `-Test` to run the Rust tests against the extracted SDK.

| Target | Additional requirements | Build command |
| --- | --- | --- |
| Windows x64 | Rust with Visual Studio x64 linker and SDK | `pwsh ./eng/build-chromium.ps1` |
| Linux x64 | Wayland or X11, Rust, GCC and binutils, NSS, NSPR, ALSA and GBM | `sh eng/build-chromium.sh` |

On Ubuntu 24.04 the additional packages are `cmake binutils libnss3 libnspr4 libasound2t64 libgbm1`. Chromium needs a working Linux sandbox. Use a desktop that permits Chromium to create its sandbox namespaces. The GTK adapter still links WebKitGTK even when CEF renders the content.

```sh
pwsh ./eng/build.ps1
# Run the platform build command above, then launch a demo.
dotnet run --project samples/Sharpite.RazorInteropDemo -p:SharpiteBundleChromium=true -- --chromium
```

All four demos accept `--chromium`. The Razor Interop demo exercises [Razor with React, Vue and Svelte](../src/content/frontend/razor-interop.md) through the Vite development server. To exercise published builds and development startup, run `pwsh ./eng/test-chromium.ps1` after both build steps.

Applications that ship Chromium own their engine updates. Review upstream CEF and Chromium security releases, update the version and both digests together in [the build script](../../eng/build-chromium.ps1), rebuild the two bundles in clean staging directories and rerun the desktop and Chromium suites. Verify the notices and update the application distribution before shipping. The helper and its matching CEF libraries must be upgraded together.

To package the runtime for the current host, run `dotnet pack src/Sharpite.Chromium/Sharpite.Chromium.csproj -c Release -o artifacts/packages`. Once both browser packages and the four managed packages are available, `pwsh ./eng/test-packages.ps1 -RequireChromium` checks the combined feed.

## Verify a build

```powershell
pwsh ./eng/build.ps1 -Test -Pack -PublishTests
```

This runs the TypeScript checks, Vitest, xUnit v3, the desktop apps, the CLI and the local package consumers. It also publishes managed Razor, external HTML assets and Native AOT versions of the HTML, Vite, Razor and Razor Interop demos. The smoke tests open real windows and close them automatically. For a virtual Linux display, run the script under `dbus-run-session -- xvfb-run -a` with `GDK_BACKEND=x11`. Use a disposable session for clipboard checks.

After building Chromium, run `pwsh ./eng/test-chromium.ps1`. It checks the runtime files, native attachment, four published samples, Native AOT HTML, multi-window routing, navigation permissions and Razor Interop under Vite. Read the [desktop test matrix](testing.md) before treating a passing build as platform qualification.

## Work on the docs

The [Astro project](../package.json) lives in `docs/`. Edit app guides under `docs/src/content/`. The contributor guides and internal notes stay out of public navigation and search. From the repository root, run these commands to preview changes.

```powershell
bun install --cwd docs --frozen-lockfile
bun run --cwd docs dev
```

Use `bun run --cwd docs build` for the static output in `docs/dist/`. The [Pages workflow](../../.github/workflows/pages.yml) builds with `SHARPITE_DOCS_BASE=/Sharpite`, checks each local link and search target, and publishes [the documentation](https://shadowninex.github.io/Sharpite/) from public `main`. Pull requests run the build and link checks only.
