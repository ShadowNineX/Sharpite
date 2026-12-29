# Platform test matrix

A working JavaScript call proves the bridge delivered a request. Native window attachment, interaction with the shell and cleanup are separate checks. Use this matrix to see which layer a test exercises and which actions still need a desktop.

## Run the suites

Run in PowerShell from a checkout with the [build prerequisites](building.md). Close other copies of the demos to avoid sharing a Chromium profile.

```powershell
pwsh ./eng/build.ps1 -Test -Pack -PublishTests
pwsh ./eng/test-razor-interop.ps1
# After building the optional Chromium runtime for this platform
pwsh ./eng/test-chromium.ps1
```

For fast checks after the first build, run `dotnet test --solution Sharpite.slnx --no-build`, `bun run --cwd web check` and `bun run --cwd web test`. A generated project should also pass a clean [package installation](../src/content/getting-started/nuget.md) outside the checkout.

The managed desktop tests copy the already-built, matching host native adapter from `artifacts/native/<rid>/`. Build the adapter first; filesystem tests require its native file operations even without a graphical session. Windows tray tests verify successful registration and recovery when the shell accepts an icon. If registration fails, they check taskbar absence or run an independent Windows SDK tray registration probe built by `eng/build.ps1 -Test`. A native refusal permits the unavailable fallback; native success or a probe error fails the managed test. A fallback is not qualification of interactive tray recovery; retain that check on a desktop that accepts registration.

Run `bun run --cwd docs build` to check links, search entries, README images and package pins against `Directory.Build.props`. The package tests compile the [Razor counter](../src/content/frontend/razor.md) and [round trip](../src/content/frontend/bindings.md) directly from their Markdown code blocks. If a section moves, update [the snippet checks](../../eng/test-doc-examples.ps1) too.

## Desktop package qualification

After building and restoring the checkout, pack a local candidate and test its installed CLI and templates in disposable consumers. On Windows, `-SmokeWindowsSystem` adds a live WebView2 check. [Package probe](../../eng/test-packages.ps1).

```powershell
$candidate = '0.1.0-desktopcheck.3'
$packages = 'artifacts/desktop-readiness/packages'
pwsh ./eng/pack.ps1 -NoRestore -Version $candidate -OutputDirectory $packages
pwsh ./eng/test-packages.ps1 -Packages $packages -Version $candidate -SmokeWindowsSystem
```

Candidate `0.1.0-desktopcheck.3` used the runtime from `4f5c2c0` and the starter sources committed as `5e84753`. It passed on Windows x64 with .NET SDK 11.0.101, Bun 1.4.5 and Node.js 26.12.1. The HTML, Vite, React, Vue, Svelte, Razor and Razor Interop starters each generated bindings and built in Debug and Release. The five Vite-based starters passed their app and tooling type checks. The HTML and Razor starters each published a single Windows GUI executable. The installed HTML starter ran a development session on WebView2 Evergreen 159.0.4402.72. The page received the expected Windows x64 OS information and a denial for an operation outside its grant.

Launch the generated Vite, React, Vue and Svelte starters in Release and use **Say hello** with the default name. Each window should display **Hello, Tails!** after submission. All four passed on WebView2 Evergreen 159.0.4402.72 with Windows UI Automation and a separate disposable browser profile for each app.

### Cross-publish build hooks

With an installed HTML starter and its parent `NuGet.Config` pointing to the local candidate feed and dependency sources, run the focused cross-publish check from a Linux x64 build host:

```powershell
pwsh ./eng/test-installed-build-hooks.ps1 -Project /path/to/consumer/App -Version 0.1.6 -CrossRuntime win-x64 -CrossPublishOnly
```

The probe copies the consumer, publishes it as a framework-dependent Windows x64 app, checks that the hook receives the target RID and Release configuration, verifies the x64 PE apphost, and confirms that a failing hook stops publication. It does not execute the foreign app. Omit `-CrossPublishOnly` to also run the existing host build and watched-development checks.

The focused probe passed from Ubuntu 26.04 WSL x64 with .NET SDK 11.0.101 and a workspace-local `Sharpite` 0.1.6 package. The combined cross-publish and watched-development probe also passed from the Linux filesystem; its file-watch restart timed out on the mounted Windows filesystem. Other cross-build hosts and CLI entry points remain unqualified.

### Installed app automation

The [package probe](../../eng/test-packages.ps1) creates a disposable installed Vite starter and passes it to [test-automation.ps1](../../eng/test-automation.ps1). The automation test edits that starter, so use a disposable copy with its parent `NuGet.Config`, restored packages and frontend dependencies. On Linux, run it in a graphical session with D-Bus. It checks synthetic DOM input and drag, registered events and generated calls, MCP tool allowlisting, session teardown, and release and publish rejection.

Ubuntu 26.04 WSLg x64 passed these checks with a local 0.1.6 candidate, WebKitGTK, .NET SDK 11.0.101, Bun 1.4.5 and Node.js 24.24.0. The installed Vite archive identified commit `379513b7ac442b1825f0df071aaaf394e964f3f8`. The test used a private profile and D-Bus session; Mesa reported unavailable GPU access and WebKit fell back. This run did not exercise a wait timeout.

## Windows installer qualification

Run `pwsh -NoProfile -File eng/test-windows-installers.ps1 -PublishedDirectory artifacts/demo-aot` with a Windows demo publish and both compilers on `PATH`. This builds two versions of each current-user installer. Set `-Scope perMachine` for the per-machine build. Add `-WithSandbox` to exercise the installation lifecycle in a disposable guest using `wsb.exe`, available with the newer Windows Sandbox on Windows 11 version 24H2 and later. Supply `-SandboxWebView2Runtime <extracted-runtime-directory>` to use Microsoft's Fixed Version runtime in the guest. Close any previous Windows Sandbox before running the probe. [Windows installer probe](../../eng/test-windows-installers.ps1) · [Windows Sandbox CLI](https://learn.microsoft.com/en-us/windows/security/application-security/application-isolation/windows-sandbox/windows-sandbox-cli) · [Fixed Version WebView2 Runtime](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/distribution#the-fixed-version-distribution-mode).

