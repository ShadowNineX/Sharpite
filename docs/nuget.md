# NuGet packages

Sharpite is a development preview. The instructions below use local packages. No NuGet.org release is required.

| Package | Consumer |
| --- | --- |
| `Sharpite` | Reference in each app for the .NET 11 host, platform adapter, build targets and binding generator. |
| `Sharpite.Razor` | Reference alongside Sharpite for interactive Razor or Razor Interop. |
| `Sharpite.Cli` | Install as a .NET tool for `sharpite dev`, `sharpite bindings` and `sharpite doctor`. |
| `Sharpite.Templates` | Install with `dotnet new install` for the C# project templates. |

## Create a local feed

Start from the [build prerequisites](building.md). Use a clean checkout and run the following from the repository root.

```powershell
pwsh ./eng/build.ps1 -Test -Pack
$feed = (Resolve-Path ./artifacts/packages).Path
$config = (Resolve-Path ./eng/preview.config).Path
$env:NUGET_PACKAGES = Join-Path $feed "../cache-$([guid]::NewGuid().ToString('N'))"
dotnet new install "$feed/Sharpite.Templates.0.1.0.nupkg"
dotnet new sharpite --help
```

The version above is the current default. Keep all four package versions in sync. A local build includes only native adapters present under `artifacts/native/`. The [desktop workflow](../.github/workflows/desktop.yml) assembles the distribution packages with all four native runtime identifiers.

## Create an app

Choose one frontend. HTML is the default. Vite, React, Vue, Svelte and Razor Interop apps require Bun to install frontend dependencies. Razor and Razor Interop apps require managed publishing.

```powershell
dotnet new sharpite -n MyApp --frontend razor-interop --no-restore -o ../MyApp
Set-Location ../MyApp
Copy-Item $config ./NuGet.Config
dotnet nuget update source preview --source $feed --configfile ./NuGet.Config
dotnet restore --configfile ./NuGet.Config
bun install --cwd frontend
dotnet run --no-restore
```

The [preview config](../eng/preview.config) pins the Sharpite package names to your local feed. Keep the generated machine-specific configuration local. Use a new cache if you rebuild the same version.

The project keeps C# in `backend/` and UI assets in `frontend/`. Keep the plugin archives under `frontend/vendor/` in version control for all Vite-based projects. The [development guide](development.md) covers the other starters and the optional CLI.

## Package an app

Use `dotnet publish -c Release` for your installed platform. For a specific target add `-r win-x64`, `-r linux-x64`, `-r osx-x64` or `-r osx-arm64` and verify the corresponding native library exists in the package. macOS adapters are compile-tested. Test the app on its target desktop before distribution.

The default package uses System. [Chromium](chromium.md) needs a separately staged runtime, its notices and an explicit project setting. Keep its files next to the executable. Opt into [Native AOT and frontend transformations](implementation.md) only after testing the ordinary publish.

## Release checks

Build from a clean revision, inspect all four package manifests, confirm the repository commit and license, and install the exact package versions into a clean cache. Test each starter against the packaged build. Use a new version for each release to avoid stale NuGet caches. The workflow produces downloadable candidate packages and has no publishing credentials or push step.
