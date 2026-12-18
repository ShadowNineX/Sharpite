# Desktop test matrix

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

Run `bun run --cwd docs build` to check links, search entries, README images and package pins against `Directory.Build.props`. The package tests compile the [Razor counter](../src/content/frontend/razor.md) and [round trip](../src/content/frontend/bindings.md) directly from their Markdown code blocks. If a section moves, update [the snippet checks](../../eng/test-doc-examples.ps1) too.

## Reproduce a bridge failure

The xUnit and Vitest suites run bounded fuzz tests with fixed seeds `173` and `6219`. They need no live app or network service. Run these commands from the repository root after the first build.

```powershell
dotnet test --project tests/Sharpite.Tests/Sharpite.Tests.csproj --no-restore -- --filter-class Sharpite.Tests.ManagedRuntimeTests
bun run --cwd web test
```

For a failing seed, rerun the same command with the same SDK and lockfile. The C# theory reports the seed and uses the call ID as the case number. The TypeScript assertions report the seed and case index. Add a minimal regression case for any failure before extending the corpus.

The tests cover malformed arguments and replies, declared and unexpected errors, late replies, duplicate calls, failed handlers and recovery after 256 pending operations. The web tests use fake timers to check the 30-second deadline without waiting for it.

## Targeted regression checks

The Windows and Linux `-PublishTests` jobs launch the Razor and Razor Interop demos as Native AOT executables with `JsonSerializerIsReflectionEnabledByDefault=false`. The counter must render, receive a click and rerender. React, Vue and Svelte must each pass the props, callback and remount checks in both directions. Run these checks again when updating Blazor WebView. The .NET 11 adapter accesses its internal message serializer, and the published executable exercises that integration.

`eng/test-chromium.ps1` requires a cleanup acknowledgement and a zero exit code from each published demo. With `SHARPITE_TRACE=1` the shutdown line records both values and the elapsed time. The five-second window detach and helper response checks stay independent. Once the helper leaves the message loop it has up to 15 seconds total to finish shutting down.

On Windows, the [Windows xUnit tests](https://github.com/ShadowNineX/Sharpite/tree/main/tests/Sharpite.Tests/Windows) check two native title bars, per-window overrides and system change messages without changing desktop settings. The framed HTML demo exercises the typed frontend setter on both browser backends.

`RazorInteropTests` requests the embedded Blazor script and module manifest before the browser commits navigation. Both must load without creating a renderer. Run `dotnet test --project tests/Sharpite.Tests -- --filter-class Sharpite.Tests.RazorInteropTests` to check this ordering without a desktop.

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

After building the desktop adapter, run `pwsh -NoProfile -File eng/test-activation.ps1`. Its disposable project starts a second apphost and forwards a spaced argument and URL. JavaScript subscribes after C# has received the link and the second process has exited successfully. The check verifies delivery on both sides, uses an isolated profile and never registers a protocol.

To test the framework from a [source build](building.md), run these commands from the repository root.

```sh
dotnet run --project samples/Sharpite.RazorInteropDemo
pwsh -File eng/test-razor-interop.ps1
```

The test builds the app, runs the TypeScript and Svelte checks, opens a desktop window and exits automatically. It checks initial props, one callback per click, updates without replacing the child, removal, stale clicks and remounts in all six directions. Use `dotnet run --project samples/Sharpite.RazorInteropDemo -- --smoke` to run the same interactions through Vite. With a matching Chromium bundle already built, use `pwsh -File eng/test-razor-interop.ps1 -Chromium`.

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
| Notifications, clipboard and browser | Windows submission and Unicode clipboard round trips on disposable CI runners, forbidden links and input validation | Check banner identity, quiet mode and an approved HTTPS link. Use a disposable clipboard. |
| Menus, tray and shortcuts | Menu validation, Windows hotkey registration and removal, simulated taskbar recreation and failed tray setup | Select a submenu, cancel a context menu, check a custom tray without default items, press shortcuts while the browser child has focus. |
| Dialogs, file drops and taskbar | Input validation, event routing, unsupported capabilities and permission checks | Accept and cancel alert, confirmation, open, multiple file, folder and save dialogs. Drop a temporary file on web content. Verify progress, badge and flash where available. |
| Activation and startup | Concurrent clients, launch arguments, protocol filtering and Windows shortcut checks in a temporary directory | Test installed links and sign-in only in a disposable OS account. Verify a mismatched shortcut is preserved. |
| Renderer and shutdown | Retired renderers, pending disposal, restart limits, clean browser exit and attachment to the expected native parent | Force a renderer failure in a throwaway app. Check recovery of C# state and failure after the configured restart limit. |
| Interactive Razor and Razor Interop apps | DOM clicks, both mounting directions in React, Vue and Svelte, prop changes, callbacks, stale clicks and remounts | Edit a live component, test forms, keyboard focus and the expected HMR or reload behavior. |
| Tooling and shipping | Doctor, activation, generated declarations, template installation, embedded and external assets, Native AOT HTML, Vite, Razor and Razor Interop, minification and optional obfuscation | Test the packaged app offline on a clean target with no developer tools. |

## Platform qualification

Windows x64 and Linux x64 run the desktop workflow. Linux uses Xvfb for X11 and a separate headless Weston session for Wayland. On Ubuntu 24.04 the CI wrapper grants user namespaces only to the six test browser executable paths for the duration of the job. It leaves Chromium sandboxing enabled.

After running `eng/test-chromium.ps1`, run `dbus-run-session -- bash eng/test-wayland.sh` with Weston and Xvfb installed. To use your existing Wayland socket instead, append `--existing-display`. The suite unsets `DISPLAY` and `GDK_BACKEND` and checks GTK drawing and input at the compositor’s scale. It verifies clicks and Unicode text insertion inside Chromium at both 1× and 2×. It runs System and Chromium with managed and Native AOT HTML apps and the managed Razor Interop demo. Check `artifacts/wayland/` for traces. Chromium runs must show a paint packet and acknowledge shutdown.

The [Wayland input test](../../tests/Wayland/ChromiumInputTests.cs) waits for both the page URL and the field’s color at the scaled click position. Chromium can send a full-size blank frame before it paints the field. The test clicks once in logical coordinates, waits for focus and then sends `Å界`. Timeout messages identify the last missing event.

After the Wayland-only checks, CI starts an independent Xvfb display alongside Weston. Run `dbus-run-session -- bash eng/test-display-selection.sh` to repeat this part on a desktop with both displays. The same published app must follow either login session, fall back if its preferred socket is unavailable, and honor an explicit GTK override. Set `SHARPITE_TRACE=1` to see which display GTK opened.

The macOS job builds both CPU architectures and checks the exported ABI. It does not open a window. Transparent Chromium surfaces remain unsupported. Razor Native AOT is in preview for Windows and Linux x64 with the System webview. The [desktop reliability review](../ai/desktop-review.md) records earlier manual checks and [desktop API guide](../src/content/desktop/desktop-api.md) lists platform-specific behavior.

For manual verification, record the exact revision, OS, CPU, display server, scale, backend and result for each action. Mark unavailable hardware or untested interactions explicitly. Keep real user data out of fixtures and avoid changing a personal desktop's startup, protocol registrations or clipboard.
