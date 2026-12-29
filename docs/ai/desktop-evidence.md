# Desktop evidence for the Wails 3.2 and Tauri 2.13 baseline

These runs support the [capability matrix](feature-parity.md). Each revision identifies the tested Sharpite checkout. A later addition to a script needs fresh evidence. CI uses disposable user profiles and local package feeds. No public release, signing identity, store review, Touch ID enrollment or account login is implied.

## Windows local unit checkpoints

| Revision | Windows changes | Local checks |
| --- | --- | --- |
| `d7afdff` | Input enablement, capture affinity, InPrivate controller options and single-file Open filename hints | 678 .NET tests. 14 Windows adapter unit tests passed on x64 and 14 on x86. |
| `b74d11e` | Native caption button policies and named Open and Save extension filters | 681 .NET tests. An additional focused run of 89 tests passed after wiring the named Save default extension. |
| `d1ef5ea` | Bottommost window ordering and optional NSIS license page | 692 .NET tests. An isolated Windows frame check covered bottom placement state, position flags and rollback without creating a window. |
| `cb32e50` | Built-in NSIS language selection | 707 .NET tests. The final focused license and language run passed 26 tests. NSIS 3.13 compiled a UTF-8 license and three language tables in both installer scopes. Archive extraction confirmed the expected artwork bytes. |
| `c4df6ef` | Dedicated frontend permission for clearing an entire browser profile | The Windows x64 workspace suite passed 711 desktop tests and 25 generator tests. The complete grant fixture includes the new opt-in and still checks denial for remote documents. |

These are local build and unit results. They do not establish native UI, installer, browser session, or wider platform behavior for these revisions.

The Windows dialog severity, taskbar attention, and WebView2 zoom controls passed 722 local .NET tests with a warning-free solution build. [Dialog tests](../../tests/Sharpite.Tests/DialogMessageTests.cs) check the fixed Windows button and icon flags, [attention tests](../../tests/Sharpite.Tests/Windows/WindowsTaskbarAttentionTests.cs) check attention flags and foreground handling, and [WebView2 option tests](../../tests/Sharpite.Tests/WebViewPermissionTests.cs) check per-window flags and profile sharing. The Rust adapter passed its 14 locked unit tests on both Windows x64 and x86. Visual shell behavior and live WebView2 keyboard handling need separate results.

The [Windows dialog probe](../../eng/test-windows-dialog-severity.ps1) checks fixture ownership, native icons and buttons, and the managed response to OK and Cancel. It passed a local build-only check and runs on disposable hosted Windows runners. The [WebView2 zoom probe](../../eng/test-windows-webview-zoom.ps1) passed locally on Windows x64 and x86 under WOW64. A same-profile peer started after verifying the disabled WebView2 setting, then reached 137 percent host zoom. The optional `-CheckKeyboard` path needs a foreground hosted runner. At `2130978` the x64 runner did not receive the trusted keyboard acknowledgement and the ARM64 runner could not acquire the intended foreground window. Shortcut behavior remains unverified.

The [InPrivate smoke](../../eng/test-windows-inprivate.ps1) checks storage separation and restart behavior on hosted Windows. The [window policy smoke](../../eng/test-windows-window-policies.ps1) reads the fixture's native caption, input, and stacking states, and checks capture affinity requests when composition is available. Both fixtures built locally, and the InPrivate fixture also published a self-contained x86 apphost. The [installer check](../../eng/test-windows-installers.ps1) exercises silent NSIS setup, upgrade and removal when the license and language chooser are configured. Live results for these added checks remain pending.

