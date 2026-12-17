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

## Run the demos from source

Sharpite is in development preview. Install the [build prerequisites](https://shadowninex.github.io/Sharpite/building/) and run these commands from the checkout.

```powershell
pwsh ./eng/build.ps1
dotnet run --project samples/Sharpite.Demo -- --no-tray
```

Try `Sharpite.ViteDemo`, `Sharpite.RazorDemo` or `Sharpite.RazorInteropDemo` in the same folder. To start your own project, [install the local templates](https://shadowninex.github.io/Sharpite/development/).

Windows and Linux x64 run the desktop test suite. macOS adapters are compile-tested. See the [test matrix](https://shadowninex.github.io/Sharpite/testing/) for platform limits.

## Contributing

[Contribute](https://shadowninex.github.io/Sharpite/contributing/) · [Get help](https://github.com/ShadowNineX/Sharpite/blob/main/SUPPORT.md) · [Report a bug](https://github.com/ShadowNineX/Sharpite/issues/new/choose) · [Security](https://github.com/ShadowNineX/Sharpite/blob/main/SECURITY.md)

## License

[MIT](https://github.com/ShadowNineX/Sharpite/blob/main/LICENSE) · [Third-party notices](https://github.com/ShadowNineX/Sharpite/blob/main/THIRD-PARTY-NOTICES.md)