WiX 5.0.2 built x64 and ARM64 MSI fixtures for both scopes. Database inspection checked the shell registrations, installer icon, Start menu shortcut and preservation of literal filenames. Validation passed, with ICE91 warnings for the intentionally per-user install paths. [Windows Installer ICE91](https://learn.microsoft.com/en-us/windows/win32/msi/ice91).

NSIS 3.13 built x64 setup packages for both scopes with warnings treated as errors, using fixtures with literal dollar signs and preprocessor-like payload filenames. The Windows SDK manifest tool verified `requireAdministrator` on the per-machine x64 setup and `asInvoker` on a current-user ARM64 build made with a Windows SDK ARM64 executable fixture. The ARM64 package still needs an install and launch on ARM64 Windows.

The integrated fixture used bundler commit `2e5a2ef` to build versions 1.0.0 and 1.1.0 in both formats and both scopes from a self-contained Windows x64 `Sharpite.Demo` publish with NSIS 3.13 and WiX 5.0.2. The demo MSIs also passed WiX validation. Inspection with 7-Zip confirmed the Unicode NSIS format, embedded apphost and correct version-specific payload markers in both current-user setups. The apphost extracted from one NSIS setup matched the published SHA-256 digest and passed the WebView2 smoke with a private profile.

The [local Windows x64 Sandbox runs](../ai/desktop-evidence.md#installer-and-universal-app-checks) passed setup, installed launch, upgrade, shell activation and uninstall in separate current-user and per-machine guests. The hosted runs also passed both scopes on x64, x86 under WOW64 and native ARM64.

Publish two versions of a disposable Windows app with the same installer ID, scope and MSI upgrade code. Build the [NSIS and MSI packages](../src/content/reference/publishing.md#package-for-windows-with-nsis-or-msi), install the first version and launch its Start menu entry. Compare the installed payload with the publish folder. Open a registered URL and a registered document whose path contains spaces. Upgrade and repeat activation on the newer version. Then uninstall, check that the launcher and owned registrations are removed, and check that user data survives. Use a disposable Windows installation for the per-machine case.

## MSI localization qualification

With WiX on `PATH`, run `pwsh -NoProfile -File eng/test-windows-msi-localization.ps1 -Cli <Sharpite.Cli.dll> -AppHost <matching-exe> -Architecture x64 -WorkDirectory <existing-output-directory>`. Repeat for `x86` and `arm64` with matching apphosts. Add `-WithRuntimeFloor` when the CLI build includes the corresponding native WebView2 version checker. The fixture inspects language, message, product, component and upgrade tables without installing the packages.

The [localization lifecycle fixture](../../eng/test-windows-msi-localization-lifecycle.ps1) uses the same inputs and requires `-BuildOnly` or `-WithCiGuest`. Package-only mode is available locally. The hosted mode checks same-version locale rejection, upgrade to a newer locale, persisted data and uninstall for its own per-user product. [MSI localization options](../src/content/reference/publishing.md#localize-an-msi-package).

## Evergreen WebView2 installer qualification

On Windows, put `makensis.exe`, `wix.exe` and `7z.exe` on `PATH` and run `pwsh -NoProfile -File eng/test-windows-webview2-installer.ps1 -PublishedDirectory <app-publish> -RuntimeInstaller <microsoft-installer.exe> -Executable <App.exe> -Mode embeddedBootstrapper -Scope currentUser`. Repeat with `-Mode offlineInstaller` using the standalone Microsoft installer and with `-Scope perMachine` for machine scope. This probe builds and inspects the packages, compares the embedded hashes, checks the MSI action and rejects an incorrect digest. [Evergreen installer manifest](../src/content/reference/publishing.md#include-the-evergreen-webview2-installer) · [Evergreen installer probe](../../eng/test-windows-webview2-installer.ps1).

NSIS 3.13 and WiX 5.0.2 compiled synthetic x64 packages for `currentUser` with `embeddedBootstrapper`, `perMachine` with `offlineInstaller`, and the default skip flow. Offline inspection verified the embedded executable digests and the absence of a prerequisite in the default packages. MSI database inspection also verified the scoped registry locators and checked deferred `/silent /install` action after old-product removal and before file installation. The prerequisite was absent from the MSI's installed-file table.

Both tools built x64 current-user and per-machine packages and ARM64 current-user packages containing the Microsoft-signed Evergreen Bootstrapper 1.3.329.19. The x64 per-machine packages also passed with the Microsoft-signed Evergreen Standalone Installer. The tracked probe matched the exact embedded SHA-256 digests and checked that a wrong digest failed the build. WiX ICE validation remains pending because the workspace returned `WIX0217` when WiX accessed the Windows Installer service.

Live prerequisite installation still needs qualification. Windows Sandbox already had an active session during the package checks. In a disposable Windows environment, exercise setup with Evergreen already installed and with the registration absent. For `perMachine`, include a case with only a per-user registration. Check that the prerequisite succeeds before the app is installed and that setup stops if the prerequisite fails. Run `offlineInstaller` with networking disabled. After successful setup, launch and uninstall the app, then check that Evergreen remains registered.

For a minimum-version MSI built from source, first build the native version checker with `pwsh -NoProfile -File rust/build.ps1 -Architecture x64`. Use `-Architecture arm64` for an ARM64 app. Add `-MinimumVersion 159.0.4402.72` to the package probe above to inspect packages with an embedded prerequisite and a minimum.

NSIS 3.13 compiled six x64 configurations covering both scopes with a minimum-version gate, both scopes with an embedded prerequisite plus a minimum, and the existing embedded and skip modes without a minimum. Package inspection verified the expected payloads, and generated-script inspection verified scoped detection before and after the vendor installer. A scratch interpreter exercised the emitted version comparison in 2,635 cases, including exact matches, lower and higher versions, leading zeros and malformed values.

WiX 5.0.2 compiled and inspected minimum-version x64 MSI packages with the production checker for skip mode in both scopes and for the signed bootstrapper in current-user scope. Inspection verified an initial check before the standard launch conditions, an early error action in skip mode, and a checked verification action after the vendor setup and before app files in embedded mode. The helper binary matched the production DLL byte for byte. The tracked x64 NSIS and MSI package probe passed with the Microsoft-signed bootstrapper and `-Scope currentUser -Mode embeddedBootstrapper -MinimumVersion 0159.00.04402.0072`, which normalized the minimum to `159.0.4402.72`. It also verified the embedded executable digest and rejected a wrong digest. Live minimum-version setup and native ARM64 checker qualification remain open.

To inspect minimum-version MSI scheduling and scope without running a package, use `pwsh -NoProfile -File eng/test-windows-msi-prerequisite-tables.ps1 -Architecture x64 -AppHost <matching-exe> -NativeHelper <matching-helper-dll>` with WiX on PATH. Repeat for `x86` and `arm64` with matching inputs. The fixture uses an inert app executable and opens each generated MSI database read-only. It checks the fixed scope, minimum version, action flags, deferred verification data and action order in both install scopes for minimum-only, embedded bootstrapper and offline installer modes. When a matching launcher is built, it also compares its exact embedded bytes and checks the fixed arguments and scheduling for both default and configured online prerequisites. Pass `-NativeLauncher <matching-launcher-exe>` to override the build artifact path.

For `webView2.minimumVersion`, repeat with a runtime below, at and above the configured version. A runtime at or above the minimum satisfies the prerequisite without launching the embedded installer. For an older runtime, verify that skip mode reports the required version and that an embedded mode checks again after provisioning. Include a case where the embedded executable exits successfully but Evergreen remains below the required version. Verify that setup stops before installing the new app files.

## Fixed Version WebView2 qualification

In a graphical Windows session, run `pwsh -NoProfile -File eng/test-fixed-webview2.ps1 -RuntimePath <extracted-dir>` with the matching Microsoft Fixed Version extraction. Add `-PublishAot` to test Native AOT. The probe checks the generated bridge and reads the browser process's executable path so it can distinguish the published `webview2/` directory from the installed Evergreen runtime even when their version strings match. It uses separate writable profiles and also checks the diagnostic when the configured runtime is absent. For deployment qualification, repeat after installation on each target architecture and check the runtime folder ACLs for an unpackaged Windows 10 install. [Sharpite Fixed Version publishing](../src/content/reference/publishing.md#bundle-a-fixed-version-webview2-runtime) · [Fixed Version probe](../../eng/test-fixed-webview2.ps1).

Managed single-file and Native AOT probes passed on Windows 11 x64 build 26300 with the Microsoft-signed Fixed Version 159.0.4402.72 CAB. Both local pages completed a generated bridge round trip, and the child browser's image path pointed into the published `webview2/` directory in fixed mode. The default configuration used the installed WebView2 Evergreen of the same version under `Program Files (x86)`. The missing configured path returned the expected deployment diagnostic before the window opened. In both publishes, all 258 runtime files matched the extracted CAB's relative paths and SHA-256 digests.

A synthetic runtime directory confirmed byte-for-byte copying into the external `webview2/` directory in a Windows x64 Debug build and both single-file and Native AOT publishes. The single-file run also covered `--no-build` and full content self-extraction. A minimal project using the same target verified staging with an ARM64 apphost. The MSBuild target returned `SHARPITE014` for a missing runtime, a source directory containing the project itself, a library project, and Linux and x86 targets.

NSIS 3.13 and WiX 5.0.2 built x64 installers from the managed single-file publish. 7-Zip extraction of the NSIS setup and inspection of the MSI's directory and component entries and embedded cabinet verified all 258 runtime destinations and SHA-256 digests in both formats. Installer execution remains a separate qualification step.

MakeAppx 10.0.26100.9457 packed the managed single-file publish into an unsigned x64 MSIX. Its manifest named the expected apphost, and its archive and block map preserved all 258 runtime paths. Every published file in the MSIX matched its original size and SHA-256 digest. MSIX signing, installation and activation still need qualification.

## CLI shell completion qualification

With `sharpite` on `PATH`, generate a script for each shell and load it in a disposable session. Check `sharpite bu` for `bundle`, `sharpite bundle ap` for matching packaging subcommands and `sharpite completions --shell po` for `powershell`. Check that suggestions stop after `sharpite dev --` and that an unsupported shell exits with code 2. [Generate shell completions](../src/content/reference/tooling.md#enable-shell-completions).

The installed Windows candidate `0.1.0-desktopcheck.5` generated scripts for all five shells and passed the package probe's parser checks. PowerShell 7.7.0 returned `--runtime` for `bundle appimage`, completed the positional shell name and the attached `--shell=powershell` value, and returned no CLI suggestions after `--`. [Installed package probe](../../eng/test-packages.ps1).

Bash 5.3.9, Fish 4.2.1, Zsh 5.9 and Elvish 0.21.0 passed live completion checks with the native Linux x64 CLI on Ubuntu 26.04.1 WSL. Bash handled both empty and partial attached shell values when Readline split `--shell=`. Zsh completed top-level and nested commands, aliases, and spaced and attached shell values through its actual Tab widget. The generated Zsh script redirects unused standard input, which resolved the apphost initialization failure in the isolated editor session. macOS shells and ARM64 CLI packages still need qualification.

## Android WebView qualification

The [source demo](../../samples/Sharpite.AndroidDemo/Sharpite.AndroidDemo.csproj) targets .NET 11 for Android with API 24 as the minimum device version. Build it separately from the desktop solution. Use the Android workload, a compatible Android SDK and Java SDK, and an Android emulator or device with an up-to-date System WebView. [Install .NET for Android](https://learn.microsoft.com/en-us/dotnet/android/getting-started/installation/net-android) · [Install Android build dependencies](https://learn.microsoft.com/en-us/dotnet/android/getting-started/installation/dependencies).

```powershell
bun install --cwd web --frozen-lockfile
dotnet build samples/Sharpite.AndroidDemo/Sharpite.AndroidDemo.csproj
dotnet build samples/Sharpite.AndroidDemo/Sharpite.AndroidDemo.csproj -t:Run
```

For a workspace-local SDK, pass `-p:AndroidSdkDirectory=<sdk-path>` and `-p:JavaSdkDirectory=<jdk-path>` to the build and run commands. With more than one device, select the target in your Android tooling.

The demo loads embedded assets and transfers a native message port to the app's local main frame. Load `/_sharpite/bridge.js` before any frontend module that uses the generated bindings. Configure services, hosted services and exports in `ConfigureSharpite`. Each connected page gets its own DI scope.

On the device, verify that the initial output reads **Hello, Sharpite!**. Enter a different name and submit it to exercise the generated C# service client. Background and resume the activity, rotate the device to recreate it, then repeat the call. Record the Android version, ABI, WebView version, and whether the device was physical or virtual.

For standalone `adb install` on an x64 emulator, build with `dotnet build samples/Sharpite.AndroidDemo/Sharpite.AndroidDemo.csproj -r android-x64 -p:EmbedAssembliesIntoApk=true`. This embeds the managed assemblies that the SDK otherwise transfers through its debug deployment targets. Publish a local release bundle with `dotnet publish samples/Sharpite.AndroidDemo/Sharpite.AndroidDemo.csproj -c Release -p:AndroidPackageFormats=aab`. The local bundle uses the default Android debug certificate. [Android build properties](https://learn.microsoft.com/en-us/dotnet/android/building-apps/build-properties) · [Android publish target](https://learn.microsoft.com/en-us/dotnet/android/building-apps/build-targets#publish).

The standalone debug APK and trimmed release APK both passed startup, generated service calls, background and resume, and rotation on an Android 17 API 37 x86_64 emulator with System WebView 145.0.7632.218. The builds used .NET SDK 11.0.101 and Android workload 37.2.31. For the release APK, publish with `-c Release -r android-x64 -p:AndroidPackageFormats=apk`. The release App Bundle contains ARM64 and x64 CoreCLR runtimes and its local signature verified with `jarsigner`. Physical devices, production signing and Play delivery still need qualification.

In the Android demo, press **Impact**, **Success**, **Selection**, and **Vibrate** to exercise all four generated haptics calls. On a disposable emulator, inspect `adb -s <emulator> shell dumpsys vibrator_manager` for completed effects under `org.sharpite.androiddemo`. This verifies the Android service path. Check how the effects feel and how device settings affect them on physical hardware. To exercise restrictions in a disposable copy of the demo, remove its `VIBRATE` assembly attribute and register `HapticAccess.Vibrate | HapticAccess.Selection`. Impact should be denied, timed vibration should return `false`, and selection should still work.

Both build configurations passed the four live haptic calls on the Android 17 emulator. A restricted copy verified the grant and permission behavior above. A preset probe exercised all five impact styles and all three notification effects, both defaults, an unsupported style, and a zero duration. Android recorded the valid submissions as finished touch effects.

To exercise the demo's custom URL registration, force-stop it on a disposable device and run `adb -s <device> shell am start -W -a android.intent.action.VIEW -c android.intent.category.BROWSABLE -d sharpite-demo://open/cold`. The **Deep links** panel should show the launch URL. Repeat with `sharpite-demo://open/warm`, then send a new URL from the launcher and rotate the activity. The live page should update, and the recreated page should show the newest URL. Compare activity identities using `adb -s <device> shell dumpsys activity activities` after the cold and warm starts.

For a web link fixture, declare an `AutoVerify` intent filter and an exact Sharpite origin/path policy. Check an allowed URL and a sibling path under the manifest's `pathPrefix`. If testing without a published test association, explicitly select the app for the example domain on a disposable emulator and record the result as user-selected routing. Check Digital Asset Links verification independently against a domain you own and an appropriately signed package. [Test Android App Links](https://developer.android.com/training/app-links/test-applinks).

On the Android 17 x64 emulator, debug and trimmed release APKs resolved custom links from cold start, reused the running activity from the foreground and background, and preserved the latest link across recreation. An HTTPS fixture selected for its example domain opened through the Android resolver. The activity accepted `/open/warm` and kept the latest accepted URL when the manifest admitted `/open-sibling`.

On a disposable device, use the demo's **Clipboard** section to copy the example text and wait for the system preview to close before reading it back. Clear the clipboard and verify that the next read reports it as empty. Use **Copy as sensitive** to check Android's redacted preview and paste the value into another app to verify that it remains pasteable. In a separate build, register only `MobileClipboardAccess.ReadText` and use the same buttons. Reads should work for text, and ordinary writes, sensitive writes and clearing should report that their operations are disabled. [Mobile clipboard grants](../src/content/frontend/bindings.md#mobile-clipboard).

The standalone debug and trimmed release APKs passed exact Unicode copy and read, clear followed by a missing result, and cross-app reads of sensitive text with the native marker set on the Android 17 API 37 x86_64 emulator with System WebView 145.0.7632.218. The read-only fixture denied ordinary writes, sensitive writes and clear, returned `null` for a URI-only clip, and rejected a read in the background. The Android API 24 to 27 clear fallback and physical devices still need a native test run.

### Android package qualification

Use the checkout's standard build prerequisites and the Android workload. Set up Android SDK and Java SDK discovery for the `dotnet` host on your path. Pack the matching runtime, Android host and templates, then build a generated app from a temporary directory.

```powershell
pwsh ./eng/build.ps1
pwsh ./eng/pack.ps1 -IncludeAndroid -Version 0.1.6-android.1
pwsh ./eng/test-android-package.ps1 -Version 0.1.6-android.1
```

Use the same version for both commands. The package test uses cached third-party dependencies and restores Sharpite from the local archives. Use `-Runtime android-arm64` for an ARM64 target. Install the signed APK printed by the script with `adb -s <device> install -r <apk>`, open **Packaged.Android**, and repeat the greeting, background and rotation checks above.

The local package consumer built standalone APKs for x64 and ARM64. The x64 APK passed the interactive checks on Android 17 API 37 with System WebView 145.0.7632.218. The ARM64 App Bundle was built with `dotnet publish -c Release -r android-arm64 -p:AndroidPackageFormats=aab` using the local debug certificate.

## iOS WebView qualification

The [source demo](../../samples/Sharpite.iOSDemo/Sharpite.iOSDemo.csproj) shares the greeting service and packaged frontend with Android. It uses a UIKit scene delegate and a `SharpiteViewController`. Each connected scene owns its app host, and each committed document has a separate message-port connection. A custom WebKit URL scheme serves the embedded assets and the local main frame receives the bridge. [UIKit scene lifecycle](https://learn.microsoft.com/en-us/dotnet/maui/ios/uikit-scene-lifecycle?view=net-maui-11.0) · [WebKit custom schemes](https://developer.apple.com/documentation/webkit/wkurlschemehandler).

The sample stages the shared frontend into its intermediate output before asset packaging. A managed reference check compiled the host and demo against Microsoft.iOS 27.2, verified the staged sample assets, and checked the generated mobile clipboard bindings. Native compilation and execution require the Xcode simulator check below.

On macOS, install the .NET 11 iOS workload and its supported Xcode and iOS Simulator runtime. Run this from the repository root with the UDID of a booted, disposable iPhone simulator.

```sh
dotnet workload install ios --skip-manifest-update
bun install --cwd web --frozen-lockfile
xcrun simctl list devices booted
sh eng/test-ios-simulator.sh <simulator-udid>
```

The script builds the release simulator app, installs it, and waits for the greeting to return from C# through WKWebView. The [iOS qualification workflow](../../.github/workflows/qualify-ios.yml) provides the same check on the Xcode 27 runner. For lifecycle checks, background and reopen the sample, rotate the simulator, and submit another greeting. Verify that dismissing the scene ends its host and that reopening creates a fresh document.

Use the **Clipboard** section on a disposable simulator to copy text, read it back, clear it, and read again. Use **Copy as sensitive** and paste the result into a second app on the same simulator. Then copy from the second app and use **Read clipboard** in the demo to exercise the system paste permission prompt and both responses. Verify local-only behavior separately with two Handoff-capable devices. [Mobile clipboard grants](../src/content/frontend/bindings.md#mobile-clipboard).

The shared frontend and origin checks have been exercised in the managed suite, Android demo and an isolated WebKitGTK transport probe. iOS simulator launch, lifecycle, signing and physical-device behavior need a native Apple test run.

## iOS haptics qualification

In the iOS demo, use **Haptic feedback** to submit impact, notification, selection and vibration effects. Use a disposable build granting only impact and selection to check that the other calls report `haptics_denied`. On a physical iPhone, check all five impacts and three notification outcomes with system haptics enabled and disabled. In the demo's call to `haptics.vibrate`, try 31,000 milliseconds to exercise the system alert fallback. Try 5,000 milliseconds and background the scene during playback to check that the vibration stops. [iOS haptics API](../src/content/frontend/bindings.md#ios-haptic-feedback).

The host and demo compiled against Microsoft.iOS 27.2 references. The managed probe verified all four generated bindings and the packaged sample controls. UIKit submission in Simulator, timed vibration, system alert fallback and cleanup on scene teardown still require native checks.

## Mobile OS information qualification

Use the **Operating system** panel in the [Android demo](#android-webview-qualification) or [iOS demo](#ios-webview-qualification) to read the platform, OS release, architecture and culture through the generated client. To verify the grants in an app, test `getInfo()` and `getHostName()` with the individual grants enabled separately. The shipped mobile demo grants general information only. [Mobile OS information grants](../src/content/frontend/bindings.md#mobile-operating-system-information).

The Android 17 API 37 x86_64 emulator with System WebView 145.0.7632.218 ran the signed Release demo and reported `android 17 (x64), en-US` through the page. Six managed tests exercised the report shape, missing-release fallback, culture and independent grants. The iOS host and demo compiled against Microsoft.iOS 27.2 references. The managed probe verified generated bindings for both operations and the packaged OS information panel. Live iOS and mobile hostname behavior still need native checks.

## Mobile geolocation qualification

Use a disposable emulator or simulator with synthetic coordinates. On Android, send a fix to a running emulator with `adb -s <emulator> emu geo fix -122.084 37.422`. The console takes longitude first. On iOS, supply a simulated location through Xcode or Simulator. [Android emulator location commands](https://developer.android.com/studio/run/emulator-console#geo) · [Test with simulated locations in Xcode](https://developer.apple.com/documentation/xcode/testing-complex-location-scenarios-with-simulated-location-data).

Build a standalone demo APK using the [Android build instructions](#android-webview-qualification). On a disposable emulator with the demo's location permission unset, run the fixture with the APK path and your emulator's console serial and AVD name.

```powershell
pwsh ./eng/test-android-geolocation.ps1 -AndroidSdk $env:ANDROID_HOME `
  -Apk /path/to/org.sharpite.androiddemo-Signed.apk -Serial emulator-5554 -ExpectedAvd MyTestAvd
```

The fixture checks the initial permission status, the denied read, the precise permission prompt, and the one-shot fix and updates from synthetic positions. It checks the watch result after cancellation and when the activity returns from backgrounding. Pass `-AdbServerPort` if your ADB server uses a custom port. [Android geolocation fixture](../../eng/test-android-geolocation.ps1).

For additional permission coverage, check that an ungranted watch leaves the permission prompt closed. Request foreground access explicitly and try denial and approximate access where the device offers those choices. Use `enableHighAccuracy: true` for a precise GPS fixture on Android. Compare precise coordinates with the synthetic fixes and record approximate results separately. Check horizontal accuracy and the Unix millisecond timestamp for each reported fix.

Return from the watch and verify that no more updates arrive. Start a fresh watch, then repeat with navigation, activity or scene teardown, and backgrounding. Test timeout with a fresh fix withheld and an expired or disabled cache. Use builds with individual Sharpite grants removed to check that permission queries, prompts, reads and watches are gated independently. [Mobile geolocation grants](../src/content/frontend/bindings.md#mobile-geolocation).

The signed Android Release APK passed on an Android 17 API 37 x86_64 emulator with System WebView 145.0.7632.218. The probe verified a denied read with no prompt, the explicit precise permission flow, a one-shot synthetic GPS fix, two watched fixes, explicit cancellation, and watch shutdown on backgrounding.

The iOS adapter, view controller and sample compiled in the managed reference probe using Microsoft.iOS 27.2. The probe also generated the watch binding. Permission prompts, simulated fix delivery, and background or scene teardown on iOS still need a native Apple test run.

## Mobile biometric qualification

Build the [Android demo](#android-webview-qualification) or [iOS demo](#ios-webview-qualification) and install it on a disposable emulator or simulator. In **Local authentication**, use **Check biometrics** before and after enrolling a simulated biometric. Press **Authenticate** to verify the matching and nonmatching paths through the OS prompt. A successful call displays **Authentication confirmed.** Record the platform release, device or simulator, available modality and authentication policy.

On Android, enroll a test fingerprint in system settings. Feed the enrolled fingerprint ID to `adb -s <emulator> emu finger touch <id>` and release it with `adb -s <emulator> emu finger remove`. During app authentication, try a separate synthetic ID before supplying the enrolled ID. A failed match within the prompt should leave the OS in control of further attempts. Select **Allow device credentials** to test a separate call using a disposable emulator PIN. [Android emulator fingerprint simulation](https://developer.android.com/studio/run/emulator-console#finger).

After enrolling a synthetic fingerprint, run the fixture against a standalone demo APK and a disposable emulator with English system labels. Pass the same fingerprint ID used at enrollment. The fixture checks ready status, cancellation in the system dialog and successful authentication with that fingerprint. Use `-AdbServerPort` if your ADB server uses a custom port. [Android biometric fixture](../../eng/test-android-biometrics.ps1).

```powershell
pwsh ./eng/test-android-biometrics.ps1 -AndroidSdk $env:ANDROID_HOME `
  -Apk /path/to/org.sharpite.androiddemo-Signed.apk -Serial emulator-5554 `
  -ExpectedAvd MyTestAvd -FingerprintId 1
```

Run the same command with `-WithoutEnrollment` in place of `-FingerprintId 1` on an emulator without enrolled biometrics. The signed Release APK passed both fixture modes on Android 17 API 37 x86_64 with System WebView 145.0.7632.218. Without enrollment, the app reported `notEnrolled` with fingerprint hardware and rejected authentication. With a confirmed synthetic enrollment, it reported `ready`, handled cancellation from the native dialog and authenticated the enrolled fingerprint on a new prompt. A separate run enabled **Allow device credentials**, selected **Use PIN** in the system prompt and confirmed that entering the disposable PIN returned successful authentication to the WebView.

On iOS, use Simulator's Face ID or Touch ID controls to change enrollment and simulate matching and nonmatching authentication. Check the first Face ID request with the sample usage description. Repeat device-credential authentication on a target that supports a test passcode. [Apple Simulator authentication controls](https://developer.apple.com/library/archive/documentation/IDEs/Conceptual/simulator_help_topics/Chapter/Chapter.html).

Cancel the prompt and check that authentication rejects without unlocking the feature. For the busy check, use a probe that starts two calls from one user action before the native prompt takes focus. Keep the first prompt open and verify that the other call reports `biometrics_busy`. Repeat prompt cleanup when the app backgrounds, the document retires or the native host is destroyed. Verify that a new prompt works after the active host returns. In a separate build, remove each Sharpite grant in turn and check that requests for the excluded operation reject. [Mobile biometric grants](../src/content/frontend/bindings.md#mobile-biometrics).

Qualify API 28 fingerprint status with the [legacy Android permission](../src/content/frontend/bindings.md#configure-the-system-prompt), then repeat without it to verify the unavailable status. On Android 10, check returning from the system credential screen and going Home during the handoff. The Android 17 emulator exercises the newer framework prompt.

The iOS adapter, view controller and demo compiled in the managed reference probe using Microsoft.iOS 27.2. The probe generated both biometric methods, verified their TypeScript options and declared errors, and checked that the sample UI and script were packaged. The system prompts and their lifecycle still need a native Apple test run.

## Mobile URL opener qualification

In the mobile demo, use **Open a link** and try both buttons with the preset address. Use a disposable build and handler to check additional [mobile URL grants](../src/content/frontend/bindings.md#open-urls-on-mobile). Confirm that the receiving app sees an allowed external URL and that an independently allowed in-app URL appears in the browser. Check a denied child path, a sibling outside the allowed subtree, a different origin, and a URL permitted only in the other presentation. A permitted scheme with no handler should report `mobile_opener_unavailable`.

On Android, check with a Custom Tabs-capable browser and an app manifest that allows discovering it. Repeat with no eligible provider and confirm external handoff still works where a handler exists. On iOS, verify that dismissing the modal browser returns to the local page. Record the OS, device, WebView and external handler or browser used for each run. [Android Custom Tabs](https://developer.android.com/develop/ui/views/layout/webapps/overview-of-android-custom-tabs) · [iOS Safari browser presentation](https://developer.apple.com/documentation/safariservices/sfsafariviewcontroller).

The iOS host and demo compiled against Microsoft.iOS 27.2 references. The managed probe verified the generated presentation options, declared errors and both opener controls in the packaged frontend. Native URL handoff and Safari browser presentation still require an Apple test run.

## Reproduce a bridge failure

The xUnit and Vitest suites run bounded fuzz tests with fixed seeds `173` and `6219`. They need no live app or network service. Run these commands from the repository root after the first build.

```powershell
dotnet test --project tests/Sharpite.Tests/Sharpite.Tests.csproj --no-restore -- --filter-class Sharpite.Tests.ManagedRuntimeTests
bun run --cwd web test
```

For a failing seed, rerun the same command with the same SDK and lockfile. The C# theory reports the seed and uses the call ID as the case number. The TypeScript assertions report the seed and case index. Add a minimal regression case for any failure before extending the corpus.

The tests cover malformed arguments and replies, declared and unexpected errors, late replies, duplicate calls, failed handlers and recovery after 256 pending operations. The web tests use fake timers to check the 30-second deadline without waiting for it.

Streaming tests exercise one ordered item per read, cancellation and document retirement, declared errors and the shared limit on active calls. The HTML demo smoke test uses its generated stream client to check ordered values, a null payload, early exit and a declared error across a real webview. See the [streaming guide](../src/content/frontend/bindings.md#stream-results) for the application API.

The demo also checks an `ArrayBuffer` reply, an upload from a typed-array subarray, an empty upload and binary stream chunks. Packaged Windows and Linux smoke builds use 600 KiB to exercise the private asset route above the inline limit. The managed tests cover single-use claims, exact lengths, expiry, cancellation and document isolation. The browser tests verify upload admission, exact byte views, inline transport and cancellation of an outstanding fetch.

Run `dotnet run --project samples/Sharpite.Demo -- --smoke --test-size-constraints --no-tray` to check the initial content bounds, replace them with two independent dimensions, reject a conflicting pair, and clear the limits. On Windows, repeat with `--borderless` to cover the frameless sizing path. The system and Chromium test runners include the check.

## Targeted regression checks

Run `pwsh ./eng/test-http.ps1` from a graphical session for the scoped HTTP and file transfer probe. Its loopback fixture checks the browser transport, an upload and download larger than the bridge request limit, same-origin replay, cross-origin replay denial, progress, failure and cancellation before a destination commits. It also checks that another filesystem write can finish while a download is waiting on the network. The script accepts `-Chromium` and `-PublishAot`. Use `-BuildOnly -RuntimeIdentifier linux-x64` to produce a Linux probe for a separate graphical session.

Run `pwsh ./eng/test-exit.ps1` from a graphical session to check that the generated frontend exit API and the managed API deliver the requested status to the parent process after hosted shutdown and disposal. The probe checks scoped access, malformed arguments, default and nonzero statuses, competing requests and the ordinary quit path. It runs through the apphost, `dotnet app.dll` and `sharpite dev`. Use `-PublishAot` to exercise a Native AOT publish or `-Chromium` with the optional Chromium runtime.

Run `pwsh ./eng/test-shell.ps1` from a graphical session to publish an app with its own sidecar. It checks command and operation grants, exact argument passing, working directory and environment, binary pipes, the capture limit, exit status, cancellation and helper cleanup on navigation. Use `-PublishAot` or `-Chromium` to qualify those configurations. To prepare a cross-publish, use `-BuildOnly -RuntimeIdentifier linux-x64` and run the reported directory's `ShellProbe` executable in the matching graphical environment. To qualify Debian delivery, use the [Debian packaging workflow](../src/content/reference/publishing.md#package-for-debian-and-ubuntu) with this output and `ShellProbe` as the executable, then run the installed command.

The Windows and Linux `-PublishTests` jobs launch the Razor and Razor Interop demos as Native AOT executables with `JsonSerializerIsReflectionEnabledByDefault=false`. The counter must render, receive a click and rerender. React, Vue and Svelte must each pass the props, callback and remount checks in both directions. Run these checks again when updating Blazor WebView. The .NET 11 adapter accesses its internal message serializer, and the published executable exercises that integration.

`eng/test-chromium.ps1` requires a cleanup acknowledgement and a zero exit code from each published demo. With `SHARPITE_TRACE=1` the shutdown line records both values and the elapsed time. The five-second window detach and helper response checks stay independent. Once the helper leaves the message loop it has up to 15 seconds total to finish shutting down.

On Windows, run `pwsh -NoProfile -File eng/test-msix.ps1 -PublishedDirectory artifacts/demo-aot` after `-PublishTests`. The test uses MakeAppx from the Windows SDK to build and inspect the unsigned demo MSIX. It checks the payload, architecture, application entry point, protocol declaration and quoted file association argument. See the [publishing guide](../src/content/reference/publishing.md#package-for-windows-with-msix) for deployment checks that require a disposable Windows environment.

The macOS bundle probe takes a fresh macOS publish of `Sharpite.Demo` and the built CLI. It checks the payload and resource layout, URL and document declarations, and protection against overwrites and linked output paths. On macOS, it also mounts the DMG, copies the app into an isolated folder, tests cold URL and document delivery through LaunchServices before and after the upgrade, and moves the installed app out of that folder. The macOS qualification workflow schedules this on both architectures.

```sh
sh eng/test-macos-bundle.sh artifacts/demo-macos dotnet src/Sharpite.Cli/bin/Release/net11.0/Sharpite.Cli.dll
```

On Linux, run the Debian bundle probe after `-PublishTests` from an active desktop session or within `dbus-run-session -- xvfb-run -a`. The probe uses the host dependency status in a temporary `dpkg` root. It installs version 1.0.0, upgrades to 1.0.1, launches the app through its packaged command, and removes it. It also checks launcher metadata and verifies that the bundler refuses linked input and existing output files.

Both Linux package probes use `gio` and `update-mime-database` in a disposable XDG profile to verify that the upgraded package's MIME declaration opens a document in the installed app. They check that the launcher and MIME payload disappear from the package root after removal.

The RPM probe uses the same published demo and requires `rpm` and `rpmbuild`. It checks the RPM header and dependencies, compares the installed executable with the publish input, and installs, upgrades and removes the app in a temporary RPM root. It runs RPM's chroot transactions in a root-mapped user namespace and uses host libraries for the desktop launch. CI sets `SHARPITE_RPM_TEST_USE_SUDO=1` on disposable runners whose user namespaces restrict chroot. Qualify Fedora dependency resolution separately with a DNF transaction on Fedora.

```sh
dbus-run-session -- xvfb-run -a sh eng/test-rpm.sh artifacts/demo-aot dotnet src/Sharpite.Cli/bin/Release/net11.0/Sharpite.Cli.dll
```

```sh
sh eng/test-deb.sh artifacts/demo-aot dotnet src/Sharpite.Cli/bin/Release/net11.0/Sharpite.Cli.dll
```

On an Arch desktop, run `sh eng/test-pacman.sh artifacts/demo-linux dotnet src/Sharpite.Cli/bin/Release/net11.0/Sharpite.Cli.dll` as a regular user. It checks the package and recipe generated by `makepkg`, rejects a tampered source archive, and uses an isolated pacman root to verify installation, GIO activation, upgrade and removal. The install phase uses a root-mapped user namespace. On a disposable runner where user namespaces are unavailable, set `SHARPITE_PACMAN_TEST_USE_SUDO=1` to let that phase use `sudo`.

The AppImage probe uses pinned tooling and a prebuilt demo. It checks overwrite protection, exact apphost and adapter bytes, launcher and MIME metadata, and the bundled WebKit library and processes in a live window. The fixture starts from a separate working directory and opens a path containing spaces and `#`.

```sh
tools=$(sh eng/fetch-appimage-test-tools.sh artifacts/appimage-tools)
PATH="$tools:$PATH" dbus-run-session -- xvfb-run -a \
    sh eng/test-appimage.sh artifacts/demo-aot "$tools/runtime-$(uname -m)" \
    dotnet src/Sharpite.Cli/bin/Release/net11.0/Sharpite.Cli.dll
```

Use `eng/test-restart.ps1 -Configuration Release -BuildOnly` to build the restart fixture, then publish its `RestartProbe.csproj` as a self-contained Linux app. Run `eng/test-appimage-restart.sh` with that publish, the type 2 runtime, and your CLI command. It verifies restart in extraction mode by default. Set `SHARPITE_APPIMAGE_TEST_FUSE=1` to also require a new FUSE mount after restart.

On Windows, the [Windows xUnit tests](https://github.com/ShadowNineX/Sharpite/tree/main/tests/Sharpite.Tests/Windows) check two native title bars, per-window overrides and system change messages without changing desktop settings. The framed HTML demo exercises the typed frontend setter on both browser backends.

`RazorInteropTests` requests the embedded Blazor script and module manifest before the browser commits navigation. Both must load without creating a renderer. Run `dotnet test --project tests/Sharpite.Tests -- --filter-class Sharpite.Tests.RazorInteropTests` to check this ordering without a desktop.

`AppUpdaterTests` exercises signed manifests and staged downloads without a network or desktop session. Run `dotnet test --project tests/Sharpite.Tests -- --filter-class Sharpite.Tests.AppUpdaterTests`. For package qualification, use an ephemeral P-256 publisher key and a loopback HTTPS feed with fixture-local trust. Sign a finished package with `sharpite update sign`, verify the client's downloaded bytes and launch or install the package in a disposable profile. Repeat with a changed manifest, altered artifact bytes and an interrupted response. Each failure should leave the destination and staging directory untouched. [Signed feed workflow](../src/content/reference/publishing.md#publish-a-signed-update-feed).

Run `dotnet test --project tests/Sharpite.Tests -- --filter-class Sharpite.Tests.UpdateSourceTests` for GitHub release selection, prerelease pagination, signed version matching, credential scope and ordered fallback. A Windows x64 Native AOT probe in the `df46838` working tree reached a public GitHub release asset and rejected its unsigned contents. Windows x64 Native AOT and Linux x64 clients verified a signed manifest and exact package bytes against a GitHub-compatible loopback HTTPS fixture with credential checks at the redirected routes. For hosted qualification, attach signed target manifests to a test repository's release and check a stable app, a prerelease-enabled app and a private repository app. [GitHub release source](../src/content/reference/publishing.md#discover-updates-from-github-releases).

Run `dotnet test --project tests/Sharpite.Tests -- --filter-class Sharpite.Tests.KeygenUpdateSourceTests` for Keygen upgrade selection, license and token handling, metadata verification and account scoping. In the `df46838` working tree, Windows x64 Native AOT reached a public Keygen upgrade and rejected its unsigned asset. Windows x64 Native AOT and Linux x64 verified exact signed package bytes using a Keygen-compatible loopback HTTPS fixture, with credential checks before and after the storage redirects. For hosted qualification, use an entitled test license and a license denied access to the release. [Keygen publishing workflow](../src/content/reference/publishing.md#distribute-updates-through-keygen).

Run `dotnet test --project tests/Sharpite.Tests -- --filter-class Sharpite.Tests.DesktopUpdaterTests` for document ownership and staging cleanup. The generated client suite checks the updater methods and the web runtime suite exercises abort handling. For the live frontend scenario, use the signed HTTPS fixture with a [local updater page](../src/content/reference/publishing.md#check-for-updates-from-your-ui). Check that download reports progress and completes while the old app is still running. Discard, check again, then stage and install the new release. Compare the installed and retained package bytes and confirm that the replacement opens with the original arguments, working directory and stored data. The `df46838` working tree with the frontend updater passed on Ubuntu 26.04 x64 WSLg using WebKitGTK. FUSE on Wayland and extraction on X11 upgraded successfully. A failed Wayland replacement restored and relaunched the previous image.

For the [built-in update window](../src/content/reference/publishing.md#use-the-built-in-updater-window), open the window from a managed command and repeat with a short scheduled interval. Check that release notes render, Download leaves the old app running, and Install and restart applies the new package. Both fixtures in the `df46838` working tree passed on Ubuntu 26.04 x64 WSLg with WebKitGTK and extracted AppImages on X11. The upgrades also passed with a `TMPDIR` long enough to require the short readiness socket.

Run `dotnet test --project tests/Sharpite.Tests -- --filter-class Sharpite.Tests.AppImageUpdateTests` on Linux to check the update lock, stale-file rejection, rollback and package architecture. For the desktop scenario, package two versions of an [AppImage updater app](../src/content/reference/publishing.md#apply-an-appimage-update-in-place) and serve the newer image through the signed HTTPS fixture. Check that the upgraded process opens from the same path with its original arguments, working directory and stored data. Compare the retained image with the old release. Repeat with a new build that exits before showing its first window and check that the old build launches again. Exercise both FUSE and `APPIMAGE_EXTRACT_AND_RUN=1`.

Run `dotnet test --project tests/Sharpite.Tests -- --filter-class Sharpite.Tests.WindowsInstallerUpdateTests` for the installer format checks. For the [Windows installer updater](../src/content/reference/publishing.md#apply-a-windows-installer-update), use two versions of a disposable app at the same install path with a signed setup package in the HTTPS fixture. Check that setup starts after the original PID exits, the replacement opens with the original arguments and settings, and the result file records success. Repeat with a changed staged package, an installer error, and an installer that returns the reboot-required code. Test MSI installation and upgrade in a disposable Windows environment.

For the [portable Windows updater](../src/content/reference/publishing.md#apply-a-portable-windows-update-in-place), use the same signed HTTPS fixture with two versions of a published executable. Confirm that the helper atomically replaces the installed executable, retains the exact previous bytes, and relaunches from the same path with the original arguments, working directory and saved settings. Compare the executable's access control list before and after the update. Repeat with a build that exits before window readiness and with a changed staged executable. Both cases should relaunch the original build. The `df46838` working tree passed these checks on Windows x64 WebView2 with Native AOT and managed single-file output on NTFS.

Run `dotnet test --project tests/Sharpite.Tests -- --filter-class Sharpite.Tests.MacBundleUpdateTests` to qualify archive extraction and bundle metadata. On macOS, the suite also checks atomic folder exchange and Apple's signing verifier using disposable bundles. For an [in-place macOS app update](../src/content/reference/publishing.md#apply-a-macos-bundle-update-in-place), use two notarized releases signed under the same designated requirement and a signed HTTPS feed. Install the first release in a disposable user-writable directory and apply the update. Verify that the new app opens with the original arguments, working directory and app settings. Test failure before readiness and verify the old signed app returns to the original path. Repeat on Intel and Apple Silicon.

The Razor demo's `--smoke` mode logs asset status codes, navigation events and frontend errors. In Chromium, a request for `/_framework/blazor.webview.js` can precede `Committed` and must still return 200. When running multiple apps on Linux, use `dbus-run-session -- xvfb-run -a -s "-screen 0 1280x1024x24 -noreset"` to keep the display available between apps.

Run `dotnet run --project samples/Sharpite.RazorDemo -- --smoke` to check the counter. Substitute another demo name to test its frontend. The [shared smoke checks](../../samples/SmokeTest.cs) allow 30 seconds for startup. The first frontend signal starts one interaction deadline. A second window, a back navigation or another render cannot extend it.

| Demo | Interaction time | Required result |
| --- | --- | --- |
| `Sharpite.Demo` | 20 seconds | The form, desktop checks, event and typed request all succeed. Add `--no-tray --two-windows` for independent routing and viewer checks. |
| `Sharpite.ViteDemo` | 15 seconds | Clicking the button displays `Hello, Vite!` in the page. |
| `Sharpite.RazorDemo` | 15 seconds | After the first render, a DOM click reaches C# and the page displays `Count: 1`. |
| `Sharpite.RazorInteropDemo` | 30 seconds | All six component pairs handle updates, removal and remounts. |

CI gives each demo process 90 seconds including launch and shutdown. An `OK` line marks an intermediate check. The PowerShell runner requires a final `PASS` line and a zero exit code. The Windows Snap probe keeps the app open until it has checked both icon sizes and the maximize hit target. To check timer races and early completion without a browser, run `dotnet test --project tests/Sharpite.Tests -- --filter-class Sharpite.Tests.SmokeTestTests --filter-class Sharpite.Tests.CounterSmokeTests`.

After a Debug solution build and the demo dependency install, run `pwsh -NoProfile -File ./eng/test-doctor.ps1`. The script uses a temporary app under `artifacts/doctor`. It checks SDK selection, the host webview, all three demo frontends, missing Vite dependencies, icon precedence, binding refresh and recovery, and a headless Debug session with a compiler error, a correction and a nonzero app exit.

After building the desktop adapter, run `pwsh -NoProfile -File eng/test-activation.ps1`. Its disposable project checks an initial document path and starts a second apphost to forward a spaced argument, deep link and file URL. JavaScript subscribes after C# has received the opens and the second process has exited successfully. The check uses an isolated profile. Use `-Chromium` to run it with the staged Chromium engine.

The full activation fixture passed on Windows x64 WebView2 and bundled Chromium, including activation, hostname grants, window placement save and reset, cache-clear submission and taskbar requests. The earlier helper build with CEF 156 exited during cache clearing with a null completion callback. Rebuilding the helper with a completion callback resolved the failure in the Chromium run. [CEF cache-clear report](https://github.com/chromiumembedded/cef/issues/4376).

A fresh Windows x64 Native AOT publish of `Sharpite.Demo` with JSON reflection disabled passed `--smoke --no-tray --two-windows --test-size-constraints` on WebView2 and bundled Chromium. Both runs exercised targeted events and requests, size-constraint changes and invalid-constraint rejection. The web type check and all 88 web tests also passed.

Run `pwsh -NoProfile -File eng/test-restart.ps1` after building the CLI and desktop adapter. The probe covers the generated `desktop.app.restart()` call from an apphost and `dotnet app.dll`. The default Debug run also exercises C# `RestartAsync()` under `sharpite dev`, where Sharpite starts its development supervisor. The probe verifies hosted service stop and disposal before the replacement starts, a new single-instance process, the preserved working directory, and exact argument delivery including a deep link. It also exercises named store grants, change delivery from C# and JavaScript, and restoration of buffered store edits in the replacement process.

These three launch paths passed on Windows x64 WebView2 and bundled Chromium. Use `-Chromium` to select the staged runtime. A WebView2 Vite variant of the restart probe verified that the replacement retained the same loopback server origin. The named store checks also passed in a Windows x64 WebView2 Native AOT app and a Linux x64 self-contained WebKitGTK apphost on Ubuntu 26.04 WSLg over Wayland and X11. Linux Chromium, macOS and ARM64 qualification remain open.

Run `pwsh -NoProfile -File eng/test-http.ps1` to exercise scoped HTTP with two ephemeral loopback endpoints. It checks allowed and denied destinations and methods, same-origin redirects, cross-origin header removal, binary requests and streamed responses, and socket closure after cancellation. Pass `-Chromium` to run with the staged Chromium runtime. The probe passed on Windows x64 WebView2 and Chromium, Windows x64 WebView2 Native AOT, and Linux x64 WebKitGTK over Wayland and X11 on Ubuntu 26.04 WSLg.

Run `pwsh -NoProfile -File eng/test-websocket.ps1` to exercise host WebSockets against an ephemeral loopback server. The probe checks scoped destinations, handshake headers, subprotocols, ordered text, fragmented binary, graceful close, cancellation and document retirement. Use `-CheckIdle` to verify a read remains pending past the ordinary bridge deadline, and `-Chromium` for the staged Chromium runtime.

The probe passed on Windows x64 WebView2 and Chromium, under Windows x64 WebView2 Native AOT, and with Linux x64 WebKitGTK over X11 and Wayland in Ubuntu 26.04 WSLg. The long idle check passed on WebView2 and native Wayland. WSS still needs a TLS endpoint check.

Run `pwsh -NoProfile -File eng/test-opener.ps1` to exercise exact and descendant grants, separate open and reveal operations, denied selections, missing items and a native batch reveal. Pass `-Chromium` to use the staged engine. On Linux the probe uses an isolated D-Bus session and a temporary MIME association. The fixture checks that the handler receives a filename containing spaces and literal `#` and `%` characters, and that FileManager1 receives exactly the requested selection.

Windows x64 WebView2, WebView2 Native AOT and Chromium passed, and Explorer showed both selected files in each run. Linux x64 WebKitGTK passed over X11 and Wayland in Ubuntu 26.04 WSLg with the isolated handler and FileManager1 fixture. A separate Wayland run confirmed that reveal returns `false` without the service. Linux file-manager UI, Finder, Linux Chromium and ARM64 qualification remain open.

Run `pwsh -NoProfile -File eng/test-logging.ps1` to exercise frontend writes, .NET level filters, structured fields, live delivery, detach and local persistence in a disposable app. Pass `-Chromium` to use the staged engine. The .NET suite also checks the live queue limit, independent permissions, file rotation and disposal.

The probe passed on Windows x64 WebView2, WebView2 Native AOT and Chromium, and on Linux x64 WebKitGTK over X11 and Wayland in Ubuntu 26.04 WSLg.

Run `pwsh -NoProfile -File eng/test-filesystem.ps1` to exercise named-root permissions, relative paths, UTF-8 and binary data, copy, rename, listing and removal. Watch checks cover cancellation, file and directory groups, atomic replacement, renames and recursion. The probe also checks streamed reads and writes, random access, truncation, hard-link write rejection, and cleanup after navigation. The asset checks exercise byte ranges and stream a whole file beyond 64 MiB after canceling an earlier request for the same URL. Use `-Chromium` to select the staged engine or `-CheckIdle` to verify that an idle watch and open file survive the bridge's usual deadline. The probe creates files inside its own artifact directory.

The append-handle check writes 16 distinct 4,096-byte records through two concurrent handles. It verifies all records and the existing file prefix, unchanged handle cursors, and rejection of reads on a write-only handle, truncation and mutation through a hard link. On Windows x64, WebView2 Evergreen 159.0.4402.72 and bundled Chromium both passed as managed Release and with `-NativeAot`. The self-contained Linux x64 build passed over XWayland and native Wayland on Ubuntu 26.04.1 WSLg with GTK 3.24.52 and WebKitGTK 2.52.6. Both Linux runs also checked symlink and named-pipe denial.

Run `pwsh -NoProfile -File eng/test-asset-middleware.ps1` to verify middleware order, packaged fallback, URI rewriting, headers, `HEAD`, binary POST, and cancellation when the requesting window closes. The probe generates responses larger than 64 MiB with known and unknown lengths. It verifies incremental delivery on Chromium and WebKit and completed file staging on WebView2. Add `-DiskDevelopment` to serve the frontend from the source directory. Add `-ViteDevelopment` after building the web packages to use the normal Vite launcher and verify SPA fallback, forwarded POST bodies and headers, same-origin redirects, and a dependency hot update without reloading the page. Use `-Chromium` to exercise browser-request aborts before headers and during an active response body.

Run `pwsh -NoProfile -File eng/test-resource-schemes.ps1` to exercise two named origins, CORS preflight and binary POST, `HEAD`, generated bindings in a window served by a registered scheme, and cancellation when that window closes. Use `-Development` to start the sample's installed Vite on loopback. Use `-Chromium` to verify browser-request cancellation in the staged Chromium engine.

Run `pwsh -NoProfile -File eng/test-picker-filesystem.ps1` in a graphical session to exercise scoped pickers. Cancel the first dialog, choose `first.txt`, choose `first.txt` and `second.txt` together, and select the `chosen` folder twice. Select `another` and `chosen` together in each of the next two dialogs, then save `export.txt` in the fixture folder. The probe checks permission boundaries, independent folder roots, the saved contents, and retirement on navigation. It also fetches scoped assets, renders a selected image, and checks `HEAD`, single and multipart ranges, unsatisfiable ranges, and URL revocation. Use `-BuildOnly` to print the path to the probe for a separate native test run.

Run `pwsh -NoProfile -File eng/test-persisted-scopes.ps1` for the relaunch scenario. In the first launch, open `first.txt`, select the `chosen` folder and confirm the suggested `saved.txt` destination. Two fresh app processes then verify restored permissions, fresh root identifiers, revocation of a live watch, handle and asset URL, and removal of selections that no longer have an active grant. Use `-PublishAot` with either backend, or `-BuildOnly -RuntimeIdentifier linux-x64` to run `ScopeProbe` separately with stages `pick`, `restore`, and `forgotten` followed by the same fresh fixture-directory argument.

Run `pwsh -NoProfile -File eng/test-clipboard.ps1` to publish a clipboard fixture. Launch the printed executable with `--disposable-clipboard` on a disposable desktop or inside an isolated X server. The fixture checks Unicode paste, the HTML fallback, platform marker availability, and replacement and clearing. Linux also checks the exact payloads advertised for HTML and sensitive text. The image scenario checks native representation availability, exact RGBA round trips for a 3 × 2 image with partial transparency and a 3840 × 2160 image spanning multiple chunks, and absence after clearing. Use `-PublishAot` for Native AOT, or build with `-Chromium` and pass `--chromium` to the fixture to select the bundled engine.

The self-contained Linux x64 WebKitGTK fixture passed on Ubuntu 26.04 WSL under an isolated Xvfb server using `-RuntimeIdentifier linux-x64` and a freshly built native adapter. It verified the advertised PNG target, exact pixels in both image sizes, replacement of old text, clearing, and the text, HTML and sensitive-format checks. The Windows x64 Native AOT fixture built, the bitmap codec tests passed, and a separate WIC PNG decode check matched the expected RGBA bytes. Windows denied creation of the isolated test window station. Live Windows clipboard behavior still needs verification.

For [desktop image clipboard qualification](../src/content/desktop/desktop-api.md#copy-and-paste-images), use the same kind of disposable session and a synthetic image with distinct colors in each corner and at least one partially transparent pixel. Compare the dimensions, row order, channels and alpha when copying from Sharpite to a second application and pasting back from that application. Pass a typed-array view into a larger buffer to check that copying uses its byte offset and length. Verify that a read returns `null` after clearing or replacing the image with text. Exercise each image grant by itself and confirm that the other operation rejects with `forbidden`. Repeat with text-only grants and a remote page to verify that both image operations stay unavailable.

Windows x64 WebView2, Native AOT WebView2 and Chromium passed. Linux x64 WebKitGTK passed over X11 and Wayland in Ubuntu 26.04 WSLg, including symlink and named-pipe denial in disposable Linux roots. The Wayland watch delivered an event after 31 seconds of inactivity. For the FIFO check, set `SHARPITE_FS_PROBE_ROOT` to a new disposable Linux directory, create a named pipe at `work/pipe` within it, and launch the built fixture with `--fifo`.

Run `pwsh -NoProfile -File eng/test-positioner.ps1` to move a real window to its work area's top-left, bottom-right and center and to check tray placement when the shell supplies its geometry. Pass `-RequireTray` on a desktop with a configured tray host or `-Chromium` to select the staged engine. Use `-ExpectUnavailable` on native Wayland and `-WestonXWayland` on Weston's X11 backend, including WSLg, where GTK's window position includes the compositor's shadow.

Windows x64 WebView2, WebView2 Native AOT and Chromium passed with tray geometry required. Linux x64 WebKitGTK on Ubuntu 26.04 WSLg passed work-area positioning in XWayland and the unavailable result in native Wayland. WSLg supplied no X11 tray host. macOS, ARM64 and mixed-DPI positioning still need live checks.

To test the framework from a [source build](building.md), run these commands from the repository root.

```sh
dotnet run --project samples/Sharpite.RazorInteropDemo
pwsh -File eng/test-razor-interop.ps1
```

The test builds the app, runs the TypeScript and Svelte checks, opens a desktop window and exits automatically. It checks initial props, one callback per click, updates without replacing the child, removal, stale clicks and remounts in all six directions. Use `dotnet run --project samples/Sharpite.RazorInteropDemo -- --smoke` to run the same interactions through Vite. With a matching Chromium bundle already built, use `pwsh -File eng/test-razor-interop.ps1 -Chromium`.

## Typed desktop arguments qualification

Run `pwsh -NoProfile -File eng/test-desktop-app-arguments.ps1 -Desktop` from a graphical session with the desktop adapter built. The fixture compiles the documented recipe and checks the generated signature, help, version, range and type validation, and response-file rejection. The desktop phase checks defaults and sends a second apphost launch with `show -z 125 -c`. The first window receives the typed subcommand and option values, and its ungranted attempt to read raw arguments returns `forbidden`. [Typed argument recipe](../src/content/reference/tooling.md#parse-desktop-application-arguments) · [Probe script](../../eng/test-desktop-app-arguments.ps1).

The probe passed on Windows x64 with WebView2 and bundled Chromium in managed Release and Native AOT. To repeat both modes and engines, run with `-Desktop`, `-Desktop -Chromium`, `-Desktop -PublishAot` and `-Desktop -Chromium -PublishAot`. The Linux x64 run used a self-contained apphost cross-published from the same recipe and page. A shell harness ran all fixture assertions in WSL with WebKitGTK 2.52.6 and GTK 3.24.52. It passed on private Xvfb (X11) and on native Wayland with WSLg 1.0.79, using a private D-Bus session and app profile for each display. macOS still needs qualification.

## Desktop SQL qualification

Run `pwsh -NoLogo -NoProfile -File eng/test-desktop-sql.ps1` from a desktop graphical session. Add `-Chromium` for the bundled engine, `-Aot` for Native AOT, or both. The script publishes a self-contained fixture using Microsoft.Data.Sqlite 11.0.1 and creates a fresh database under `artifacts/`. It runs base and upgrade phases through the generated frontend bindings. The managed phases verify rollback, refusal of edited history and refusal of an empty migration plan when the selected dialect has an existing journal. [SQL probe](../../eng/test-desktop-sql.ps1).

Runtime `d900ed5` passed all five phases on Windows x64 with both WebView2 and bundled Chromium in managed Release and Native AOT. The three local documents verified independent grants and allowed operations, validation of exact parameters, base64 and 64-bit integer round trips, row-count limits and aborting before execution. The managed phases preserved the upgraded data and journal after a failed migration, edited history and an empty plan. A separate SQLite 3.46.1 SQL-level probe also checked concurrent writer exclusion and rollback of schema, data and journal changes.

Linux x64 WebKitGTK 2.52.6 and GTK 3.24.52 passed all five phases over a private Xvfb X11 display and over native Wayland on WSLg 1.0.79 (Weston `a7e35fdab455`). Both runs used private D-Bus and application state. The published provider bundle loaded native SQLite 3.53.4. The browser exercised the base and upgrade phases. Rollback and migration history checks ran through the same provider without opening a window. PostgreSQL and MySQL server runs, Linux Chromium and Native AOT, macOS, mobile and ARM64 are pending.

Use a disposable database file and a local page with generated SQL bindings. Register named read and write statements with declared parameter types. Give one page access to the statements it needs, then check a peer with narrower access and a page without a grant. Verify wrong or missing parameters are rejected before the connection factory runs. Write and read rows, compare the affected-row count and result values, then restart with the same migration history and confirm it is reused. Use a disposable copy to verify refusal when an applied migration is changed. [Sharpite database setup](../src/content/desktop/desktop-api.md#query-a-registered-database).

## Window state qualification

Run `pwsh -NoProfile -File ./eng/test-window-state.ps1` after building the Windows desktop adapter. The probe builds a Release app and runs its seed and restart phases under a fresh app identity. [Window state smoke test](../../eng/test-window-state.ps1).

Use a disposable app identity and two named windows with different [persistence selections](../src/content/desktop/desktop-api.md#choose-which-window-state-to-restore). For a size-only window, move and resize it, close the app, and verify on restart that the size was restored while normal placement was used. Repeat with position, maximized, visible and fullscreen selections. Check that the windows restore independently and that excluding a part leaves the launch behavior for that part in effect. Test a placement file from an earlier Sharpite version to verify its size, position and maximized state still load.

Exercise explicit save, restore and reset from C#. Repeat the generated frontend calls with and without `DesktopAccess.WindowState`, and check that restore uses the window's configured parts. After resetting, close and reopen the window and check that its configured initial state is restored. For a hidden main window, verify that the tray can reopen it. Repeat with a display disconnected and an active Wayland session when checking how the OS applies stored position.

The Windows x64 Release fixture ran twice under one disposable app identity with WebView2 Evergreen 159.0.4402.72 installed. The first launch verified that the secondary window saved only size and visibility and that the main window kept its normal bounds after entering fullscreen and hiding. On restart, the secondary window restored hidden at the saved size and the main window reopened visible in fullscreen without an active tray. Leaving fullscreen recovered its normal bounds. The generated `desktop.windowState.restore()` call restored fullscreen and the remembered normal bounds after a resize and move. The same fixture verified denial without the grant and a `false` result with the grant but no configured parts. Managed tests also covered remote-origin rejection. Active tray, mixed-DPI displays, Linux and macOS still need native checks for these selections.

## Window decoration qualification

On a disposable desktop profile, toggle the native frame off and on and check `WindowState.IsDecorated` or the generated `isDecorated` field after each transition. Repeat with a window that starts borderless. Check drag regions, size limits and normal controls before and after the frame changes. For web calls, grant `AllowWindowDecorations()` separately from `DesktopAccess.Window`, then verify denial in a window with only the `Window` grant and after navigating to a remote page. [Runtime window decorations](../src/content/desktop/desktop-api.md#toggle-native-window-decorations).

Enable `WindowStateParts.Decorations`, change to a borderless frame, save and restart under the same app identity. Verify that the frame restores and that the window keeps the size and position chosen by its other persistence flags. Repeat with a saved decorated frame and with an older state file that has no decoration value. Check the visible frame separately from state reporting on Linux, where the window manager can decide which decorations to draw.

The live Windows x64 probe passed on a WebView2 window that started framed, a transparent WebView2 window that started borderless, and a bundled Chromium window that started framed. It checked the native frame styles, stable bounds, retained menu, independent resize policy, hidden and maximized state, deferred fullscreen changes and DPI-adjusted client size limits. The native Snap target returned `HTMAXBUTTON` when borderless and returned after leaving fullscreen. Pointer gestures, transparency pixels and moving across displays with different DPI settings still need separate checks.

Run `pwsh -NoProfile -File ./eng/test-window-state.ps1` to exercise the generated decoration API and persistence from seed to restart. Add `-Chromium` to select the bundled engine and `-NativeAot` to publish a native executable. Windows x64 passed with both engines in managed Release and Native AOT. [Window state smoke test](../../eng/test-window-state.ps1).

The Linux x64 native probe passed on Ubuntu 26.04.1 WSL with GTK 3.24.52 and WebKitGTK 2.52.6. Isolated Xvfb verified requested frame state, changes from both initial frame styles, state notifications, unchanged resize policy and X11 title-theme hints. WSLg XWayland also confirmed fullscreen entry, a frame change while fullscreen, the retained request after fullscreen exit and restoration of the previous dark title-theme hint. These probes verified GTK state and X11 hints. Compositor-drawn appearance and AppKit still need native checks.

## Windows capture-affinity qualification

Run `pwsh -NoProfile -File eng/test-windows-window-policies.ps1 -CaptureAffinityOnly -RuntimeIdentifier win-x64` on Windows with the matching native adapter. This checks native affinity and restoration for the fixture's granted window and confirms that the ungranted peer is unaffected. Repeat with the applicable `win-x86` or `win-arm64` adapter.

In an MSVC developer PowerShell with a matching architecture and C++/WinRT headers, run `pwsh -NoProfile -File eng/test-windows-capture-affinity-output.ps1`. The output fixture checks its own synthetic window before exclusion, during exclusion and after restoration using single-window Windows Graphics Capture. It inspects the frame in memory. [Windows capture results](../ai/desktop-evidence.md#windows-capture-affinity) · [Microsoft display affinity](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-setwindowdisplayaffinity).

## Windows global shortcut qualification

Run `pwsh -NoLogo -NoProfile -File eng/test-global-shortcuts.ps1` in an interactive Windows session with WebView2. Add `-Chromium` to select the bundled engine. The probe creates its own app identity and profile. It sends its test shortcuts only while the matching probe window owns keyboard focus. Add `-SkipInput` to run the registration and cleanup checks without sending keystrokes. [Global shortcut probe](../../eng/test-global-shortcuts.ps1).

Use a disposable app with a managed shortcut and two local pages that have `DesktopAccess.Shortcuts`. Verify each owner's lookup and list, callback delivery, explicit removal and removal when its page reloads. Include an ungranted page to check grant denial. Force a native collision on the second key in a batch and verify the first key becomes available again. Check that bulk removal and remove-all touch only the caller's registrations. Release every registered shortcut at the end of the run. [Sharpite shortcut API](../src/content/desktop/desktop-api.md#register-global-shortcuts) · [Windows global shortcuts](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-registerhotkey).

For release delivery, hold the trigger key and confirm the press callback arrives while the key is down. Let go of the trigger and check one subsequent release with the same accelerator spelling. Repeat for a quick tap. Try unregistering or reloading the document while a key is held and check that the retired registration receives no callback after removal. [Win32 key state](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-getasynckeystate).

A Windows x64 fixture on WebView2 Evergreen 159.0.4402.72 verified the builder registration, a dynamic managed callback and exactly-once frontend delivery. A Win32 reservation caused `desktop_unavailable` and left no registration. An app-local duplicate was rejected. The owning page queried and removed its registration. An authorized peer received `false` for both operations, and an ungranted query returned `forbidden`. The probe reserved the native key again after frontend removal and after a document reload. A fresh apphost reserved both managed keys after the original host quit.

The expanded batch probe passed in managed Release on Windows x64 with WebView2 Evergreen and bundled Chromium using `-SkipInput` and `-SkipInput -Chromium`. A Win32 collision triggered rollback and the fixture reserved the released key again. Invalid batches left existing registrations intact, removal counted canonical aliases once, and lists reflected the caller's ownership. Grant denial, page reload and process-exit cleanup also passed. The desktop refused focus for these runs, so keyboard delivery was exercised only in the earlier WebView2 run.

After adding release callbacks, both managed Release engines passed the same registration and cleanup checks with `-SkipInput`. All eight focused tests passed. They exercised collisions and removal through User32 on a message-only window, and checked release ordering, timer lifecycle, independent registrations, repeat, reentrant replacement, suspension, removal and timer failure with controlled key state. Windows declined the probe's foreground request for the keyboard run. Native keyboard-to-release-callback delivery remains pending on Windows.

After the Wayland portal changes, Windows x64 WebView2 passed `eng/test-global-shortcuts.ps1 -SkipInput` again.

## Linux global shortcut qualification

Run `sh eng/test-linux-x11-hotkeys.sh` with the Linux adapter build dependencies, Xvfb with XTEST and the `xtst` development headers and library. The probe builds the native adapter, starts its own Xvfb display and puts a separate X11 client in focus. [X11 shortcut probe](../../eng/test-linux-x11-hotkeys.sh) · [Sharpite shortcut API](../src/content/desktop/desktop-api.md#register-global-shortcuts).

The native adapter probe passed on Ubuntu 26.04.1 WSL x64 using private Xvfb 21.1.22 with XTEST, GTK 3.24.52 and WebKitGTK 2.52.6. Both the WebKit GTK adapter and Chromium's GTK container delivered presses while another X11 client owned focus. The probe checked modifier combinations, lock states, autorepeat, duplicate rejection, rollback after a collision on one lock state, release on removal and shutdown, and delivery of an unmatched key to the focused client. It also checked removing the last shortcut in its own callback and registering a new one afterward. The Wayland session indicator rejected registration when GTK was forced onto X11.

The expanded Xvfb probe passed in both GTK container modes. It verified a single press and release pair through autorepeat, trigger release after modifiers lifted, and no release callback after unregistration or shutdown while the trigger was held. Removing a shortcut from either callback worked, and a separate X11 client could acquire the released grab. [XKB autorepeat](https://xorg.freedesktop.org/releases/current/doc/libX11/XKB/xkblib.html).

A published self-contained Linux x64 WebKitGTK app also passed in the isolated Xvfb environment. Its local page used the generated batch registration and listing, received a synthesized X11 chord once with its original spelling, removed it through aliases, then verified that another press produced no event. Bulk removal cleared the remaining shortcut.

A second self-contained Linux x64 WebKitGTK run in network-isolated Xvfb verified one ordered press and release pair with the original spelling, including a 650 ms hold without an early or duplicate event. A subscribed peer received neither event, and unregistering while held suppressed the later release. The app-owned startup chord delivered its two managed callbacks in order, and neither reached the page.

On WSLg, the native Wayland GTK probe ran at scale 2 with `DISPLAY` unset. Direct X11 shortcut registration returned unavailable, and the painting, input, decorations and tray fallback checks passed. A full Chromium frontend and a physical X11 desktop remain pending. [Native Wayland probe](../../rust/src/linux/probe.rs).

## Wayland global shortcut qualification

Run `sh eng/test-linux-portal-hotkeys.sh` with the Linux adapter development dependencies, GIO, D-Bus tools and Xvfb. It starts a private session bus and a test portal, creates an isolated `.desktop` entry and selects the Wayland portal route while GTK runs on Xvfb. The test service can return controlled approval, denial and lifecycle signals. [Portal fixture](../../eng/test-linux-portal-hotkeys.sh).

To also exercise the generated frontend bindings, use the .NET SDK and the repository's web build prerequisites to publish the probe. Pass its Linux apphost to the same script.

```sh
dotnet publish tests/Fixtures/PortalShortcutProbe/PortalShortcutProbe.csproj -c Release -r linux-x64 --self-contained -o artifacts/portal-shortcut-probe
sh eng/test-linux-portal-hotkeys.sh artifacts/portal-shortcut-probe/PortalShortcutProbe
```

On Ubuntu 26.04.1 WSL x64 with runtime `22f00d4`, the native fixture passed against the test portal with and without host Registry support. It verified registration on the same connection as Registry, early portal responses, denial or a reply without the requested binding, press and release filtering, cancellation of requests and sessions, revocation and connection-loss cleanup. The Linux native X11 tests also passed with the updated adapter in both GTK container modes, including X11 fallback rejection for a Wayland session.

A generated Linux x64 WebKitGTK app passed against the same isolated service. Pending registrations stayed out of lookup and enumeration. `AbortSignal` closed the request and its session, and a denied batch rolled back its earlier binding. An approved shortcut appeared in the owner's list and delivered press and release callbacks, and revocation removed it from the list. The probe also verified that a press during batch approval and its later release stayed hidden, a subsequent press and release both arrived, and bulk removal closed both sessions. The service supplied the portal events in these tests.

On a desktop with a Global Shortcuts portal provider, launch a disposable app from a matching installed `.desktop` entry. Approve a shortcut, choose a different trigger in the portal if offered and keep another app in focus while pressing and releasing that trigger. Check that the owning page receives the requested accelerator string and a peer page receives no events. Then cancel or deny a second binding and confirm the owner sees the failure. Remove an accepted shortcut and verify any other registered shortcut still fires. Reload the page during approval and verify the retired document gets no registration or callback. [Sharpite Wayland shortcuts](../src/content/desktop/desktop-api.md#approve-global-shortcuts-on-wayland) · [XDG portal protocol](https://flatpak.github.io/xdg-desktop-portal/docs/doc-org.freedesktop.portal.GlobalShortcuts.html).

The Ubuntu 26.04.1 WSLg environment has xdg-desktop-portal 1.21.1 and the GTK provider 1.15.3. The installed GTK provider advertises other desktop portals and lacks `GlobalShortcuts`. A compositor-backed approval and key delivery run requires a desktop with a provider for that interface.

Verify two accepted shortcuts can stay active together on Plasma and GNOME, then remove one and check the other still fires. KDE uses one KGlobalAccel component per app ID. A session loads that component's actions and removes loaded actions omitted from its requested set. GNOME creates sessions by handle, stores choices by app ID and looks up a single session for settings-driven rebinds. Concurrent sessions, selective removal and saved remappings remain unqualified on both desktops. [KDE session and action handling](https://github.com/KDE/xdg-desktop-portal-kde/blob/master/src/globalshortcuts.cpp) · [KDE component identity](https://github.com/KDE/xdg-desktop-portal-kde/blob/master/src/globalshortcuts.h) · [GNOME portal backend](https://github.com/GNOME/xdg-desktop-portal-gnome/blob/main/src/globalshortcuts.c) · [GNOME shortcut settings](https://github.com/GNOME/gnome-control-center/blob/main/panels/keyboard/cc-keyboard-manager.c).

## macOS global shortcut qualification

Clang and LLD 22.1.2 on WSL cross-compiled the complete adapter, including the Carbon press and release handler, for arm64 and x86_64 using the macOS 15.5 SDK with a macOS 11.0 object target. Both complete Mach-O libraries linked without unresolved symbols at a macOS 14.0 deployment target. The build reported a preexisting save-dialog deprecation. The Carbon shortcut code separately compiled with `-Wall -Werror` and linked for both architectures against the macOS 11.3 SDK with a macOS 11.0 deployment target. A complete adapter link targeting macOS 11.0 remains unverified.

A live macOS run is pending. Use a disposable AppKit app with managed and frontend shortcuts. Verify ordered press and release callbacks while the app is in the background, and check that removing a held shortcut ends callbacks for that registration. Use an alternate keyboard layout at registration, check that F21 returns unavailable and validate native registration cleanup at shutdown.

## Sonda quality checks

Run `bash eng/quality.sh` on Linux x64 with curl, sha256sum and jq. The script verifies the pinned Sonda download, checks the source tree and writes `artifacts/sonda/report.json`. GitHub Actions retains the report for seven days, including on a failed gate. Inspect parser warnings and code smells alongside the gate. The default scan has no coverage input, so it cannot establish a test coverage percentage.

## What runs automatically

The [desktop contract](../../src/Sharpite/DesktopContract.cs) is the inventory for generated methods and events. Check the [permission tests](../../tests/Sharpite.Tests/FeatureTests.cs), [lifetime tests](../../tests/Sharpite.Tests/LifetimeTests.cs), [desktop regressions](../../tests/Sharpite.Tests/DesktopReliabilityTests.cs) and [generator tests](../../tests/Generator). Contract checks cover names, types and routing. A native operation needs its own runtime check.

| Feature | Automated evidence | Extra check on a real desktop |
| --- | --- | --- |
| App, paths, displays and theme | Generated types, permission grants, app identity, backend, theme and display data | Move between displays with different scale factors and change the OS theme. |
| Windows and placement | State subscriptions, title changes, limits, close veto, immediate close during creation, replacement and state validation | Move, center, resize, topmost, hide, focus, minimize, maximize, restore, toggle fullscreen and restart with a monitor removed. |
| Custom chrome | Native Windows hit tests and icons, CSS roles and System transparency smoke | Drag the title bar, test exclusion zones, hover for Snap Layouts, check alpha and backdrop contrast. |
| Webview | Navigation, back, zoom, stale documents, blocked origins, profile selection and data permissions | Try forward, reload, print preview and DevTools. Check cookie and cache clearing with a disposable profile. |
| Bridge and DI | Generated C# and TypeScript, events, callbacks, cancellation, scope retirement and two-window routing | Close a window mid-request while the other window stays interactive. |
| Notifications, clipboard and browser | Windows submission and Unicode clipboard round trips, HTML fallback and sensitive format checks on disposable clipboard sessions, forbidden links and input validation | Check banner identity, quiet mode and an approved HTTPS link. Use a disposable clipboard for paste and history checks. |
| Menus, tray and shortcuts | Menu validation, Windows hotkey registration and removal, simulated taskbar recreation and failed tray setup | Select a submenu, cancel a context menu, check a custom tray without default items, press shortcuts while the browser child has focus. |
| Dialogs, file drops and taskbar | Input validation, event routing, unsupported capabilities and permission checks | Accept and cancel alert, confirmation, open, multiple file, folder and save dialogs. Drop a temporary file on web content. Verify progress, badge and flash where available. |
| Activation and startup | Concurrent clients, launch arguments, protocol filtering and Windows shortcut checks in a temporary directory | Test installed links and sign-in only in a disposable OS account. Verify a mismatched shortcut is preserved. |
| Renderer and shutdown | Retired renderers, pending disposal, restart limits, clean browser exit and attachment to the expected native parent | Force a renderer failure in a throwaway app. Check recovery of C# state and failure after the configured restart limit. |
| Interactive Razor and Razor Interop apps | DOM clicks, both mounting directions in React, Vue and Svelte, prop changes, callbacks, stale clicks and remounts | Edit a live component, test forms, keyboard focus and the expected HMR or reload behavior. |
| Tooling and shipping | Doctor, activation, generated declarations, template installation, embedded and external assets, Native AOT HTML, Vite, Razor and Razor Interop, minification and optional obfuscation | Test the packaged app offline on a clean target with no developer tools. |

## Windows login startup qualification

In a disposable Windows account, run a published apphost with a separate app identity and a local window granted `DesktopAccess.Startup`. Configure representative fixed arguments, enable startup and inspect the created Shell Link. Check that the target and argument vector survive a second launch. Disable startup and verify removal, including preservation of any unrelated shortcut. Validate actual launch separately by signing out and signing in to the disposable account. [Sharpite startup API](../src/content/desktop/desktop-api.md#start-when-the-user-signs-in) · [Windows startup applications](https://support.microsoft.com/en-us/windows/experience/startup-boot/configure-startup-applications-in-windows).

The checked-in `WindowsShellTests` passed on Windows x64 using Shell Links in a temporary directory. They read the arguments back from the link and used `CommandLineToArgvW` to verify exact boundaries for empty strings, whitespace, quotes, backslashes and Unicode. They also checked conversion from a legacy zero-argument link, a later argument update, removal and byte-for-byte preservation of foreign or edited links. Launch through sign-in still needs qualification.

## Linux login startup qualification

Use a published apphost in a stable path with an opt-in `DesktopAccess.Startup` window and an isolated, absolute `XDG_CONFIG_HOME`. Check that `desktop.startup.isEnabled()` starts out false. Enable startup, verify that the generated `autostart/Sharpite-*.desktop` file references the apphost, and relaunch the same build to check that startup remains enabled. Use `gio launch <entry>` to verify desktop-entry parsing and the executable target directly. Disable startup and confirm the entry is gone. Check an existing entry with a different target and verify its original contents are preserved. [Desktop startup grant](../src/content/desktop/desktop-api.md#start-when-the-user-signs-in).

The self-contained Linux x64 app passed on Ubuntu 26.04.1 LTS under WSL with WebKitGTK 2.52.6, Xvfb, D-Bus and a disposable XDG profile. An ungranted window left the startup directory absent. The granted window and C# API checked initial state, repeated enabling and disabling, and preservation of a conflicting desktop entry. GIO 2.88.0 launched the exact registered apphost with zero arguments, including when its path contained a space, dollar sign, hash and backtick. A path containing `%f` was rejected and left no entry. Four focused xUnit cases passed on Linux.

The bundled Linux x64 AppImage passed in extraction mode in the same session. The fixture verified grant denial, registration, removal and collision preservation. GIO launched the original AppImage at its stable path, which contained spaces, with zero arguments.

The direct-entry backend probe used GIO 2.88.0 and a disposable XDG profile on Ubuntu WSL. It launched the apphost with all 15 fixture arguments intact, including empty values, spaces, controls, Unicode, double quotes, a standalone semicolon and literal percent sequences. The systemd 259.9 XDG generator accepted the same entry. Re-enabling updated its arguments, and disabling removed an entry with a previously configured argument list. The probe also accepted a legacy zero-argument entry and preserved an externally edited `Exec` line.

Run `SHARPITE_VERIFY_XDG_STARTUP_LOADERS=1 dotnet test --project tests/Sharpite.Tests -- --filter-class Sharpite.Tests.LinuxStartupTests` on Linux with GIO and the systemd XDG autostart generator installed. For backslashes, dollar signs and backticks, Sharpite uses a private launcher. The fixture verifies exact literal arguments through GIO and through the command emitted by the systemd generator, including a quoted XDG directory, failed replacement and preservation of foreign files. [Linux launcher evidence](../ai/desktop-evidence.md#linux-autostart-launcher) · [systemd XDG issue](https://github.com/systemd/systemd/issues/36044).

Verify actual sign-in separately in a disposable desktop session that reads the isolated XDG profile. Enable startup, sign out, sign in and check the launched app's identity. Disable startup and repeat the sign-in to check removal. AppImage FUSE mode, installed distribution packages, ARM64 and additional desktop sessions still need native checks.

## macOS login startup qualification

Install a disposable `.app` with a separate app identity, and configure fixed startup arguments. Enable startup and inspect the user's LaunchAgent plist with `plutil -lint` and `plutil -p`. Check that `ProgramArguments` references the installed app and keeps each supplied argument separate. Check the system Login Items settings, sign out and back in to verify launch, disable startup and repeat the sign-in to verify removal. [Sharpite startup API](../src/content/desktop/desktop-api.md#start-when-the-user-signs-in) · [Apple LaunchAgents guide](https://developer.apple.com/library/archive/documentation/MacOSX/Conceptual/BPSystemStartup/Chapters/CreatingLaunchdJobs.html).

All five `MacStartupTests` passed on Windows using scratch `.app` bundles with XML manifests. They covered exact arguments and LaunchAgent keys, existing-entry updates, repeated removal, protection of foreign and edited entries, symlink rejection and validation of the declared bundle executable. Python's `plistlib` independently read the generated plist and recovered the expected value types and arguments, including empty strings, line breaks and literal shell punctuation. Native macOS sign-in, approval controls, Darwin file ownership checks and the binary `Info.plist` path still need qualification.

## Platform qualification

Windows x64 and Linux x64 run the desktop workflow. Linux uses Xvfb for X11 and a separate headless Weston session for Wayland. On Ubuntu 24.04 the CI wrapper grants user namespaces only to the six test browser executable paths for the duration of the job. It leaves Chromium sandboxing enabled.

The desktop workflow also schedules a native Windows ARM64 runner for the System backend. It verifies the SDK architecture, builds the adapter, runs the source and Native AOT demos, creates an unsigned MSIX, and launches an HTML starter from the assembled NuGet package. The installed-package smoke checks that the WebView2 bridge reports ARM64 and enforces the window's desktop grant. Release packing checks that each Windows adapter's PE machine matches its RID.

After running `eng/test-chromium.ps1`, run `dbus-run-session -- bash eng/test-wayland.sh` with Weston and Xvfb installed. To use your existing Wayland socket instead, append `--existing-display`. The suite unsets `DISPLAY` and `GDK_BACKEND` and checks GTK drawing and input at the compositor’s scale. It verifies clicks and Unicode text insertion inside Chromium at both 1× and 2×. It runs System and Chromium with managed and Native AOT HTML apps and the managed Razor Interop demo. Check `artifacts/wayland/` for traces. Chromium runs must show a paint packet and acknowledge shutdown.

The [Wayland input test](../../tests/Wayland/ChromiumInputTests.cs) waits for both the page URL and the field’s color at the scaled click position. Chromium can send a full-size blank frame before it paints the field. The test clicks once in logical coordinates, waits for focus and then sends `Å界`. Timeout messages identify the last missing event.

After the Wayland-only checks, CI starts an independent Xvfb display alongside Weston. Run `dbus-run-session -- bash eng/test-display-selection.sh` to repeat this part on a desktop with both displays. The same published app must follow either login session, fall back if its preferred socket is unavailable, and honor an explicit GTK override. Set `SHARPITE_TRACE=1` to see which display GTK opened.

The release workflow checks both macOS adapter ABIs. The separate [system webview qualification workflow](../../.github/workflows/qualify-system-webview.yml) runs `eng/build.ps1 -Test -Pack` on Linux ARM64 and both macOS architectures. Run it from Actions on the revision to qualify. It opens real WebKitGTK or WKWebView windows, runs the activation probe, and tests locally assembled packages. Keep its results separate from the ABI checks and from Native AOT, Wayland and manual shell qualification.

Transparent Chromium surfaces remain unsupported. Razor Native AOT is in preview for Windows and Linux x64 with the System webview. The [desktop reliability review](../ai/desktop-review.md) records earlier manual checks and [desktop API guide](../src/content/desktop/desktop-api.md) lists platform-specific behavior.

For manual verification, record the exact revision, OS, CPU, display server, scale, backend and result for each action. Mark unavailable hardware or untested interactions explicitly. Keep real user data out of fixtures and avoid changing a personal desktop's startup, protocol registrations or clipboard.
