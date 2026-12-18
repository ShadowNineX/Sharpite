# Implementation notes

This snapshot predates the 0.1.1 release. For current supported behavior, see [platform support](../src/content/reference/implementation.md).

[Developer guide](../src/content/getting-started/development.md) · [Product decisions](plan.md) · [Technical design](architecture.md) · [Release checks](roadmap.md) · [Desktop review](desktop-review.md)

## What runs today

Sharpite targets .NET 11. The system backend has native adapters for Win32 and WebView2, GTK 3 and WebKitGTK 4.1, and AppKit and WKWebView. The adapters share a C ABI in `native/include/sharpite.hpp`. The host uses direct platform APIs so it can check navigation and message sources before calling .NET.

| Feature | Current coverage |
| --- | --- |
| Windows x64 | The HTML, Vite, Razor and Razor Interop demo windows pass automated WebView2 smoke tests. External HTML assets and Native AOT HTML and Vite publishes also pass. |
| Linux x64 | All four WebKitGTK demos pass in Ubuntu under WSLg. Hosted Ubuntu CI also tests external HTML assets and Native AOT HTML and Vite publishes under Xvfb. The GTK tray requires an X11 tray manager. On Wayland the app keeps normal window-close behavior. |
| macOS | The workflow compiles the adapter for Intel and Apple Silicon. Interactive testing on both remains a release check. |
| Desktop APIs | [C# and generated JS/TS controls](../src/content/desktop/desktop-api.md) include opt-in window, webview, display, dialog, clipboard, browser, notification, path and app information access. Each local window has its own grants. |
| Razor | Native AOT preview uses source-generated WebView messages and app-scoped JSON contexts. WebView 11.0.1 lacks an IPC configuration API. Retest the two accessors in `WebViewJson` on each framework update. The smoke checks cover counter rerendering and all six framework directions with JSON reflection disabled. `SHARPITE001` describes the preview. Keep upstream trim and AOT warnings visible. |
| [Chromium preview](../src/content/desktop/chromium.md) | The opt-in sandboxed CEF backend runs on Windows x64 and Linux x64. Linux uses a child window on X11 and an off-screen surface in GTK on native Wayland. System remains the default. |
| [Razor Interop](../src/content/frontend/razor-interop.md) | React, Vue and Svelte can host exported Razor components and run inside Razor. Tests exercise updates, callbacks, disposal and remounts in both directions. |
| Later releases | Android, installers and updates remain on the roadmap. |

See [desktop integration](../src/content/desktop/desktop-api.md#desktop-integration) for app identity, activation, profiles, native menus, permissions, window state, diagnostics and the platform support table. The [tooling guide](../src/content/reference/tooling.md) covers project checks and binding regeneration.

## Building and testing

From the repository root, run `pwsh ./eng/build.ps1`. This restores Bun dependencies, compiles the framework TypeScript, installs the local Vite plugin into the demo, restores .NET packages, builds the native adapter for this host and builds the solution. The ordering matters because the local plugin exports files in `dist/`.

```powershell
dotnet run --project samples/Sharpite.Demo
dotnet run --project samples/Sharpite.ViteDemo
dotnet run --project samples/Sharpite.RazorDemo
dotnet run --project samples/Sharpite.RazorInteropDemo
```

Run each command separately. The desktop demo exercises a generated C# greeting, an event sent to subscribed windows, a typed frontend request, a file picker, a notification and a replacement tray menu. Use `-- --no-tray` to disable the tray. On Windows, the host uses a temporary notification icon when there is no configured tray. For automatic verification use `-- --smoke`. Each demo exits with a nonzero code if the round trip fails.

For a two-window routing check, run `dotnet run --project samples/Sharpite.Demo -- --smoke --no-tray --two-windows`. The test changes the URL fragment, attempts a blocked navigation, visits a second page and goes Back. It then closes one window during startup and opens a preview. It broadcasts an event, sends another event to the preview and asks each window for its own count and last event.

The [desktop workflow](../../.github/workflows/desktop.yml) runs `pwsh ./eng/build.ps1 -Test -Pack -PublishTests` on Windows and Linux. Linux CI runs under D-Bus and Xvfb with software rendering. Locally, use a graphical session. For a WSLg installation with GPU errors, try `WEBKIT_DISABLE_DMABUF_RENDERER=1` and `LIBGL_ALWAYS_SOFTWARE=1`.

- Run `dotnet test --solution Sharpite.slnx --no-build` after building to exercise the xUnit v3 suites through Microsoft.Testing.Platform. They cover permissions, document lifetime, requests, events, external assets, generated C# and JS, strict TypeScript and compiler diagnostics.
- Repository projects emit XML documentation. Missing public XML comments fail the build with `CS1591`. An xUnit fixture verifies the failure and the successful documented build.
- `bun run --cwd web check` type-checks the runtime, Vite plugin, obfuscator and tests. `bun run --cwd web test` builds the web tools and runs Vitest against the obfuscator, compiled CLI, TypeBox schema and bundled bridge. The HTML demo and template intentionally use plain JavaScript so their users can skip frontend tooling.
- `-Pack` creates local NuGet and npm packages in `artifacts/packages/`. Together with `-Test` it installs the CLI and template in an isolated environment, generates all seven starters, refreshes their editor declarations and builds them against the local packages. Only the disposable test projects use local npm archives.
- The [release workflow](../../.github/workflows/publish.yml) validates a new `v` tag against `main` and passes its version to Desktop CI through `SharpiteReleaseVersion`. `Directory.Build.props` supplies the offline fallback. `eng/npm.ps1` prepares public copies of the private plugin manifests with the version and source commit. The release uses the archives tested in that run, verifies both registries and attaches the GitHub release to the existing tag. Manual runs only test a proposed version. See [publishing](../contributors/contributing.md#publish-a-version).

## App layout and bindings

Keep one app project at the root, C# in `backend/` and the UI in `frontend/`. Install the templates with `dotnet new install Sharpite.Templates` and [choose a frontend](../src/content/getting-started/development.md#choose-a-frontend). Vite-based projects pin `@sharpite/vite` in `frontend/package.json`. Only Razor Interop also needs `@sharpite/razor-interop`. Run `bun install --cwd frontend` inside the new project before the first launch.

A Debug `dotnet run` launches the package's development session. The `sharpite dev` tool calls that same path. Plain HTML edits reload the view, Vite owns frontend HMR and C# or Razor source edits rebuild and restart the app. A restart loses in-memory state. IDE debugging through the handoff needs separate verification.

```csharp
var builder = SharpiteApp.CreateBuilder(args);
builder.Services.AddSingleton<ISettings, Settings>();
builder.Expose<ISettings>()
    .MainWindow(window => window.Title("Settings"))
    .UseTray(tray => tray.Menu(menu => menu
        .Item("Preferences", app => app.MainWindow.Show())
        .Quit("Exit")));
```

`UseTray()` supplies Open and Quit and hides the main window on close when a tray is available. `Menu(...)` replaces the full menu. It may omit either or both items. Supply a way to restore or exit if you hide the window.

`[JsFunction]` exports one method. `Expose<T>()` exposes a registered service contract. Use `[JsIgnore]` or `[JsName("name")]` for exceptions. A Roslyn build tool writes C# dispatchers, JSON metadata, JavaScript and TypeScript declarations. Editor declarations go to `obj/Sharpite/types/bindings.d.ts`. An `IEvent` carries a typed notification and an `IRequest<TResult>` asks the targeted frontend for a result. See the [demo service](../../samples/Sharpite.Demo/backend/Program.cs) and [frontend](../../samples/Sharpite.Demo/frontend/main.js) for both directions.

Each generated permission name must identify a single method, event or request. If two declarations claim the same name, the build reports both locations. Use a distinct `[JsFunction("name")]` or rename the message type. The generator models inherited public properties, nullable values, conditional omissions and renamed JSON enum members. Flags enums, recursive DTOs, custom JSON converters and nonstandard number handling require a simpler boundary type.

## Origins and publishing

The webview receives one self-contained script. TypeBox validates each incoming host envelope before the bridge can resolve a call, emit an event, dispatch a request or deliver a Razor message. The TypeScript type is inferred from that schema. The document ID must match the current page. Replies must also match both the pending call ID and the method name. Payload types belong to the generated application contract.

Local pages use intercepted resources. Remote content starts without bridge access. A remote window needs `Navigate("https://example.org/")` and an exact grant such as `AllowOrigin("https://example.org", "settings.read")` for a method. The Linux System adapter disables the remote bridge. The Chromium helper verifies the sending frame on both operating systems. Grant only the names required by a site you control. The managed tests cover exact origins and document retirement. A full live cross-origin, redirect and subframe test matrix is still required before deploying remote bindings.

| Publish option | Behavior |
| --- | --- |
| Default | The frontend is embedded. The system engine is used. Deployment still needs the native adapter. |
| `-p:SharpiteAssetMode=External` | Include `frontend/` beside the application. Keep its `.sharpite-assets` manifest and matching generated bindings together. The contract check detects incompatible generated declarations. It does not authenticate modified files. |
| `-p:PublishAot=true -r win-x64` | Compile the HTML or Vite host to native code. Change the RID for a different build host. Native compilation does not protect secrets. |
| `-p:SharpiteObfuscateJavaScript=true` | During Release publish, rename local identifiers with Rolldown. The Vite starters include this build tool. For HTML, run `bun add -d rolldown` in `frontend/`. Dynamic scope can make a file ineligible. |
| `-p:SharpiteMinifyHtmlCss=true` | Apply conservative whitespace trimming to HTML and CSS during Release publish. |

Native AOT and both transforms are off by default. Local packs include only the adapters present in `artifacts/native/<rid>/`. A multi-platform distribution needs the native outputs from each supported host before packing. The generator loads Roslyn from the consuming .NET SDK because an SDK compiler binary can be specific to the machine that created the package.
