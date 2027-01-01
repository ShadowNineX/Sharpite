# Publish your app

From the project directory, create a Release build for your desktop. For Vite-based apps, run `bun install` in the frontend folder first. Sharpite runs the production frontend build during publish.

```sh
dotnet publish -c Release -o ../publish
```

Use a fresh output folder when switching publish settings. Old DLLs can remain from a previous build. Distribute the contents of the folder and test on a machine with the [required webview](../getting-started/development.md#desktop-requirements). Framework-dependent apps need the .NET 11 runtime.

If your app runs bundled commands, set `SharpiteSidecarDirectory` and distribute the resulting `sidecars/` directory with the app. Each helper keeps its own runtime files even when the main app uses Native AOT or single-file publishing. [Register and package a command](../desktop/desktop-api.md#run-a-registered-command).

## Windows desktop executables

New Windows starters keep the Debug console for development. Release uses `WinExe` so launching the app opens only its desktop window. The System backend publishes a single EXE by default with embedded frontend assets. Use `-p:PublishSingleFile=false` for a folder build. Chromium still needs its separate browser files.

For an existing System app, add this property group below your main settings. Keep `<OutputType>Exe</OutputType>` in the main group for Debug. The condition also handles publishing for a specific Windows target from another OS.

```xml
<PropertyGroup Condition="'$(Configuration)' == 'Release' and ($(RuntimeIdentifier.StartsWith('win-')) or ('$(RuntimeIdentifier)' == '' and $([MSBuild]::IsOSPlatform('Windows'))))">
  <OutputType>WinExe</OutputType>
  <PublishSingleFile Condition="'$(_IsPublishing)' == 'true' and '$(PublishSingleFile)' == '' and '$(PublishAot)' != 'true' and '$(UseAppHost)' != 'false' and '$(SharpiteBundleChromium)' != 'true'">true</PublishSingleFile>
  <IncludeNativeLibrariesForSelfExtract Condition="'$(PublishSingleFile)' == 'true'">true</IncludeNativeLibrariesForSelfExtract>
  <DebugType Condition="'$(PublishSingleFile)' == 'true'">embedded</DebugType>
</PropertyGroup>
```

`IncludeNativeLibrariesForSelfExtract` puts `sharpite_native.dll` inside the EXE. The [.NET host extracts native libraries](https://learn.microsoft.com/dotnet/core/deploying/single-file/overview#native-libraries) at launch. `DebugType` embeds debug symbols. The [Razor starters](../../../../templates/content/razor/StarterProject.csproj) also set `StaticWebAssetsEnabled` to `false` for single-file builds because Sharpite serves their embedded assets.

### Troubleshoot publish output

| What you see | What to check |
| --- | --- |
| A console opens beside the app | Open the published EXE directly. Check that the Release project evaluates to `WinExe`. The development launcher keeps a console for logs and Ctrl+C. |
| The console stays open after you close the window | With [close to tray](../desktop/desktop-api.md#close-to-the-tray), use **Quit** to stop the app. |
| A native DLL or PDB beside the EXE | Check the extraction and debug symbol settings above. Publish into a new empty directory to rule out old files. |
| A `webview2/` directory | Distribute it with the EXE when you opt into a Fixed Version WebView2 Runtime. |
| A `chromium/` or `frontend/` directory | Keep it with the EXE. Bundled Chromium and explicitly external frontend assets need their own files. |

### Bundle a Fixed Version WebView2 Runtime

The Windows System backend normally uses the installed WebView2 Runtime. To deploy a specific release with the app, download Microsoft's **Fixed Version** CAB for `win-x86`, `win-x64` or `win-arm64` and extract it with `expand.exe`. Select the extracted directory that directly contains `msedgewebview2.exe`. Keep its complete directory tree. [Microsoft WebView2 downloads](https://developer.microsoft.com/en-us/microsoft-edge/webview2/#download) · [Microsoft Fixed Version deployment guide](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/distribution#the-fixed-version-runtime-distribution-mode).

Set `SharpiteWebView2RuntimePath` in the `.csproj` for your Windows executable. The setting accepts an absolute path or a path relative to the project file. In a multi-platform project, set the property only for the matching Windows target.

```xml
<PropertyGroup>
  <SharpiteWebView2RuntimePath>vendor\webview2-x64</SharpiteWebView2RuntimePath>
</PropertyGroup>
```

In the Windows System app, opt in before building the app host.

```csharp
builder.UseFixedWebView2Runtime();
```

For code shared across platforms, call this method only when running the System backend on Windows. The method defaults to `webview2/` under `AppContext.BaseDirectory`. To stage the runtime yourself, pass a relative directory such as `builder.UseFixedWebView2Runtime("browser/webview2")` and place the complete runtime at the corresponding path in the publish output. `SharpiteWebView2RuntimePath` always stages files in `webview2/`. The runtime executable must exist and match the app's architecture. WebView2 reports initialization errors for a runtime that fails to load.

Publish to a fresh directory, for example with `dotnet publish -c Release -r win-x64 --self-contained true -o ../windows-publish`. The app and its runtime stay side by side, including when you use single-file publishing or Native AOT. Include the whole publish directory in your NSIS, MSI, MSIX or portable distribution. Sharpite uses the runtime you supply and leaves downloading and releasing new security updates to the app publisher. [Evergreen and Fixed Version updates](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/evergreen-vs-fixed-version).

Deploy to a local drive. For an unpackaged Windows 10 app with Fixed Version 120 or later, grant inheritable read and execute permission on the deployed runtime directory to **ALL APPLICATION PACKAGES** and **ALL RESTRICTED APPLICATION PACKAGES**. Apply Microsoft's ACL instructions in your deployment process and verify permissions after installation. [Windows 10 Fixed Version permissions](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/distribution#the-fixed-version-runtime-distribution-mode).

Sharpite keeps the writable WebView2 user-data profile under `%LOCALAPPDATA%\Sharpite`. WebView2 environment variables such as `WEBVIEW2_BROWSER_EXECUTABLE_FOLDER` and `WEBVIEW2_USER_DATA_FOLDER`, and administrative policy, can override the runtime and profile locations. When testing the package, verify the browser process path and version with the target user's policy in effect. [WebView2 loader options](https://learn.microsoft.com/en-us/microsoft-edge/webview2/reference/win32/webview2-idl#createcorewebview2environmentwithoptions) · [WebView2 policy settings](https://learn.microsoft.com/en-us/deployedge/microsoft-edge-webview-policies).

### Publish a 32-bit Windows app

Use the system webview and a Sharpite package that includes the `win-x86` adapter. Build a managed app with the 64-bit .NET SDK.

```powershell
dotnet publish -c Release -r win-x86 --self-contained true -o ../windows-x86
```

Keep all files from the publish directory together. Build sidecars and native libraries for the architecture of the process that loads them. An x86 process running under WOW64 reports `x86` in the app information and the host architecture in OS information. The x86 workflow has been exercised on x64 Windows with WebView2 Evergreen. It does not include Native AOT or bundled Chromium.

To check a source build, run `pwsh ./eng/test-windows-x86.ps1` from the repository after `eng/build.ps1` on x64 Windows with the Visual Studio x86 C++ tools. The test checks the native ABI, runs the managed tests in a 32-bit process and launches the self-contained demo.

### Package for Windows with NSIS or MSI

Start with a published Windows apphost in a fresh directory. On your Windows build host, make `makensis.exe` from NSIS 3 available on `PATH` for a setup executable or `wix.exe` from WiX 5 or later for an MSI. The bundler invokes your existing compiler. [NSIS compiler](https://nsis.sourceforge.io/Docs/Chapter3.html) · [WiX command line](https://docs.firegiant.com/wix/tools/wixexe/).

```powershell
dotnet publish -c Release -r win-x64 --self-contained true -o ../windows-publish
sharpite bundle nsis --input ../windows-publish --manifest ./installer.json -o '../My App-setup.exe'
sharpite bundle msi --input ../windows-publish --manifest ./installer.json -o '../My App.msi'
```

The default filenames are `<id>-<version>-<arch>-setup.exe` and `<id>-<version>-<arch>.msi` in the current directory. For an explicit output, choose a new file outside the publish directory. Package creation preserves an existing destination.

WiX v7 requires acceptance of its EULA. When WiX already records acceptance for the build user, run the MSI command as shown. To pass explicit acceptance for a single build, append `--accept-wix-eula wix7`. [WiX EULA acceptance](https://docs.firegiant.com/wix/osmf/#accept-the-eula-wix-v7-and-later).

Both commands accept the same installer manifest.

```json
{
  "id": "org.example.myapp",
  "name": "My App",
  "publisher": "Example",
  "version": "1.2.0",
  "executable": "MyApp.exe",
  "upgradeCode": "d4466405-1537-43ce-8a72-e952ad154878",
  "scope": "currentUser",
  "schemes": ["example-notes"],
  "fileAssociations": [
    {
      "name": "Example Note",
      "mimeType": "application/x-example-note",
      "extensions": ["example-note"]
    }
  ]
}
```

Use the published apphost filename for `executable`. The bundler reads the architecture from the apphost and accepts `win-x86`, `win-x64` and `win-arm64` publishes. NSIS setup requires Windows 10 or later. A 64-bit setup requires the matching native architecture. A 32-bit setup uses the 32-bit registry view and the 32-bit Program Files directory for a machine-wide install. Keep a separate MSI release family for each architecture. Sharpite uses distinct [product codes](https://learn.microsoft.com/en-us/windows/win32/msi/productcode) for 32-bit and 64-bit packages. Stock NSIS uses an emulated x86 setup launcher to install the native ARM64 app. Use three numeric `version` fields within the Windows Installer limits of 255, 255 and 65,535 respectively. Supply a unique `upgradeCode` GUID for each MSI release family. Keep the installer format, `id`, `scope` and any `upgradeCode` stable as the version increases. [Windows Installer product version](https://learn.microsoft.com/en-us/windows/win32/msi/productversion) · [MSI upgrade code](https://learn.microsoft.com/en-us/windows/win32/msi/upgradecode).

In the default `currentUser` scope, NSIS installs to `%LOCALAPPDATA%\Programs\<id>` and MSI installs to `%LOCALAPPDATA%\<id>`. Select `perMachine` to install for all users under `%ProgramFiles%\<id>` with elevation. Both formats create a Start menu entry and show `name`, `publisher` and `version` in Windows' installed apps list.

### Localize an MSI package

Set `msi.culture` to a specific Windows culture such as `fr-FR` or `ja-JP`. Build a separate MSI for each culture. If you omit the output path, Sharpite adds the culture to the filename for packages outside the default `en-US` locale. The package uses the selected installer language and the localized options enable a UTF-8 MSI string table.

```json
{
  "msi": {
    "culture": "fr-FR",
    "messages": {
      "downgrade": "Une version plus récente de {productName} est déjà installée.",
      "currentUserOnly": "Ce paquet s’installe uniquement pour l’utilisateur actuel.",
      "allUsersOnly": "Ce paquet s’installe uniquement pour tous les utilisateurs.",
      "webView2Required": "Installez Microsoft Edge WebView2 Evergreen {minimumVersion} ou une version ultérieure.",
      "sameVersionOtherLanguage": "Cette version de {productName} est déjà installée dans une autre langue."
    }
  }
}
```

Each message is optional and otherwise uses its default English text. Keep custom messages to a single line of up to 255 characters. Use `{productName}` in the downgrade or same-version message and `{minimumVersion}` in the WebView2 requirement. The custom messages apply to Sharpite's installer conditions.

Keep the MSI upgrade code stable between languages in the same architecture and scope. A newer release can replace an older release in another language. Setup blocks installing another language of the same version alongside the existing product. The default `en-US` package keeps its existing product identity. [WiX package language](https://docs.firegiant.com/wix/schema/wxs/package/#language) · [Windows Installer ProductCode](https://learn.microsoft.com/en-us/windows/win32/msi/productcode) · [WiX upgrade language behavior](https://docs.firegiant.com/wix/schema/wxs/majorupgrade/#ignorelanguage).

### Export WiX authoring for a custom MSI

Export the generated package authoring and its staged inputs to a new directory outside the published app:

```powershell
sharpite bundle msi --input .\publish --manifest .\installer.json --emit-authoring .\installer-source
```

The export contains `package.wxs`, the app payload and any staged installer resources. `build.json` lists the exported files and the WiX command for the detected architecture. The exported paths are relative, so you can move the directory and build from its new location. For an x64 export:

```powershell
Set-Location .\installer-source
wix build package.wxs -arch x64 -bindpath . -intermediatefolder obj -pdbtype none -o package.msi
```

You can edit your own copy of the authoring or supply additional WiX source files and localization files to the compiler. To include a component group from a fragment, add its `ComponentGroupRef` to the intended feature. Preserve package identity and scope across releases, then verify install, upgrade and removal for the changed package. Use `--output` with the regular bundle command to compile the generated MSI directly. [WiX build command](https://docs.firegiant.com/wix/tools/wixexe/) · [WiX component group references](https://docs.firegiant.com/wix/schema/wxs/componentgroupref/).

### Let users select the NSIS installation scope

Set `nsis.installMode` to `both` to offer a scope choice in interactive setup. The current-user path needs a non-elevated process. The all-users path requests administrator approval if needed. An already-elevated process refuses current-user setup. The NSIS-only values `currentUser` and `perMachine` select a fixed scope directly, and omitting `installMode` uses the manifest's `scope`.

For silent setup with `both`, use `/S /CurrentUser` or `/S /AllUsers` to select the scope explicitly. Without an explicit switch, silent setup uses the recorded scope of an existing mixed-mode installation, or the current-user scope for a fresh installation. When migrating a fixed-scope package, use the matching switch on the first upgrade. An upgrade in the opposite scope refuses to move the existing installation. [Tauri NSIS install modes](https://v2.tauri.app/reference/config/#nsisconfig) · [NSIS silent setup](https://nsis.sourceforge.io/Docs/Chapter3.html#3.2).

To customize the NSIS setup pages, add an `nsis` object to the installer manifest. Each field is optional. Relative paths resolve from the manifest directory.

```json
{
  "nsis": {
    "headerImage": "art/setup-header.bmp",
    "uninstallerHeaderImage": "art/uninstall-header.bmp",
    "sidebarImage": "art/setup-sidebar.bmp",
    "licenseFile": "legal/license.txt",
    "languages": ["English", "German"],
    "displayLanguageSelector": true
  }
}
```

For the standard Modern UI layout, use 150 × 57 pixel headers and a 164 × 314 pixel welcome sidebar. Each image must be a BMP file, at most 4096 pixels per side and 16 MiB. `uninstallerHeaderImage` controls the uninstall header independently. If omitted, the uninstaller inherits the setup header. If you supply only the uninstall header, setup uses the standard NSIS header. [NSIS Modern UI documentation](https://nsis.sourceforge.io/Docs/Modern%20UI%202/Readme.html).

Use an optional UTF-8 `licenseFile` to show a license page after the welcome page in interactive NSIS setup. Supply a nonempty plain-text `.txt` file. Both the source and the staged Windows text are limited to 1 MiB. [NSIS license data documentation](https://nsis.sourceforge.io/Reference/LicenseData).

Use `languages` to choose built-in NSIS language identifiers in fallback order. The default is English. NSIS picks the closest supported system language and uses the first language when it has no match. Set `displayLanguageSelector` with at least two languages to show a choice on each interactive setup run. Fixed-scope setup preselects the installed language when it is still supported. Mixed-scope setup records the language once it has verified the selected scope and process elevation. [NSIS language selection](https://nsis.sourceforge.io/Docs/Modern%20UI%202/Readme.html#language-selection-dialog).

Use `nsis.customLanguageFiles` to translate Sharpite's installer messages. Each key names a configured NSIS language and each value is the path to a UTF-8 JSON file relative to the manifest. For example, with `"languages": ["English", "French"]`, set `"customLanguageFiles": {"French": "installer-fr.json"}` and add these entries to that file.

```json
{
  "scopePrompt": "Choisissez à qui cette application est destinée.",
  "currentUserChoice": "Installer pour l’utilisateur actuel",
  "allUsersChoice": "Installer pour tous les utilisateurs (administrateur requis)"
}
```

Omitted entries use the English text. The built-in NSIS language tables still supply the standard installer pages. Each translated value must be one line of plain text, at most 240 characters. The compiler treats quotes and dollar signs as text.

| Message | Translation keys |
| --- | --- |
| Scope selection and flags | `scopePrompt`, `currentUserChoice`, `allUsersChoice`, `currentUserOptionValue`, `allUsersOptionValue`, `conflictingScopes` |
| Scope or identity conflicts | `upgradeIdentity`, `startMenuFolderMismatch`, `bothScopesInstalled`, `currentUserScopeExists`, `machineScopeExists` |
| Administrator approval | `elevationMarkerValue`, `elevationIdentity`, `administratorApproval`, `setupToken`, `setupElevatedCurrentUser`, `setupElevationFailed`, `uninstallToken`, `uninstallElevatedCurrentUser`, `uninstallElevationFailed` |
| Installation paths and files | `unsafePath`, `resourceConflict`, `writeFailed`, `removeFailed` |
| Windows architecture | `unsupportedWindows` requires `{architecture}` |
| WebView2 prerequisite | `webView2Required` and `webView2InstallationFailed` require `{runtime}`. `webView2ExitCode` requires `{exitCode}`. `webView2Installing` and `webView2InstallingOrUpdating` are plain text. |

Use each required placeholder exactly once in its translated message. For example, `"webView2Required": "Installez {runtime} avant de relancer le programme d’installation."` includes the configured runtime version when the manifest sets a minimum.

Set `nsis.startMenuFolder` to group the app shortcut under a folder in the selected scope’s Start menu Programs directory. The default folder is the app’s `id`. Supply one Windows folder name. Uninstall removes the shortcut and removes the folder if it is empty. Keep the same folder for upgrades and retries. To move the shortcut to a different folder, uninstall the existing version before installing with the new setting. [Tauri NSIS configuration](https://v2.tauri.app/reference/config/#nsisconfig).

Set `nsis.installerIcon` and `nsis.uninstallerIcon` to separate `.ico` files for the setup and uninstaller executables. Each field falls back to the manifest `icon` when omitted. The app shortcut uses the manifest `icon`. [Tauri installer icon](https://v2.tauri.app/reference/config/#installericon) · [Tauri uninstaller icon](https://v2.tauri.app/reference/config/#uninstallericon).

Set `nsis.compression` to `lzma` (the default), `zlib`, `bzip2` or `none`. The first three select the corresponding NSIS compressor. Use `none` to disable payload compression. [Tauri NSIS compression](https://v2.tauri.app/reference/config/#nsiscompression) · [NSIS SetCompressor](https://nsis.sourceforge.io/Reference/SetCompressor).

Set `nsis.installerHooks` to a trusted `.nsh` file with any of the `NSIS_HOOK_PREINSTALL`, `NSIS_HOOK_POSTINSTALL`, `NSIS_HOOK_PREUNINSTALL`, `NSIS_HOOK_POSTUNINSTALL` or `NSIS_HOOK_PREFINISHPAGE` macros. The install hooks run before and after the normal copy, registry and shortcut work. Uninstall hooks also run when an upgrade prunes the previous build, so make them safe to repeat during retries and upgrade cleanup. The pre-finish hook can adjust the page's compiler defines immediately before NSIS declares the finish page. Hooks can abort setup. Any side effects already performed by a hook persist after an abort. [Tauri NSIS installer hooks](https://v2.tauri.app/reference/config/#installerhooks) · [Tauri hook examples](https://v2.tauri.app/distribute/windows-installer/#extending-the-installer).

Set `icon` to an `.ico` file relative to the manifest. `schemes` and `fileAssociations` are optional. Use app-specific URI schemes so the installer can pass its registration conflict checks. Match the declarations to `builder.DeepLink(...)` and `HandleFileExtension(...)` so your app can receive those launches. [Activation and file handling](../desktop/activation.md).

Ship the completed publish, including external frontend assets, sidecars and any bundled browser files. For a System app, provision Evergreen WebView2 with the installer option below, make it available on target machines separately, or [bundle a Fixed Version runtime](#bundle-a-fixed-version-webview2-runtime). Keep user data in an application data folder outside the install directory. Sign the completed installers through your release signing process. Test install, Start menu launch, upgrade and removal in a disposable Windows environment. When you register protocols or file types, test opening them before and after an upgrade. [SignTool](https://learn.microsoft.com/en-us/windows/win32/seccrypto/signtool).

#### Sign Windows packages during a build

Pass `--sign-command` to `sharpite bundle msi` or `sharpite bundle nsis` to use your release signing executable. Supply a trusted JSON file with the absolute executable path and its argument array. Use one standalone `%1` argument for the file being signed.

```json
{
  "cmd": "C:\\Release Tools\\SignPackage.exe",
  "args": ["--profile", "desktop release", "%1"]
}
```

```powershell
sharpite bundle msi --input ./publish --manifest ./windows.json --sign-command ./sign-command.json
```

The command runs directly with the JSON file's directory as its working directory. It signs the staged application executable before packaging, then the finished MSI or NSIS setup before publication. Update the supplied file in place and use a nonzero exit code to stop the build if signing fails. The original publish files stay intact. Configure credentials separately through your signing provider. Verify the resulting signatures in your release workflow. The hook covers the application executable and the outer installer. Sign sidecars and other payload binaries before packaging as appropriate. The embedded NSIS uninstaller and `--emit-authoring` are outside this workflow. [Tauri signing command](https://github.com/tauri-apps/tauri/blob/tauri-cli-v2.13.1/crates/tauri-utils/src/config.rs#L1239-L1267) · [Microsoft SignTool](https://learn.microsoft.com/en-us/windows/win32/seccrypto/signtool).

#### Include the Evergreen WebView2 installer

For a Windows System app that uses Evergreen WebView2, add a `webView2` object to the shared NSIS and MSI manifest. The two embedded modes include a Microsoft setup executable you supply at package build time.

| `mode` | Microsoft executable to supply | Network access on the install machine |
| --- | --- | --- |
| `downloadBootstrapper` | Setup obtains the **Evergreen Bootstrapper** directly from Microsoft. Omit `installer` and `sha256`. | Microsoft download and certificate validation access when setup needs to install or update Evergreen. |
| `embeddedBootstrapper` | **Evergreen Bootstrapper**. Microsoft selects the runtime architecture when setup runs. | Microsoft download access when setup needs to install or update Evergreen. |
| `offlineInstaller` | **Evergreen Standalone Installer** for your app architecture, x86, x64 or ARM64. | The embedded installer contains the runtime for offline setup. |
| `skip` | No executable. With no minimum version, omitting `webView2` or setting it to `null` has the same effect. | Provision Evergreen separately if your app uses it. |

For the embedded modes, download from Microsoft and verify the executable's Authenticode signature and publisher through your release process. Keep the prerequisite `.exe` outside the publish directory passed to `--input`. Use `(Get-FileHash -LiteralPath 'prerequisites/MicrosoftEdgeWebView2RuntimeInstallerX64.exe' -Algorithm SHA256).Hash` to get the digest of the verified file. Put the 64 hexadecimal digits in `sha256` and use an absolute `installer` path or one relative to the manifest. The bundler validates the executable format and verifies the staged bytes against the digest. [Microsoft WebView2 downloads](https://developer.microsoft.com/en-us/microsoft-edge/webview2/#download) · [Get-AuthenticodeSignature](https://learn.microsoft.com/en-us/powershell/module/microsoft.powershell.security/get-authenticodesignature) · [Get-FileHash](https://learn.microsoft.com/en-us/powershell/module/microsoft.powershell.utility/get-filehash).

```json
{
  "webView2": {
    "mode": "offlineInstaller",
    "installer": "prerequisites/MicrosoftEdgeWebView2RuntimeInstallerX64.exe",
    "sha256": "<64 hexadecimal digits from the verified file>"
  }
}
```

For a small NSIS or MSI package with an online prerequisite, use `"webView2": { "mode": "downloadBootstrapper" }`. Setup contacts a fixed Microsoft HTTPS endpoint only if the installed Runtime is missing or below the configured minimum. It checks Windows Authenticode trust and the Microsoft code-signing publisher before running the downloaded file. Download or verification failure stops setup. Use `offlineInstaller` for installations without network access. [Microsoft Evergreen deployment](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/distribution#deploying-the-evergreen-webview2-runtime) · [Microsoft code-signing CA identities](https://support.microsoft.com/en-us/servicing/os/windows/2025/05/windows-support-for-the-application-control-for-business-new-ca-handling-logic).

During install or upgrade, setup reads the Evergreen `pv` registration to decide whether to run the prerequisite. A `currentUser` setup checks the machine and current user's registrations. A `perMachine` setup checks the machine registration. When necessary, setup runs the Microsoft installer with `/silent /install` before installing the new app files. Microsoft chooses the runtime installation scope based on the process's elevation. For MSI online mode, run a `currentUser` package from an unelevated interactive Windows session with a loaded user profile. Windows Installer runs the `perMachine` action as LocalSystem. The executable serves as a temporary prerequisite, and app removal leaves the shared runtime installed. [Microsoft Evergreen detection and deployment](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/distribution#deploying-the-evergreen-webview2-runtime) · [MSI executable custom actions](https://learn.microsoft.com/en-us/windows/win32/msi/custom-action-type-2).

Both installer formats treat any nonzero prerequisite exit code as a setup failure. NSIS also checks for Evergreen again after a successful exit. MSI runs the prerequisite policy for a fresh installation or major upgrade and skips it during same-product repair and removal. [MSI executable action return codes](https://learn.microsoft.com/en-us/windows/win32/msi/custom-action-type-2).

Set `webView2.minimumVersion` to enforce an Evergreen version during setup. Use four numeric components separated by periods. Each component may range from 0 to 65,535 and the complete version must be greater than `0.0.0.0`.

```json
{
  "webView2": {
    "mode": "skip",
    "minimumVersion": "159.0.4402.72"
  }
}
```

In this example, setup requires the selected scope to have Evergreen 159.0.4402.72 or newer. Setup compares the registered components numerically and treats a malformed version as missing. If Evergreen is missing or too old, skip mode stops setup and asks the user to install an eligible runtime. Add the same field to an embedded mode to run the supplied Microsoft installer when the requirement is unmet. Setup checks the registered version again before installing the app files, so the supplied installer must produce a version that meets the minimum. Omitting `minimumVersion` keeps the presence check for embedded modes. [Microsoft Evergreen version detection](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/distribution#detect-if-a-webview2-runtime-is-already-installed).

### Package for Windows with MSIX

Install the Windows SDK and open a Developer PowerShell where `MakeAppx.exe` is available. Use a fresh staging directory and publish a self-contained app for the desired Windows architecture.

```powershell
dotnet publish -c Release -r win-x64 --self-contained true -o ../msix-stage
```

For an ARM64 System app, use `win-arm64` with a Sharpite build that includes the ARM64 adapter and set `ProcessorArchitecture="arm64"` in the manifest. Run the package on a Windows ARM64 machine before distribution. See [platform support](implementation.md#what-runs-today) for the current qualification status.

For a 32-bit System app, use a managed `win-x86` publish with the x86 adapter and set `ProcessorArchitecture="x86"`.

Place an `AppxManifest.xml` in the staging directory. Adapt the [demo manifest](../../../../samples/Sharpite.Demo/packaging/windows/AppxManifest.xml) with your package name, publisher, four-part version, architecture and published executable. Put the 50×50 store logo, 150×150 tile logo and 44×44 app logo in `Assets/`. Set the publisher to the subject of your signing certificate. Keep your package identity stable across upgrades. Change or remove the sample protocol and file association declarations as appropriate for your app. [Windows desktop package components](https://learn.microsoft.com/windows/msix/desktop/desktop-to-uwp-manual-conversion).

```powershell
sharpite bundle msix --input ../msix-stage --manifest ../msix-stage/AppxManifest.xml --output ../MyApp.msix
```

The CLI checks the manifest architecture against its published application executables and any Sharpite adapter. It passes the staged files and your authored manifest to MakeAppx for validation. You can also supply the manifest from outside the staging directory when the staging directory has no manifest. The CLI finds MakeAppx on `PATH` or in the Windows SDK installation for the CLI's architecture. It writes an unsigned package to a new output file. [MakeAppx options](https://learn.microsoft.com/windows/msix/package/create-app-package-with-makeappx-tool).

To package the same staged input directly with the SDK, use this command.

```powershell
MakeAppx.exe pack /no /d ../msix-stage /p ../MyApp.msix
```

Keep the app's complete publish output in the package, including external frontend assets and any bundled browser files. A System app uses the [installed WebView2 runtime](../getting-started/development.md#desktop-requirements) or the [Fixed Version runtime](#bundle-a-fixed-version-webview2-runtime) you bundle. Save user data through the usual application data directories. Windows manages the installed application directory.

Sign the package through your normal release signing process with the SHA-256 digest used by MakeAppx. Verify the signature and test installation, Start menu launch, upgrade and removal in a disposable Windows environment. For apps with a registered protocol, also exercise cold and warm activation. [Microsoft's MSIX signing guide](https://learn.microsoft.com/windows/msix/package/sign-app-package-using-signtool).

#### Generate the MSIX manifest and artwork

Pass `--metadata` in place of `--manifest` to generate a standard full-trust desktop application manifest and its five core logo assets. The metadata file supplies the package identity and points to a PNG or SVG icon relative to the metadata file.

```json
{
  "identityName": "Example.MyApp",
  "publisher": "CN=Example",
  "version": "1.0.0.0",
  "displayName": "My App",
  "publisherDisplayName": "Example",
  "executable": "MyApp.exe",
  "icon": "artwork/app.svg",
  "protocols": [{ "scheme": "example-app" }],
  "fileAssociations": [{ "name": "example-document", "extensions": ["exampledoc"] }]
}
```

```powershell
sharpite bundle msix --input ../publish --metadata ./msix.json --output ../MyApp.msix
```

Set `executable` to the publish-relative path to your apphost. Sharpite reads the target architecture from that executable and generates the store, square, wide, and splash assets with a transparent contain fit. Omit the optional `description` to use the display name. The package uses the same unsigned Windows SDK workflow.

The optional `protocols` and `fileAssociations` arrays register schemes and file types in the application manifest. Write each scheme without a trailing colon and each file extension without a leading dot. Use a unique lowercase name and list up to 1,000 extensions in each file association. Either type can supply a `displayName` without leading or trailing whitespace. An omitted label uses the application's display name. Sharpite also generates the file association icon from the supplied artwork. Configure the matching handlers in your app to receive [activation arguments](../desktop/activation.md). [Windows protocol manifest schema](https://learn.microsoft.com/en-us/uwp/schemas/appxpackage/uapmanifestschema/element-uap10-protocol).

Provide your own `AppxManifest.xml` for additional manifest extensions. [Wails 3.2.0 MSIX manifest and artwork generation](https://github.com/wailsapp/wails/blob/v3.2.0/v3/internal/commands/msix.go#L357-L447).

## Package for macOS

Publish a self-contained app for `osx-arm64` on Apple Silicon or `osx-x64` for Intel. Keep each publish in a fresh directory. On macOS or Linux, assemble the publish as an application bundle.

```sh
dotnet publish -c Release -r osx-arm64 --self-contained true -o ../macos-publish
sharpite bundle app --input ../macos-publish --manifest ./app.json --output '../My App.app'
```

Adapt the demo's [app manifest](../../../../samples/Sharpite.Demo/packaging/macos/app.json). Set `identifier` to a reverse-DNS bundle identifier, `name` to the display name, `executable` to the published apphost filename and `version` to a three-part numeric version. Use `buildVersion` for a separate build number. If you omit `--output`, Sharpite uses `name` with an `.app` suffix in the current directory. Keep the bundle identifier stable across upgrades. [Apple bundle structure](https://developer.apple.com/documentation/bundleresources/placing-content-in-a-bundle) · [Tauri app bundles](https://v2.tauri.app/distribute/macos-application-bundle/).

Sharpite stages the publish together under `Contents/MacOS` so .NET runtime files, native adapters and external frontend assets retain their relative paths. It checks the Mach-O apphost and top-level dynamic libraries. An existing universal publish must contain both slices in each of those libraries. Sharpite uses the highest deployment target found in the checked binaries for the bundle. Set `minimumSystemVersion` to require a newer system.

- Set `icon` to an `.icns` file. Add files or directories under `resources` to copy them into `Contents/Resources` by basename. Resolve these paths relative to `app.json`.
- List URL `schemes` that the app handles through `builder.DeepLink`. Sharpite writes them into the bundle's URL registrations. [Activation and deep links](../desktop/activation.md).
- Set `infoPlist` to an additional XML property list for platform settings such as permission descriptions. Its top-level keys must be distinct from the generated keys.

On macOS, sign the completed `.app` through your release signing process before creating a distribution disk image. The disk image command copies the bundle with macOS `ditto`, preserving its metadata, and includes a link to `/Applications` for drag-and-drop installation.

```sh
sharpite bundle dmg --input '../My App.app' --output '../My App.dmg' --volume-name 'My App'
```

For distribution outside the Mac App Store, follow Apple's signing, notarization and stapling workflow for your app and its distribution image. Verify the final image and test install, Finder launch, upgrade and removal on your supported macOS architectures. Test cold and warm URL activation if you register a scheme. [Apple distribution guide](https://developer.apple.com/documentation/xcode/packaging-mac-software-for-distribution) · [Tauri DMG guide](https://v2.tauri.app/distribute/dmg/).

For the Mac App Store, sign your sandboxed app with the App Store distribution identity, then [build the signed submission package](macos-app-store.md).

### Choose destinations for macOS bundle resources

Set `resourceFiles` in the app manifest to map destinations under `Contents/Resources` to individual files or directories. A destination can rename a file or place a directory under a nested path.

```json
{
  "resourceFiles": {
    "guides/intro.txt": "content/readme.txt",
    "guides/library": "content/catalog"
  }
}
```

In this example, `sharpite bundle app` resolves the sources relative to the manifest and copies the catalog tree under `Contents/Resources/guides/library`. Absolute source paths also work. Choose relative destinations with forward slashes and distinct file or directory paths. Sharpite rejects links in mapped resources and overlapping targets, including a target that collides with an app icon or an entry in the existing `resources` list. At runtime, [resolve a packaged resource](../desktop/desktop-api.md#resolve-packaged-resources) using a path such as `guides/intro.txt`. [Tauri CLI 2.13.1 bundled resource map](https://github.com/tauri-apps/tauri/blob/tauri-cli-v2.13.1/crates/tauri-utils/src/config.rs#L1904-L1944).

For confined Linux applications, see the [Flatpak manifest](flatpak.md) and [Snapcraft project](snapcraft.md) workflows. Both stage a self-contained publish. Test the final package under its own sandbox before distributing it.

## Package for Debian and Ubuntu

Use the Sharpite CLI and `dpkg-deb` on a Debian or Ubuntu build host. Publish to a fresh directory on a Linux filesystem so sidecars and bundled browser helpers retain their executable permissions. For a self-contained x64 System app, run these commands from your project directory.

```sh
dotnet publish -c Release -r linux-x64 --self-contained true -o ../linux-publish
sharpite bundle deb --input ../linux-publish --manifest ./deb.json
```

Adapt the [demo's `deb.json`](../../../../samples/Sharpite.Demo/packaging/linux/deb.json). Set `package` to a Debian package name and `executable` to the filename of the Linux apphost in the publish directory. Set `version`, `name` and `maintainer` for your app. To show a launcher icon, provide `icon` as a PNG path relative to `deb.json`. Set `schemes` to the URL schemes your app handles and `mimeTypes` to existing types such as `text/plain` if the app opens them. Match the schemes configured with `DeepLink(...)` and validate activation arguments in the app. [Debian control fields](https://www.debian.org/doc/debian-policy/ch-controlfields.html) · [Desktop entry specification](https://specifications.freedesktop.org/desktop-entry/latest-single/).

The CLI infers the Debian architecture from the published executable and checks the architecture of any separate Sharpite adapter. It adds GTK 3 and WebKitGTK 4.1 dependencies. Use `depends` for additional libraries required by your .NET deployment, sidecars and browser backend on the distributions you target. The demo lists host dependencies for self-contained .NET on recent Debian and Ubuntu releases. [Ubuntu .NET dependencies](https://learn.microsoft.com/dotnet/core/install/linux-ubuntu-install#dependencies).

The default filename is `package_version_architecture.deb` in the current directory. Use `--output` to set another file outside the publish directory. Package creation preserves an existing destination. The installed command is `/usr/bin/<package>`, and the application files live under `/usr/lib/<package>`.

Set `"compression": { "type": "zstd", "level": 3 }` in `deb.json` to choose the archive compression. Use `gzip` or `xz` with levels 0 through 9, `zstd` with levels -131072 through 22, `bzip2` with levels 1 through 9, or `none` without a level. Gzip level 0 produces an uncompressed archive. Omit `level` to use the compressor's default or omit `compression` to use the build host's default. Installing Zstandard packages requires dpkg 1.21.18 or later. Building with a nonnegative Zstandard level also requires that version.

For bzip2, put `bzip2` and `ar` on the build host's PATH. The package uses bzip2 for the payload and gzip for its control metadata so native Debian tools can read both. Negative Zstandard levels require `zstd` and `ar` on the build host. These optional tools are only used for their selected compression modes. [Debian archive format](https://manpages.debian.org/trixie/dpkg-dev/deb.5.en.html) · [dpkg-deb compression options](https://manpages.debian.org/trixie/dpkg/dpkg-deb.1.en.html#OPTIONS).

Test `sudo apt install ./your-package_1.0.0_amd64.deb`, launch from the application menu, then test upgrade and removal in a disposable environment. Keep the package name stable and increase its Debian version for an upgrade.

## Package for Fedora with RPM

Use the Sharpite CLI and `rpmbuild` on Linux. Fedora provides `rpmbuild` in the `rpm-build` package. Publish on a system compatible with the oldest target distribution, then use a fresh publish directory as input. For ARM64, replace `linux-x64` with `linux-arm64`.

```sh
dotnet publish -c Release -r linux-x64 --self-contained true -o ../linux-publish
sharpite bundle rpm --input ../linux-publish --manifest ./rpm.json
```

Adapt the [demo's RPM manifest](../../../../samples/Sharpite.Demo/packaging/linux/rpm.json). Set `package`, `name`, `version`, `license` and the published apphost filename in `executable`. `release` defaults to `1`. Increment it for a repack of the same upstream version. `epoch`, `description`, `maintainer` and `homepage` are optional. Provide a PNG `icon` relative to the manifest and list any URI `schemes` or existing `mimeTypes` the app accepts.

Sharpite declares the Fedora package names `gtk3` and `webkit2gtk4.1`. Declare all additional application and .NET dependencies explicitly in `depends`, including the .NET runtime if you publish framework-dependent. The manifest also accepts `recommends`, `provides`, `conflicts` and `obsoletes` as lists of RPM relations. The bundler preserves prebuilt binaries. [WebKitGTK on Fedora](https://packages.fedoraproject.org/pkgs/webkitgtk/webkit2gtk4.1/) · [RPM package dependencies](https://rpm.org/docs/latest/manual/dependencies.html).

The default filename is `package-version-release.arch.rpm` in the current directory. Use `--output` to choose another path outside the publish directory. The CLI infers `x86_64` or `aarch64` from the apphost, checks any separate adapter, and preserves existing destination files. It installs the app under `/usr/lib/<package>` and puts the launch command in `/usr/bin`.

Set `"compression": { "type": "zstd", "level": 3 }` in `rpm.json` to choose payload compression. Use `gzip` or `xz` with levels 0 through 9, `zstd` with levels 0 through 22, `bzip2` with levels 1 through 9, or `none` without a level. Omit `level` to use the compressor's default or omit `compression` to use the build host's default. The selected compressor must be available in the host's RPM build tools. [RPM payload flags](https://rpm.org/docs/latest/man/rpm-payloadflags.7).

RPM's payload flags support nonnegative Zstandard levels. Negative Zstandard levels are currently unsupported for RPM. The RPM builder generates the package's payload digest. Recompressing the finished RPM would invalidate that digest and any existing package signature.

On a disposable Fedora desktop, test `sudo dnf install ./your-package-1.0.0-1.x86_64.rpm` and launch from the application menu. Test URL or MIME activation if configured, then upgrade and remove the package. Sign release packages through your usual RPM signing workflow. [RPM distribution and signing guide](https://v2.tauri.app/distribute/rpm/).

## Package an AppImage

Publish a self-contained System webview app on a Linux build host with GTK 3 and WebKitGTK 4.1 development files. Use the oldest Linux baseline you intend to support and match the build host to the publish architecture. AppImages use the target desktop's system ABI, including glibc and graphics drivers. [Tauri's AppImage baseline guidance](https://v2.tauri.app/distribute/appimage/).

Put `linuxdeploy` and `appimagetool` on `PATH`. Their architecture-suffixed AppImage filenames also work once marked executable. Supply a local [AppImage type 2 runtime](https://github.com/AppImage/type2-runtime/releases) for the same architecture. [linuxdeploy](https://github.com/linuxdeploy/linuxdeploy/releases) · [appimagetool](https://github.com/AppImage/appimagetool/releases).

```sh
dotnet publish -c Release -r linux-x64 --self-contained true -o ../linux-publish
sharpite bundle appimage --input ../linux-publish --manifest ./appimage.json \
  --runtime ./runtime-x86_64 --output '../My App.AppImage'
'../My App.AppImage'
```

Adapt the [demo's AppImage manifest](../../../../samples/Sharpite.Demo/packaging/linux/appimage.json). Set `package`, `name`, `version`, the published `executable`, and a PNG `icon` relative to the manifest. The default output is `package-version-architecture.AppImage` in the current directory. Keep the published `libsharpite_native.so` beside the apphost, including when you use a single-file publish. The packager deploys GTK and WebKit libraries and helpers before copying the original publish so the apphost and adapter retain their bytes. Use `libraries` to name additional dynamically loaded libraries relative to the manifest.

Use `files` to include individual files and directories at explicit AppDir paths. The keys are destinations inside the image. Source paths are relative to the manifest unless you give an absolute path. For example, `"files": { "/usr/share/my-app/config.json": "assets/config.json", "/usr/share/my-app/examples": "examples" }` copies the file and the contents of the examples directory. The packager preserves file bytes and executable bits. It rejects links, special files, traversal, and collisions with generated or published files. [Tauri 2.13.1 AppImage file staging](https://github.com/tauri-apps/tauri/blob/tauri-v2.13.1/crates/tauri-bundler/src/bundle/linux/appimage/linuxdeploy.rs#L82-L89).

Set `bundleMediaFramework` to `true` to include GStreamer plugins installed on the build host and their scanner. This option uses the `gstreamer-1.0` pkg-config metadata. Include the plugins your app needs and check their redistribution terms. [GStreamer packaging guidance](https://v2.tauri.app/distribute/appimage/#multimedia-support-via-gstreamer).

Sharpite checks the scanner directory reported by pkg-config, then checks the system GStreamer library and libexec layouts for older packages. The build fails if no plugin or scanner is present. With the normal AppImage prerequisites, set `SHARPITE_APPIMAGE_TEST_MEDIA=1` when running `eng/test-appimage.sh` to check scanner discovery, packaged plugins and startup. Exercise the media formats your app needs separately.

To check actual audio playback, also set `SHARPITE_APPIMAGE_MEDIA_FEED` to a directory containing the local Sharpite package and `SHARPITE_APPIMAGE_MEDIA_VERSION` to its exact version. The probe checks the restored package digest and plays a one-second silent PCM WAV in the bundled WebKit browser. Populate the local NuGet cache with the target runtime pack and dependencies first. Set `SHARPITE_APPIMAGE_NUGET_CACHE` if that cache is outside `~/.nuget/packages`.

Use `APPIMAGE_EXTRACT_AND_RUN=1 './My App.AppImage'` on test hosts where FUSE mounting is unavailable. Test on a clean target desktop, including the bundled webview and any native sidecars or media formats you ship. The image carries its icon, launcher and optional `schemes`, `mimeTypes` and `fileAssociations` metadata for desktop integration. To update a manually distributed image, exit the app and replace the image file. To remove it, remove that file and any launcher your desktop integration registered. [AppImage runtime and extraction](https://docs.appimage.org/user-guide/troubleshooting/fuse.html).

## Publish a signed update feed

Use `AppUpdater` in managed code or [check from your frontend](#check-for-updates-from-your-ui) to download a verified package from an HTTPS feed. Your app chooses when to check, where to show the release and when to download it. Sharpite supports [AppImage replacement](#apply-an-appimage-update-in-place), [Windows installer handoff](#apply-a-windows-installer-update) and [macOS bundle replacement](#apply-a-macos-bundle-update-in-place).

Use a dedicated P-256 signing key and inject its private PEM into your release job through `SHARPITE_UPDATE_SIGNING_KEY`. Run `sharpite update public-key` in that job to obtain the public PEM. Embed the public PEM in the app and keep it stable across updates. Apply any required platform signing to your package before signing the feed.

```sh
sharpite update sign --app-id org.example.notes --target linux-x64-appimage \
  --version 1.4.0 --input './Notes.AppImage' \
  --url 'https://downloads.example.org/notes/1.4.0/Notes.AppImage' \
  --notes ./release-notes.md --output ./latest-linux-x64-appimage.json
```

Upload the artifact to its versioned URL before publishing the manifest to the app's feed URL. Use a separate target and feed per package and architecture. Use a separate target for prerelease channels if stable and prerelease installations should receive different releases. A static HTTPS site or a public release host with HTTPS redirects can serve the files.

Use the installed build's version and the same app ID and target used for signing. In this example, `publisherPublicKeyPem` is your embedded public key, `downloadDirectory` is an existing app-controlled directory, and `confirmDownload` is your application's confirmation UI.

```csharp
var updater = new AppUpdater("org.example.notes", "linux-x64-appimage", "1.3.0",
    new Uri("https://downloads.example.org/notes/latest-linux-x64-appimage.json"),
    publisherPublicKeyPem);
var release = await updater.CheckAsync(cancellationToken);
if (release is not null && await confirmDownload(release.Version, release.Notes, release.Size))
{
    var file = Path.Combine(downloadDirectory, $"Notes-{release.Version}.AppImage");
    await updater.DownloadAsync(release, file, cancellationToken: cancellationToken);
}
```

`CheckAsync` returns null for equal or older versions. It throws for invalid feeds, signatures and app or target mismatches. Treat release notes as text or render them with a sanitizer. `DownloadAsync` takes an optional `IProgress<long>` for bytes received. It only creates the final file after the signed size and digest match. It leaves an existing destination intact and removes temporary data on cancellation or verification failure. On Linux, packages downloaded this way start without execute permissions.

Format 1 stores Base64 fields named `payload` and `signature`. The signature uses ECDSA P-256 with SHA-256 and the fixed-width IEEE P1363 encoding over the exact UTF-8 payload bytes. The payload binds the app ID, target, version, HTTPS artifact URL, byte length, SHA-256 digest and optional release notes. The feed is capped at 256 KiB. Checks time out after 30 seconds and downloads after 30 minutes. [Signature encoding in .NET](https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.dsasignatureformat?view=net-11.0).

## Discover updates from GitHub Releases

Publish a GitHub release with a semantic version tag such as `v1.4.0`. Upload each package and attach the corresponding manifest as `latest-{target}.json`. Sign the package with `sharpite update sign` using the version in the tag without the `v` prefix. For a public package, pass its GitHub release asset download URL to `--url`. [GitHub releases](https://docs.github.com/en/rest/releases/releases) · [GitHub release assets](https://docs.github.com/en/rest/releases/assets).

```csharp
builder.Identity("org.example.notes", "Notes", installedVersion)
    .UseUpdateSources(publisherPublicKeyPem, [new GitHubUpdateSource("example/notes")]);
```

By default, the source checks GitHub's latest published stable release. Set `GitHubUpdateOptions.IncludePrereleases` to consider published prereleases alongside stable releases. In this mode, the source compares matching tags by SemVer precedence across the release listing. Set `ManifestAssetName` to choose a different manifest filename for a target or channel. Sharpite accepts the release after verifying the manifest signature, application ID, package target and version.

For private repositories, supply a runtime `AccessToken` callback with contents read access. Upload the artifact first to obtain its release asset ID, then sign the stable REST URL `https://api.github.com/repos/OWNER/REPO/releases/assets/ASSET_ID`. Sharpite sends credentials to the configured repository's API routes and follows binary redirects without credentials. For GitHub Enterprise Server, set `ApiBase` to the server's HTTPS REST base, such as `https://git.example.org/api/v3/`. [Release asset permissions](https://docs.github.com/en/rest/releases/assets#get-a-release-asset).

Use an ordered list in `UseUpdateSources` or `AppUpdater.FromSources` to fall back to another source after a missing release or a network failure. `UpdateSource.Https` wraps a static manifest URL. `UpdateSource.Resolve` receives the app ID, target and installed version, and can return a signed manifest URL from your own release service. The check stops at the first verified newer release or reports a signature or metadata error. All configured sources use the same pinned publisher key.

### Discover a signed release through Wails

`WailsUpdateSource` is an opt-in discovery adapter for the [Wails update manifest protocol](https://wails.io/reference/update-manifest/). It maps Sharpite targets to Wails platform/architecture values, requests the endpoint with `platform`, `arch`, `version` and optional `channel`, then looks for this publisher-owned sidecar mapping:

```json
{
  "metadata": {
    "sharpite": {
      "manifest": "https://updates.example/releases/latest-linux-x64-appimage.json",
      "target": "linux-x64-appimage",
      "artifact": "https://updates.example/releases/Sharpite-1.4.0-linux-x64.AppImage"
    }
  }
}
```

Configure it alongside other ordered sources:

```csharp
builder.UseUpdateSources(publisherPublicKeyPem,
    [new WailsUpdateSource(new Uri("https://updates.example/check/{{platform}}/{{arch}}"), "stable")]);
```

To serve several Sharpite targets from one endpoint, use `metadata.sharpite.targets` with a property for each exact package target, such as `win-x86-msi` and `win-x86-nsis`. Each entry supplies its own absolute HTTPS `manifest` and `artifact` URLs. The artifact must appear in the Wails artifact list for the matching platform and architecture.

Sharpite verifies the HTTPS sidecar with its pinned P-256 key and checks the signed app ID, target, release version and artifact URL. If the Wails artifact specifies a size, it must match the signed size. The download uses the signed size and SHA-256 digest. Sharpite requires a sidecar to authenticate the release. `204 No Content` and `404 Not Found` mean no release.

## Discover updates from an AppCast

`AppCastUpdateSource` discovers releases from an HTTPS Sparkle RSS feed. Add a Sharpite target and a link to the signed manifest on each enclosure. The enclosure URL must match the artifact URL inside that manifest.

```xml
<rss xmlns:sparkle="http://www.andymatuschak.org/xml-namespaces/sparkle"
     xmlns:sharpite="https://sharpite.dev/xml-namespaces/update">
  <channel><item>
    <enclosure url="https://updates.example.org/notes/notes.AppImage"
      sparkle:version="1.4.0" sparkle:os="linux"
      sharpite:target="linux-x64-appimage"
      sharpite:manifest="https://updates.example.org/notes/1.4.0.json" />
  </item></channel>
</rss>
```

```csharp
builder.UseUpdateSources(publisherPublicKeyPem,
    [new AppCastUpdateSource(new Uri("https://updates.example.org/notes/appcast.xml"))]);
```

The source selects the newest stable semantic version for the exact target. Set `IncludePrereleases = true` to include previews. The `sparkle:shortVersionString` field takes precedence over `sparkle:version`. An optional `sparkle:os` must match `windows`, `macos`, or `linux`. The manifest must match the selected version, app ID, target and enclosure URL. Sign it using the [signed feed workflow](#publish-a-signed-update-feed). A Sparkle signature alone cannot authenticate a Sharpite update.

## Distribute updates through Keygen

Use `KeygenUpdateSource` to check for releases the installed app is eligible to download. Set the same semantic version in Sharpite and the Keygen release. The source checks the installed version using Keygen's upgrade endpoint and uses the returned release to retrieve the signed manifest for the current package. [Keygen release upgrades](https://keygen.sh/docs/api/releases/#releases-upgrade).

```csharp
builder.Identity("org.example.notes", "Notes", installedVersion)
    .UseUpdateSources(publisherPublicKeyPem, [new KeygenUpdateSource("notes-example", new()
    {
        Product = keygenProductId,
        Channel = "stable",
        LicenseKey = cancellationToken => licenses.ReadLicenseKeyAsync(cancellationToken)
    })]);
```

In this example, `keygenProductId` is the Keygen product UUID and `licenses` is the app's license store. For Open distribution, leave both credential callbacks unset. For licensed distribution, supply a license key or use `AccessToken` with an entitled runtime token. An explicit authorization denial ends the check with an error. Set `Package` to disambiguate a Keygen package and `Constraint` to pass a version constraint such as `1.0`. Keygen supports `stable`, `rc`, `beta`, `alpha` and `dev` channels. [Keygen authentication](https://keygen.sh/docs/api/authentication/) · [Keygen release channels](https://keygen.sh/docs/api/channels/).

Upload each finished package to the Keygen release. Use its stable API URL, `https://api.keygen.sh/v1/accounts/ACCOUNT/artifacts/ARTIFACT_UUID`, as the `--url` when you sign the package. Upload the resulting manifest to the same release as `latest-{target}.json`, then publish the release. You can override the manifest filename with `ManifestAssetName`. For a self-hosted instance, set `ApiBase` to its HTTPS API base, including `/v1/` if applicable. Sharpite sends credentials to the configured account's API for the update request and artifact ID downloads. Redirected storage requests carry no Keygen credentials. [Keygen artifact downloads](https://keygen.sh/docs/api/artifacts/#artifacts-retrieve).

## Use the built-in updater window

Configure `UseUpdateFeed` and call `await app.ShowUpdateWindowAsync()` from a managed command while the app is running. The built-in window checks the installed version, shows the release notes and download size, lets the user cancel a download, and asks them to install and restart once the package is verified. It follows the system's light or dark appearance.

```csharp
builder.Identity("org.example.notes", "Notes", installedVersion)
    .UseUpdateFeed(publisherPublicKeyPem, target =>
        new Uri($"https://downloads.example.org/notes/latest-{target}.json"))
    .ScheduleUpdateChecks(TimeSpan.FromHours(6));
```

`ScheduleUpdateChecks` is optional. When configured, the first check runs after the interval. Up-to-date results stay in the background. A newer release opens the updater once per version in the current app session. Download and installation each require the user's action. A failed check is reported through `app.Error`, and the next interval tries again. Both manual and scheduled updates use the same signed feed and package checks as the [frontend API](#check-for-updates-from-your-ui).

## Check for updates from your UI

Configure the feed in managed code and grant updater permissions to the local window that presents releases. The host chooses the package target from the running app and keeps the feed URL, publisher key and installer format in managed code. Set `WindowsInstallerKind.Msi` when you distribute an MSI. Setup EXE is the default.

```csharp
builder.Identity("org.example.notes", "Notes", installedVersion)
    .UseUpdateFeed(publisherPublicKeyPem, target =>
        new Uri($"https://downloads.example.org/notes/latest-{target}.json"))
    .MainWindow(window => window.AllowDesktop(DesktopAccess.UpdaterCheck | DesktopAccess.UpdaterInstall));
```

`isAvailable()` indicates whether this launch supports the configured installer. It returns false for launches such as a development app without an installable package. `check()` returns null for equal or older versions, or a release with its version, notes, byte count and an opaque ID. Use `UpdaterCheck` alone in a window that only needs to display the latest version.

The following handler uses two confirmations and a native HTML `<progress>` element. Pass an `AbortController` signal to stop a pending download from a Cancel button.

```js
import { desktop } from './sharpite/bindings.js';

async function checkForUpdates(progress, signal) {
  const { updater } = desktop;
  if (!await updater.isAvailable()) return;
  const release = await updater.check();
  if (!release || !window.confirm(`Download version ${release.version}?\n\n${release.notes ?? ''}`)) return;

  const stop = updater.onProgress(event => {
    if (event.id !== release.id) return;
    progress.max = event.total;
    progress.value = event.received;
  });
  try {
    await updater.download(release.id, signal);
  } finally {
    stop();
  }
  if (window.confirm(`Close the app and install version ${release.version}?`))
    await updater.install(release.id);
  else
    await updater.discard(release.id);
}
```

Progress reports bytes received. Wait for the download to resolve before enabling Install because the host is still verifying and staging the package after the last byte arrives. Handle rejected calls in the UI and show release notes as text or use a sanitizer. A successful new check, explicit discard, or document retirement releases the previous staging directory. Save frontend state before calling `install()` because installation starts app shutdown.

## Apply an AppImage update in place

Set the application's ID and build-time semantic version with `builder.Identity("org.example.notes", "Notes", installedVersion)`. Each release must use a Sharpite build that supports the AppImage startup handshake. Use the same ID and exact new version when signing the feed. Keep each image in a user-owned, writable directory on a filesystem that supports hard links, file locks and atomic rename.

Call the updater from a managed action such as a **Check for Updates** menu item. Ask the user to confirm the release before applying it.

```csharp
if (OperatingSystem.IsLinux() && app.AppImageUpdateTarget is { } target)
{
    var updater = new AppUpdater(app.Info.Id, target, app.Info.Version,
        new Uri($"https://downloads.example.org/notes/latest-{target}.json"),
        publisherPublicKeyPem);
    var release = await updater.CheckAsync(cancellationToken);
    if (release is not null && await confirmDownload(release.Version, release.Notes, release.Size))
    {
        await app.ApplyAppImageUpdateAsync(release, cancellationToken: cancellationToken);
    }
}
```

Sharpite stages and authenticates a matching type 2 AppImage, waits for app shutdown, then replaces the image at its original path and restarts it with the original arguments and working directory. The old image is retained as `previous.AppImage` inside a private update directory beside the installed image. `ApplyAppImageUpdateAsync` returns this backup path once the restart is scheduled.

The replacement has 45 seconds to report its app ID and version after its first window is ready or its windowless host starts. If launch or readiness fails, Sharpite restores and relaunches the previous image and reports the failure from `Run`. Keep any app-data migrations compatible with rollback during this startup period. Recovery restores the application image. Data written by app code has its own lifecycle. [Linux atomic rename](https://man7.org/linux/man-pages/man2/rename.2.html).

## Apply a Windows installer update

Set `<SharpiteWindowsUpdater>true</SharpiteWindowsUpdater>` in the app project. The publish embeds a helper for the selected Windows architecture and still supports single-file and Native AOT output. Set the app ID and current semantic version with `builder.Identity`. Package a self-contained publish as an [MSI or NSIS installer](#package-for-windows-with-nsis-or-msi) that updates the existing install path. Keep the setup process alive until installation completes and let Sharpite relaunch the app.

Sign the finished installer with `sharpite update sign`, using the corresponding target `win-x86-msi`, `win-x64-msi`, `win-arm64-msi`, `win-x86-exe`, `win-x64-exe` or `win-arm64-exe`. Use a separate signed feed for each target. Apply your normal Windows code signing before signing the feed.

Machine-wide releases use separate signed target names such as `win-x64-machine-msi` and `win-x64-machine-exe`. Substitute `x86`, `x64` or `arm64` for the package architecture. Use a matching machine target only for a package you built for all users. The target records the publisher's scope declaration. The current installer updater declines machine-wide feed targets before staging or shutdown. Applying these feeds in-app requires a protected installer handoff.

```csharp
var kind = WindowsInstallerKind.Exe;
if (OperatingSystem.IsWindows() && app.GetWindowsInstallerUpdateTarget(kind) is { } target)
{
    var updater = new AppUpdater(app.Info.Id, target, app.Info.Version,
        new Uri($"https://downloads.example.org/notes/latest-{target}.json"),
        publisherPublicKeyPem);
    var release = await updater.CheckAsync(cancellationToken);
    if (release is not null && await confirmDownload(release.Version, release.Notes, release.Size))
    {
        var resultPath = await app.ApplyWindowsInstallerUpdateAsync(release, kind,
            cancellationToken: cancellationToken);
        // Save resultPath with the app's local settings if the next launch needs to show the outcome.
    }
}
```

The helper waits for the current process to exit successfully. It rechecks the staged digest and runs setup. MSI uses Windows Installer's passive display with automatic system restart disabled. EXE installers control their own prompts and Windows elevation. After setup exits successfully, the helper starts the app from its original path with its original arguments and working directory. Reboot-required and unsuccessful installers leave the app closed. Package installation and rollback follow the installer's own rules. [Windows Installer command options](https://learn.microsoft.com/en-us/windows/win32/msi/standard-installer-command-line-options).

The EXE helper starts setup with its default arguments. For an unattended NSIS update, include a trusted `.nsh` containing `SilentInstall silent` through the package manifest's `nsis.installerHooks` field before you build and sign the installer. This sets the package's default install mode, including when someone launches it directly. [NSIS silent install directive](https://nsis.sourceforge.io/Reference/SilentInstall).

`ApplyWindowsInstallerUpdateAsync` returns the reserved path of a local JSON result. It contains a `stage` such as `complete`, `verify`, `installer-start`, `installer-exit`, `reboot-required` or `restart`, and the numeric Windows or installer `code`. The file appears when the helper finishes. Keep it if you need to diagnose an update. Once the helper has exited, its temporary directory can be removed.

## Apply a portable Windows update in place

Set `<SharpiteWindowsUpdater>true</SharpiteWindowsUpdater>` in the project and publish a self-contained single-file app or a Native AOT executable. For a custom single-file project, set `<IncludeNativeLibrariesForSelfExtract>true</IncludeNativeLibrariesForSelfExtract>` so the bundle includes the native adapter. Portable replacement requires Windows 10 version 1709 or later and a writable local NTFS directory. Publish companion files that are compatible with the executable versions on this update channel.

Set the app identity and semantic version with `builder.Identity`. Sign the finished executable for `win-x86-portable`, `win-x64-portable` or `win-arm64-portable` using [the signed feed workflow](#publish-a-signed-update-feed). Select the portable package when configuring the built-in updater.

```csharp
builder.Identity("org.example.notes", "Notes", installedVersion)
    .UseUpdateFeed(publisherPublicKeyPem, target =>
        new Uri($"https://updates.example.org/notes/latest-{target}.json"),
        WindowsInstallerKind.Portable);
```

In a managed update flow, use `GetWindowsInstallerUpdateTarget(WindowsInstallerKind.Portable)` to select the target and `ApplyWindowsInstallerUpdateAsync(release, WindowsInstallerKind.Portable)` after confirmation. The helper waits for a successful shutdown, verifies the staged executable again, retains `previous.exe` beside its `result.json`, and replaces the executable at its original path. It relaunches with the original arguments and working directory. If the replacement fails to report readiness, the helper restores and relaunches the previous executable. [Windows file replacement](https://learn.microsoft.com/en-us/windows/win32/fileio/moving-and-replacing-files).

## Apply a macOS bundle update in place

Use the same bundle ID and three-part release version in your macOS packaging manifest and `builder.Identity`. Sign the entire `.app`, notarize it, and staple the ticket to the app before archiving it. Sign a separate feed for each running architecture using `osx-x64-app` or `osx-arm64-app`. A universal bundle can serve both feeds from the same artifact URL. [Apple distribution signing](https://developer.apple.com/documentation/xcode/creating-distribution-signed-code-for-the-mac/) · [Apple notarization and stapling](https://developer.apple.com/documentation/security/customizing-the-notarization-workflow).

```sh
COPYFILE_DISABLE=1 /usr/bin/tar -czf ./Notes.app.tar.gz -C ./publish 'Notes.app'
sharpite update sign --app-id org.example.notes --target osx-arm64-app \
  --version 1.4.0 --input ./Notes.app.tar.gz \
  --url 'https://downloads.example.org/notes/1.4.0/Notes.app.tar.gz' \
  --output ./latest-osx-arm64-app.json
```

Use one `.app` at the archive root, including its signature and stapled ticket files. Keep installable builds in a folder the app can update, such as a user-owned Applications folder on APFS. The volume must support atomic exchange of two directory names. [Apple volume swap support](https://developer.apple.com/documentation/foundation/urlresourcekey/volumesupportsswaprenamingkey).

```csharp
if (OperatingSystem.IsMacOS() && app.MacBundleUpdateTarget is { } target)
{
    var updater = new AppUpdater(app.Info.Id, target, app.Info.Version,
        new Uri($"https://downloads.example.org/notes/latest-{target}.json"),
        publisherPublicKeyPem);
    var release = await updater.CheckAsync(cancellationToken);
    if (release is not null && await confirmDownload(release.Version, release.Notes, release.Size))
    {
        await app.ApplyMacBundleUpdateAsync(release, cancellationToken: cancellationToken);
    }
}
```

After verifying the archive, Sharpite stages the bundle beside the install location. It verifies the bundle ID, version, architecture, and code signature against the installed app's designated signing requirement, then runs the macOS distribution assessment on the staged app. If staging succeeds, Sharpite waits for app shutdown, atomically exchanges the bundles, and restarts the app with its original arguments and working directory. The old bundle stays at the backup path returned when the restart is scheduled. If the replacement fails the 45-second startup check, Sharpite restores and relaunches the old bundle. Keep app-data migrations compatible during that startup window. Mac App Store builds use the App Store update workflow. [Apple designated requirements](https://developer.apple.com/library/archive/technotes/tn2206/).

## Package for Arch Linux

Run the Sharpite CLI as an unprivileged user on Arch with `base-devel`, `makepkg` and `bsdtar` available. Start with a Linux publish for the target architecture. The bundler preserves the apphost, native adapter, and any shipped sidecars. It declares GTK 3 and WebKitGTK 4.1 as package dependencies. Add other runtime requirements for your publish and backend to `depends`. [Arch packaging tools](https://man.archlinux.org/man/core/pacman/makepkg.8.en) · [Arch WebKitGTK package](https://archlinux.org/packages/extra/x86_64/webkit2gtk-4.1/).

```sh
dotnet publish -c Release -r linux-x64 --self-contained true -o ../linux-publish
sharpite bundle pacman --input ../linux-publish --manifest ./pacman.json --output ../arch-release
sudo pacman -U ../arch-release/your-app-bin-1.0.0-1-x86_64.pkg.tar.zst
```

Adapt the [demo's Pacman manifest](../../../../samples/Sharpite.Demo/packaging/linux/pacman.json). Set `package` to the app's command name and `executable` to its published apphost filename. Set `version`, `name`, and `license`. The Arch package name defaults to `<package>-bin`, and `release` defaults to `1`. Set `packageName` to override the Arch package name. Use `epoch` for Arch version ordering when needed. The manifest also accepts `homepage`, `description`, `maintainer`, `icon`, `licenseFile`, `changelog`, `installScript`, `optDepends`, `provides`, `conflicts`, and `replaces`. File paths are relative to the manifest. [PKGBUILD reference](https://man.archlinux.org/man/core/pacman/PKGBUILD.5.en).

Set `files` to place files and directories at explicit paths in the package. For example, `"files": { "/usr/share/my-app/config.json": "assets/config.json", "/usr/share/my-app/examples": "examples" }` copies the file and the contents of the examples directory into both the binary package and its checksummed AUR source archive. Source paths are relative to the manifest unless absolute. The packager preserves file bytes and executable bits. It rejects links, special files, traversal, collisions with generated or published files, and destinations reserved for pacman metadata. Use `installScript` for install and upgrade hooks. [Tauri 2.13.1 Pacman file staging](https://github.com/tauri-apps/tauri/blob/tauri-v2.13.1/crates/tauri-bundler/src/bundle/linux/pacman.rs#L68-L89).

The output directory contains the package, `PKGBUILD`, `.SRCINFO`, and a checksummed `.tar.gz` payload. Give `--output` a new directory outside the publish. The packager uses `makepkg` to build the package without installing its runtime dependencies on the build host. `pacman -U` checks those dependencies when you install it. Verify the app launcher, URL or file handling, upgrade, and removal on a disposable Arch system.

### Publish a binary AUR recipe

Set `sourceUrl` to the public HTTPS address where the generated `.tar.gz` payload will live. The recipe pins its SHA-256 checksum. Use `--recipe-only` to produce the payload, `PKGBUILD`, and `.SRCINFO` without building a `.pkg.tar.zst`. The recipe targets the architecture of the publish used to generate it.

Upload the payload to the `sourceUrl` release location. Include `PKGBUILD`, `.SRCINFO`, and any generated `.install` or `.changelog` files in the AUR repository. Keep the payload and compiled package in release storage. Test from a fresh recipe checkout with `makepkg --verifysource` and `makepkg` before publishing. Regenerate the metadata every time the release or source archive changes. [AUR submission guidelines](https://wiki.archlinux.org/title/AUR_submission_guidelines).

## Register file associations

For app-owned document types, add `fileAssociations` to a Windows NSIS or MSI, Debian, RPM, Pacman, AppImage or macOS app manifest. List file extensions without the leading dot. Use a unique MIME type and keep these identifiers stable across releases.

```json
{
  "fileAssociations": [
    {
      "name": "Notes Document",
      "mimeType": "application/vnd.example.notes",
      "extensions": ["mynote"]
    }
  ]
}
```

- Debian, RPM, and Pacman bundles install a shared MIME declaration and add its types to the desktop launcher. AppImages carry the same metadata inside the image. Keep using `mimeTypes` for existing MIME registrations. The installed desktop's MIME and application caches handle recognition and default app selection. [Shared MIME-info specification](https://specifications.freedesktop.org/shared-mime-info/latest/ar01s02.html).
- macOS bundles advertise the document types and export their content identifiers in `Info.plist`. Set `typeIdentifier` to supply a reverse-DNS identifier, or keep the default bundle identifier followed by the first extension. `role` defaults to `Viewer` and also accepts `Editor`. For existing content types or custom declarations, supply the relevant properties through `infoPlist`. [Apple document types](https://developer.apple.com/documentation/bundleresources/information-property-list/cfbundledocumenttypes).
- For [NSIS or MSI](#package-for-windows-with-nsis-or-msi), the installer registers the declared handler with the published apphost. Windows manages the default app for each extension. [Windows default apps](https://support.microsoft.com/en-us/windows/apps/change-default-apps-in-windows).
- For MSIX, set `fileAssociations` in [generated metadata](#generate-the-msix-manifest-and-artwork) or add a `windows.fileTypeAssociation` extension to an authored manifest. The `Parameters` attribute passes the selected path as one quoted argument. [Microsoft packaged app file associations](https://learn.microsoft.com/windows/apps/desktop/modernize/integrate-packaged-app-with-file-explorer).

Use the same extension in [`HandleFileExtension`](../desktop/activation.md#open-associated-documents) to receive document opens at runtime.

## Choose a target

For a self-contained Windows x64 app, include the .NET runtime in the output.

```sh
dotnet publish -c Release -r win-x64 --self-contained true -o ../publish/win-x64
```

Use `linux-x64`, `osx-x64` or `osx-arm64` for other supported targets. Use a separate output directory for each platform and backend. For [bundled Chromium](../desktop/chromium.md), keep the complete `chromium/` folder next to the executable, including licenses and executable permissions.

## Native AOT

Native AOT is off by default. Install the [native compiler prerequisites](https://learn.microsoft.com/dotnet/core/deploying/native-aot/) on your target platform and opt in during publish. Use `linux-x64` on Linux.

```sh
dotnet publish -c Release -r win-x64 -p:PublishAot=true
```

### Interactive Razor preview

Sharpite 0.1.6 adds opt-in Native AOT for Razor and Razor Interop on Windows x64 and Linux x64 with the System webview. [Upgrade your app](../getting-started/nuget.md#upgrade-an-existing-app) before using the publish command above. With earlier releases, leave `PublishAot` off or pass `-p:PublishAot=false` for a managed build.

In the preview, `SHARPITE001` is an informational reminder. A basic Razor counter needs no extra setup. [Register generated JSON metadata](../frontend/razor-interop.md#native-aot-and-custom-payloads) for custom types passed through Blazor JavaScript interop. Keep the Blazor WebView version supplied by `Sharpite.Razor`. AOT and trimming warnings from Blazor can still appear.

Run the published executable on each target. Exercise the first render, clicks, callbacks and navigation. If a custom component fails, compare with a managed publish and check your JSON registrations.

## Frontend assets

Pass these optional properties to `dotnet publish -c Release`. You can combine them.

| Publish option | Behavior |
| --- | --- |
| `-p:SharpiteAssetMode=External` | Include `frontend/` beside the application. Keep its `.sharpite-assets` manifest and matching generated bindings together. The contract check detects incompatible generated declarations. It does not authenticate modified files. |
| `-p:SharpiteObfuscateJavaScript=true` | During Release publish, rename local identifiers. Vite starters include the required tool. For HTML, run `bun add -d rolldown` in `frontend/`. Dynamic scope can make a file ineligible. |
| `-p:SharpiteMinifyHtmlCss=true` | Apply conservative whitespace trimming to HTML and CSS during Release publish. |

These options are off by default. Neither native compilation nor JavaScript obfuscation protects secrets. Keep credentials out of distributed application files.
