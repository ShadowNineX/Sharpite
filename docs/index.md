# Quick start

Sharpite runs a web interface inside a native desktop window. Write the backend in C# and use HTML, Vite or interactive Razor for the UI. A build generates the JavaScript client and TypeScript declarations from your C# exports.

## Run the desktop demo

Start with the [build prerequisites](building.md) for your operating system. The current .NET 11 preview builds from source. In PowerShell, clone the repository and launch the HTML demo.

```powershell
git clone https://github.com/ShadowNineX/Sharpite.git
cd Sharpite
pwsh ./eng/build.ps1
dotnet run --project samples/Sharpite.Demo -- --no-tray
```

Enter your name and select **Greet**. The page calls a C# method and displays the returned string. Closing the window ends this session.

## Follow the call

The [demo service](../samples/Sharpite.Demo/backend/Program.cs) marks its greeting method for export. The generator turns the C# name into a camelCase JavaScript function.

```csharp
[JsFunction]
public static string Greet(string name) => $"Hello, {name.Trim()}!";
```

In a local HTML page, import that function from the generated module. The client returns a promise, so your UI can await the result.

```js
import { greet } from '/sharpite/bindings.js';

const message = await greet('Alex');
console.log(message); // Hello, Alex!
```

Use [service registration](development.md#register-a-service) for methods that need dependency injection. Desktop actions such as opening a file picker also need [window permissions](desktop-api.md#give-a-page-the-capabilities-it-needs).

## Choose a frontend

| Use | Run from the checkout |
| --- | --- |
| Plain HTML and JavaScript | `dotnet run --project samples/Sharpite.Demo` |
| Vite with TypeScript and hot updates | `dotnet run --project samples/Sharpite.ViteDemo` |
| Interactive Razor components | `dotnet run --project samples/Sharpite.RazorDemo` |
| [React, Vue and Svelte with Razor](razor-interop.md) | `dotnet run --project samples/Sharpite.RazorInteropDemo` |

## Choose a browser

Sharpite uses the system webview by default. Windows uses WebView2, Linux uses WebKitGTK and macOS uses WKWebView. [Bundled Chromium](chromium.md) is available on Windows and Linux x64. See [platform coverage](implementation.md#what-runs-today) for the current limits, including macOS testing.

## Start your own project

[Create a new app](development.md) with the local templates or [use the NuGet packages](nuget.md) in an existing project. Select `--frontend razor-interop` to combine Razor with JavaScript components. For the local feed, pass `--no-restore` when creating the project and run the restore command from the guide. See [testing](testing.md) for the automated checks.
