# Quick start

Sharpite runs a web interface inside a native desktop window. Write the backend in C# and use HTML, Vite or interactive Razor for the UI. A build generates the JavaScript client and TypeScript declarations from your C# exports.

Sharpite is in **development preview**. Check [platform support](../reference/implementation.md) and [security defaults](security.md) before choosing a backend or granting a page access to the desktop.

## Create your first app

Install the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) and check the [webview for your OS](development.md#desktop-requirements). Open a terminal in the folder where you keep your projects.

```sh
dotnet new install Sharpite.Templates
dotnet new sharpite -n MyApp
cd MyApp
dotnet run
```

The first command installs [Sharpite.Templates](https://www.nuget.org/packages/Sharpite.Templates) once. The next command creates a `MyApp` folder and automatically restores the [Sharpite runtime from NuGet](https://www.nuget.org/packages/Sharpite). The default HTML starter needs no JavaScript tools.

In the window, enter your name and click **Say hello**. Change the greeting in `backend/Greetings.cs`, save, and try the button again after the app restarts.

## Follow the call

The [starter](../../../../templates/content/shared/backend/Greetings.cs) uses `[JsFunction]` to export one static C# method. Sharpite generates the JavaScript function `greet` from its name.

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

Keep `[JsFunction]` for standalone functions. To group related methods or inject dependencies, [switch to a service](development.md#register-a-service) with `.Expose<IGreeter, Greeter>()` and call `greeter.greet(name)`. See [how to choose a binding style](../frontend/bindings.md#choose-between-jsfunction-and-expose).

Built-in desktop actions such as opening a file picker also need [window permissions](../desktop/desktop-api.md#give-a-page-the-capabilities-it-needs).

## Choose a frontend

For Vue with TypeScript, install Node.js 24 and Bun. From your projects folder, run

```sh
dotnet new sharpite -n Notes --frontend vue
cd Notes/frontend
bun install
bun run dev
```

Edit `src/components/GreetingForm.vue` for the UI, `src/composables/useGreeting.ts` for the call to C# and `../backend/Greetings.cs` for the response. `bun sharpite dev` starts the same session. For a terminal command that works without the `bun` prefix, [install the optional CLI](../reference/tooling.md#use-the-global-command).

For a C# UI, create an [interactive Razor app](../frontend/razor.md) from your projects folder.

```sh
dotnet new sharpite -n Counter --frontend razor
cd Counter
dotnet run
```

See [all seven starters](development.md#choose-a-frontend) for Vite, React, Svelte and [Razor Interop](../frontend/razor-interop.md). You can [name the C# and frontend folders](development.md#choose-your-folders) or [add Sharpite to an existing project](nuget.md#add-sharpite-to-an-existing-project).

## Choose a browser

Sharpite uses the system webview by default. Windows uses WebView2, Linux uses WebKitGTK and macOS uses WKWebView. On Windows and Linux x64, add `--backend chromium` when you create your project to [bundle Chromium](../desktop/chromium.md). See [platform coverage](../reference/implementation.md#what-runs-today) for the current limits, including macOS testing.

## Next steps

[Open a second window](../desktop/desktop-api.md#multiple-windows), [build a custom title bar](development.md#custom-windows), [handle typed errors](../frontend/bindings.md#handle-a-declared-error) or [publish your app](../reference/publishing.md). For setup and API questions, [ask in Discussions](https://github.com/ShadowNineX/Sharpite/discussions/new?category=q-a).
