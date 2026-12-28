# ![Sharpite logo](https://raw.githubusercontent.com/ShadowNineX/Sharpite/main/docs/public/favicon.png) Sharpite

[![Desktop CI](https://github.com/ShadowNineX/Sharpite/actions/workflows/desktop.yml/badge.svg)](https://github.com/ShadowNineX/Sharpite/actions/workflows/desktop.yml)
[![License MIT](https://img.shields.io/badge/license-MIT-148468)](https://github.com/ShadowNineX/Sharpite/blob/main/LICENSE)

Build desktop apps with **C# and the web** in one .NET 11 project. Use HTML, Vite or interactive Razor. Sharpite generates typed clients from your C# methods.

[Quick start](https://shadowninex.github.io/Sharpite/) · [NuGet](https://www.nuget.org/packages/Sharpite) · [Desktop APIs](https://shadowninex.github.io/Sharpite/desktop-api/) · [Security](https://shadowninex.github.io/Sharpite/security/) · [Examples](https://github.com/ShadowNineX/Sharpite/tree/main/samples) · [Releases](https://github.com/ShadowNineX/Sharpite/releases)

![Sharpite Demo on Windows showing a C# greeting, a value read back from the page and a received event](https://raw.githubusercontent.com/ShadowNineX/Sharpite/main/docs/public/images/sharpite-demo.png)

[Sharpite.Demo](https://github.com/ShadowNineX/Sharpite/tree/main/samples/Sharpite.Demo) running on Windows with a custom HTML title bar. [Run it from source](#run-the-demos-from-source).

## Create your first app

Install the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) and check your [desktop webview](https://shadowninex.github.io/Sharpite/development/#desktop-requirements). Plain HTML and interactive Razor need no Node.js or Bun.

```sh
dotnet new install Sharpite.Templates
dotnet new sharpite -n MyApp
cd MyApp
dotnet run
```

Click **Say hello** to call `Greet` in `backend/Greetings.cs`. Configure the window in `backend/Program.cs`.

```csharp
using Sharpite;

using var app = SharpiteApp.CreateBuilder(args)
    .MainWindow(window => window.Title("Notes").Size(960, 640))
    .Build();

app.Run();
```

### Vue, React and Svelte

For Vue with TypeScript, install Node.js 24 and Bun. From your projects folder, run

```sh
dotnet new sharpite -n Notes --frontend vue
cd Notes/frontend
bun install
bun run dev
```

Replace `vue` with `react`, `svelte` or `vite`. Use `razor` for [interactive C# components](https://shadowninex.github.io/Sharpite/razor/), or `razor-interop` to [mount components in both directions](https://shadowninex.github.io/Sharpite/razor-interop/). The Vite starters include `bun sharpite dev`, `bun sharpite doctor` and `bun sharpite bindings`.

## Install the `sharpite` command

The templates provide `dotnet new sharpite`. To run `sharpite` directly in your terminal, install the CLI once for your user account.

```sh
dotnet tool install --global Sharpite.Cli
sharpite --version
```

Run `sharpite doctor` and `sharpite dev` from your app folder or any subfolder, including `frontend/`. If your terminal can't find the command, [check your PATH](https://shadowninex.github.io/Sharpite/tooling/#command-not-found).

## Sharpite, Wails and Tauri

| | Sharpite | [Wails v3](https://v3.wails.io/) | [Tauri v2](https://v2.tauri.app/concept/architecture/) |
| --- | --- | --- | --- |
| Native application code | C# on .NET 11 | Go | Rust |
| Desktop rendering | System webview or [prebuilt Chromium](https://shadowninex.github.io/Sharpite/chromium/) | System webview | [System webview](https://v2.tauri.app/reference/webview-versions/) |
| Calling native code | [Generated JS and TypeScript clients](https://shadowninex.github.io/Sharpite/bindings/) | [Generated bindings for Go services](https://v3.wails.io/reference/overview/) | [Rust commands via `invoke`](https://v2.tauri.app/develop/calling-rust/) |

See the [feature parity matrix](docs/ai/feature-parity.md) for the comparison baseline and outstanding platform checks.

## Status and known limits

Sharpite is in **development preview**. APIs can change between releases.

- Windows and Linux x64 run the desktop suite with both System and Chromium. Linux supports [native Wayland](https://shadowninex.github.io/Sharpite/chromium/#native-wayland) and X11. Bundled Chromium targets Windows and Linux x64. The macOS Intel and Apple Silicon jobs run [live WKWebView and package checks](docs/ai/desktop-evidence.md#installed-packages-at-c60c63b).
- Transparent windows require the System backend. [Check platform support](https://shadowninex.github.io/Sharpite/implementation/) before choosing a backend.
- Razor and Razor Interop use managed builds by default. Sharpite 0.1.6 adds an opt-in [Native AOT preview](https://shadowninex.github.io/Sharpite/publishing/#interactive-razor-preview) for the System backend on Windows and Linux x64.
- Local pages can call exported C# services. Built-in desktop APIs require per-window grants. [Review permissions and navigation](https://shadowninex.github.io/Sharpite/security/) before loading remote content.

## Run the demos from source

Install the [build prerequisites](https://github.com/ShadowNineX/Sharpite/blob/main/docs/contributors/building.md) and run these commands from the checkout to open the demo pictured above.

```powershell
pwsh ./eng/build.ps1
dotnet run --project samples/Sharpite.Demo -- --borderless --no-tray
```

Try `Sharpite.ViteDemo`, `Sharpite.RazorDemo` or `Sharpite.RazorInteropDemo` in the same folder.

## Contributing

[Contribute](https://github.com/ShadowNineX/Sharpite/blob/main/CONTRIBUTING.md) · [Ask a question](https://github.com/ShadowNineX/Sharpite/discussions/new?category=q-a) · [Report a bug](https://github.com/ShadowNineX/Sharpite/issues/new?template=bug.yml) · [Security](https://github.com/ShadowNineX/Sharpite/blob/main/SECURITY.md)

## License

[MIT](https://github.com/ShadowNineX/Sharpite/blob/main/LICENSE) · [Third-party notices](https://github.com/ShadowNineX/Sharpite/blob/main/THIRD-PARTY-NOTICES.md)
