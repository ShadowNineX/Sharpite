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

Run `dotnet run` to open the window. To add interactive Razor components, also run `dotnet package add Sharpite.Razor` and follow the [Razor starter](../../../../templates/content/razor) for the Razor SDK, host and component setup. Keep the two package versions in sync. The templates already include these references for Razor and Razor Interop.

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

If `dotnet new sharpite --help` does not list `--backend`, install the current template package again with `dotnet new install Sharpite.Templates`. Updating templates affects new projects. To upgrade an existing app, update its Sharpite package references together.

## Package an app

Use `dotnet publish -c Release` to build for your desktop. The [publishing guide](../reference/publishing.md) covers self-contained apps, platform targets, Native AOT and external assets.
