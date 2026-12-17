# Build your first Sharpite app

## Install the local preview

Start with the [repository prerequisites](building.md#prerequisites). These commands build the packages, install the template for your .NET CLI and put the optional Sharpite tool under `artifacts/tools`. Run them in PowerShell from the checkout.

```powershell
pwsh ./eng/build.ps1 -Pack
$feed = (Resolve-Path ./artifacts/packages).Path
$config = (Resolve-Path ./eng/preview.config).Path
$env:NUGET_PACKAGES = Join-Path $feed "../cache-$([guid]::NewGuid().ToString('N'))"
dotnet new install "$feed/Sharpite.Templates.0.1.0.nupkg"
dotnet tool install Sharpite.Cli --version 0.1.0 --configfile $config --tool-path ./artifacts/tools
$tools = (Resolve-Path ./artifacts/tools).Path
$env:PATH = "$tools$([IO.Path]::PathSeparator)$env:PATH"
```

Create the app in its own folder. The restore below points this project at the local preview and NuGet.org. If you rebuild the preview under the same package version, use a fresh package cache to test the new binaries.

```powershell
dotnet new sharpite -n MyApp --frontend html --no-restore -o ../MyApp
Set-Location ../MyApp
Copy-Item $config ./NuGet.Config
dotnet nuget update source preview --source $feed --configfile ./NuGet.Config
dotnet restore --configfile ./NuGet.Config
dotnet run --no-restore
```

The [preview configuration](../eng/preview.config) resolves Sharpite packages only from the local feed and other dependencies from NuGet.org. Use a fresh cache when rebuilding the same version. The copied configuration contains your local path. Keep it out of shared commits.

| Starter | First edit | Setup |
| --- | --- | --- |
| `html` | Change `frontend/main.js` and save to reload. | No Node.js or Bun required by the app. |
| `vite` | Change `frontend/src/main.ts` to try hot module replacement. | Use `--frontend vite`, then `bun install --cwd frontend` before launching. Keep `frontend/vendor/sharpite-vite.tgz` under version control. |
| `react` | Edit `frontend/src/App.tsx`. | Use `--frontend react` for Vite and React Fast Refresh. |
| `vue` | Edit `frontend/src/App.vue` or `useGreeting.ts`. | Use `--frontend vue` for Vue single-file components and Vite. |
| `svelte` | Edit `frontend/src/App.svelte`. | Use `--frontend svelte` for Svelte and Vite. |
| `razor` | Edit the counter in `frontend/App.razor`. | Use `--frontend razor`. Publish a managed app. |
| `razor-interop` | Edit the Razor parent in `backend/App.razor` or a framework component in `frontend/src/`. | Use `--frontend razor-interop`, then `bun install --cwd frontend`. Keep both plugin archives in `frontend/vendor/`. |

For React, Vue and Svelte, run `bun install --cwd frontend` before the first launch. Each starter installs only the selected framework. Run `dotnet build -t:SharpiteBindings` followed by `bun run --cwd frontend check` for type checks. The Vue starter checks its TypeScript composable with `tsc` and compiles the template with Vite. Svelte and Razor Interop use the TypeScript 7.1 release candidate for native Svelte diagnostics. Other starters use stable TypeScript 7 or plain JavaScript.

## Daily development

- `dotnet run` and `sharpite dev` share the Debug session. The console reports the frontend mode, the changed source file and the next step if a rebuild fails. Edit the file again to retry. Ctrl+C stops the session.
- On Windows, the watcher starts the [SDK's Debug apphost](https://learn.microsoft.com/en-us/dotnet/core/deploying/) so tray notifications use the project's name and icon. Use `AssemblyTitle` in your project file for a friendly display name. No publish step is needed. With `UseAppHost=false` the watcher runs the DLL through `dotnet.exe` and Windows may identify it as **.NET Host**.
- The watcher restarts the C# host for `.cs`, `.razor` and project edits. Use `dotnet run --project path/to/MyApp` or `sharpite dev --project path/to/MyApp` from another directory. Use `--` before app arguments.
- `sharpite bindings` or `dotnet build -t:SharpiteBindings` refreshes editor types without a desktop window or Vite build. It works before the first Bun install in the Vite starter. The generated declaration lives at `obj/Sharpite/types/bindings.d.ts`. Change the C# source to update it.
- Both the HTML and Vite starters know where to find the declarations. Hover over `greet` in an editor with JavaScript or TypeScript support to see the C# summary and parameter documentation. Import from `/sharpite/bindings.js` in HTML or `@sharpite/bindings` in Vite.
- [Development tools](tooling.md) covers `sharpite doctor`, automatic binding refresh, `sharpite bindings --watch` and compiler diagnostics. Doctor checks SDK selection, webview prerequisites and the project frontend. See [desktop review](desktop-review.md) for runtime checks.

## Register a service

Use `Expose<TService,TImplementation>()` for one instance per connected page. Pass `ServiceLifetime.Singleton` for shared state. Only the contract's public methods are exported. Keep the existing `Expose<TService>()` overload for your own DI factories.

```csharp
using Sharpite;

using var app = SharpiteApp.CreateBuilder(args)
    .Expose<IGreeter, Greeter>()
    .Build();
app.Run();

/// <summary>Greetings available to the page.</summary>
public interface IGreeter
{
    /// <summary>Build a greeting for the supplied name.</summary>
    /// <param name="name">Name to display.</param>
    /// <returns>A personal greeting.</returns>
    string Greet(string name);
}

internal sealed class Greeter : IGreeter
{
    public string Greet(string name) => $"Hello, {name}!";
}
```

```js
import { greeter } from '/sharpite/bindings.js';
console.log(await greeter.greet('Alex'));
```

## Typed events

Define an event as a C# record implementing `IEvent`. For example, the demo emits `new Pulse("Tray")` from C#. JavaScript receives a typed payload with a `source` property.

```ts
import { events } from '@sharpite/bindings';

const stop = events.pulse.on(({ source }) => console.log(source));
const cancelNext = events.pulse.once(({ source }) => console.log('First pulse', source));
```

Call `stop()` when the component unmounts. The one-shot listener removes itself before your callback runs. Call `cancelNext()` to cancel it early.

## App icon

The green Sharpite icon is the default for new apps. To use your own icon, put a multi-size `.ico` file in the project and set `ApplicationIcon` in your `.csproj` before any explicit import of `Sharpite.targets`.

```xml
<PropertyGroup>
  <ApplicationIcon>assets/app.ico</ApplicationIcon>
</PropertyGroup>
```

Rebuild to update the Windows executable, window icons and default tray icon. On Linux and macOS, Sharpite embeds the image for the native host. A custom Windows `Win32Resource` or macOS bundle icon takes precedence. Use `builder.UseTray(tray => tray.Icon("tray.ico"))` for a separate tray icon and include that file in the output directory.

## Custom windows

See [desktop APIs](desktop-api.md) for runtime controls, window events, permissions and native dialogs.

The native frame and opaque background are defaults. Enable either option independently on the main window or a named window.

```csharp
builder.MainWindow(w => w.Title("My app").Size(1000, 700)
    .Borderless()
    .TransparentBackground());
```

Use CSS alpha on the page background so text and controls stay opaque. For a completely clear area, leave both the root and body transparent. A clickable transparent area still belongs to the window.

```html
<header class="titlebar">
  <strong>My app</strong>
  <input class="search" aria-label="Search">
  <button class="minimize" aria-label="Minimize">−</button>
  <button class="maximize" aria-label="Maximize or restore">□</button>
  <button class="close" aria-label="Close">×</button>
</header>
```

```css
html { background: transparent }
body { margin: 0; background: rgb(245 246 239 / 84%) }
.titlebar { --sharpite-region: drag; display: flex; align-items: center; user-select: none }
.search { --sharpite-region: no-drag; margin-left: auto }
.minimize { --sharpite-region: minimize }
.maximize { --sharpite-region: toggle-maximize }
.close { --sharpite-region: close }
.maximize:is(:hover, [data-sharpite-hover]) { background: #dcebe6 }
```

| `--sharpite-region` | Behavior |
| --- | --- |
| `drag` | Move the window by its title bar. Double-click to toggle maximization. |
| `no-drag` | Exclude an interactive area inside a drag region. Standard inputs, links and buttons are automatically excluded. |
| `minimize` | Minimize this window. |
| `maximize` or `toggle-maximize` | Mark the maximize button for native Snap Layouts on Windows 11. Use `toggle-maximize` for a combined maximize and restore button across platforms. |
| `restore` | Restore the window. |
| `close` | Use the same close policy as the native frame, including hide-to-tray when enabled. |

The controls apply to local borderless pages. Use native HTML buttons for keyboard access. The bridge adds `data-sharpite-borderless` to the root element so one page can hide custom controls in framed windows. The attributes `data-sharpite-drag`, `data-sharpite-no-drag` and `data-sharpite-window="close"` also work. C# can call `Minimize()`, `Maximize()`, `Restore()`, `ToggleMaximize()` or `Close()` on a window.

Windows owns the [Snap Layouts menu](https://learn.microsoft.com/en-us/windows/apps/desktop/modernize/ui/apply-snap-layout-menu). Keep one visible maximize target and style `[data-sharpite-hover]` alongside `:hover`. Windows settings and display geometry determine the available choices. Linux uses the window manager's behavior. On Linux, transparency requires a compositor. macOS page transparency remains unverified.

Sharpite includes a [default manifest](../src/Sharpite.Build/Sharpite.manifest) for Windows executables, including Native AOT. If you set `ApplicationManifest`, provide a `Win32Resource` or enable `NoWin32Manifest`, Sharpite leaves that choice in place. The maximize target uses a [layered child window](https://learn.microsoft.com/en-us/windows/win32/winmsg/using-windows#using-layered-windows). For a custom manifest, include the Windows 10 and 11 compatibility entry under `assembly`, merging it into any existing `compatibility` section.

```xml
<compatibility xmlns="urn:schemas-microsoft-com:compatibility.v1">
  <application>
    <supportedOS Id="{8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a}" />
  </application>
</compatibility>
```

Rebuild and launch the published `.exe` directly to verify hover. Running the DLL with `dotnet` uses the host's own manifest.

Run the [demo](../samples/Sharpite.Demo/frontend/styles.css) from the repository root with `dotnet run --project samples/Sharpite.Demo -- --borderless --transparent --no-tray`.
