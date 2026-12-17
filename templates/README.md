# Sharpite desktop templates

Start with the .NET 11 SDK and a [supported desktop webview](https://shadowninex.github.io/Sharpite/building/). Follow the [local preview setup](https://shadowninex.github.io/Sharpite/development/) to build the packages and configure source mapping. From the checkout, install the matching template archive.

```sh
dotnet new install ./artifacts/packages/Sharpite.Templates.0.1.0.nupkg
dotnet new sharpite -n MyApp --no-restore -o ../MyApp
```

Choose a frontend when creating the project. Run `dotnet new sharpite --help` for all options.

| Option | Starter | First edit |
| --- | --- | --- |
| `--frontend html` (default) | HTML and JavaScript calling C# | `frontend/index.html` |
| `--frontend vite` | Vite with typed C# bindings | `frontend/src/main.ts` |
| `--frontend react` | React with Vite and TypeScript | `frontend/src/App.tsx` |
| `--frontend vue` | Vue with Vite and TypeScript | `frontend/src/App.vue` |
| `--frontend svelte` | Svelte with Vite and TypeScript | `frontend/src/App.svelte` |
| `--frontend razor` | Interactive Razor components | `frontend/App.razor` |
| `--frontend razor-interop` | React, Vue and Svelte in Razor and Razor in each framework | `backend/App.razor` and `frontend/src/main.ts` |

For Vite, React, Vue, Svelte and Razor Interop apps, install Node.js 24 and Bun. Run `bun install --cwd frontend` once before `dotnet run`. Keep the matching Sharpite archives in `frontend/vendor/` under source control. Use `dotnet build -t:SharpiteBindings` to refresh editor types.

Use the [local NuGet guide](https://shadowninex.github.io/Sharpite/nuget/) to restore and run the generated app.
