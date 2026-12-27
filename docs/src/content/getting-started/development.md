# Build your first Sharpite app

## Create an app

With the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) installed, run these commands from your projects folder. Skip the first line if you've already installed the templates.

```sh
dotnet new install Sharpite.Templates
dotnet new sharpite -n MyApp
cd MyApp
dotnet run
```

The template restores Sharpite from NuGet.org. Click **Say hello** to call C# from the page. Edit `frontend/index.html` to see the window reload, or change `Greet` in `backend/Greetings.cs` to restart the C# host. Press Ctrl+C in the terminal to stop.

## Desktop requirements

The NuGet package includes the native adapter for each desktop. The default System backend uses your platform's webview.

| Desktop | What you need |
| --- | --- |
| Windows x64 or ARM64 | [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/), usually already installed. |
| Linux x64 or ARM64 | GTK 3, WebKitGTK 4.1 and a graphical session. On Ubuntu 24.04 the runtime packages are `libgtk-3-0t64` and `libwebkit2gtk-4.1-0`. |
| macOS Intel or Apple Silicon | The built-in WKWebView. Interactive testing is in progress. |

For ARM64, build from source or use a package containing the matching native adapter. See [platform support](../reference/implementation.md#what-runs-today) for the available backends.

## Choose a frontend

Use `--frontend` when you create the project. HTML and Razor work with just .NET and the system webview. For the other starters, install [Node.js 24](https://nodejs.org/) and [Bun](https://bun.sh/) first.

| Starter | Creation command | First edit |
| --- | --- | --- |
| HTML | `dotnet new sharpite -n MyApp` | `frontend/main.js` |
| [Razor](../frontend/razor.md) | `dotnet new sharpite -n MyApp --frontend razor` | `frontend/App.razor` |
| Vite | `dotnet new sharpite -n MyApp --frontend vite` | `frontend/src/main.ts` |
| React | `dotnet new sharpite -n MyApp --frontend react` | `frontend/src/App.tsx` |
| Vue | `dotnet new sharpite -n MyApp --frontend vue` | `frontend/src/components/GreetingForm.vue` |
| Svelte | `dotnet new sharpite -n MyApp --frontend svelte` | `frontend/src/App.svelte` |
| [Razor Interop](../frontend/razor-interop.md) | `dotnet new sharpite -n MyApp --frontend razor-interop` | `backend/App.razor` |

For example, after installing the templates, create a React app and start its Vite development server together with C#.

```sh
dotnet new sharpite -n Notes --frontend react
cd Notes
bun install --cwd frontend
dotnet run
```

Use the same Bun step for Vite, Vue, Svelte and Razor Interop. Bun installs [@sharpite/vite](https://www.npmjs.com/package/@sharpite/vite) from npm. Only Razor Interop also needs [@sharpite/razor-interop](https://www.npmjs.com/package/@sharpite/razor-interop). Commit `frontend/bun.lock`, then use `dotnet run` for each session.

For older projects, [upgrade the app packages and scripts](nuget.md#upgrade-an-existing-app) before using the project-local commands.

If you prefer working in `frontend/`, run `bun install` there once. Start the same desktop session with `bun run dev` or `bun sharpite dev`. Use `bun sharpite bindings` followed by `bun run check` to check frontend types. These commands work without a global CLI.

The Vite-based starters keep their entry module in `frontend/src/` and load styles from `src/styles/app.css`. React and Vue put shared components in `src/components/`, Svelte uses `src/lib/components/`, and Razor Interop keeps its framework integrations in `src/interop/`.

For all Vite-based starters, `tsconfig.app.json` checks browser code and `tsconfig.node.json` checks `vite.config.ts` and related build tooling. The Vue starter's `bun run check` uses `vue-tsc` to check `.vue` files as well as TypeScript. It pins TypeScript 6.0.3 for the JavaScript compiler API that `vue-tsc` uses. [Vue type-checking guide](https://vuejs.org/guide/typescript/overview.html) · [Vue Language Tools compiler compatibility](https://github.com/vuejs/language-tools/issues/6156).

Svelte and Razor Interop use `svelte-check` for browser code. It reports its TypeScript 7 support as experimental.

To type `sharpite dev` directly in your terminal, install the CLI once with `dotnet tool install --global Sharpite.Cli`. Check the installation with `sharpite --version`. If the command isn't recognized, [check the tools directory on your PATH](../reference/tooling.md#command-not-found).

## Choose your folders

The starters use `backend/` and `frontend/` by default. To put C# in `src/` and Vue with TypeScript in `web/`, run

```sh
dotnet new sharpite -n MyApp --frontend vue --backend-dir src --frontend-dir web
cd MyApp/web
bun install
bun sharpite dev
```

For an existing app, move the C# files anywhere under the project root. The SDK includes them automatically. If you rename the frontend folder, update this property in the `.csproj` and restart development.

```xml
<PropertyGroup>
  <SharpiteFrontendDirectory>web</SharpiteFrontendDirectory>
</PropertyGroup>
```

Keep the project file at the root. Use your chosen folder wherever this guide says `frontend/`. You can also [choose where the generated client goes](../reference/tooling.md#export-bindings-to-a-directory).

## Create a team starter

Start with an installed Sharpite template. Use a distinct project name as a placeholder so `dotnet new` can replace it in project files, namespaces and asset names.

```sh
dotnet new sharpite -n MyTeamStarter --frontend html --no-restore
```

Customize the generated backend and frontend. Keep the project's Sharpite package versions and build properties, and remove any machine-specific settings, credentials or build output. In `MyTeamStarter/.template.config/template.json`, add your team's template identity and short name.

```json
{
  "$schema": "https://json.schemastore.org/template",
  "author": "My Team",
  "identity": "Example.Team.SharpiteStarter",
  "name": "Team Sharpite Starter",
  "description": "Creates the team's Sharpite desktop app.",
  "shortName": "team-sharpite",
  "sourceName": "MyTeamStarter",
  "classifications": ["Desktop", "Sharpite"],
  "tags": { "language": "C#", "type": "project" }
}
```

From the folder containing `MyTeamStarter`, install the local template. Preview the generated files, then create and build a test app in a separate folder.

```sh
dotnet new install ./MyTeamStarter
dotnet new team-sharpite -n SupportDesk --dry-run
dotnet new team-sharpite -n SupportDesk -o SupportDesk
dotnet build SupportDesk
```

Use the [.NET template packaging guide](https://learn.microsoft.com/en-us/dotnet/core/tutorials/cli-templates-create-template-pack) when you want to share a versioned template package with your team.

## Pick a browser

Sharpite uses the system webview unless you select another backend. For a [prebuilt Chromium browser](../desktop/chromium.md) on Windows or Linux x64, combine the two options when creating the project.

```sh
dotnet new sharpite -n Dashboard --frontend react --backend chromium
cd Dashboard
bun install --cwd frontend
dotnet run
```

## Daily development

- `dotnet run` starts the Debug session. The [optional CLI](../reference/tooling.md) offers the same session through `sharpite dev`. The console reports the frontend mode, the changed source file and the next step if a rebuild fails. Edit the file again to retry. Ctrl+C stops the session.
- [Windows Release builds](../reference/publishing.md#windows-desktop-executables) open a GUI window without a console. If you enabled [the system tray](../desktop/desktop-api.md#window-lifetime), closing the main window can leave the process running. Use **Quit** in the default tray menu to exit.
- On Windows, set `AssemblyTitle` in the project file to change the name on tray notifications. Leave `UseAppHost` enabled so Windows can identify the app during development.
- The watcher restarts the C# host for `.cs`, `.razor` and project edits. Use `dotnet run --project path/to/MyApp` or `sharpite dev --project path/to/MyApp` from another directory. Use `--` before app arguments.
- `sharpite bindings` or `dotnet build -t:SharpiteBindings` refreshes editor types without a desktop window or Vite build. It works before the first Bun install in the Vite starter. The generated declaration lives at `obj/Sharpite/types/bindings.d.ts`. Change the C# source to update it.
- Both the HTML and Vite starters know where to find the declarations. Hover over `greet` in an editor with JavaScript or TypeScript support to see the C# summary and parameter documentation. Import from `/sharpite/bindings.js` in HTML or `@sharpite/bindings` in Vite.
- [Development tools](../reference/tooling.md) covers `sharpite doctor`, automatic binding refresh, `sharpite bindings --watch` and compiler diagnostics. Doctor checks SDK selection, webview prerequisites and the project frontend.

## Configure the app host

`SharpiteBuilder` implements `IHostApplicationBuilder`. Its `Services`, `Configuration`, `Logging`, `Environment` and `Metrics` properties share the application's host. The host reads `appsettings.json` and environment-specific settings from the app's output directory, even when you launch it from another folder. Ensure those files are included in your app output when you need them.

Register dependencies fluently with `ConfigureServices`, or add them directly to `builder.Services`. Registration alone does not expose a service to a page. Use `Expose<T>()` separately when the page needs its generated contract.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Sharpite;

var builder = SharpiteApp.CreateBuilder(args)
    .ConfigureServices(services => services.AddSingleton<MyService>());
using var app = builder.Build();
app.Run();
```

The host starts registered hosted services when the primary desktop app runs and stops them when its event loop exits. Dispose the app after `Run` returns to release the service provider. Building and disposing an app without running it does not start hosted services. The arguments supplied to `CreateBuilder` are reserved for app activation and are not implicitly added to host configuration.

## Register a service

Use a service to group related methods or inject dependencies through a constructor. For a standalone helper, the starter's `[JsFunction]` is enough. [Compare the two approaches](../frontend/bindings.md#choose-between-jsfunction-and-expose).

In the HTML starter, `.Expose<IGreeter, Greeter>()` registers `Greeter` with dependency injection and exposes the public instance methods of `IGreeter`. The first type defines the page API. The second supplies the implementation.

Replace `backend/Program.cs` in `MyApp`. Change the namespace in both C# files if your project has a different name.

```csharp
using MyApp;
using Sharpite;

using var app = SharpiteApp.CreateBuilder(args)
    .Expose<IGreeter, Greeter>()
    .Build();
app.Run();
```

Replace the contents of `backend/Greetings.cs` so the starter's standalone `[JsFunction]` export goes away. The interface methods need no export attributes.

```csharp
namespace MyApp;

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

In `frontend/main.js`, change the import from `greet` to `greeter` and call `greeter.greet` in the same button handler. Sharpite drops the leading `I` from `IGreeter` and uses camel case for both names.

```js
import { greeter } from '/sharpite/bindings.js';

const name = /** @type {HTMLInputElement} */ (document.querySelector('#name'));
const result = /** @type {HTMLParagraphElement} */ (document.querySelector('#result'));
document.querySelector('#greet')?.addEventListener('click', async () => {
  result.textContent = await greeter.greet(name.value);
});
```

Run `dotnet run` and click **Say hello**. The greeting should still appear. In Vite apps, import `greeter` from `@sharpite/bindings`.

### Choose the service lifetime

By default, each connected page gets its own service instance. Reloading the page creates a new scope. To share one instance across windows, use `.Expose<IGreeter, Greeter>(ServiceLifetime.Singleton)` and import `Microsoft.Extensions.DependencyInjection`.

If you already register the service, use the one-type overload to expose the existing registration. For example, replace the builder setup in `Program.cs` with the following code.

```csharp
using Microsoft.Extensions.DependencyInjection;
using MyApp;
using Sharpite;

var builder = SharpiteApp.CreateBuilder(args);
builder.Services.AddSingleton<IGreeter, Greeter>();
using var app = builder.Expose<IGreeter>().Build();
app.Run();
```

## Typed events

Define an event in `backend/Pulse.cs`. When C# calls `await app.BroadcastAsync(new Pulse("Tray"))`, subscribed pages receive a typed payload with a `source` property.

```csharp
using Sharpite;

namespace MyApp;

/// <summary>Identifies where the notification came from.</summary>
/// <param name="Source">The component that sent the event.</param>
public sealed record Pulse(string Source) : IEvent;
```

```ts
import { events } from '@sharpite/bindings';

const stop = events.pulse.on(({ source }) => console.log(source));
const cancelNext = events.pulse.once(({ source }) => console.log('First pulse', source));
```

Call `stop()` when the component unmounts. The one-shot listener removes itself before your callback runs. Call `cancelNext()` to cancel it early. See [a complete round trip](../frontend/bindings.md#make-a-round-trip) for a working example with both directions.

## App icon

To replace the default Sharpite icon, add a multi-size `.ico` file to your project and set `ApplicationIcon` in your `.csproj`.

```xml
<PropertyGroup>
  <ApplicationIcon>assets/app.ico</ApplicationIcon>
</PropertyGroup>
```

Rebuild to update the Windows executable, window icons and default tray icon. On Linux and macOS, Sharpite embeds the image for the native host. A custom Windows `Win32Resource` or macOS bundle icon takes precedence. Use `builder.UseTray(tray => tray.Icon("tray.ico"))` for a separate tray icon and include that file in the output directory.

## Custom windows

The native title bar follows the desktop theme by default. Choose `w.TitleBarTheme(TitleBarTheme.Light)` or `w.TitleBarTheme(TitleBarTheme.Dark)` to [override it for one window](../desktop/desktop-api.md#native-title-bar-colors).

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

The default Windows manifest enables Snap Layouts. If your app supplies a custom manifest, include the Windows 10 and 11 compatibility entry under `assembly`, merging it into any existing `compatibility` section.

```xml
<compatibility xmlns="urn:schemas-microsoft-com:compatibility.v1">
  <application>
    <supportedOS Id="{8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a}" />
  </application>
</compatibility>
```

Rebuild and launch the published `.exe` directly to verify hover. Running the DLL with `dotnet` uses the host's own manifest.