The [ARM64 job after the cookie fix](https://github.com/ShadowNineX/Sharpite/actions/runs/52070997846/job/161005569001) reached the plain alert and showed its single enabled button under `IDCANCEL`. The updated fixture checks that an alert has one visible enabled button and a confirmation has two separately enabled controls. It preserves ownership, severity icon and managed confirmation checks. This fixture passed on self-contained x86 under WOW64 and on hosted [Windows x64](https://github.com/ShadowNineX/Sharpite/actions/runs/52072832457/job/161011348587) and [ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/52072832457/job/161011348729) at `42e7a73`.

The [ARM64 job at `4b18544`](https://github.com/ShadowNineX/Sharpite/actions/runs/52196451333/job/161407951443) applied Windows capture protection and verified exact native HWND affinity during enablement and restoration. Both WebView2 keyboard probes in the same job failed during focus acquisition before sending a trusted key. The revised fixture classifies an unavailable foreground window separately from delivery or behavior assertions.

The [MSI updater build-only fixture](../../eng/test-windows-msi-update.ps1) created and inspected two packages for each of Windows x64 and x86. In each pair, the two releases have a shared UpgradeCode and different ProductCodes. The live installed upgrade and relaunch remain separate checks.

The Windows [installed guide test](../../eng/test-doc-examples.ps1) built a generated 0.1.6 app from a fresh local package with `dotnet.exe` absent from PATH. Binding generation and asset assembly used the SDK host. A source build also passed with `DOTNET_HOST_PATH` unset and `dotnet` available on PATH. [.NET host selection](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-environment-variables#dotnet_host_path).

## Windows 11 WinUI tray

The [WinUI tray fixture](../../eng/test-windows-winui-tray.ps1) identified native XAML menu items on Windows 11 build 26300 with Windows App Runtime 2.7.2. Four consecutive x64 runs passed command invocation, checked and disabled state, submenu activation, repeated opening and Escape dismissal. A separate local capture checked the dark theme. The x86 smoke passed some runs. In a failed diagnostic run both native popup windows opened and dismissed when another process gained foreground focus. Isolated x86 repeatability and ARM64 need live results.

A network-disabled Windows Sandbox guest on build 26100 ran the self-contained x64 fixture with `--expect-classic --expect-rid=win-x64` and a locally mapped Microsoft Fixed Version WebView2 runtime. The guest had no registered x64 Windows App Runtime 2. The native classic popup opened and dismissed, and its pointer and keyboard activation callbacks both arrived. Reproduce the fallback with the PowerShell probe's `-ExpectClassic` option on an eligible Windows desktop.

The [ARM64 job at `2d81de6`](https://github.com/ShadowNineX/Sharpite/actions/runs/52077766246/job/161027026557) installed Windows App Runtime 2.7.2 and timed out waiting for the popup. The independent Windows SDK shell probe had confirmed that the runner refused tray registration. The revised fixture can exercise the WinUI renderer directly on such a host. That mode passed locally on Windows x64. ARM64 tray integration still requires a functioning Explorer notification area.

The [ARM64 job at `6a92191`](https://github.com/ShadowNineX/Sharpite/actions/runs/52080396389/job/161035509022) installed Windows App Runtime 2.7.2 and passed the renderer mode after the Windows SDK shell probe reported refused tray registration. It verified actual XAML controls, repeated opening, commands, checkbox state, submenus and dismissal. The [ARM64 job at `586777f`](https://github.com/ShadowNineX/Sharpite/actions/runs/52083128934/job/161044318474) repeated the renderer pass on Windows 11 build 26200. The independent SDK probe again reported `2147500037` on tray registration. Testing the full path still requires an ARM64 desktop that accepts notification icons.

The [ARM64 job at `7a8dc74`](https://github.com/ShadowNineX/Sharpite/actions/runs/52194945492/job/161403110338) repeated the native XAML pass with a self-contained `win-arm64` apphost. It asserted the runtime identifier and printed `Arm64` and `XAML/MenuFlyoutItem`. The independent SDK probe again returned `2147500037` for notification icon registration.

## Windows icon inputs

On Windows x64 build 26300, `pwsh -NoProfile -File ./eng/test-icons.ps1` passed using the source CLI on .NET 11 x64 and x86 under WOW64. The working tree was based on `742c474`. The fixture compared the ICO digest from a direct input and a JSON manifest, verified exact RGBA pixels from a relative source path with transparent padding, and rejected malformed manifests, missing images and manifest chains. It also checked that a PNG with a `.json` extension still works. This CLI test uses no webview.

## Cross-platform SVG icons

The [source CLI fixture](../../eng/test-icons.ps1) passed under Windows x64 and Windows x86 .NET 11. It verified direct SVG input, an SVG manifest, exact RGBA pixels after cropping and padding, a viewBox-only ICO, and rejection of missing fit and malformed XML. An SVG referencing a local external shape and stylesheet retained only its inline artwork.

On Ubuntu 26.04.1 x64 in WSL with the .NET 11.0.0 Linux runtime, the CLI accepted a viewBox-only SVG both directly and through its manifest. Both runs generated identical ICO files and produced ICNS and hicolor outputs.

The complete icon fixture also passed on Ubuntu against the extracted 0.1.6 CLI NuGet package using PowerShell 7.7.1. The archive included the Windows x86, x64, and ARM64, Linux x64 and ARM64, and universal macOS renderer binaries. The separate framework package loaded its MSBuild runner without bundling the native renderer.

The expanded icon check covered PNG manifests, SVG sources and manifests, output sizes, and matching ICO, ICNS and hicolor assets. Native hosted jobs emitted the fixture's completion marker on [Windows x64](https://github.com/ShadowNineX/Sharpite/actions/runs/52083128934/job/161044318465), [Windows ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/52083128934/job/161044318474), [Linux x64](https://github.com/ShadowNineX/Sharpite/actions/runs/52083128934/job/161044318286) and [Linux ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/52083128934/job/161044318324) at `586777f`, and on [Intel](https://github.com/ShadowNineX/Sharpite/actions/runs/52080396383/job/161035508616) and [Apple Silicon](https://github.com/ShadowNineX/Sharpite/actions/runs/52080396383/job/161035509045) at `6a92191`.

The Windows x64 solution checkpoint at `c63d678` with the local workspace changes passed 732 managed tests and both TypeScript projects' type checks. The extracted Windows CLI passed the same icon fixture. The extracted framework runner assembled the demo's external frontend assets.

## Windows WebDriver

The [WebDriver fixture](../../eng/test-windows-webdriver.ps1) passed on Windows x64 build 26300 with matching WebView2 Evergreen and x64 Microsoft EdgeDriver 159.0.4402.78. A second run with `-RuntimeIdentifier win-x86` passed with a self-contained x86 apphost under WOW64 and the same x64 driver. Both used a disposable profile, opened a W3C session, found a button, checked a trusted WebDriver click, verified a generated C# binding call and deleted the session. The source checkout was based on `55bd8c7`. Windows ARM64 remains open.

## Runtime application icons

The [Windows WebView2 fixture](../../eng/test-windows-app-icon.ps1) passed on x64 and x86 under WOW64. Native readback of both icon sizes confirmed startup icons, replacement on windows using the shared icon, preservation of a per-window override, inheritance for a new window, and restoration of the startup icon. Invalid ICO input left the current icon in use. Run the fixture with `-WithLocalProfile` on a Windows desktop.

The [ARM64 run at `7a8dc74`](https://github.com/ShadowNineX/Sharpite/actions/runs/52194945492/job/161403110338) passed the same native app and per-window icon checks, and read both expected sizes from the standalone Windows demo.

The [GTK icon regression](../../rust/src/linux/app_icon.rs) and a managed smoke using `Window.SetIconAsync` and `SharpiteApp.SetIconAsync` passed on Ubuntu x64 under private Xvfb and Weston. They confirmed retention after an invalid path, per-window override across app icon replacement and reset, inheritance by future windows, and resuming the current app icon when clearing an override. The native test also checked release of the retired pixbuf and safe destruction and recreation of an inherited peer during the icon notification. The measured result is GTK window icon state. Shell placement and Linux ARM64 remain open.

The [native GTK fixture](../../rust/src/linux/app_icon.rs) passed on Ubuntu x64 under Xvfb/Openbox and private Weston. It confirmed the selected pixbuf for existing and newly opened windows, retention after an invalid path, restoration and shutdown cleanup. It checks GTK window icon state. On macOS, the [native probe](../../rust/src/macos/probe.rs) compiles for Intel and Apple Silicon and checks application icon replacement, failure retention and restoration. Verify live macOS and remaining native architecture results.

At `42e7a73`, the native Mac probe failed its AppKit pointer-identity check immediately after the icon setter returned success on [Intel](https://github.com/ShadowNineX/Sharpite/actions/runs/52072831625/job/161011348018) and [Apple Silicon](https://github.com/ShadowNineX/Sharpite/actions/runs/52072831625/job/161011348272). The revised probe opens a window and compares the image returned by AppKit before replacement, after replacement, after a failed load and after restoration. Hosted runs also collect native desktop probe failures so the separate WKWebView checks can execute.

On [Apple Silicon at `c4f182a`](https://github.com/ShadowNineX/Sharpite/actions/runs/52076273492/job/161022298369), replacement and failed-load retention passed and the restored image differed from the initial image. The updated adapter resets AppKit's default with a null image and keeps any explicit Sharpite startup image for restore. The selected-display workflow in the same run entered fullscreen before a request to leave returned an error during AppKit's transition. The updated adapter defers the latest fullscreen state request until that transition ends.

The [Apple Silicon job at `f318fb0`](https://github.com/ShadowNineX/Sharpite/actions/runs/52078622968/job/161029797268) passed native pixel comparison after restoring the default and explicit startup icons. The separate browser fixture entered and left fullscreen on the selected display and rejected invalid coordinates and an ungranted peer. The simulated native fullscreen failure checkpoint expected a main-queue task to execute during its run-loop pump. The revised native check verifies that an already satisfied state clears immediately.

The [Intel](https://github.com/ShadowNineX/Sharpite/actions/runs/52080396383/job/161035508616) and [Apple Silicon](https://github.com/ShadowNineX/Sharpite/actions/runs/52080396383/job/161035509045) jobs at `6a92191` both passed the native icon replacement, failed-load retention and pixel comparison after restoring default and explicit startup icons.

## WebView2 downloads

The [download fixture](../../eng/test-windows-webview-downloads.ps1) passed on Windows x64 and with the self-contained Windows x86 apphost under WOW64. The browser served both attachment requests. The ordinary window saved the expected bytes and the blocked window produced no download. The profile is prepared in a separate process that waits for the setup browser to release it before the app starts. Run the fixture on Windows with `-WithLocalProfile`. The [x64](https://github.com/ShadowNineX/Sharpite/actions/runs/52058689080/job/160966402542) and [ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/52058689080/job/160966402518) hosted jobs also passed the download step before failing in the separate keyboard zoom check. [Microsoft BrowserProcessExited](https://learn.microsoft.com/en-us/microsoft-edge/webview2/reference/winrt/microsoft_web_webview2_core/corewebview2environment?view=webview2-winrt-1.0.3856.49#browserprocessexited).

## WebKitGTK downloads

The [Linux download fixture](../../eng/test-linux-webview-downloads.ps1) passed on Ubuntu 26.04 WSLg x64 with WebKitGTK 2.52.6 on XWayland and with the native Wayland backend and X11 display unset. Two windows shared the same profile and both requested attachments from a private loopback origin. The ordinary window wrote the expected 30 bytes to the private download directory verified by GLib. The blocked window left no file. The `-VerifyAllowBoth` control saved both files with blocking disabled. The [native Linux ARM64 job at `1fe57c8`](https://github.com/ShadowNineX/Sharpite/actions/runs/52059533833/job/160969110869) also passed the ordinary and blocked pair.

## WKWebView downloads

The [opt-in native delegate probe](../../rust/src/macos/probe.rs) checks selector isolation, navigation action classification, displayable inline responses, and attachment and non-displayable responses. On [Intel](https://github.com/ShadowNineX/Sharpite/actions/runs/52059533833/job/160969111042) and [Apple Silicon](https://github.com/ShadowNineX/Sharpite/actions/runs/52059533833/job/160969110536) macOS at `1fe57c8`, that probe and the [loopback app fixture](../../eng/test-macos-webview-downloads.ps1) passed. The ordinary peer loaded and the blocked page survived the attachment navigation without a download file.

## Host-directed browser download destinations

The [loopback fixture](../../eng/test-browser-download-destination.ps1) verified that the host chose the accepted download's path, the output matched the response bytes, a second window declined its download, and exactly one successful callback arrived. It passed with WebView2 on Windows x64 and a self-contained x86 app under WOW64. It also passed with WebKitGTK on Linux x64 using an isolated runtime profile and D-Bus session. The same fixture passed at `42e7a73` on [Windows ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/52072832457/job/161011348729) and [Linux ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/52072831625/job/161011347611).

The [combined WKWebView fixture](../../eng/test-macos-webview-downloads.ps1) at `c4f182a` confirmed per-window opt-out, an ordinary peer download, host-selected destination and an independently declined download on [Apple Silicon](https://github.com/ShadowNineX/Sharpite/actions/runs/52076273492/job/161022298369) and [Intel](https://github.com/ShadowNineX/Sharpite/actions/runs/52076273492/job/161022298735).

## System webview background changes

The [WebView2 fixture](../../eng/test-windows-webview-background.ps1) passed in isolated same-profile windows on Windows x64 and a self-contained Windows x86 app under WOW64. The controller readback matched opaque colors, Windows alpha normalization and zero alpha in the transparent window. An opaque window rejected the zero-alpha request.

The same Windows x64 and x86 fixture also changed each Win32 client color through the C# window API. It sent `WM_ERASEBKGND` to the two fixture windows with an offscreen GDI surface and checked the exact RGB pixel for each window, including ignored Windows alpha. Desktop compositing remains open.

At `8fba24f`, the [hosted Windows ARM64 job](https://github.com/ShadowNineX/Sharpite/actions/runs/52064430213/job/160984674922) passed both background layers, the native WebView2 zoom policy and host zoom, accelerator policy startup, external owner and child lifetime checks. The job later failed in the separate dialog probe. The corresponding [x64 job](https://github.com/ShadowNineX/Sharpite/actions/runs/52064430213/job/160984674927) passed the same checks before that failure.

The [WebKitGTK fixture](../../eng/test-linux-webview-background.sh) passed on Ubuntu 26.04 WSLg x64 with private XDG storage, on Wayland and XWayland. It checked independent WebKit and native frame colors, changed RGBA in same-profile windows, and rejected non-opaque native colors in the ordinary window. A native GTK fixture with an RGBA visual also checked the exact premultiplied pixel when GTK rendered its realized window into an offscreen Cairo image. Native ARM64 and final compositor pixels remain open.

The AppKit window background adapter and its [property probe](../../rust/src/macos/probe.rs) passed locked Rust cross-checks for Intel and Apple Silicon. The probe checks opaque and semi-transparent colors, peer isolation, and a missing window. Native macOS execution and compositing remain open.

## Native Windows ownership

The [owner fixture](../../eng/test-windows-native-owner.ps1) passed in x64 WebView2 and with a self-contained x86 app under WOW64. It checked `GW_OWNER` and top-level style for a window opened by trusted C# using an HWND from the same UI thread. Destroying the owner emitted one `Closed` event and removed the window without raising `Closing`. Destroying a second owner before WebView2 startup also removed its window, and late callbacks did not restore it.

The [child fixture](../../eng/test-windows-native-child.ps1) also passed Windows x64 WebView2 and self-contained x86 under WOW64. It checked `GetParent` and `WS_CHILD`, parent-relative logical geometry, explicit resize, and rejection of fullscreen, bottom ordering and caption-button changes. Native parent destruction retired the child before and after the webview became ready, with one `Closed` event and no late revival. Mixed DPI remains open. Both fixtures also passed on [hosted Windows ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/52064430213/job/160984674922).

The [cooperative owner fixture](../../eng/test-windows-cooperative-owner.ps1) passed locally on Windows x64 and self-contained x86 under WOW64. It rejected the wrong process ID, verified `GW_OWNER` and top-level style for owners on another thread and in a fixture process, and observed one `Closed` without `Closing` when the owner lifetime ended. It checked retirement before and after WebView2 readiness. Native ARM64 remains open.

## Linux launcher indicators

The [launcher fixture](../../eng/test-linux-launcher.sh) started a WebKitGTK app on Ubuntu 26.04 WSLg x64 over Wayland and XWayland and monitored only its private D-Bus session. The managed taskbar API emitted typed Unity LauncherEntry updates for 37 percent progress and a count of 91 against the configured `.desktop` ID. It cleared progress and count independently and rejected a nonnumeric badge.

The [ARM64 job at `586777f`](https://github.com/ShadowNineX/Sharpite/actions/runs/52083129013/job/161044318564) passed the same LauncherEntry message fixture. A panel drawing those indicators remains a separate check.

## Fullscreen on a selected display

On Ubuntu 26.04 WSL x64, the [native GTK fixture](../../rust/src/linux/fullscreen_target.rs) passed on isolated Openbox with Xvfb and headless Weston 14.0.2, each with a single virtual display. A separate nested Weston session exposed two virtual outputs. GTK reported fullscreen on the selected noncurrent monitor, then exited fullscreen. The [WebKitGTK app fixture](../../eng/test-fullscreen-monitor.ps1) passed in the single-display X11 and Wayland environments. A granted local page selected the display and observed fullscreen entry and exit. It rejected an off-screen point, and the peer with only the general window grant was denied.

The [AppKit property and delegate probe](../../rust/src/macos/probe.rs) covers negative display coordinates, origin restoration on failed entry or exit, and cleanup when no transition starts. The [Intel](https://github.com/ShadowNineX/Sharpite/actions/runs/52080396383/job/161035508616) and [Apple Silicon](https://github.com/ShadowNineX/Sharpite/actions/runs/52080396383/job/161035509045) jobs at `6a92191` passed entry and exit, invalid point rejection and peer grant enforcement for the selected display. Mixed-DPI multiple-display behavior remains open.

## Desktop browser profile clearing

The [profile clearing fixture](../../eng/test-webview-clear-all.ps1) passed on Windows x64 WebView2, with a self-contained x86 app and x86 native adapter under WOW64, and on Ubuntu 26.04 x64 WebKitGTK over WSLg. It checked the default frontend denial, seeded cookies, localStorage and IndexedDB in two disposable profiles, saw the first profile's data from a second window, awaited clearing and verified the result after navigation. All three kinds of data were absent from the first profile and still present in the second. The Linux probe used a private HTTP loopback origin and the desktop .NET 11.0.101 SDK.

On WKWebView, [Intel](https://github.com/ShadowNineX/Sharpite/actions/runs/52080396383/job/161035508616) and [Apple Silicon](https://github.com/ShadowNineX/Sharpite/actions/runs/52080396383/job/161035509045) at `6a92191` passed clearing cookies, localStorage and IndexedDB only in the selected shared profile, with the separate local-window grant.

The [native Linux ARM64 run at `7405084`](https://github.com/ShadowNineX/Sharpite/actions/runs/52052986657/job/160948168653) passed completion and profile isolation under WebKitGTK. The fixture at `10bb609` checked denial with the legacy-only permission and allowed clearing with the separate opt-in on Windows and Linux x64. At `c4df6ef`, the updated profile fixture also passed on [Linux ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/52055054310/job/160954810019) and [Windows ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/52055054270/job/160954810387). The latter job later failed in the separate WebView2 download fixture.

The dedicated grant also passed with a self-contained Windows x86 apphost under WOW64 at `556675e`.

## AppKit and WKWebView property policies

The [Intel](https://github.com/ShadowNineX/Sharpite/actions/runs/52080396383/job/161035508616) and [Apple Silicon](https://github.com/ShadowNineX/Sharpite/actions/runs/52080396383/job/161035509045) jobs at `6a92191` passed per-window link preview, inactive scheduling, inspector availability and legacy window sharing property checks. Actual scheduling timing, Safari attachment and screen capture were outside the property probes.

## Application shutdown and veto

The [resident app](../../eng/test-resident-app.ps1), [exit](../../eng/test-exit.ps1) and [restart](../../eng/test-restart.ps1) fixtures passed on hosted [Windows x64](https://github.com/ShadowNineX/Sharpite/actions/runs/52194945492/job/161403110469), [Windows ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/52194945492/job/161403110338), [Linux x64](https://github.com/ShadowNineX/Sharpite/actions/runs/52194945492/job/161403110275), [Linux ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/52194945492/job/161403110249), [Intel macOS](https://github.com/ShadowNineX/Sharpite/actions/runs/52080396383/job/161035508616) and [Apple Silicon](https://github.com/ShadowNineX/Sharpite/actions/runs/52080396383/job/161035509045). The resident fixture reopened the main window while the host remained active, vetoed exit code 9 while the browser was attached, and then exited with code 17. Each shutdown callback ran once, with hosted service disposal between the two callbacks. Windows and Linux x64 Chromium also passed.

The self-contained Windows x86 WebView2 fixtures passed locally under WOW64. They confirmed native process architecture, resident reopen and veto, exit behavior, and replacement with a new PID that retained arguments, working directory and stored data. The hosted x86 workflow now repeats these checks.

## Desktop clipboard

The disposable [clipboard fixture](../../eng/test-clipboard.ps1) verified Unicode text and clear, HTML with a plain-text fallback, sensitive text format, and RGBA pixels including alpha at 3 × 2 and 3840 × 2160. It passed on [Windows x64 WebView2 and Chromium](https://github.com/ShadowNineX/Sharpite/actions/runs/52194945492/job/161403110469), [Windows ARM64 WebView2](https://github.com/ShadowNineX/Sharpite/actions/runs/52194945492/job/161403110338), [Linux x64 WebKitGTK and Chromium](https://github.com/ShadowNineX/Sharpite/actions/runs/52194945492/job/161403110275), [Linux ARM64 WebKitGTK](https://github.com/ShadowNineX/Sharpite/actions/runs/52194945492/job/161403110249), [Intel macOS](https://github.com/ShadowNineX/Sharpite/actions/runs/52080396383/job/161035508616) and [Apple Silicon](https://github.com/ShadowNineX/Sharpite/actions/runs/52080396383/job/161035509045). These fixtures round-trip through the same app. Linux used private X11.

A local x64 GTK 3 run used a Wayland keyboard and pointer seat in Weston nested inside private Xvfb with independent Sharpite and GTK processes. It verified exact HTML and Unicode fallback, the sensitive format and text, and exact RGBA images at both sizes in both directions. A fresh seat returned empty text and image reads. Weston 14.0.2 kept the previous offer after `set_selection(NULL)`, so clearing an existing offer and sequential replacement remain open. A separate seatless Weston run verified the [GTK change at `773ee91`](https://github.com/ShadowNineX/Sharpite/commit/773ee91) returns unavailable for writes and empty for text reads without a native abort. Windows x86, Wayland ARM64 and cross-application transfers on the other platforms remain open. [Wayland selection request](https://wayland.freedesktop.org/docs/html/apa.html#protocol-spec-wl_data_device-request-set_selection).

## Native file drag phases

The [Windows OLE fixture](../../tests/Sharpite.Tests/Windows/WindowsDropTargetTests.cs) directly invoked the registered target callbacks on x64 and x86 under WOW64. It verified grouped paths, physical client coordinates, cancellation, legacy delivery, malformed paths and changing the target during a callback. The [GTK fixture](../../rust/src/linux/file_drag.rs) drove an XTEST pointer between a real GTK drag source and two destination windows under private Xvfb. It verified exact file and position data, enter, movement, cancellation, drop, and the legacy per-file route. The scoped [AppKit probe](../../rust/src/macos/file_drag.rs) builds for Intel and Apple Silicon and is ready to run against WKWebView with a fixture-only pasteboard. [Bridge tests](../../web/runtime/file-drop.test.ts) verified drop-zone targeting, CSS coordinates, multiple listeners and hover cleanup. Live Explorer and Finder gestures, native Wayland gestures, and Chromium routing remain open.

In browser-compatible mode, the [private WebView2 fixture](../../eng/test-windows-webview2-file-drops.ps1) passed locally on x64 and x86 under WOW64. It submitted two disk-backed fixture files to a private WebView2 instance through loopback CDP. WebView2 reported a trusted drop and Sharpite received both exact paths in order, including Unicode and a space. DOM-synthetic events carrying either an in-memory or real disk file produced no additional paths. The same browser delivered a trusted internal HTML text drag to the page's target with its expected text and no additional file path. The probe did not use the system pointer. Native ARM64 and Explorer gestures remain open.

## Directional window resizing

The [Windows tests](../../tests/Sharpite.Tests/Windows/WindowsResizeDragTests.cs) passed all eight directions, rejection and negative monitor coordinates on x64 and x86 under WOW64. An [isolated GTK X11 fixture](../../rust/src/linux/window_resize.rs) performed real corner and edge resizing under Openbox using a genuine primary press and verified exact geometry. A separate main-thread WebKitGTK fixture verified the same corner behavior. Both Linux fixtures ran on x64.

On x64 native Wayland in nested Weston, the genuine press serial reached `xdg_toplevel.resize` and GTK changed the window from 300 × 240 to 375 × 285 during the gesture. On release the compositor sent a zero-size configure and GTK restored the old dimensions. A separate stock GTK 3 window reproduced that behavior. Post-release Wayland geometry, Linux ARM64 and native Windows sizing gestures remain open.

## Native cursor grab lifecycle

The [Windows lease fixture](../../tests/Sharpite.Tests/Windows/WindowsCursorConfinementTests.cs) used an injected backend to verify exact window ownership, foreign clip preservation, moving the client rectangle, focus loss, Escape, deferred desktop cleanup and failed native calls. The [AppKit lease tests](../../rust/src/macos/cursor_grab.rs) used a fake Core Graphics backend to verify one owner, retry after failed restoration, and release without automatic reacquisition. Locked native-probe builds passed for Intel and Apple Silicon. The managed permission tests checked that the local cursor grab grant is independent of cursor reads and moves and that a remote page is denied. These tests did not lock or confine the host cursor. The [Windows hosted fixture](../../eng/test-windows-cursor-grab.ps1) built on x64 and x86 under WOW64. It checks real clip coordinates, peer denial, explicit release, focus loss and pointer restoration on a disposable runner. Actual pointer confinement and fixed-position lock on native desktops remain open.

## Flatpak document picker

The [GTK lifecycle test](../../rust/src/linux/native_file_picker_fixture.rs) passed on Linux x64 under private Xvfb and D-Bus. It verified that destroying the owner cancels the real GTK native chooser. The [Wayland Flatpak probe](../../eng/flatpak/verify-portal-ci.sh) is wired for x64 and ARM64. It builds a separate strict fixture bundle, correlates a real FileChooser request and response, and checks cancellation, the exact selected document bytes and lack of direct access to both host fixture files. Local build, shell and D-Bus parser checks passed. The installed Wayland portal round trip and transient parenting remain open.

## Named file picker filters

The [managed dialog tests](../../tests/Sharpite.Tests/FileDialogTests.cs) passed on Windows x64, including order, Unicode names, normalized extensions and limits for the native adapter. The [Linux x64 GTK fixture](../../rust/src/linux/native_file_picker_fixture.rs) passed under private Xvfb and seated Weston with isolated D-Bus sessions. It verified the default group, switching groups, case-insensitive extensions, and the legacy flat list on GTK chooser objects. Both Open and Save exercised the GTK widget and native chooser. The [AppKit probe](../../rust/src/macos/services/dialog_filters.rs) builds for Intel and Apple Silicon and checks the Open and Save panel type choices, switching, and restoration after use. Live macOS panel interaction, Linux ARM64, and the Flatpak portal's display and enforcement of filter choices remain open. [GTK portal filter transport](https://github.com/GNOME/gtk/blob/gtk-3-24/gtk/gtkfilechoosernativeportal.c#L350-L358).

The [Flatpak log verifier](../../eng/flatpak/verify-portal-log.py) checks that the actual `OpenFile` request contains both groups in order and selects the first group through `current_filter`. The managed fixture builds and the parser passed with local GTK serialization and private D-Bus monitor formatting. The [hosted Windows picker probe](../../eng/test-windows-picker-filters.ps1) builds on x64 and x86 under WOW64. It targets the fixture's real Open and Save controls, checks the order and selection, then cancels both dialogs. The installed Flatpak and live Windows runs remain pending.

## Declarative app CLI matches

The [app-owned schema and match binding recipe](../src/content/reference/cli-matches.md) reads a packaged JSON definition using the same launch parser for startup and single-instance activation. The [recipe fixture](../../eng/test-desktop-app-arguments.ps1) at `3f6d5c8` passed on Windows x64 WebView2 in managed Release and Native AOT with JSON reflection disabled, self-contained Windows x86 under WOW64, and Linux x64 WebKitGTK 2.52.6 over private X11 and Wayland. It verified the example's rendered match map after two secondary launches, including nested commands, a spaced positional value, repeated flags and list options. The peer's match request and both pages' raw argument requests returned `forbidden`. The fixture also checked help, version, choices, required positional values and disabled response files. Other targets and optional engines remain to be qualified.

## Display lookup by desktop coordinates

The [geometry tests](../../tests/Sharpite.Tests/DisplayAtTests.cs) passed on Windows x64, covering left and top inclusion, right and bottom exclusion, negative origins, overflow-safe endpoints, overlaps and off-display points. The [live fixture](../../eng/test-fullscreen-monitor.ps1) at `c090bd8` passed with `-DisplayLookupOnly` on Windows x64 WebView2, self-contained x86 under WOW64, and Linux x64 WebKitGTK over private X11 and Weston Wayland. It compared each display center with actual system display geometry, required `null` off-screen, and denied a peer with the window grant but without the display grant.

## Framework version metadata

The [framework version test](../../tests/Sharpite.Tests/FrameworkVersionTests.cs) distinguished the Sharpite release version, configured application version, and .NET runtime version. The default Windows x64 build and a separate `SharpiteReleaseVersion=0.1.6-rc.3` build passed, with the prerelease suffix preserved and the source revision omitted. The [live version fixture](../../eng/test-desktop-paths.ps1) passed on Windows x64 WebView2 and self-contained x86 under WOW64. The granted page received the host's version, and the ungranted peer was denied.

## Lexical path utilities

The [managed syntax tests](../../tests/Sharpite.Tests/DesktopPathTextTests.cs) passed all 30 Windows and POSIX cases on Windows x64. They cover drives, UNC shares, ordinary relative paths, aggregate input limits, and Windows device namespaces. All 43 desktop contract tests and all 25 generator tests passed. The [exhaustive TypeScript consumer](../../tests/Generator/DesktopClient.mts) exercises each path binding through the WebView2, WebKit and Chromium transport shims.

The [published path fixture](../../eng/test-desktop-paths.ps1) passed in x64 WebView2 and self-contained x86 under WOW64 with existing compatible native adapters. Both verified native path separators and list delimiters, string operations, resolution from the host working directory, and denial to the ungranted peer.

At `63658ee` the same fixture also passed on Linux x64 WebKitGTK over private X11 and Weston Wayland. The two logs recorded their actual GDK display backend and the checks for lexical paths, packaged sidecars and permission denial. Linux ARM64 and macOS remain open.

## Desktop image decoding

All nine [managed image tests](../../tests/Sharpite.Tests/DesktopImageTests.cs) passed on Windows x64 with .NET 11. They cover PNG filters and exact pixels, the CLI's square, contain and cover behavior, ICO frame selection, bitmap row order and padding, alpha and mask handling, and malformed input. The [generated client tests](../../tests/Generator/DesktopClient.mts) check binary views, stream framing and local RGBA copying across the WebView2, WebKit and Chromium transport shims. The 47 desktop contract tests include the independent image and file-read permissions. The web suite passed 146 tests, including the image stream helpers and the Vite mock.

The [published image fixture](../../eng/test-desktop-images.ps1) passed in x64 WebView2 and self-contained x86 under WOW64 with compatible native adapters, and in Linux x64 WebKitGTK over private X11 and Weston Wayland. It exercised PNG and ICO file decoding, offset binary input, invalid image errors, copied RGBA, and exact pixels across multiple chunks. The two peer pages checked the image grant and file-read grant independently. Windows ARM64, Linux ARM64 and macOS live results remain open.

The expanded PNG and ICO tests passed 26 cases on Windows x64. The [PNG fixtures](../../tests/Sharpite.Tests/PngFormatTests.cs) cover packed and 16-bit samples, palette and transparent colors, filters, and all Adam7 passes. The [ICO fixtures](../../tests/Sharpite.Tests/IcoPaletteTests.cs) cover indexed rows, BGR555, PNG-backed palettes, and transparency masks. The CLI's original PNG acceptance and fit behavior also passed. The updated live fixture verified exact indexed PNG colors and three alpha values in WebView2 on Windows x64 and x86 under WOW64, and WebKitGTK on Linux x64 under private X11 and Weston Wayland.

## Native menu section headings

The [managed heading tests](../../tests/Sharpite.Tests/MenuSectionHeaderTests.cs) passed all eight cases on Windows x64, including unselectable headings, preserved callback indexes, and rejection of conflicting context item fields. The [generated client fixture](../../tests/Generator/DesktopClient.mts) forwarded a nested heading through the WebView2, WebKit and Chromium transport shims. The AppKit probe compiled with locked dependencies for Intel and Apple Silicon. It checks AppKit heading identity, absent action and shortcut, nesting, and the following command tag. Live AppKit presentation and native keyboard navigation remain open.

## Standard application menu roles

The [managed role tests](../../tests/Sharpite.Tests/ApplicationMenuRoleTests.cs) and heading regression tests passed all 14 cases on Windows x64. The [AppKit probe](../../rust/src/macos/services/menu.rs) compiled for Intel and Apple Silicon, including role identity, default shortcuts, unknown-role fallback and command indexes in application, context and tray menus. Live AppKit presentation and action dispatch remain open.

## Windows x86 log destinations

The [logging fixture](../../eng/test-logging.ps1) passed in a self-contained Windows x86 WebView2 apphost under WOW64 using a compatible x86 adapter. It verified frontend filtering, structured metadata, live delivery, listener detach, JSON Lines persistence, and configured text rotation preserving the previous session and both host and frontend records. The test used a private browser profile and did not require elevation.

## Per-destination log record filtering

All eleven [file destination tests](../../tests/Sharpite.Tests/FileLogProviderTests.cs) passed on Windows x64. A rejected record or throwing predicate left the previous log untouched, and an accepted record triggered rotation. Another destination received the unfiltered records. The [live fixture](../../eng/test-logging.ps1) passed in Windows x64 WebView2, self-contained x86 under WOW64, and Linux x64 WebKitGTK over private X11 and Weston Wayland. The configured JSON Lines destination kept only the matching frontend record. The original host and frontend delivery, detach, persistence, and text rotation checks also passed.

## NSIS custom installer translations

All 37 [language fixture tests](../../tests/Sharpite.Tests/NsisLanguageTests.cs) passed on Windows x64. NSIS 3.13 compiled fixed current-user, fixed per-machine and mixed-scope installers with UTF-8 German overrides. The compiler reported two language tables each in setup and uninstall. The fixture included literal quotes and dollar syntax, unknown and duplicate-key rejection, and English fallback. The compilation checks left installer execution and live language selection open.

The expanded 41-test run also passed. NSIS 3.13 compiled Windows x64 packages for the translated minimum-version check, the translated embedded Evergreen bootstrapper prerequisite, and the stock-English embedded prerequisite. The tests verified that each required architecture, runtime or exit-code placeholder appears exactly once and that literal NSIS token text stays escaped. Live language selection and prerequisite execution remain open.

## Native cursor appearance

The [GTK native fixture](../../rust/src/linux/cursor_appearance.rs) passed on Ubuntu x64 under Xvfb and nested Weston with an input seat. It verified that the override targeted the owned surface, left the peer alone and restored the previous device cursor. A separate local WebKitGTK test moved an isolated pointer, observed crosshair and transparent cursor pixels through XFixes on X11, and tested browser click delivery. On native Wayland it observed the compositor detach the cursor surface while hidden. Both displays restored the selected icon on show and returned to the current CSS cursor on clear. Native Linux ARM64 and the separately owned X11 Chromium child remain open.

The [Win32 state tests](../../tests/Sharpite.Tests/Windows/WindowsCursorAppearanceTests.cs) passed on x64 and x86 under WOW64 with injected cursor handles. The [Windows hosted fixture](../../eng/test-windows-cursor-appearance.ps1) also built on both architectures. It checks WebView2 cursor handles, visibility, CSS restoration and peer behavior on a disposable runner. The [AppKit probe](../../rust/src/macos/cursor_appearance_probe.rs) builds on Intel and Apple Silicon. It checks native cursor shapes, a transparent cursor bitmap, independent visibility, restoration and peer isolation. Visible browser cursor changes still need qualification on Windows and macOS.

## Linux system webview printing

The [print fixture](../../eng/test-linux-print.sh) passed on Linux x64 WebKitGTK under private Xvfb and Weston. It confirmed the native dialog is transient for the granted owner, denied a peer without the WebView grant, and cancelled with no file. An accepted run used the GTK virtual file printer, produced a one-page PDF and verified its text by reading the PDF's font mapping. All print output remained in the fixture directory. Native Linux ARM64 and the other desktop engines remain open.

The [Windows print preview fixture](../../eng/test-windows-webview-print.ps1) built on x64. On a disposable runner it opens WebView2 print preview through a granted page, denies a peer, identifies the fixture-owned Cancel control, and closes the preview twice without submitting a job. A live result is still pending.

## Browser profile cookie operations

The [cookie fixture](../../eng/test-webview-profile-cookies.ps1) passed in isolated WebView2 profiles on Windows x64 and x86 under WOW64 and in WebKitGTK under private Weston Wayland and Xvfb/Openbox X11 on Ubuntu 26.04 WSL x64. It verified session and persistent cookies, Secure, HTTP-only and SameSite attributes, per-URL and whole-profile reading, updates, and exact name/domain/path removal. Same-profile windows shared updates and a separate profile saw none of the fixture cookies. It used synthetic domains and did not connect to them. Linux exact deletion uses the cookie returned by WebKit to avoid successful no-op deletion of a fabricated cookie.

The same native cookie fixture passed under X11 on [Ubuntu 24.04 ARM64 at `af02eb5`](https://github.com/ShadowNineX/Sharpite/actions/runs/52067303604/job/160993794363), including URL filtering, exact deletion and profile sharing and isolation.

The [x64](https://github.com/ShadowNineX/Sharpite/actions/runs/52069117285/job/160999614173) and [ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/52069117285/job/160999614207) runners at `f042fd7` observed that the selected cookie survived the first read after a successful WebView2 deletion request. Sharpite now deletes the exact cookie returned by WebView2 and checks the profile again within a bounded wait. The unchanged assertion passed on local x64 and x86 under WOW64 and on [hosted native Windows ARM64 at `7b51f33`](https://github.com/ShadowNineX/Sharpite/actions/runs/52070997846/job/161005569001). [WebView2 cookie manager](https://learn.microsoft.com/en-us/microsoft-edge/webview2/reference/win32/icorewebview2cookiemanager#deletecookie).

On [Intel macOS at `af02eb5`](https://github.com/ShadowNineX/Sharpite/actions/runs/52067303604/job/160993794106), the Foundation unit test failed before the app-level cookie probe. The adapter now accepts the lowercase same-site values returned by Foundation and verifies the parsed cookie's domain before writing. Both Apple architecture checks compiled. Rerun the Foundation unit test and WKWebView profile fixture on native Mac hosts. [Apple SameSite policy values](https://developer.apple.com/documentation/foundation/httpcookiestringpolicy).

The Foundation parsing and URL filter tests passed natively on [Intel](https://github.com/ShadowNineX/Sharpite/actions/runs/52072831625/job/161011348018) and [Apple Silicon](https://github.com/ShadowNineX/Sharpite/actions/runs/52072831625/job/161011348272) at `42e7a73`. Both jobs stopped at the independent Mac icon probe before the WKWebView application-level cookie fixture.

The WKWebView fixture at `c4f182a` enumerated native cookies, filtered them by URL, deleted an exact identity by path and verified sharing and isolation across profiles on [Apple Silicon](https://github.com/ShadowNineX/Sharpite/actions/runs/52076273492/job/161022298369) and [Intel](https://github.com/ShadowNineX/Sharpite/actions/runs/52076273492/job/161022298735). Both jobs also separately cleared cookies, localStorage and IndexedDB only in the selected shared profile.

## Linux window attention

The [GTK 3 native probe](../../rust/src/linux/probe.rs) passed on Ubuntu 26.04.1 x64 WSLg using the Wayland backend with scale 2. Informational and critical requests set the GTK urgency hint, and cancellation cleared it without changing native focus state. Visible compositor or taskbar presentation still needs desktop-shell evidence.

## Installed app upgrade on Linux

On Ubuntu 26.04 WSLg x64, an installed HTML app upgraded from the local Sharpite 0.1.5 candidate at `486c673e1e698c60a70c8fc3e1a65fd719cd2c16` to the local 0.1.6 candidate at `f1818c15368a016a0739b5f5c17b4e3452e9d772`. The app followed the [package upgrade workflow](../src/content/getting-started/nuget.md#upgrade-an-existing-app) with only the package reference changed. Both windows called generated C# bindings in WebKitGTK. The newer app read the browser-storage marker written by the earlier app from the same private XDG profile. Both managed builds passed without warnings, and deployed native binaries matched their archives. A separate local 0.1.5 archive failed startup because its native ABI did not match its managed assembly.

The installed Vite starter passed the same upgrade with paired NuGet and npm packages on Linux x64. The 0.1.6 Vite archive was rebuilt from the exact NuGet candidate revision with Bun 1.4.5, the frozen lockfile and the repository's npm packing workflow. A temporary loopback registry served the version-matched archives. Both versions built and type-checked, the upgraded frontend called regenerated C# bindings, and the same WebKitGTK profile recovered the earlier browser marker.

## Linux WebDriver

On Ubuntu 26.04 x64 under WSLg and D-Bus, the [complete Linux fixture](../../eng/test-linux-webdriver.sh) built the opt-in adapter and an isolated app with .NET SDK 11.0.101 and Bun 1.4.5. WebKitGTK and WebKitWebDriver 2.52.6 opened a W3C session, delivered a trusted click, returned a generated native binding response and deleted the session. The app used a fresh XDG profile and Mesa software fallback. Fresh default and feature-enabled Release adapters lacked the test opt-in switch. Native Linux ARM64 remains open.

The Ubuntu x64 solution checkpoint used an isolated `7405084` checkout with the [NSIS line-ending fixture correction](../../tests/Sharpite.Tests/NsisLanguageTests.cs). The desktop suite passed 681 tests, the generator suite passed 25, and the web type checks passed.

## GTK 4 and WebKitGTK 6 qualification

The Wails 3.2 Linux baseline uses GTK 4 and WebKitGTK 6. The standalone Rust probe exercises a real native window, one local `sharpite://` page, an unregistered asset rejection and a JavaScript reply through the WebKitGTK 6 API. The CI workflow checks X11 and Wayland on x64 and ARM64. The Ubuntu 24.04 [x64](https://github.com/ShadowNineX/Sharpite/actions/runs/52035641191/job/160892286610) and [ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/52035641191/job/160892286721) jobs passed on both `GdkX11Display` and `GdkWaylandDisplay` with WebKit sandboxing enabled. Sharpite packages continue to use GTK 3 and WebKitGTK 4.1. The probe does not qualify GTK 4 window controls, service APIs or packaging. [Wails platform requirements](https://v3.wails.io/status/) · [Probe source](../../rust/gtk4/probe.rs) · [Qualification workflow](../../.github/workflows/qualify-gtk4.yml).

The [GTK 4 webview module](../../rust/gtk4/webview.rs) now owns the WebKit contexts, views and default, ephemeral or persistent network sessions. The probe checks context and session identity, shared persistent sessions, and data and cache paths. This revision still needs the two Linux runner results for both display protocols.

## Installed packages at c60c63b

The installed packages passed both hostname permission cases and compared platform, OS architecture, version, locale, newline and executable extension with the running .NET host. Each native target passed the custom store codec restart and window grant checks, and exercised build hooks through Debug, Release, deliberate failure and a watched development restart. The Windows x64 job also ran both OS information cases through a self-contained x86 app under WOW64. [Installed test entry point](../../eng/test-packages.ps1) · [Store codec probe](../../eng/test-installed-store.ps1) · [Build hook probe](../../eng/test-installed-build-hooks.ps1).

| System webview | x64 | ARM64 |
| --- | --- | --- |
| WebView2 | [Windows x64 and x86](https://github.com/ShadowNineX/Sharpite/actions/runs/51894704366/job/160454357957) | [Windows ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/51894704366/job/160454357940) |
| WebKitGTK | [Linux x64](https://github.com/ShadowNineX/Sharpite/actions/runs/51894704366/job/160454357907) | [Linux ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/51894704366/job/160454357945) |
| WKWebView | [Intel Mac](https://github.com/ShadowNineX/Sharpite/actions/runs/51894704366/job/160454357896) | [Apple Silicon](https://github.com/ShadowNineX/Sharpite/actions/runs/51894704366/job/160454357843) |

All six package jobs also passed the two-window binding policy and per-document IPC isolation fixtures. The package checks verified private and exposed plugin calls, plugin template lifecycle, the packaged localhost bridge and listener release, and authenticated frontend server grants and shutdown. [Binding policy fixture](../../eng/test-installed-policy.ps1) · [IPC isolation fixture](../../eng/test-installed-isolation.ps1) · [Plugin fixture](../../eng/test-installed-plugin.ps1) · [Package test entry point](../../eng/test-packages.ps1).

The binding policy and isolation fixtures also passed from a locally built 0.1.6 package in self-contained Windows x86 processes under WOW64. The app and its worker asserted their process architecture. The isolation fixture checked rewriting, denial, stream delivery, worker retirement on navigation, and fail-closed handling of an exited worker and an incomplete reply.

The [Windows package job at `586777f`](https://github.com/ShadowNineX/Sharpite/actions/runs/52083128934/job/161059735563) repeated the binding policy and IPC isolation tests with self-contained x86 consumers. The [installed plugin](../../eng/test-installed-plugin.ps1), [plugin template](../../eng/test-plugin-template.ps1) and [localhost](../../eng/test-installed-localhost.ps1) fixtures also passed locally under WOW64 using a local 0.1.6 feed based on `586777f`. They exercised both private and exposed plugin consumers, generated permission metadata, hosted service startup and shutdown, and the localhost bridge, request policy, cookie clearing and listener teardown. Each consumer asserted x86 at runtime.

The [installed server fixture](../../eng/test-installed-server.ps1) also passed the real x86 host under WOW64 using the local 0.1.6 feed. Its process asserted the runtime identifier and architecture, and verified loopback HTTP and WebSocket authentication, Host and Origin checks, generated calls and events, grant enforcement, and shutdown. Linux additionally launched the authenticated browser client. Production HTTPS deployment remains a separate check.

The same fixture passed HTTPS and WSS on Windows x64, self-contained Windows x86 and Ubuntu x64 with the .NET 11 Linux SDK. The clients checked the exact leaf and trusted an ephemeral fixture root in memory. Default trust rejected the certificate. The TLS run verified authentication, request policy, grants and shutdown with encrypted transport.

The source probes passed HTTP request and file transfer checks on Windows and Linux x64 and ARM64, both macOS architectures, and both x64 Chromium hosts. Those same runners passed frontend logging, structured metadata, live delivery, detach and local persistence. The macOS jobs passed the separate native PNG metadata and exact RGBA round trip. The Apple Silicon shell test timed out on the first attempt and passed in the [rerun](https://github.com/ShadowNineX/Sharpite/actions/runs/51894704309/job/160885222165). [Desktop source runs](https://github.com/ShadowNineX/Sharpite/actions/runs/51894704366) · [Additional system webview runs](https://github.com/ShadowNineX/Sharpite/actions/runs/51894704309).

## Desktop binary transport and named schemes

The [HTML demo smoke](../../samples/Sharpite.Demo/frontend/main.js) checks stream ordering, completion, cancellation and typed failures. It also checks a patterned 600 KiB binary reply, a sliced binary POST, an empty body and binary stream round trips. The [desktop source runs](https://github.com/ShadowNineX/Sharpite/actions/runs/51894704366) passed on Windows WebView2 x64, ARM64 and x86 under WOW64, and on Linux WebKitGTK x64 and ARM64. The macOS smoke enables the raw binary transport and passed on [Apple Silicon](https://github.com/ShadowNineX/Sharpite/actions/runs/52034465408/job/160888458187) and [Intel](https://github.com/ShadowNineX/Sharpite/actions/runs/52034465408/job/160888458533). The 600 KiB transfer exceeds the 512 KiB inline limit. The bundled x64 Chromium smoke passed on [Windows](https://github.com/ShadowNineX/Sharpite/actions/runs/51894704366/job/160444040111) and on [Linux](https://github.com/ShadowNineX/Sharpite/actions/runs/52034465435/job/160888458733), where the managed and Native AOT demos also ran on Wayland.

The [named scheme probe](../../eng/test-resource-schemes.ps1) checks CORS preflights, binary POST, HEAD, response headers, generated bindings and cancellation. The same source runs passed on Windows and Linux x64 and ARM64, both Mac architectures and the two x64 Chromium hosts. The probe also passed locally under Windows x86 WebView2, asserting the process architecture and returning the full 350,003-byte POST body. Linux named scheme CI used X11. The native Wayland demo runs exercise binary IPC through packaged app routes. The remaining live checks cover named schemes with Chromium on native Wayland and development mode on Linux and macOS runners.

The expanded packaged demo returns a 600 KiB item through a binary stream and checks every byte. It passed locally in a self-contained Windows x64 WebView2 app and in a Linux x64 WebKitGTK app under private WSL X11. The dedicated [Wayland qualification script](../../eng/test-wayland.sh) now runs the named scheme probe and checks the native GDK Wayland display marker, which passed locally on Linux x64 WebKitGTK in WSLg. The [desktop source suite](../../eng/build.ps1) now runs the named scheme probe against a loopback Vite server. This mode passed locally on Windows x64 WebView2.

## Workspace visibility qualification

The [managed fixture](../../eng/test-workspaces.ps1) passed locally on Windows x64 WebView2 and Chromium. It verified that Windows returns unsupported for workspace visibility and denies the request from a peer window with ordinary window access. Both macOS native probes type-checked with locked dependencies. At 8557b70 the private Openbox fixture passed on [Linux x64](https://github.com/ShadowNineX/Sharpite/actions/runs/52037710516/job/160898952136) and [ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/52037710516/job/160898951873), observing the X11 desktop property change and restore. The same fixture now also tests the X11 taskbar hint. AppKit workspace behavior and live taskbar hint coverage require separate results.

The same managed fixture passed local Windows x64 taskbar hide and restore requests on WebView2 and Chromium and verified denial for the ungranted peer. A separate local HWND check observed successful Explorer requests for normal, maximized, minimized and hidden windows and checked native style, geometry, visibility and focus before and after the requests. Visual taskbar membership, Explorer restarts and the new X11 taskbar hint still need qualification.

## Rust desktop runs at df5ff75

The completed source jobs passed on [Windows ARM64 WebView2](https://github.com/ShadowNineX/Sharpite/actions/runs/51892854385/job/160438091401), WebKitGTK on [Linux x64](https://github.com/ShadowNineX/Sharpite/actions/runs/51892854385/job/160438091457) and [Linux ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/51892854482/job/160438091687), and [Apple Silicon WKWebView](https://github.com/ShadowNineX/Sharpite/actions/runs/51892854482/job/160438091842). Each passed the [navigation probe](https://github.com/ShadowNineX/Sharpite/blob/df5ff75/eng/test-webview-navigation.ps1) for zoom, history round trips, reload lifetime and peer permission, and the [asset middleware probe](https://github.com/ShadowNineX/Sharpite/blob/df5ff75/eng/test-asset-middleware.ps1). The latter sends a 710,005-byte raw binary POST and verifies every returned byte; it also checks two 64 MiB + 9 byte generated responses, HEAD metadata and peer-window cancellation. WebKitGTK and WKWebView check incremental delivery; WebView2 permits buffering. The browser-initiated stream-abort branch runs only for Chromium. Windows and Linux additionally passed the Vite-development middleware mode.

The same jobs passed [HTTP transfer checks](https://github.com/ShadowNineX/Sharpite/blob/df5ff75/eng/test-http.ps1), including local file upload, redirect replay, progress, cancellation and atomic downloads. Their separate disposable [clipboard probe](https://github.com/ShadowNineX/Sharpite/blob/df5ff75/eng/test-clipboard.ps1) passed HTML, text fallback, sensitive format and RGBA image checks. The [primary Linux ARM64 job](https://github.com/ShadowNineX/Sharpite/actions/runs/51892854385/job/160438091472) independently passed these probes. Linux x64 also passed navigation, HTTP and clipboard with Chromium. The Linux clipboard probes used private X11/D-Bus sessions; this is not Wayland clipboard evidence.

The source jobs run package construction without `-SmokeSystem`. The [installed build-hook probe](https://github.com/ShadowNineX/Sharpite/blob/df5ff75/eng/test-installed-build-hooks.ps1), including failure propagation and watched restart, belongs to the separate installed-package jobs; no pass is claimed until those jobs finish. The Chromium suite at this revision only invokes the asset-middleware probe on Windows, so Linux Chromium middleware upload and stream coverage is not implied by the system-webview results above.

## Native Linux Vite launcher

On Ubuntu 26.04 x64, `pwsh -NoProfile -File ./eng/test-asset-middleware.ps1 -ViteDevelopment` passed from a source snapshot of `619ecb9` on WebKitGTK over private Weston and Xvfb/Openbox. The Sharpite launcher started Vite 8 on Linux with Node 24 and Bun 1.4.5. Both runs exercised the Vite HTTP fallback, SPA routing, redirects and a live module update, as well as binary POST, CSP, streaming and cancellation. The test used private XDG profiles and a Linux loopback server.

The [packaged Chromium variant](../../eng/test-asset-middleware.ps1) passed on the same Linux x64 source snapshot under both private X11 and Wayland. It exercised binary requests, incremental response streaming, CSP, browser-initiated cancellation, and Chromium helper shutdown. It used the existing CEF stage and checked Ubuntu NSS and NSPR runtime libraries in a private library directory.

## Rust desktop adapters

At 11e90e6 the [Linux ARM64 source suite](https://github.com/ShadowNineX/Sharpite/actions/runs/51889244687/job/160426535141) and [ARM64 packages](https://github.com/ShadowNineX/Sharpite/actions/runs/51889244773/job/160426535237) passed with the corrected portal binding. Both that source suite and [Linux x64](https://github.com/ShadowNineX/Sharpite/actions/runs/51889244687/job/160426535230) passed pointer settings, positioning, clipboard HTML, text fallback, sensitive format and RGBA image checks. The x64 job also ran the optional Chromium suite. [Apple Silicon](https://github.com/ShadowNineX/Sharpite/actions/runs/51889244773/job/160426535295) passed the same clipboard checks, AppKit ownership and focus checks and tray-relative placement. The Intel probe timed out waiting for the notch panel to hide. Windows ARM64 encountered an occluded desktop during the native pointer test.

The [source build guide](../../rust/README.md) covers the locked adapter workspace and the separate optional Chromium workspace. At [379513b](https://github.com/ShadowNineX/Sharpite/commit/379513b7ac442b1825f0df071aaaf394e964f3f8), the Windows x64 development machine passed the [Chromium suite](../../eng/test-chromium.ps1) with the Rust-built helper, including Native AOT, four demos, file streaming and navigation rejection. The [locally installed package](../../eng/test-packages.ps1) passed system-webview checks for x64 and x86 under WOW64. The x86 [ABI probe](../../rust/windows/probes/src/bin/windows-x86-abi.rs) checked exported symbols, stream layout and 1,000 callbacks. The x64 DLL kept all 18 adapter exports. On Ubuntu 26.04 WSL the GTK adapter kept all 50 exports. The two-window demo ran with sandboxed Rust Chromium on X11 and native Wayland. Both x64 platforms passed the six Chromium unit tests against the staged SDK.

The 379513b Linux jobs passed local [Snap and Flatpak launches](https://github.com/ShadowNineX/Sharpite/actions/runs/51888190953) and [desktop service checks](https://github.com/ShadowNineX/Sharpite/actions/runs/51888191028) on x64 and ARM64. The ARM64 system suite stopped while compiling the portal fixture because it assumed a signed C character. The desktop workflow also found a stale link and flagged raw COM output pointers.

The earlier GTK and WKWebView switch at d9a1a14 passed the [Apple Silicon](https://github.com/ShadowNineX/Sharpite/actions/runs/51884134385/job/160410242226) and [Intel](https://github.com/ShadowNineX/Sharpite/actions/runs/51884134385/job/160410241875) source probes for window ownership, three-launch window state, scoped HTTP transfers, SQLite and read-only login item status. The Intel job subsequently failed DNS resolution during artifact upload. These probes predate the native focus and pointer assertions.

## Installer and universal app checks

An NSIS 3.13 mixed-scope package with two languages passed silent installation, implicit same-scope upgrade and removal for both scopes in disposable Windows x64 Sandbox. The elevated test rejected `/CurrentUser` with exit 15 and left both ownership keys empty, then installed and removed the all-users package. A Windows restricted token qualified the current-user lifecycle and its canonical owner marker. It rejected a move to the opposite scope with exit 14 and preserved the build marker. In a separate interactive run, the clean wizard showed Current User selected, accepted an explicit All Users selection and completed installation and removal under an already-elevated token. An elevation request from the restricted guest returned exit 18. Verify UAC consent and refusal from a normal split-token desktop, the interactive current-user path, and x86 and ARM64 qualification. The [NSIS artwork probe](../../eng/test-windows-nsis-artwork.ps1) compiles the mixed variant alongside the fixed scopes.

The elevated child fixture recorded a fresh setup receipt, and uninstall removed the receipt along with the owner key. This confirms that setup has a completion check specific to the current attempt, including when a previous run installed the exact same build. The mixed package compiler checks passed with the [x86](https://github.com/ShadowNineX/Sharpite/actions/runs/52069117234/job/160999613844), [x64](https://github.com/ShadowNineX/Sharpite/actions/runs/52069117234/job/160999613969) and [ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/52069117234/job/160999613495) apphosts at `f042fd7`. [NSIS `ExecShellWait`](https://nsis.sourceforge.io/Docs/Chapter4.html#4.9.1.4).

Both fixed scopes passed NSIS install, upgrade-prune and uninstall hook marker checks at `4a153bf` on [Windows x86 under WOW64](https://github.com/ShadowNineX/Sharpite/actions/runs/52060597396/job/160972479365), [Windows x64](https://github.com/ShadowNineX/Sharpite/actions/runs/52060597396/job/160972479569) and [native Windows ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/52060597396/job/160972479574). The check is silent and leaves the finish-page hook unqualified.

At `7405084`, [Windows x86 under WOW64](https://github.com/ShadowNineX/Sharpite/actions/runs/52052986663/job/160948168579), [Windows x64](https://github.com/ShadowNineX/Sharpite/actions/runs/52052986663/job/160948168691) and [native Windows ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/52052986663/job/160948168726) each passed the NSIS artwork fixture and the installer lifecycle in both scopes and formats. The lifecycle checked silent setup with the license page and language selector configured, the literal dollar sign in the custom NSIS Start menu folder, shell activation, payload replacement, app data preservation, WebView2 startup and removal. All three passed the [in-app MSI updater](../../eng/test-windows-msi-update.ps1) using a signed loopback feed, verifying shutdown and relaunch with the original arguments, working directory and profile. The installer packages were unsigned.

At `4b18544`, the [ARM64 signed NSIS test](https://github.com/ShadowNineX/Sharpite/actions/runs/52196451365/job/161407951759) staged the signed-feed package and observed the original process shut down. It timed out waiting for the interactive setup to finish. The revised fixture compiles the replacement package with `SilentInstall silent` because the generic EXE updater launches with no installer-specific arguments. [NSIS silent install directive](https://nsis.sourceforge.io/Reference/SilentInstall).

At `62954d9`, the corrected per-user fixture passed signed loopback updates for both NSIS and MSI on [Windows x64](https://github.com/ShadowNineX/Sharpite/actions/runs/52199604910/job/161418109640), [native ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/52199604910/job/161418109986) and [x86 under WOW64](https://github.com/ShadowNineX/Sharpite/actions/runs/52199604910/job/161418110225). The WebView2 app relaunched with its original arguments, working directory and profile. The feed signature verified the installer bytes. These runs used fixture installers without production code signing.

At f402700 all three [Windows x64](https://github.com/ShadowNineX/Sharpite/actions/runs/51890440167/job/160430372787), [x86 under WOW64](https://github.com/ShadowNineX/Sharpite/actions/runs/51890440167/job/160430373068) and [ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/51890440167/job/160430373122) jobs passed with the Rust helpers. Each ran the [portable updater](../../eng/test-windows-update-helper.ps1) through mismatch rejection, rollback on failed readiness and successful replacement. The [installer guest](../../eng/windows-installer-guest.ps1) checked per-user and machine-wide installation, Start menu shortcuts, shell delivery of documents and custom URLs, upgrades, WebView2 launch and complete removal for NSIS and MSI. These are unsigned packages. The installer guest invokes setup directly. A signed feed driving MSI through the running app is a separate check.

At d9a1a14, the [Windows x64](https://github.com/ShadowNineX/Sharpite/actions/runs/51884134349/job/160410241788) and [Windows x86](https://github.com/ShadowNineX/Sharpite/actions/runs/51884134349/job/160410242120) jobs installed NSIS and MSI packages in both scopes on disposable desktops, checked Start menu, protocol and document delivery, upgraded and uninstalled. The ARM64 NSIS upgrade failed writing the uninstaller. These jobs used the previous Windows helpers.

The local Windows x64 Sandbox runs at `c4df6ef` passed NSIS 3.13 and WiX 5.0.2 installation, WebView2 launch, shell protocol and explicit document delivery, payload replacement, app-owned data preservation and uninstall in both scopes. NSIS also passed custom Start menu folder placement. The guests ran with networking disabled and Microsoft Fixed Version WebView2 159.0.4402.72 on the guest disk. The first MSI install took 123 seconds in each guest, exceeding the original 60-second cutoff. Use the [installer fixture](../../eng/test-windows-installers.ps1) with `-WithSandbox -SandboxWebView2Runtime <extracted-runtime-directory>` to repeat the run. The separate offline Evergreen installer returned `0x80040902` inside the guest. [Microsoft Fixed Version instructions](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/distribution#the-fixed-version-distribution-mode).

Using the NSIS hook implementation from `38e4ec5`, new Windows x64 Sandbox runs checked the exact hook markers for both scopes. The initial setup recorded preinstall and postinstall. Upgrade recorded the new preinstall, the previous uninstall hooks during pruning, and the new postinstall. Final removal recorded the new build's uninstall hooks. The setup also compiled the pre-finish hook. The [installer fixture](../../eng/test-windows-installers.ps1) saves the ordered runtime markers as `nsis-hooks.txt`.

The [NSIS compiler fixture](../../eng/test-windows-nsis-artwork.ps1) built LZMA, zlib, bzip2 and uncompressed current-user packages with NSIS 3.13. On Windows x64 Sandbox, each package installed the same apphost SHA-256 and then removed the apphost and uninstaller. To repeat the check, use a fresh guest, install each `compression-*.exe` in turn, compare the installed apphost against the fixture's `payload` copy, and remove that installation before testing the next package.

At 3c6a5ab, the [Intel](https://github.com/ShadowNineX/Sharpite/actions/runs/51881270849/job/160408296610) and [Apple Silicon](https://github.com/ShadowNineX/Sharpite/actions/runs/51881270849/job/160408296659) jobs passed the [universal app check](../../eng/macos/test-universal.sh) with ad-hoc signing. This checks local native launch on each Mac. Developer ID, notarization and store submission require separate evidence.

## Services at 3914251

The [x64](https://github.com/ShadowNineX/Sharpite/actions/runs/51878382336/job/160391682111) and [ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/51878382336/job/160391682339) Ubuntu jobs passed real PostgreSQL and MySQL migrations, scoped commands, large results and insert IDs. They used runner-local sockets and a disposable MySQL container. Both also passed Openbox window-state restarts and AppImage playback of silent PCM. The [Apple Silicon](https://github.com/ShadowNineX/Sharpite/actions/runs/51878382390/job/160391682721) and [Linux ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/51878382390/job/160391682665) jobs passed owner and remembered-selection checks. Apple Silicon also passed the 600 KiB WKWebView transfer and a signed app reading login-item status. No login item was registered. The universal app and Windows installer jobs still failed at this revision.

## Selected workflow results at 749deca

| Native system webview | x64 | ARM64 |
| --- | --- | --- |
| WebView2 | [Windows](https://github.com/ShadowNineX/Sharpite/actions/runs/51876498537/job/160385562792) | [Windows](https://github.com/ShadowNineX/Sharpite/actions/runs/51876498537/job/160385562799) |
| WebKitGTK | [Linux](https://github.com/ShadowNineX/Sharpite/actions/runs/51876498537/job/160385562919) | [Linux](https://github.com/ShadowNineX/Sharpite/actions/runs/51876498537/job/160385562795) |
| WKWebView | [Intel](https://github.com/ShadowNineX/Sharpite/actions/runs/51876498535/job/160385563031) | [Apple Silicon](https://github.com/ShadowNineX/Sharpite/actions/runs/51876498535/job/160385563003) |

These six jobs exercised scoped file access, WebSocket and HTTP transfers, opener restrictions, restart, initial and forwarded activation, logging, window positioning, clipboard formats and named sidecars. Windows and Linux x64 also ran Chromium for the transfer, filesystem, opener, restart, activation, logging and positioning checks. Windows x64 ran Chromium clipboard checks. X11 did not provide a tray rectangle. This revision predates the new shell profiles, input toggles and file metadata.

The [Apple Silicon job](https://github.com/ShadowNineX/Sharpite/actions/runs/51876498535/job/160385563003) passed the WebKit app checks, including the three window-state launches, SQLite migrations, and the [ad-hoc hardened app and disk image](../../eng/macos/test-sign.sh). A local signature does not establish a Developer ID identity or notarization.

On Ubuntu 24.04 [x64](https://github.com/ShadowNineX/Sharpite/actions/runs/51876498597/job/160385562704) and [ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/51876498597/job/160385563073), the [Openbox state test](../../eng/test-window-state.ps1) passed all three launches. The [AppImage media test](../../eng/test-appimage-media.sh) reached playback completion with a generated silent PCM file on both architectures. This covers audio playback in the extracted image. Video, hardware audio devices, subtitles and FUSE mounting are separate checks. Both jobs failed the independent database step when the host MySQL server could not create the disposable data directory. No PostgreSQL or MySQL app result was obtained from this revision.

The local Windows x64 Chromium runs at this revision passed the three window-state launches, [HTTP transfers](../../eng/test-http.ps1), [WebSocket messages with the idle check](../../eng/test-websocket.ps1) and [SQLite upgrade and rollback](../../eng/test-desktop-sql.ps1). WebView2 also passed the window-state probe with Native AOT. The [isolation probe](../../eng/test-installed-isolation.ps1) passed on Windows x64 WebView2 and an isolated x64 WebKitGTK session in WSL using a locally built managed candidate and the e31e50d Linux adapter. It exercised transforms, denial, document replacement, worker failure and a stalled reply.

## Installed packages at 3db5171

The [Desktop workflow](https://github.com/ShadowNineX/Sharpite/actions/runs/51871209159) passed its six installed consumers. [The versioned consumer script](https://github.com/ShadowNineX/Sharpite/blob/3db5171/eng/test-packages.ps1) ran CLI upgrade and completion checks, Vite automation with a delayed handler, private and exposed plugin contracts, the plugin starter, localhost, server and two-window binding policies. These checks predate the JSON permission manifests and custom store codec. The separate universal-app job failed on debug artifacts at this revision.

| Webview | x64 | ARM64 |
| --- | --- | --- |
| Windows WebView2 | [Windows x64](https://github.com/ShadowNineX/Sharpite/actions/runs/51871209159/job/160377572615) | [Windows ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/51871209159/job/160377572745) |
| Ubuntu WebKitGTK | [Linux x64](https://github.com/ShadowNineX/Sharpite/actions/runs/51871209159/job/160377572632) | [Linux ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/51871209159/job/160377572722) |
| macOS WKWebView | [Intel](https://github.com/ShadowNineX/Sharpite/actions/runs/51871209159/job/160377572635) | [Apple Silicon](https://github.com/ShadowNineX/Sharpite/actions/runs/51871209159/job/160377572652) |

The server checks use a loopback WebSocket client. Linux also runs the generated browser client in WebKitGTK. No external account or public endpoint is involved.

## System jobs

| Target | Native runtime | Source tests | Assembled NuGet and npm packages |
| --- | --- | --- | --- |
| Windows x64 | WebView2 | [02bcc69](https://github.com/ShadowNineX/Sharpite/actions/runs/51865795715/job/160351116031) | [02bcc69](https://github.com/ShadowNineX/Sharpite/actions/runs/51865795715/job/160359694397) |
| Windows ARM64 | WebView2 | [02bcc69](https://github.com/ShadowNineX/Sharpite/actions/runs/51865795715/job/160351116096) | [02bcc69](https://github.com/ShadowNineX/Sharpite/actions/runs/51865795715/job/160359694392) |
| Ubuntu x64 | WebKitGTK, X11 | [02bcc69](https://github.com/ShadowNineX/Sharpite/actions/runs/51865795715/job/160351116064) | [02bcc69](https://github.com/ShadowNineX/Sharpite/actions/runs/51865795715/job/160359694385) |
| Ubuntu ARM64 | WebKitGTK, X11 | [02bcc69](https://github.com/ShadowNineX/Sharpite/actions/runs/51865795658/job/160351115460) | [02bcc69](https://github.com/ShadowNineX/Sharpite/actions/runs/51865795715/job/160359694373) |
| macOS 15 Apple Silicon | WKWebView | [02bcc69](https://github.com/ShadowNineX/Sharpite/actions/runs/51865795658/job/160351115714) | [02bcc69](https://github.com/ShadowNineX/Sharpite/actions/runs/51865795715/job/160359694331) |
| macOS 15 Intel | WKWebView | [02bcc69](https://github.com/ShadowNineX/Sharpite/actions/runs/51865795658/job/160351115670) | [02bcc69](https://github.com/ShadowNineX/Sharpite/actions/runs/51865795715/job/160359694360) |

Use the [primary workflow](../../.github/workflows/desktop.yml) and [additional system workflow](../../.github/workflows/qualify-system-webview.yml) for the corresponding runner setup. Run `pwsh ./eng/build.ps1 -Test -Pack` on the target with a graphical session. The primary Windows and Linux jobs add `-PublishTests`. The additional jobs collect independent failures and fail at the end if any check fails. The versioned [6eaa514](https://github.com/ShadowNineX/Sharpite/blob/6eaa514/eng/build.ps1) and [02bcc69](https://github.com/ShadowNineX/Sharpite/blob/02bcc69/eng/build.ps1) scripts define the tests covered by the links above.

| Capability | Reproducible checks in the system jobs | Scope remaining |
| --- | --- | --- |
| Activation, single instance and files | [Activation](../../eng/test-activation.ps1) launches a second apphost, forwards to a delayed frontend and checks initial and subsequent events. [Managed tests](../../tests/Sharpite.Tests/ActivationTests.cs) exercise simultaneous clients. | Concurrent cold desktop launches, installed default file handlers and shell-specific registration |
| Process, lifecycle and store | [Restart](../../eng/test-restart.ps1) and [exit](../../eng/test-exit.ps1) exercise apphost and DLL startup, permissions, status codes, disposal, ownership, arguments and store persistence. | Installer-specific handoff and crash recovery |
| Network and transfer | [HTTP](../../eng/test-http.ps1) includes a scoped file transfer. [WebSocket](../../eng/test-websocket.ps1) exercises local frames. | Remote TLS, optional idle mode and provider-specific behavior |
| Shell, logging and filesystem | [Shell](../../eng/test-shell.ps1), [logging](../../eng/test-logging.ps1), [filesystem](../../eng/test-filesystem.ps1) and [opener](../../eng/test-opener.ps1) use app-defined grants and disposable data. | Privileged resources and actual default-app selection |
| Windows, assets and bridge | [Positioner](../../eng/test-positioner.ps1), [middleware](../../eng/test-asset-middleware.ps1), [resource schemes](../../eng/test-resource-schemes.ps1) and all four demo smoke tests | Physical displays, hot plugging, real tray geometry and new CSP assertions |
| Installed consumers | [Candidate check at 02bcc69](https://github.com/ShadowNineX/Sharpite/blob/02bcc69/eng/test-packages.ps1) uses `-SmokeSystem` to install the assembled candidate, generate projects, run the frontend mock, check the native RID in a real window and reject a disallowed app call. The [Debug automation probe](../../eng/test-automation.ps1) also exercised MCP and checked publish safeguards. | The additional CLI, independent plugin, and biometric scenarios need runs containing those changes. |

## Private browser sessions

On Windows 11 build 26300 the [private browser fixture](../../eng/test-private-webview.ps1) checked cookie, localStorage and IndexedDB isolation across concurrent private windows, a reopened window and a regular named profile. It passed on x64 and self-contained x86 under WOW64. The `-WithSharedWebView2Folder` run on each architecture confirmed that distinct InPrivate controller profiles remained isolated when WebView2 used one user data folder.

On Ubuntu x64 with WebKitGTK 2.52.6, the [native regression](../../rust/src/linux/private_sessions.rs) passed on isolated X11 and Weston Wayland. It checked independent ephemeral contexts, named persistent profile reuse, scheme registration, cancel, creation failure and reuse of the cancelled ID.

The managed fixture also passed on Ubuntu x64 WebKitGTK 2.52.6 under isolated X11 and native Weston Wayland. Both self-contained executions exercised cookies, localStorage and IndexedDB across concurrent private windows and verified the retained regular profile after reopening.

At `2d81de6`, the managed fixture passed all five phases on [Apple Silicon WKWebView](https://github.com/ShadowNineX/Sharpite/actions/runs/52077766230/job/161027026627), [Intel WKWebView](https://github.com/ShadowNineX/Sharpite/actions/runs/52077766230/job/161027026587), [Linux ARM64 WebKitGTK](https://github.com/ShadowNineX/Sharpite/actions/runs/52077766246/job/161027026490), and [Windows ARM64 WebView2](https://github.com/ShadowNineX/Sharpite/actions/runs/52077766246/job/161027026557).

## Initial browser JavaScript and user-agent policies

The [static browser fixture](../../eng/test-static-webview.ps1) loaded HTML and CSS while page scripts were disabled, then confirmed that an ordinary peer still executed inline and external scripts. The [user-agent fixture](../../eng/test-user-agent.ps1) read the custom value before the first page call, verified it persisted across native navigation, kept the ordinary peer's default and checked all four request headers through asset middleware.

Both fixtures passed on [Windows x64 and self-contained x86 at `c4f182a`](https://github.com/ShadowNineX/Sharpite/actions/runs/52076273536/job/161022298667). Both passed at `2d81de6` on [Windows ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/52077766246/job/161027026557), [Linux x64](https://github.com/ShadowNineX/Sharpite/actions/runs/52077766246/job/161027026667), [Linux ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/52077766230/job/161027026288), [Apple Silicon](https://github.com/ShadowNineX/Sharpite/actions/runs/52077766230/job/161027026627) and [Intel macOS](https://github.com/ShadowNineX/Sharpite/actions/runs/52077766230/job/161027026587).

## Direct tray activation

The [tray fixture](../../eng/test-windows-winui-tray.ps1) passed targeted pointer and keyboard notification callback delivery on Windows 11 x64 and self-contained x86 under WOW64. Context-menu commands, submenu activation and dismissal did not trigger a primary activation. Physical Explorer input needs a separate check.

On Ubuntu x64, a private X11 XEmbed tray host and XTEST input exercised primary pointer activation, Enter, Space, independent context-menu invocation and Escape, menu replacement, opt-out, host loss and shutdown. The [Apple Silicon job at `f318fb0`](https://github.com/ShadowNineX/Sharpite/actions/runs/52078622968/job/161029797268) passed default tray menu setup, opt-in action through the native status button, replacement menu selection and cleanup. Physical AppKit input remains open.

The [native Wayland tray fixture](../../rust/src/linux/status_notifier_fixture.rs) passed on Ubuntu x64 with private headless Weston and a separate D-Bus watcher. It checked the exported icon and tooltip, disabled items, checkboxes, submenu invocation, stale command rejection, primary activation delivery, host loss and recovery, and removal on quit. It also checked that a watcher reporting a host without a live icon or menu consumer keeps the tray pending, and that losing the last consumer restores the lost state while the watcher remains online. [The Wayland runner](../../eng/test-wayland.sh) repeats the isolated fixture. Rendering and activation through a desktop panel and the Linux ARM64 result remain open.

## Desktop caption controls

The [managed fixture](../../eng/test-caption-buttons.ps1) passed locally on Windows x64 WebView2. It checked per-window permission, the three caption policies after decoration and resizability updates, and programmatic close while the native close control was disabled.

On Ubuntu x64 under isolated X11 and Weston Wayland, the [managed fixture](../../eng/test-caption-buttons.ps1) passed alongside the [GTK fixture](../../rust/src/linux/caption.rs). The GTK probe checked the independent close hint, peer isolation, unavailable button types and cancellable programmatic close. The AppKit probe compiled on Intel and Apple Silicon and checks the corresponding native title-bar controls. Hosted macOS runtime results remain pending. [AppKit probe](../../rust/src/macos/caption.rs).

## Desktop input enablement

The [managed fixture](../../eng/test-caption-buttons.ps1) passed on Windows x64 and self-contained x86 under WOW64, checking independent permission grants, restoration and peer state. [Windows ARM64 at `586777f`](https://github.com/ShadowNineX/Sharpite/actions/runs/52083128934/job/161044318474) passed the managed fixture and separate Win32 state checks. The [GTK fixture](../../rust/src/linux/input_enabled.rs) verified pointer and keyboard delivery before disablement, rejection while disabled and delivery after re-enabling on private X11. Private X11 and Weston Wayland checked child state, independent transient peers and programmatic close while disabled. The same property checks passed on Linux ARM64 at `586777f` in [Openbox X11](https://github.com/ShadowNineX/Sharpite/actions/runs/52083128939/job/161044317834) and [Weston Wayland](https://github.com/ShadowNineX/Sharpite/actions/runs/52083128934/job/161044318324).

At `586777f`, the managed input fixture passed on [Intel](https://github.com/ShadowNineX/Sharpite/actions/runs/52083129013/job/161044318277) and [Apple Silicon](https://github.com/ShadowNineX/Sharpite/actions/runs/52083129013/job/161044318532). At `a817a62`, the [isolated AppKit input probe](../../rust/src/macos/input_enabled.rs) verified sheet ownership, peer isolation, preservation of a foreign sheet and programmatic close on [Intel](https://github.com/ShadowNineX/Sharpite/actions/runs/52194615992/job/161402041696) and [Apple Silicon](https://github.com/ShadowNineX/Sharpite/actions/runs/52194615992/job/161402042025). Both jobs also passed the managed input fixture and reported a separate NSAlert probe failure.

## Desktop document title notifications

The [managed fixture](../../eng/test-document-title.ps1) passed on Windows x64 and self-contained x86 WebView2 and Windows x64 Chromium. It verified top-level titles of two independent windows, an iframe that reports no host title, a title in a window with page JavaScript disabled, a script change after navigation and unchanged window captions. Native Linux x64 WebKitGTK passed under private X11 and Weston Wayland, including Unicode, navigation, script changes, independent windows, native GTK captions and cleanup after close. Bundled Chromium passed the managed fixture on both Linux display protocols. A Chromium helper rebuilt from `7a8dc74` accepted the new managed host, and the previous managed demo launched with the new helper. WKWebView code compiled for Intel and Apple Silicon.

At `07e7b49`, the [Apple Silicon](https://github.com/ShadowNineX/Sharpite/actions/runs/52196068535/job/161406705538) and [Intel](https://github.com/ShadowNineX/Sharpite/actions/runs/52196068535/job/161406706117) jobs passed the managed document-title fixture and the generated simple fullscreen entry, exit, frame restore and peer-grant checks. The independent AppKit fullscreen probe failed its hidden-window scenario because the test window remained visible. The revised probe explicitly hides it before the assertion.

## macOS native window tabbing

The jobs at `4b18544` on [Intel](https://github.com/ShadowNineX/Sharpite/actions/runs/52196451355/job/161407951249) and [Apple Silicon](https://github.com/ShadowNineX/Sharpite/actions/runs/52196451355/job/161407951470) displayed a native AppKit tab group, checked window isolation and selected and closed a tab through native window behavior. The native tabbing probe also checks that simple fullscreen rejects a grouped window.

## Desktop document identity and grants

The [navigation fixture](../../eng/test-webview-navigation.ps1) in the `586777f` runs passed the explicit local-window call, denial from a peer, and cancellation on document reload on all seven system targets. [Windows and Linux](https://github.com/ShadowNineX/Sharpite/actions/runs/52083128934) · [Intel and Apple Silicon](https://github.com/ShadowNineX/Sharpite/actions/runs/52083129013).

The expanded fixture also checked the committed origin, an allowed outbound event, revocation after subscribing and a later allowed event confirming that the subscription transport remained usable. It observed the enforced default CSP block an ordinary packaged iframe. The expanded fixture passed locally on Windows x64 and x86 WebView2, Windows x64 Chromium, and Linux x64 WebKitGTK with X11 and Weston Wayland. Live HTTPS remote-window coverage remains open.

## Desktop cursor positioning

The [managed cursor fixture](../../eng/test-cursor-position.ps1) passed on Windows x64 WebView2. It checked the read-only, move-only and ungranted windows independently, plus out-of-bounds and hidden-window rejection. The self-contained Windows x86 fixture built. The Windows motion and restoration case requires a hosted Windows desktop.

The [GTK probe](../../rust/src/linux/cursor.rs) moved and restored the pointer on a private X11 display with Openbox at scale 1 and scale 2. It read back content-relative positions with a native menu inset, rejected movement from the menu, and rejected hidden, missing and out-of-bounds targets. A private Weston display reported unavailable for desktop pointer reads and movement. The [AppKit probe](../../rust/src/macos/cursor.rs) compiles for Intel and Apple Silicon. Live Quartz movement remains pending.

## Desktop bottom placement

The [managed fixture](../../eng/test-workspaces.ps1) passed on Windows x64 WebView2 and Ubuntu x64 under Openbox, including below placement, transitions to and from topmost, restoration and denial to an ungranted peer. The [native X11 fixture](../../rust/src/linux/window_order.rs) observed Openbox acknowledge `_NET_WM_STATE_BELOW` and confirmed peer isolation and mutual exclusivity with `ABOVE`. Both Linux fixtures also passed on [ARM64 at `586777f`](https://github.com/ShadowNineX/Sharpite/actions/runs/52083128939/job/161044317834). Bare Xvfb without a window manager and native Weston Wayland returned unavailable. The [AppKit probe](../../rust/src/macos/window_order.rs) checks native levels and overlapping-window order. [Intel at `586777f`](https://github.com/ShadowNineX/Sharpite/actions/runs/52083129013/job/161044318277) passed. The updated probe measures the relative order of the fixture windows beneath any unrelated windows.

## Linux and macOS message severity

The [GTK fixture](../../rust/src/linux/message_dialog_fixture.rs) passed on Ubuntu x64 in private X11 and Weston Wayland sessions and on [Linux ARM64 at `586777f`](https://github.com/ShadowNineX/Sharpite/actions/runs/52083128939/job/161044317834) in X11. It exercised nine native dialogs across information, warning and error types. Each checked the transient owner, literal dialog text, actual response buttons and the result of programmatically selecting a button. The [AppKit fixture](../../rust/src/macos/services/dialogs.rs) compiles on Intel and Apple Silicon and checks native styles, legacy defaults, button results and modal cleanup. The revised probe exercises AppKit's localized alert button when it is implicit. Live AppKit results remain pending.

## NSIS installer-time WebView2 download

All 44 [managed NSIS generator tests](../../tests/Sharpite.Tests/NsisLanguageTests.cs) passed on Windows x64. MakeNSIS 3.13 compiled the online mode with x86, x64 and ARM64 payloads in fixed current-user, fixed per-machine and selectable scopes. A standalone x86 probe under WOW64 resolved and invoked the real installer-helper export with an empty input, returning Win32 error 87 before network access. The [native helper tests](../../rust/windows/msi/src/evergreen.rs) passed nine cases, including real Microsoft HTTPS acquisition and Authenticode verification without execution. The CLI rejected online mode for MSI and rejected file and hash fields in NSIS online mode. Full NSIS installation, upgrade and minimum-version recovery with the online prerequisite remain open.

## MSI current-user Evergreen detection

The [native MSI evaluator](../../rust/windows/msi/src/lib.rs) still checks machine-wide Evergreen first. A per-user fallback obtains and closes the registry handle for the current thread token. Six standard tests passed on Windows x64 and x86 under WOW64, including a read-only query under self-impersonation. A different-account MSI installation and native ARM64 runtime verification remain open. [Microsoft RegOpenCurrentUser](https://learn.microsoft.com/en-us/windows/win32/api/winreg/nf-winreg-regopencurrentuser).

## MSI prerequisite tables

[The read-only fixture](../../eng/test-windows-msi-prerequisite-tables.ps1) passed 18 WiX 5 MSI inspections on Windows with .NET 11. It built the current CLI and used cached architecture-matched apphosts and version checker binaries for x86, x64 and ARM64, both scopes, and minimum-only, embedded bootstrapper and offline installer modes. It checked the fixed minimum and scope, embedded binary entries, custom-action flags and data, and action conditions and sequence before file installation. No MSI or fixture executable ran.

## Linux in-app owned windows

The [owned-window fixture at 9befb9b](https://github.com/ShadowNineX/Sharpite/blob/9befb9b/eng/test-owned-windows.ps1) passed on Linux x64 WebKitGTK over private Xvfb and Weston. Both runs checked startup and runtime nested ownership, a canceled owner close that preserved the child relationships, and the survival of a child that detached when the owner closed. The live Wayland trace recorded both `xdg_toplevel.set_parent` relationships. Detachment was confirmed through managed state and survival after the owner surface was destroyed.

## Linux local webview navigation

The [navigation fixture at b9811ed](https://github.com/ShadowNineX/Sharpite/blob/b9811ed/eng/test-webview-navigation.ps1) passed on Linux x64 WebKitGTK over private X11 and Weston Wayland. Both sessions verified zoom limits, native back and forward history, pending call cancellation on reload, committed-origin event delivery, revocation of a grant and denial to an ungranted peer. The fixture used local pages.

## Distribution limits

The Linux x64 package resource probe at `42e7a73` launched the extracted Debian package and the extract-and-run AppImage with WebKitGTK inside an isolated X11 and D-Bus session. Both resolved the app directory and a normalized bundled resource and rejected traversal outside it. The Debian probe opened an associated document through GIO with a disposable XDG profile. RPM execution and installing the Debian package transactionally were outside this run. [Debian probe](../../eng/test-deb.sh) · [AppImage probe](../../eng/test-appimage.sh) · [Demo assertions at 42e7a73](https://github.com/ShadowNineX/Sharpite/tree/42e7a73/samples/Sharpite.Demo).

The expanded packages include fixture `help.txt` bytes and require both the managed resolver and generated binding checks. On Ubuntu 26.04 x64 with private Xvfb, the revised Debian script installed, upgraded, compared the packaged file, resolved it through both callers and delivered a document through GIO before uninstalling. The revised AppImage script compared the extracted file and ran both resolution checks with bundled WebKit, a deep link and a document argument. These local runs used app and CLI binaries from `42e7a73`. The expanded RPM and ARM64 results remain pending. [Debian fixture](../../eng/test-deb.sh) · [RPM fixture](../../eng/test-rpm.sh) · [AppImage fixture](../../eng/test-appimage.sh).

The [macOS bundle fixture](../../eng/test-macos-bundle.sh) now includes inert sidecar bytes under `Contents/MacOS/sidecars`. Local cross-layout runs verified both Intel and Apple Silicon Mach-O bundles. The initial and upgraded LaunchServices launches also require the installed demo to resolve and read the sidecar. Live macOS sidecar results remain pending.

The [Flatpak probe](../../eng/flatpak/verify-ci.sh) built the GNOME 51 demo locally on each CI host at 3858d48, installed it in an isolated user installation and ran the GTK webview with the generated service call, event and typed request. [Ubuntu x64](https://github.com/ShadowNineX/Sharpite/actions/runs/51870324553/job/160366352781) and [Ubuntu ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/51870324553/job/160366352869) both passed. The Snap jobs in that run failed at snapd initialization. On 3db5171 Snap installed with strict confinement on both architectures but the user session could not create the required process scope.

At `a817a62`, the installed GNOME 51 Flatpak passed generated service calls, events, typed requests and the 600 KiB binary stream on [x64](https://github.com/ShadowNineX/Sharpite/actions/runs/52194616040/job/161403093009) and [ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/52194616040/job/161403093021). The installed strict Snap passed the same checks on [x64](https://github.com/ShadowNineX/Sharpite/actions/runs/52194616040/job/161403093123) and [ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/52194616040/job/161403092969). Both launches used private X11 displays. Store submission, upgrade lifecycle and compositor portal behavior remain separate checks.

The local [Windows x86 probe](../../eng/test-windows-x86.ps1) passed on Windows x64 under WOW64 with the .NET 11 SDK, including 1,000 native stream callbacks, native and managed structure layouts, the managed test executable and the self-contained HTML demo. A locally packed 0.1.6 app passed the [installed x86 check](../../eng/test-packages.ps1) with and without the hostname grant. The [installer compiler checks](../../eng/test-windows-installers.ps1) exercised NSIS 3.13 and WiX 5.0.2 with two versions per scope and format. The per-user MSI validator reported ICE91 warnings about fixed per-user paths. No installer ran on the development machine.

The Ubuntu jobs above also checked [Debian](../../eng/test-deb.sh) and [RPM](../../eng/test-rpm.sh) install, launch, GIO document delivery, upgrade and removal. RPM uses `--nodeps` in an isolated root. [AppImage](../../eng/test-appimage.sh) checked extracted file identity, bundled WebKit and document launch. ARM64 FUSE, Fedora dependency resolution and system defaults need separate evidence.

Both macOS source jobs ran [bundle and disk-image checks](../../eng/test-macos-bundle.sh) including installation under a temporary directory, explicit LaunchServices document delivery, upgrade and removal. The [native probe at 02bcc69](https://github.com/ShadowNineX/Sharpite/blob/02bcc69/tests/native/macos-window.m) checked AppKit backdrop selection, resizing and removal. It did not measure visible compositing.

At `6a92191`, the bundle probe also queried LaunchServices for the default application for a fixture document and launched it without selecting a handler before and after the upgrade. It passed on [Intel](https://github.com/ShadowNineX/Sharpite/actions/runs/52080396383/job/161035508616) and [Apple Silicon](https://github.com/ShadowNineX/Sharpite/actions/runs/52080396383/job/161035509045).

At [e31e50d](https://github.com/ShadowNineX/Sharpite/actions/runs/51872238305), the [strict snap test](../../eng/snapcraft/verify-ci.sh) used the systemd user bus to create its application scope. Build, install and WebKit launch passed on [x64](https://github.com/ShadowNineX/Sharpite/actions/runs/51872238305/job/160372527394) and [ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/51872238305/job/160372527426). The same revision passed Flatpak on [x64](https://github.com/ShadowNineX/Sharpite/actions/runs/51872238305/job/160372527413) and [ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/51872238305/job/160372527453). These tests use disposable profiles and local packages. No store submission was performed.
