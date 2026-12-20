# Sharpite app templates

Start with the .NET 11 SDK and a [supported desktop webview](https://shadowninex.github.io/Sharpite/development/). Install the templates once from NuGet.org, then create and run an HTML app.

```sh
dotnet new install Sharpite.Templates
dotnet new sharpite -n MyApp
cd MyApp
dotnet run
```

For another frontend, use a command such as `dotnet new sharpite -n MyApp --frontend react` instead of the second line. Run `dotnet new sharpite --help` for all options.

| Option | Starter | First edit |
| --- | --- | --- |
| `--frontend html` (default) | HTML and JavaScript calling C# | `frontend/index.html` |
| `--frontend vite` | Vite with typed C# bindings | `frontend/src/main.ts` |
| `--frontend react` | React with Vite and TypeScript | `frontend/src/App.tsx` |
| `--frontend vue` | Vue with Vite and TypeScript | `frontend/src/App.vue` |
| `--frontend svelte` | Svelte with Vite and TypeScript | `frontend/src/App.svelte` |
| `--frontend razor` | Interactive Razor components | `frontend/App.razor` |
| `--frontend razor-interop` | React, Vue and Svelte in Razor and Razor in each framework | `backend/App.razor` and `frontend/src/main.ts` |

For Vite, React, Vue, Svelte and Razor Interop apps, install Node.js 24 and Bun. Run `bun install --cwd frontend` once before `dotnet run`. Bun installs the Sharpite plugins from npm. Commit `frontend/bun.lock` to keep installs reproducible. Use `dotnet build -t:SharpiteBindings` to refresh editor types.

From `frontend/`, run `bun run dev` or `bun sharpite dev` to start both C# and Vite. Try `bun sharpite doctor` to check the project. These commands work without a global Sharpite installation.

Sharpite uses your system webview by default. On Windows and Linux x64, add `--backend chromium` to any starter to bundle a prebuilt browser. For example, run `dotnet new sharpite -n MyApp --backend chromium`.

Choose your own folders with `dotnet new sharpite -n MyApp --frontend vue --backend-dir src --frontend-dir web`. Run `dotnet tool install --global Sharpite.Cli` once to use `sharpite dev` directly. Use `sharpite bindings -o web/src/generated --typescript` from the project root to export a TypeScript client.

See the [development guide](https://shadowninex.github.io/Sharpite/development/) for live reload, C# services and typed events.

With a local Android package build and the .NET 11 Android workload, run `dotnet new sharpite-android -n MyApp --application-id com.example.myapp` to create an Android app with embedded HTML and generated C# bindings. Follow the [Android setup guide](https://shadowninex.github.io/Sharpite/nuget/#create-an-android-app) for package restore and device setup.
