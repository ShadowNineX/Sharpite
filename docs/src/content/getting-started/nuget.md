# NuGet packages

## Create an app

The quickest way to start is to install [Sharpite.Templates](https://www.nuget.org/packages/Sharpite.Templates) once with the .NET 11 SDK. The template creates your project and restores the packages it needs.

```sh
dotnet new install Sharpite.Templates
dotnet new sharpite -n MyApp
cd MyApp
dotnet run
```

Choose from [seven frontends](development.md#choose-a-frontend). The default HTML app runs without Bun, Node.js or the optional Sharpite CLI.

To use `sharpite dev`, `sharpite doctor` and `sharpite bindings` directly, [install the CLI](../reference/tooling.md#use-the-global-command) separately with `dotnet tool install --global Sharpite.Cli`. Run `sharpite --version` to verify it.

## Add Sharpite to an existing project

From a .NET 11 executable project, add the runtime. It includes the native adapters, build targets and binding generator.

```sh
dotnet package add Sharpite
```

For a minimal app, create `frontend/index.html` with `<h1>Hello from Sharpite</h1>` and use this entry point in `Program.cs`.

```csharp
using Sharpite;

using var app = SharpiteApp.CreateBuilder(args).Build();
app.Run();
```

Run `dotnet run` to open the window. To add interactive Razor components, also run `dotnet package add Sharpite.Razor` and follow the [Razor guide](../frontend/razor.md#how-the-component-mounts) for the SDK, host and component setup. Keep the two package versions in sync. The templates already include these references for Razor and Razor Interop.

## Package reference

| Package on NuGet.org | When to use it |
| --- | --- |
| [Sharpite](https://www.nuget.org/packages/Sharpite) | The runtime used by every Sharpite app. |
| [Sharpite.Razor](https://www.nuget.org/packages/Sharpite.Razor) | Interactive Razor components and [Razor Interop](../frontend/razor-interop.md). |
| [Sharpite.Templates](https://www.nuget.org/packages/Sharpite.Templates) | Install once to enable `dotnet new sharpite`. |
| [Sharpite.Cli](https://www.nuget.org/packages/Sharpite.Cli) | [Optional tools](../reference/tooling.md) for diagnostics, dev sessions and binding generation. |
| [Sharpite.Chromium.win-x64](https://www.nuget.org/packages/Sharpite.Chromium.win-x64) | [Prebuilt Chromium](../desktop/chromium.md) for Windows x64. |
| [Sharpite.Chromium.linux-x64](https://www.nuget.org/packages/Sharpite.Chromium.linux-x64) | Prebuilt Chromium for Linux x64. |

## Update the templates

Stop running development sessions before updating the CLI. On Windows, an open `sharpite dev` process can lock the installed tool. From a terminal, run

```sh
dotnet new install Sharpite.Templates@SHARPITE_VERSION
dotnet new sharpite --help
```

Check for `--backend-dir` and `--frontend-dir`. If you installed the global command, also run `dotnet tool update --global Sharpite.Cli --version SHARPITE_VERSION`. The template update applies to new projects. It leaves existing files untouched.

## Upgrade an existing app

1. In your project file, update `Sharpite` and any `Sharpite.Razor` or `Sharpite.Chromium.*` references to the same version as the templates above. Keep the platform conditions on the [Chromium packages](../desktop/chromium.md#add-chromium-to-an-existing-app). Run `dotnet restore`.
2. In Vite apps, set `@sharpite/vite` in `devDependencies` to that exact version. For Razor Interop, also update `@sharpite/razor-interop` in `dependencies`. Replace any old `file:` references to Sharpite archives. Add or update the [two Bun scripts](../reference/tooling.md#work-from-the-frontend) and run `bun install --cwd frontend`.
3. Run `dotnet build`. For Vite apps, run `bun run --cwd frontend check` and commit the updated lockfile. Once the build works, you can remove obsolete Sharpite archives from `frontend/vendor/`.
4. Run `dotnet run`. If you want the new Windows publishing defaults in an older project, [update your Release settings](../reference/publishing.md#windows-desktop-executables).

For the full change list, see the [release notes](https://github.com/ShadowNineX/Sharpite/releases).

## Package an app

Use `dotnet publish -c Release` to build for your desktop. The [publishing guide](../reference/publishing.md) covers self-contained apps, platform targets, Native AOT and external assets.
