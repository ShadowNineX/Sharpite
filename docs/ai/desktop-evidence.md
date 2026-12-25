# Desktop evidence for the Wails 3.2 and Tauri 2.13 baseline

These are observed runs of the [capability matrix](feature-parity.md), dated 2026-12-25 UTC. The revision is the tested Sharpite checkout. A later addition to a script needs fresh evidence. CI uses disposable user profiles and local package feeds. No public release, signing identity, store review, Touch ID enrollment or account login is implied.

## System jobs

| Target | Native runtime | Source tests | Assembled NuGet and npm packages |
| --- | --- | --- | --- |
| Windows x64 | WebView2 | [6eaa514](https://github.com/ShadowNineX/Sharpite/actions/runs/51864370380/job/160346543473) | [6eaa514](https://github.com/ShadowNineX/Sharpite/actions/runs/51864370380/job/160355032449) |
| Windows ARM64 | WebView2 | [6eaa514](https://github.com/ShadowNineX/Sharpite/actions/runs/51864370380/job/160346543717) | [6eaa514](https://github.com/ShadowNineX/Sharpite/actions/runs/51864370380/job/160355032491) |
| Ubuntu x64 | WebKitGTK, X11 | [6eaa514](https://github.com/ShadowNineX/Sharpite/actions/runs/51864370380/job/160346543654) | [6eaa514](https://github.com/ShadowNineX/Sharpite/actions/runs/51864370380/job/160355032479) |
| Ubuntu ARM64 | WebKitGTK, X11 | [02bcc69](https://github.com/ShadowNineX/Sharpite/actions/runs/51865795658/job/160351115460) | [6eaa514](https://github.com/ShadowNineX/Sharpite/actions/runs/51864370380/job/160355032508) |
| macOS 15 Apple Silicon | WKWebView | [02bcc69](https://github.com/ShadowNineX/Sharpite/actions/runs/51865795658/job/160351115714) | [6eaa514](https://github.com/ShadowNineX/Sharpite/actions/runs/51864370380/job/160355032481) |
| macOS 15 Intel | WKWebView | [02bcc69](https://github.com/ShadowNineX/Sharpite/actions/runs/51865795658/job/160351115670) | Pending |

Use the [primary workflow](../../.github/workflows/desktop.yml) and [additional system workflow](../../.github/workflows/qualify-system-webview.yml) for the corresponding runner setup. Run `pwsh ./eng/build.ps1 -Test -Pack` on the target with a graphical session. The primary Windows and Linux jobs add `-PublishTests`. The additional jobs collect independent failures and fail at the end if any check fails. The versioned [6eaa514](https://github.com/ShadowNineX/Sharpite/blob/6eaa514/eng/build.ps1) and [02bcc69](https://github.com/ShadowNineX/Sharpite/blob/02bcc69/eng/build.ps1) scripts define the tests covered by the links above.

| Capability | Reproducible checks in the system jobs | Scope remaining |
| --- | --- | --- |
| Activation, single instance and files | [Activation](../../eng/test-activation.ps1) launches a second apphost, forwards to a delayed frontend and checks initial and subsequent events. [Managed tests](../../tests/Sharpite.Tests/ActivationTests.cs) exercise simultaneous clients. | Concurrent cold desktop launches, installed default file handlers and shell-specific registration |
| Process, lifecycle and store | [Restart](../../eng/test-restart.ps1) and [exit](../../eng/test-exit.ps1) exercise apphost and DLL startup, permissions, status codes, disposal, ownership, arguments and store persistence. | Installer-specific handoff and crash recovery |
| Network and transfer | [HTTP](../../eng/test-http.ps1) includes a scoped file transfer. [WebSocket](../../eng/test-websocket.ps1) exercises local frames. | Remote TLS, optional idle mode and provider-specific behavior |
| Shell, logging and filesystem | [Shell](../../eng/test-shell.ps1), [logging](../../eng/test-logging.ps1), [filesystem](../../eng/test-filesystem.ps1) and [opener](../../eng/test-opener.ps1) use app-defined grants and disposable data. | Privileged resources and actual default-app selection |
| Windows, assets and bridge | [Positioner](../../eng/test-positioner.ps1), [middleware](../../eng/test-asset-middleware.ps1), [resource schemes](../../eng/test-resource-schemes.ps1) and all four demo smoke tests | Physical displays, hot plugging, real tray geometry and new CSP assertions |
| Installed consumers | [Candidate check at 6eaa514](https://github.com/ShadowNineX/Sharpite/blob/6eaa514/eng/test-packages.ps1) uses `-SmokeSystem` to install the assembled candidate, generate projects, run the frontend mock, check the native RID in a real window and reject a disallowed app call. | The additional CLI, independent plugin, biometric and automation scenarios need runs containing those changes. |

## Distribution limits

The Ubuntu jobs above also checked [Debian](../../eng/test-deb.sh) and [RPM](../../eng/test-rpm.sh) install, launch, GIO document delivery, upgrade and removal. RPM uses `--nodeps` in an isolated root. [AppImage](../../eng/test-appimage.sh) checked extracted file identity, bundled WebKit and document launch. ARM64 FUSE, Fedora dependency resolution and system defaults need separate evidence.

Both macOS source jobs ran [bundle and disk-image checks](../../eng/test-macos-bundle.sh) including installation under a temporary directory, explicit LaunchServices document delivery, upgrade and removal. The [native probe at 02bcc69](https://github.com/ShadowNineX/Sharpite/blob/02bcc69/tests/native/macos-window.m) checked AppKit backdrop selection, resizing and removal. It did not measure visible compositing.
