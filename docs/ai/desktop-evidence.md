# Desktop evidence for the Wails 3.2 and Tauri 2.13 baseline

These are observed runs of the [capability matrix](feature-parity.md), observed on 2026-12-25 and 2026-12-26 UTC. The revision is the tested Sharpite checkout. A later addition to a script needs fresh evidence. CI uses disposable user profiles and local package feeds. No public release, signing identity, store review, Touch ID enrollment or account login is implied.

## Rust desktop adapters

The [source build guide](../../rust/README.md) covers the locked adapter workspace and the separate optional Chromium workspace. At [379513b](https://github.com/ShadowNineX/Sharpite/commit/379513b7ac442b1825f0df071aaaf394e964f3f8), the Windows x64 development machine passed the [Chromium suite](../../eng/test-chromium.ps1) with the Rust-built helper, including Native AOT, four demos, file streaming and navigation rejection. The [locally installed package](../../eng/test-packages.ps1) passed system-webview checks for x64 and x86 under WOW64. The x86 [ABI probe](../../rust/windows/probes/src/bin/windows-x86-abi.rs) checked exported symbols, stream layout and 1,000 callbacks. The x64 DLL kept all 18 adapter exports. On Ubuntu 26.04 WSL the GTK adapter kept all 50 exports. The two-window demo ran with sandboxed Rust Chromium on X11 and native Wayland. Both x64 platforms passed the six Chromium unit tests against the staged SDK.

The 379513b Linux jobs passed local [Snap and Flatpak launches](https://github.com/ShadowNineX/Sharpite/actions/runs/51888190953) and [desktop service checks](https://github.com/ShadowNineX/Sharpite/actions/runs/51888191028) on x64 and ARM64. The ARM64 system suite stopped while compiling the portal fixture because it assumed a signed C character. The desktop workflow also found a stale link and flagged raw COM output pointers.

The earlier GTK and WKWebView switch at d9a1a14 passed the [Apple Silicon](https://github.com/ShadowNineX/Sharpite/actions/runs/51884134385/job/160410242226) and [Intel](https://github.com/ShadowNineX/Sharpite/actions/runs/51884134385/job/160410241875) source probes for window ownership, three-launch window state, scoped HTTP transfers, SQLite and read-only login item status. The Intel job subsequently failed DNS resolution during artifact upload. These probes predate the native focus and pointer assertions.

## Installer and universal app checks

At d9a1a14, the [Windows x64](https://github.com/ShadowNineX/Sharpite/actions/runs/51884134349/job/160410241788) and [Windows x86](https://github.com/ShadowNineX/Sharpite/actions/runs/51884134349/job/160410242120) jobs installed NSIS and MSI packages in both scopes on disposable desktops, checked Start menu, protocol and document delivery, upgraded and uninstalled. The ARM64 NSIS upgrade failed writing the uninstaller. These jobs used the previous Windows helpers.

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

## Distribution limits

The [Flatpak probe](../../eng/flatpak/verify-ci.sh) built the GNOME 51 demo locally on each CI host at 3858d48, installed it in an isolated user installation and ran the GTK webview with the generated service call, event and typed request. [Ubuntu x64](https://github.com/ShadowNineX/Sharpite/actions/runs/51870324553/job/160366352781) and [Ubuntu ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/51870324553/job/160366352869) both passed. The Snap jobs in that run failed at snapd initialization. On 3db5171 Snap installed with strict confinement on both architectures but the user session could not create the required process scope.

The local [Windows x86 probe](../../eng/test-windows-x86.ps1) passed on Windows x64 under WOW64 with the .NET 11 SDK, including 1,000 native stream callbacks, native and managed structure layouts, the managed test executable and the self-contained HTML demo. A locally packed 0.1.6 app passed the [installed x86 check](../../eng/test-packages.ps1) with and without the hostname grant. The [installer compiler checks](../../eng/test-windows-installers.ps1) exercised NSIS 3.13 and WiX 5.0.2 with two versions per scope and format. The per-user MSI validator reported ICE91 warnings about fixed per-user paths. No installer ran on the development machine.

The Ubuntu jobs above also checked [Debian](../../eng/test-deb.sh) and [RPM](../../eng/test-rpm.sh) install, launch, GIO document delivery, upgrade and removal. RPM uses `--nodeps` in an isolated root. [AppImage](../../eng/test-appimage.sh) checked extracted file identity, bundled WebKit and document launch. ARM64 FUSE, Fedora dependency resolution and system defaults need separate evidence.

Both macOS source jobs ran [bundle and disk-image checks](../../eng/test-macos-bundle.sh) including installation under a temporary directory, explicit LaunchServices document delivery, upgrade and removal. The [native probe at 02bcc69](https://github.com/ShadowNineX/Sharpite/blob/02bcc69/tests/native/macos-window.m) checked AppKit backdrop selection, resizing and removal. It did not measure visible compositing.

At [e31e50d](https://github.com/ShadowNineX/Sharpite/actions/runs/51872238305), the [strict snap test](../../eng/snapcraft/verify-ci.sh) used the systemd user bus to create its application scope. Build, install and WebKit launch passed on [x64](https://github.com/ShadowNineX/Sharpite/actions/runs/51872238305/job/160372527394) and [ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/51872238305/job/160372527426). The same revision passed Flatpak on [x64](https://github.com/ShadowNineX/Sharpite/actions/runs/51872238305/job/160372527413) and [ARM64](https://github.com/ShadowNineX/Sharpite/actions/runs/51872238305/job/160372527453). These tests use disposable profiles and local packages. No store submission was performed.
