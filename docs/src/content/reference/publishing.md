# Publish your app

From the project directory, create a Release build for your desktop.

```sh
dotnet publish -c Release -o ../publish
```

Use a fresh output folder when switching publish settings. Old DLLs can remain from a previous build. Distribute the contents of the folder and test on a machine with the [required webview](../getting-started/development.md#desktop-requirements). Framework-dependent apps need the .NET 11 runtime.

## Windows desktop executables

New Windows starters keep the Debug console for development. Release uses `WinExe` so launching the app opens only its desktop window. The System backend publishes a single EXE by default with embedded frontend assets. Use `-p:PublishSingleFile=false` for a folder build. Chromium still needs its separate browser files.

For an existing Windows app, use these settings in your project file. Keep `<OutputType>Exe</OutputType>` in the main property group for Debug.

```xml
<PropertyGroup Condition="'$(Configuration)' == 'Release' and '$(OS)' == 'Windows_NT'">
  <OutputType>WinExe</OutputType>
  <PublishSingleFile>true</PublishSingleFile>
  <IncludeNativeLibrariesForSelfExtract>true</IncludeNativeLibrariesForSelfExtract>
  <DebugType>embedded</DebugType>
</PropertyGroup>
```

`IncludeNativeLibrariesForSelfExtract` puts `sharpite_native.dll` inside the EXE. The [.NET host extracts native libraries](https://learn.microsoft.com/dotnet/core/deploying/single-file/overview#native-libraries) at launch. `DebugType` embeds debug symbols. The Razor starters also disable static web asset output for single-file builds because Sharpite serves their embedded assets.

## Choose a target

For a self-contained Windows x64 app, include the .NET runtime in the output.

```sh
dotnet publish -c Release -r win-x64 --self-contained true -o ../publish/win-x64
```

Use `linux-x64`, `osx-x64` or `osx-arm64` for other supported targets. Use a separate output directory for each platform and backend. For [bundled Chromium](../desktop/chromium.md), keep the complete `chromium/` folder next to the executable, including licenses and executable permissions.

## Native AOT

For HTML or Vite apps, install the [native compiler prerequisites](https://learn.microsoft.com/dotnet/core/deploying/native-aot/) on your target platform and opt in during publish.

```sh
dotnet publish -c Release -r win-x64 -p:PublishAot=true
```

Native AOT is off by default. Interactive Razor and Razor Interop require a managed build. If you see `SHARPITE001`, remove `PublishAot` from your project or publish command.

## Frontend assets

Pass these optional properties to `dotnet publish -c Release`. You can combine them.

| Publish option | Behavior |
| --- | --- |
| `-p:SharpiteAssetMode=External` | Include `frontend/` beside the application. Keep its `.sharpite-assets` manifest and matching generated bindings together. The contract check detects incompatible generated declarations. It does not authenticate modified files. |
| `-p:SharpiteObfuscateJavaScript=true` | During Release publish, rename local identifiers. Vite starters include the required tool. For HTML, run `bun add -d rolldown` in `frontend/`. Dynamic scope can make a file ineligible. |
| `-p:SharpiteMinifyHtmlCss=true` | Apply conservative whitespace trimming to HTML and CSS during Release publish. |

These options are off by default. Neither native compilation nor JavaScript obfuscation protects secrets. Keep credentials out of distributed application files.
