# Sharpite Chromium

Create a .NET 11 desktop app with a prebuilt Chromium runtime on Windows or Linux x64.

```sh
dotnet new install Sharpite.Templates
dotnet new sharpite -n MyApp --backend chromium
cd MyApp
dotnet run
```

The template selects the runtime for your platform. You can also use `--frontend react`, `vue`, `svelte`, `vite`, `razor` or `razor-interop`. Vite-based projects need Node.js 24 and Bun. Run `bun install --cwd frontend` before their first launch.

For existing projects, match the version of Sharpite and [configure the browser](https://shadowninex.github.io/Sharpite/chromium/). Distribute the complete `chromium/` folder with your app, including the license and third-party credits.
