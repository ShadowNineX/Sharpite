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

## Create an Android app

The Android starter is available from a local package build. Set up the .NET 11 Android workload, a compatible Android SDK and Java SDK, and an Android emulator or device. [Build the local packages](https://github.com/ShadowNineX/Sharpite/blob/main/docs/contributors/testing.md#android-package-qualification) · [Install .NET for Android](https://learn.microsoft.com/en-us/dotnet/android/getting-started/installation/net-android) · [Install Android build dependencies](https://learn.microsoft.com/en-us/dotnet/android/getting-started/installation/dependencies).

Install the templates package from that build. Choose an application ID unique to your app.

```sh
dotnet new install /path/to/packages/Sharpite.Templates.SHARPITE_VERSION.nupkg
dotnet new sharpite-android -n MyApp --application-id com.example.myapp
cd MyApp
dotnet build -t:Run "-p:RestoreAdditionalProjectSources=/path/to/packages"
```

With several devices connected, pass `-p:Device=<serial>` to target the serial shown by `adb devices`. Edit the HTML in `frontend/` and register C# services in `backend/MainActivity.cs`. The app targets Android API 24 and later. Its build embeds the frontend and generates the JavaScript client for the greeting service.

An existing .NET 11 Android project can use the same setup. Reference matching versions of `Sharpite.Android` for `SharpiteActivity` and `Sharpite` for the asset and binding targets. Derive your launcher activity from `SharpiteActivity` and expose services in `ConfigureSharpite`. [Mobile clipboard](../frontend/bindings.md#mobile-clipboard) · [Android haptics](../frontend/bindings.md#android-haptic-feedback) · [Android deep links](../frontend/bindings.md#android-deep-links).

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
| `Sharpite.WebHost` | Optional [localhost assets](../reference/localhost.md) or an [authenticated browser server](../reference/server.md). Use a matching build from the candidate feed until published. |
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

Check for `--backend-dir` and `--frontend-dir`. The template update applies to new projects. It leaves existing files untouched.

If you installed the global CLI, update it to a specific release with:

```sh
dotnet tool update --global Sharpite.Cli --version SHARPITE_VERSION
sharpite --version
```

Omit `--version` to update to the latest stable version from your configured package sources. To select a preview, provide its full version with `--version`. `dotnet tool list --global` shows the installed package version. An unavailable version reports an error; check your package sources and version before trying again. The tool update command does not downgrade an installed version.

## Upgrade an existing app

1. In your project file, update `Sharpite` and any `Sharpite.Razor` or `Sharpite.Chromium.*` references to the same version as the templates above. Keep the platform conditions on the [Chromium packages](../desktop/chromium.md#add-chromium-to-an-existing-app). Run `dotnet restore`.
2. In Vite apps, set `@sharpite/vite` in `devDependencies` to that exact version. For Razor Interop, also update `@sharpite/razor-interop` in `dependencies`. Replace any old `file:` references to Sharpite archives. Add or update the [two Bun scripts](../reference/tooling.md#work-from-the-frontend) and run `bun install --cwd frontend`.
3. Run `dotnet build`. For Vite apps, run `bun run --cwd frontend check` and commit the updated lockfile. Once the build works, you can remove obsolete Sharpite archives from `frontend/vendor/`.
4. Run `dotnet run`. If you want the new Windows publishing defaults in an older project, [update your Release settings](../reference/publishing.md#windows-desktop-executables).

For the full change list, see the [release notes](https://github.com/ShadowNineX/Sharpite/releases).

## Package an app

Use `dotnet publish -c Release` to build for your desktop. The [publishing guide](../reference/publishing.md) covers self-contained apps, platform targets, Native AOT and external assets.

From an Android starter project, publish an ARM64 Android App Bundle with the same local package source used to build the app.

```sh
dotnet publish -c Release -r android-arm64 -p:AndroidPackageFormats=aab "-p:RestoreAdditionalProjectSources=/path/to/packages"
```

By default the Android workload uses its local debug certificate. Configure your app's upload key before submitting the bundle to Google Play. [Android signing build properties](https://learn.microsoft.com/en-us/dotnet/android/building-apps/build-properties#androidkeystore).
