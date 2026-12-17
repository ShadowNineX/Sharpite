# Build and test Sharpite

Start here to work on the framework or run the samples. For an app built from the local NuGet feed, follow [Create an app](development.md).

## Prerequisites

Install the .NET 11 SDK selected by [global.json](../global.json), PowerShell 7.3 or later, Node.js 24 and Bun 1.4.5. Run the scripts from the checkout root. The default System backend uses the browser supplied by the platform.

| Platform | Requirements |
| --- | --- |
| Windows x64 | Visual Studio C++ x64 build tools, Windows SDK and WebView2 Evergreen |
| Ubuntu x64 | `build-essential pkg-config libgtk-3-dev libwebkit2gtk-4.1-dev` and a graphical session |
| macOS | Xcode command line tools. CI compiles Intel and Apple Silicon adapters. Interactive qualification is pending. |

For the optional CEF build, see [Bundle Chromium](chromium.md). A managed System app built from the HTML or Razor template doesn't need the frontend tools once the packages are built.

## Run a sample

```powershell
pwsh ./eng/build.ps1
dotnet run --project samples/Sharpite.Demo -- --no-tray
```

With a tray, closing the main window can hide it. Choose **Exit demo** from the tray to quit. Run one of the following projects at a time.

| Project | What to try |
| --- | --- |
| [Sharpite.Demo](../samples/Sharpite.Demo) | Call C# from HTML, send a typed event and ask JavaScript for selected text. |
| [Sharpite.ViteDemo](../samples/Sharpite.ViteDemo) | Edit the TypeScript frontend while the development server runs. |
| [Sharpite.RazorDemo](../samples/Sharpite.RazorDemo) | Click an interactive Razor counter. |
| [Sharpite.RazorInteropDemo](../samples/Sharpite.RazorInteropDemo) | Mount React, Vue and Svelte inside Razor and Razor inside each framework. |

To try a [custom title bar](development.md#custom-windows) and a translucent background on Windows or Linux, run the HTML app with the System backend.

```powershell
dotnet run --project samples/Sharpite.Demo -- --borderless --transparent --no-tray
```

## Verify a build

```powershell
pwsh ./eng/build.ps1 -Test -Pack -PublishTests
```

This runs the TypeScript checks, Vitest, xUnit v3, the desktop apps, the CLI and the local package consumers. It also publishes managed Razor, external HTML assets and Native AOT HTML and Vite apps. The smoke tests open real windows and close them automatically. For a virtual Linux display, run the script under `dbus-run-session -- xvfb-run -a` with `GDK_BACKEND=x11`. Use a disposable session for clipboard checks.

After building Chromium, run `pwsh ./eng/test-chromium.ps1`. It checks the runtime files, native attachment, four published samples, Native AOT HTML, multi-window routing, navigation permissions and Razor Interop under Vite. Read the [desktop test matrix](testing.md) before treating a passing build as platform qualification.

## Work on the docs

The [Astro project](../docs/package.json) lives in `docs/`. The Markdown files are also readable on GitHub. From the repository root, run these commands to preview changes.

```powershell
bun install --cwd docs --frozen-lockfile
bun run --cwd docs dev
```

Use `bun run --cwd docs build` for the static output in `docs/dist/`. The [Pages workflow](../.github/workflows/pages.yml) builds with `SHARPITE_DOCS_BASE=/Sharpite`, checks each local link and search target, and publishes [the documentation](https://shadowninex.github.io/Sharpite/) from public `main`. Pull requests run the build and link checks only.
