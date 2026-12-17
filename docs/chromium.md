# Bundling Chromium

Sharpite uses the system webview by default. Choose Chromium when shipping a particular engine with your app matters more than download size. Both choices use the same .NET 11 windows, services, generated bindings and per-document permissions. System builds skip the CEF download, build and deployment.

## Run it from source

Rebuild and restage the helper whenever you update Sharpite. Older helpers lack the local viewer navigation checks. The host rejects their unversioned startup response.

Build the [normal desktop prerequisites](../README.md#run-the-demos-from-source) first. Use a graphical session on the target architecture. The first Chromium build downloads the pinned [CEF minimal distribution](https://cef-builds.spotifycdn.com/index.html), verifies its SHA-256 digest and compiles the helper and C++ wrapper. Incremental builds reuse the SDK in `artifacts/cef`.

| Target | Additional requirements | Build command |
| --- | --- | --- |
| Windows x64 | Visual Studio C++ x64 tools with CMake and Ninja | `pwsh ./eng/build-chromium.ps1` |
| Linux x64 | X11 or XWayland, CMake 3.21+, Ninja, GCC with C++20, binutils, NSS, NSPR, ALSA and GBM | `sh eng/build-chromium.sh` |

On Ubuntu 24.04 the additional packages are `cmake ninja-build binutils libnss3 libnspr4 libasound2t64 libgbm1`. Chromium needs a working Linux sandbox. Use a desktop that permits Chromium to create its sandbox namespaces. The GTK adapter still links WebKitGTK even when CEF renders the content.

```sh
pwsh ./eng/build.ps1
# Run the platform build command above, then launch a demo.
dotnet run --project samples/Sharpite.RazorInteropDemo -p:SharpiteBundleChromium=true -- --chromium
```

All four demos accept `--chromium`. The Razor Interop demo exercises [Razor with React, Vue and Svelte](razor-interop.md) through the Vite development server. To exercise published builds and development startup, run `pwsh ./eng/test-chromium.ps1` after both build steps.

## Configure an application

Select the engine before building the app. A single helper owns all the Chromium windows for this process.

```csharp
var builder = SharpiteApp.CreateBuilder(args)
    .Identity("org.example.notes", "Notes")
    .UseBackend(WebViewBackend.Chromium)
    .MainWindow(window => window.Title("Notes").Profile("notes"));

using var app = builder.Build();
app.Run();
```

Read `app.Backend` in C#. A local page granted `DesktopAccess.AppInfo` can read `(await desktop.app.getInfo()).backend`. Its generated TypeScript type is `"System" | "Chromium"`.

Include the runtime in the app project. Keeping this setting in the project also applies it to rebuilds during a development session.

```xml
<PropertyGroup>
  <SharpiteBundleChromium>true</SharpiteBundleChromium>
</PropertyGroup>
```

A checkout uses `artifacts/chromium/<rid>` by default. A NuGet consumer sets `SharpiteChromiumRoot` to an absolute path to the matching staged directory, for example `$(MSBuildProjectDirectory)/vendor/chromium/win-x64`. Keep that directory dedicated to the verified runtime. MSBuild copies its entire contents to `chromium/` beside the program on build and publish. Ship the whole folder, including executable permissions, locales, sandbox, `LICENSE.txt` and `CREDITS.html`. This remains a separate folder for single-file and Native AOT apps.

Use separate publish directories for System and Chromium. MSBuild reports `SHARPITE010` for unsupported targets or missing required files. Selecting Chromium without its runtime fails at startup. There is no implicit switch to a different engine.

## Runtime boundaries

- Sharpite launches the [CEF](https://github.com/chromiumembedded/cef) browser helper with private binary stdin/stdout pipes. The Windows bootstrap supplies sandbox information. Renderers communicate through CEF IPC. There is no remote debugging port or bundled HTTP server.
- At startup the helper verifies that the native browser window is attached to the expected parent. On X11, GTK uses the root visual for the browser surface and waits for CEF to close each child before destroying its parent. A timed-out shutdown or an unexpected helper exit returns a failing process exit code.
- Packaged resources use `https://sharpite.localhost/` and the existing managed asset store. Only the active Vite loopback origin is trusted during a Vite session. One local resource is limited to 64 MiB. A bridge packet has a 4 MiB UTF-8 limit and incoming messages retain the managed two-million-character limit.
- The Vite integration test opens a second server on a different loopback port and issues a real HTTP redirect. It verifies that the destination receives zero requests, that child frames lack a bridge and that popups stay blocked. All six Razor interactions then run in the surviving document.
- Remote HTTPS windows start without a bridge. Grant only exact origins and individual service members. The helper validates the native main frame and origin. The managed host checks the committed origin, window secret, document ID and grants. Remote pages never receive Razor or desktop bindings. Popups and nested document navigation are blocked. Live tests with third-party HTTPS sites, including redirects between granted and ungranted origins, remain a release check.
- The default browsing context is in memory. A named profile persists below the app-specific Chromium data directory. Windows with the same profile share a context. CEF allows one running helper for an app ID. Use [single-instance activation](activation.md) or distinct app IDs. Diagnostics are in `Sharpite/<app ID hash>/Chromium/browser.log` under the local application data directory.
- This preview targets Windows and Linux x64. macOS, native Wayland embedding and transparent Chromium surfaces remain open work. Use System for transparent or backdrop windows. The Windows smoke probe verifies the native Snap hit target and both icon sizes on a borderless Chromium window. Physical file drops, keyboard shortcuts and the visible shell flyout still need separate desktop checks. The HTML demo runs with Native AOT on both platforms. Razor still requires a managed publish.

## Distribution and maintenance

The tested CEF 156.0.35 bundles occupy about 435 MB on Windows and 391 MB on Linux, uncompressed. The Linux build strips debug symbols only from the staged shared library. The original verified SDK stays intact. A Windows Razor Interop demo smoke run took about 1.6 seconds from launch through six interactive checks and exit. This timing covers the whole local test, including shutdown.

Applications that ship Chromium own their engine updates. Review upstream CEF and Chromium security releases, update the version and both digests together in [CMakeLists.txt](../native/chromium/CMakeLists.txt), rebuild the two bundles in clean staging directories and rerun the desktop and Chromium suites. Verify the notices and update the application distribution before shipping. The helper and its matching CEF libraries must be upgraded together.
