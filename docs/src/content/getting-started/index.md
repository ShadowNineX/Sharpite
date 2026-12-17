# Quick start

Sharpite runs a web interface inside a native desktop window. Write the backend in C# and use HTML, Vite or interactive Razor for the UI. A build generates the JavaScript client and TypeScript declarations from your C# exports.

## Create your first app

Install the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) and check the [webview for your OS](development.md#desktop-requirements). Open a terminal in the folder where you keep your projects.

```sh
dotnet new install Sharpite.Templates
dotnet new sharpite -n MyApp
cd MyApp
dotnet run
```

The first command installs the [templates from NuGet.org](https://www.nuget.org/packages/Sharpite.Templates). You only need it once. The next command creates a `MyApp` folder and restores its packages automatically. The default HTML starter needs no JavaScript tools.

In the window, enter your name and click **Say hello**. Change the greeting in `backend/Greetings.cs`, save, and try the button again after the app restarts.

## Follow the call

The [starter service](../../../../templates/content/shared/backend/Greetings.cs) exports a C# method. Sharpite generates the JavaScript function `greet` from its name.

```csharp
[JsFunction]
public static string Greet(string name) => $"Hello, {name}!";
```

The [button handler](../../../../templates/content/html/frontend/main.js) imports the generated function. You can call it from an HTML module and await the result.

```js
import { greet } from '/sharpite/bindings.js';

const message = await greet('Alex');
console.log(message); // Hello, Alex!
```

Use [service registration](development.md#register-a-service) for methods that need dependency injection. Desktop actions such as opening a file picker also need [window permissions](../desktop/desktop-api.md#give-a-page-the-capabilities-it-needs).

## Choose a frontend

For a C# UI, create an interactive Razor app from your projects folder.

```sh
dotnet new sharpite -n Counter --frontend razor
cd Counter
dotnet run
```

See [all seven starters](development.md#choose-a-frontend) for Vite, React, Vue, Svelte and [Razor Interop](../frontend/razor-interop.md). If you already have a project, [add Sharpite with NuGet](nuget.md#add-sharpite-to-an-existing-project).

## Choose a browser

Sharpite uses the system webview by default. Windows uses WebView2, Linux uses WebKitGTK and macOS uses WKWebView. On Windows and Linux x64, add `--backend chromium` when you create your project to [bundle Chromium](../desktop/chromium.md). See [platform coverage](../reference/implementation.md#what-runs-today) for the current limits, including macOS testing.

## Next steps

[Ask the page for a value from C#](../frontend/bindings.md#make-a-round-trip), [build a custom title bar](development.md#custom-windows) or [publish your app](../reference/publishing.md). For setup and API questions, [ask in Discussions](https://github.com/ShadowNineX/Sharpite/discussions/new?category=q-a).
