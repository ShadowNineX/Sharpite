# Sharpite

Build a desktop app in one .NET 11 project with a C# backend and a plain HTML, Vite or interactive Razor frontend. Sharpite defaults to the system webview, offers [bundled Chromium](docs/chromium.md) on Windows and Linux x64, and generates JavaScript clients and TypeScript declarations from C#.

**Development preview.** The packages are built locally. See the [implementation status](docs/implementation.md) for verified platforms and limits, and the [plan](docs/plan.md) for the release goals.

## Run the demos from source

Install the .NET 11 SDK, Bun 1.4.5, Node.js 24 and PowerShell 7. On Windows x64, install Visual Studio C++ build tools with a Windows SDK and the WebView2 Evergreen runtime. On Ubuntu x64, install `build-essential pkg-config libgtk-3-dev libwebkit2gtk-4.1-dev`. On macOS, install the Xcode command line tools.

```powershell
pwsh ./eng/build.ps1
dotnet run --project samples/Sharpite.Demo
dotnet run --project samples/Sharpite.ViteDemo
dotnet run --project samples/Sharpite.RazorDemo
dotnet run --project samples/Sharpite.MixedDemo
```

The [mixed demo](docs/mixed.md) mounts React, Vue and Svelte components inside Razor and Razor components inside each framework. The [Chromium guide](docs/chromium.md) explains how to run any demo with the bundled engine.

Run one demo at a time. The HTML demo can stay in the tray when closed. Use **Exit demo** or launch with `-- --no-tray` to quit on close. A packaged HTML or Razor app does not need Bun or Node.js for its normal build or launch.

Try a [custom title bar and translucent background](docs/development.md#custom-windows) on Windows or Linux.

```powershell
dotnet run --project samples/Sharpite.Demo -- --borderless --transparent --no-tray
```

## Use desktop APIs

The [desktop API guide](docs/desktop-api.md) covers window controls, state events, displays, webview zoom and history, native dialogs, clipboard text, standard paths, notifications and opening links. C# can use these APIs directly. Grant each local page the features it needs.

```csharp
builder.MainWindow(w => w.Title("Editor").MinSize(560, 400).Center()
    .AllowDesktop(DesktopAccess.Window | DesktopAccess.Dialogs));
```

```js
import { desktop } from "/sharpite/bindings.js";

const folder = await desktop.dialogs.pickFolder();
if (folder !== null) await desktop.window.setTitle(folder);
```

## Start a project

The [development guide](docs/development.md) walks through installing the local preview, creating an app, refreshing editor bindings and customizing windows. After installing the template, choose `html`, `vite` or `razor`. From the checkout, use the local preview feed for the first restore.

```powershell
$feed = (Resolve-Path ./artifacts/packages).Path
dotnet new sharpite -n MyApp --frontend html -o ../MyApp
Set-Location ../MyApp
dotnet restore --source $feed --source https://api.nuget.org/v3/index.json
dotnet run --no-restore
```

`sharpite dev` starts the same Debug workflow. Run `sharpite bindings` to refresh IntelliSense without opening a window. The Vite starter includes its matching plugin. Run `bun install --cwd frontend` once for that starter.

## Expose a C# method

```csharp
using Sharpite;

var builder = SharpiteApp.CreateBuilder(args)
    .MainWindow(window => window.Title("Greeter").Size(900, 600));

using var app = builder.Build();
app.Run();

internal static class Greetings
{
    [JsFunction]
    public static string Greet(string name) => $"Hello, {name}!";
}
```

Call it from a module in `frontend/`.

```js
import { greet } from '/sharpite/bindings.js';
document.querySelector('output').textContent = await greet('Alex');
```

For Vite, import from `@sharpite/bindings`. Use `builder.Expose<IMyService, MyService>()` to register and expose a service in one call. For an existing registration, use `builder.Expose<IMyService>()`. The [desktop example](samples/Sharpite.Demo/backend/Program.cs) also demonstrates events, frontend requests, dialogs and a custom tray menu.

## Check the build

```powershell
pwsh ./eng/build.ps1 -Test -Pack
```

The test pass includes xUnit v3, TypeScript checks and self-closing native windows. Linux needs a graphical session or Xvfb with D-Bus. Local packages go to `artifacts/packages/` and contain only the native adapters built in `artifacts/native/`. Native AOT, external assets and JavaScript obfuscation are opt-in publish choices. Read the [build and packaging notes](docs/implementation.md) before distributing an app.
