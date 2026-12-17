# <img src="https://raw.githubusercontent.com/ShadowNineX/Sharpite/main/src/Sharpite.Build/sharpite.png" width="40" alt=""> Sharpite

[![Desktop CI](https://github.com/ShadowNineX/Sharpite/actions/workflows/desktop.yml/badge.svg)](https://github.com/ShadowNineX/Sharpite/actions/workflows/desktop.yml)
[![License MIT](https://img.shields.io/badge/license-MIT-148468)](https://github.com/ShadowNineX/Sharpite/blob/main/LICENSE)

Build desktop apps with **C# and the web** in one .NET 11 project. Use HTML, Vite or interactive Razor. Sharpite generates JavaScript clients and TypeScript declarations from your C# methods.

[Documentation](https://shadowninex.github.io/Sharpite/) · [Templates](https://shadowninex.github.io/Sharpite/nuget/) · [Desktop APIs](https://shadowninex.github.io/Sharpite/desktop-api/) · [Examples](https://github.com/ShadowNineX/Sharpite/tree/main/samples)

```csharp
using Sharpite;

using var app = SharpiteApp.CreateBuilder(args)
    .MainWindow(window => window.Title("Notes").Size(960, 640))
    .Build();

app.Run();
```

- **Native windows.** Use the system webview by default or [bundle Chromium](https://shadowninex.github.io/Sharpite/chromium/) on Windows and Linux x64.
- **Typed communication.** Call C# from JavaScript, request values from the page and subscribe to events. Grant each window just the desktop access it needs.
- **Razor Interop.** Mount [React, Vue or Svelte in Razor](https://shadowninex.github.io/Sharpite/razor-interop/) and Razor components inside each framework.

## Create your first app

Install the .NET 11 SDK and make sure your [desktop webview](https://shadowninex.github.io/Sharpite/development/) is available. Install the templates once from NuGet.org.

```sh
dotnet new install Sharpite.Templates
dotnet new sharpite -n MyApp
cd MyApp
dotnet run
```

The default HTML app needs only .NET and the system webview. For a different frontend, add `--frontend react`, `vue`, `svelte`, `vite`, `razor` or `razor-interop` to the creation command. Vite-based apps also need Node.js 24 and Bun. Run `bun install --cwd frontend` inside the new project before the first launch.

In a Vite-based app, run `bun run dev` or `bun sharpite dev` from `frontend/`. These scripts work without a global CLI.

To ship [prebuilt Chromium](https://shadowninex.github.io/Sharpite/chromium/) on Windows or Linux x64, use `dotnet new sharpite -n MyApp --backend chromium`. NuGet restores the matching browser for your platform.

## Install the `sharpite` command

The templates provide `dotnet new sharpite`. To run `sharpite` directly in your terminal, install the CLI once for your user account.

```sh
dotnet tool install --global Sharpite.Cli
sharpite --version
```

Run `sharpite doctor` and `sharpite dev` from your app folder or any subfolder, including `frontend/`. If your terminal can't find the command, [check your PATH](https://shadowninex.github.io/Sharpite/tooling/#command-not-found).

## Run the demos from source

Sharpite is in development preview. Install the [build prerequisites](https://github.com/ShadowNineX/Sharpite/blob/main/docs/contributors/building.md) and run these commands from the checkout.

```powershell
pwsh ./eng/build.ps1
dotnet run --project samples/Sharpite.Demo -- --no-tray
```

Try `Sharpite.ViteDemo`, `Sharpite.RazorDemo` or `Sharpite.RazorInteropDemo` in the same folder.

Windows and Linux x64 run the desktop test suite. macOS adapters are compile-tested. See [platform support](https://shadowninex.github.io/Sharpite/implementation/) for details.

## Contributing

[Contribute](https://github.com/ShadowNineX/Sharpite/blob/main/CONTRIBUTING.md) · [Ask a question](https://github.com/ShadowNineX/Sharpite/discussions/new?category=q-a) · [Report a bug](https://github.com/ShadowNineX/Sharpite/issues/new?template=bug.yml) · [Security](https://github.com/ShadowNineX/Sharpite/blob/main/SECURITY.md)

## License

[MIT](https://github.com/ShadowNineX/Sharpite/blob/main/LICENSE) · [Third-party notices](https://github.com/ShadowNineX/Sharpite/blob/main/THIRD-PARTY-NOTICES.md)
