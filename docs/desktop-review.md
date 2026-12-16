# Desktop reliability review

[Implementation and build commands](implementation.md) · [Release checks](roadmap.md)

An independent review of `ec57c6c` found failures in navigation, document ownership, binding generation, development asset lookup and cleanup. The follow-up review covered the fixes and found additional edge cases in failed loads, cancellation deadlines and JSON serialization. This record covers the .NET 11 desktop preview.

## Behavior to preserve

| Failure | Change | Regression check |
| --- | --- | --- |
| A blocked link could exit the app or disconnect a visible page. | The host checks a proposed URL without replacing the document. Only a top-level commit retires the old scope. Windows ignores cancelled, denied and superseded completions. | Run the HTML demo with `--smoke`. It changes the fragment, attempts `about:blank` and calls C# again. |
| A failed page could close unrelated windows. | A provisional failure preserves a previously committed page. An initial or committed load failure closes the affected window. A fatal engine failure still ends the host with a nonzero exit code. | [Lifetime tests](../tests/Sharpite.Tests/LifetimeTests.cs) and the two-window failure check below. |
| Back could restore a cached JS heap with an expired session. | On a persisted `pageshow`, the HTML bridge replaces its document ID, rejects outstanding calls, restores active subscriptions and drops old asynchronous replies. Razor reloads to create a fresh component tree. | The HTML smoke test visits a second page and goes Back before the event and request checks. [Vitest](../web/runtime/bridge.test.ts) tests the bundled bridge. |
| An old Razor renderer could send to its replacement. | Delivery checks the renderer identity on the UI thread. Targeted requests and events also retain the document that was current when the call started. | Queue an update, replace the host, then try late render and navigation messages. Only the replacement can send. |
| A failed open or disposal could leak resources. | Failed startup releases the name and closes a partially opened window. Root cleanup runs even when a retired scope reports a fault. | Exercise both creation and menu failures, reopen the same name and check a root disposal sentinel. |
| An invalid timeout could start a frontend operation. Cancellation could outlive a service scope. | Requests validate their deadline before sending. Calls match cancellation by name and ID. Deadlines and explicit cancellation share a tracked task that teardown awaits. | [Managed tests](../tests/Sharpite.Tests/Program.cs) check for zero sent messages and hold a callback open while retiring its scope. |
| One origin permission could refer to multiple operations. Generated types could disagree with the JSON sent. | The generator rejects ambiguous names and unsupported JSON shapes. It accounts for inherited members, aliases and conditional serialization. | [Generator tests](../tests/Generator/GeneratorTests.cs) compile the generated C#, check serialized values and type-check the declarations. |
| Live HTML could omit new files and resurrect deleted ones. | Plain HTML and Razor development sessions read current eligible files using the packaging exclusions. Generated bindings stay under host control. Published assets still use the manifest. | Create and delete scripts after opening the asset store, then check excluded paths and generated bindings. |

## Local desktop checks

- **Windows x64 and Ubuntu x64.** In a separate local probe, the main window navigated from page A to B and back while a second window requested a missing HTML file. The failed window closed. The main window still invoked C# on return. WebView2 loaded a new page in this run. WebKitGTK restored a cached page and the trace confirmed `pageshow.persisted`. That case stalled before the handshake fix and passed afterward.
- **Ubuntu renderer loss.** A disposable native build called `webkit_web_view_terminate_web_process` on its own demo view after it loaded. The host logged the process loss and exited with code 1 before the watchdog. The distributed adapter contains no fault injection.
- **Windows 11 title bar.** The previous host rendered at a device pixel ratio of 1 on a 200% display. With per-monitor DPI awareness, WebView2 reported 2 and a 50 × 40 CSS pixel button produced a 100 × 80 native target. Hovering opened the system [Snap Layouts menu](https://learn.microsoft.com/en-us/windows/apps/desktop/modernize/apply-snap-layout-menu). In both opaque and transparent test windows, the target followed a moved button, disappeared behind a modal dialog, returned on dismissal and disappeared on removal. The probe checked the hit-test result and the color at the center of the button.
- **CSS alpha.** On Windows, a clear area showed the surface behind the window and a half-transparent red area blended with it. An opaque green control stayed green in both framed and borderless windows. On Ubuntu, the WebKitGTK surface returned alpha values of 0, 128 and 255 respectively. The [demo and CSS examples](development.md#custom-windows) show how to try this in a local app.
- **Regression suite.** The Windows and Ubuntu builds each passed 41 xUnit v3 tests and 34 Vitest tests. Desktop checks covered plain HTML, interactive Razor, Vite and two-window routing with `--borderless --transparent --no-tray`.
- **Automation.** Run `pwsh ./eng/build.ps1 -Test -Pack -PublishTests` on a graphical host. The [desktop workflow](../.github/workflows/desktop.yml) runs this command on Windows and Ubuntu, including template installation, external assets, managed Razor and Native AOT HTML and Vite publishes. The two fault probes above are separate from CI.

## Remaining release checks

macOS compilation, window interaction and WKWebView transparency still need Intel and Apple Silicon hosts. Test mixed-DPI monitor changes on Windows and drag behavior on a standalone Linux desktop. Windows renderer termination, live cached Razor restoration and the full remote redirect and frame matrix still need dedicated runs. Linux remote pages remain display-only. Razor Native AOT remains unsupported. A bound service that ignores cancellation can delay shutdown until it finishes.

Always pair the managed library with its matching native adapter. This revision changes the window creation signature, adds window commands and reports document commits and load failures.
