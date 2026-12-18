# Bundle Chromium

Sharpite uses your system webview by default. Choose Chromium when you want to ship the same browser engine on Windows and Linux x64. NuGet supplies a prebuilt browser and helper. You don't need a C++ toolchain or a separate browser download.

## Create a Chromium app

With the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) installed, run these commands from your projects folder.

```sh
dotnet new install Sharpite.Templates
dotnet new sharpite -n MyApp --backend chromium
cd MyApp
dotnet run
```

The first restore downloads about 194 MB on Windows or 162 MB on Linux. Only the matching browser package is restored. The project selects the target platform again when you publish with a runtime identifier. System apps skip both packages.

You can combine `--backend chromium` with [any frontend](../getting-started/development.md#choose-a-frontend). For example, `dotnet new sharpite -n Counter --frontend razor --backend chromium` creates an interactive Razor app.

## Add Chromium to an existing app

Use matching versions of Sharpite and the browser package. From your project directory, run the command for your target.

| Target | Install |
| --- | --- |
| Windows x64 | `dotnet package add Sharpite.Chromium.win-x64` |
| Linux x64 | `dotnet package add Sharpite.Chromium.linux-x64` |

For a shared Windows and Linux project, use these conditional references in your `.csproj`. Add the property group before the item group.

```xml
<PropertyGroup>
  <SharpiteBundleChromium>true</SharpiteBundleChromium>
  <SharpiteTarget>$(RuntimeIdentifier)</SharpiteTarget>
  <SharpiteTarget Condition="'$(SharpiteTarget)' == ''">$(NETCoreSdkRuntimeIdentifier)</SharpiteTarget>
</PropertyGroup>
<ItemGroup>
  <PackageReference Include="Sharpite.Chromium.win-x64" Version="SHARPITE_VERSION" Condition="'$(SharpiteTarget)' == 'win-x64'" />
  <PackageReference Include="Sharpite.Chromium.linux-x64" Version="SHARPITE_VERSION" Condition="'$(SharpiteTarget)' == 'linux-x64'" />
</ItemGroup>
```

In `backend/Program.cs`, select Chromium before calling `Build()`.

```csharp
using Sharpite;

using var app = SharpiteApp.CreateBuilder(args)
    .UseBackend(WebViewBackend.Chromium)
    .Build();

app.Run();
```

Run `dotnet run`. Check `app.Backend` in C# to confirm the active browser. Local pages with `DesktopAccess.AppInfo` can read `(await desktop.app.getInfo()).backend`.

## Desktop requirements

- **Windows x64** supports standard and custom window frames. Use System for transparent or backdrop windows.
- **Linux x64** requires a Wayland or X11 session, [GTK 3 and WebKitGTK](../getting-started/development.md#desktop-requirements), NSS, NSPR, ALSA and GBM. Chromium requires a working sandbox. If your OS blocks sandbox creation, check the desktop's user namespace policy or use System.
- **macOS** uses the System backend. Transparent Chromium windows are unavailable on all platforms.

## Native Wayland

Starting with Sharpite 0.1.7, both System and Chromium can run without an X server or XWayland. Keep the framework and Chromium package versions in sync. Use `dotnet run` on either desktop. When both displays are available, Sharpite prefers your login session and falls back to the other display if it cannot connect. An explicit `GDK_BACKEND` setting takes precedence.

To check a Wayland session explicitly, run this from your project directory.

```sh
env -u DISPLAY GDK_BACKEND=wayland dotnet run
```

System uses WebKitGTK directly. With Chromium, GTK displays software-rendered frames and forwards input to the sandboxed browser. Test animation-heavy views on your target hardware. Linux distributions may still install X11 client libraries as dependencies of GTK or Chromium.

The compositor controls window placement, focus and decorations. Use the system title bar theme or draw your own borderless title bar. The GTK tray icon needs an X11 tray manager, so keep essential actions available in the window. Closing the last window exits normally when the tray is unavailable.

## Storage and navigation

The default browser profile keeps session data in memory. Give your window a profile name with `window.Profile("notes")` to persist data. Windows with the same profile share storage. Use [single-instance activation](activation.md) for a shared app identity.

Local pages can call the services and desktop features the window grants them. Remote HTTPS pages start without access. Grant only the exact origins and methods you trust. Remote content has no Razor host or desktop bindings.

## Ship the app

Run `dotnet publish -c Release` and distribute the entire output folder. Keep `chromium/` beside the executable, including locales, permissions, `LICENSE.txt` and `CREDITS.html`. This folder also ships with single-file and Native AOT builds. When deploying Linux files from Windows, preserve the executable bit on `chromium/sharpite_browser` or set it on the target machine.

The browser adds about 435 MB on Windows or 391 MB on Linux after extraction. Update the browser package together with Sharpite and ship an updated build to deliver browser security fixes.

## Troubleshooting

If the build reports `SHARPITE010`, check the target and installed package, remove any old `SharpiteChromiumRoot` override and restore again. Use separate output folders for System and Chromium. At startup, a missing or incompatible Chromium runtime produces an error. For launch problems, check `Sharpite/<app ID hash>/Chromium/browser.log` under your local application data directory.
