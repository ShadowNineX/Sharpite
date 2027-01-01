# Sharpite implementation roadmap

[Product decisions](plan.md) · [Technical design and sample app](architecture.md)

The [Wails and Tauri parity matrix](feature-parity.md) tracks the broader goal, including mobile, app distribution and official plugins. The milestones below describe the desktop foundation.

Build a small app that reads a theme from C#, then use it to prove each additional feature. The first engineering risk is whether the native host can identify who sent a message. The first developer milestone is opening a plain HTML app and calling C# without writing any bridge code.

Each milestone ends with a runnable example or a repeatable check. The [implementation status](../src/content/reference/implementation.md) records the current test coverage and outstanding platform checks.

## Desktop API and tooling milestone

The current goal is a system-webview desktop framework that developers can use from one .NET 11 project. Windows is the first target for system integration. Keep the following checks separate from the [post-v1 stages](#after-v1).

| Area | Implementation | Remaining qualification |
| --- | --- | --- |
| Host reliability | ABI check before initialization, tray Open recreates the main window, cancellation on shutdown, opt-in renderer recovery and local error events. [Live fixtures](desktop-evidence.md#webkitgtk-renderer-termination-and-replacement) restored an unsaved draft after native renderer loss on Linux x64 and on Windows x64 and x86 under WOW64. | Qualify the managed fixture on hosted Linux and Windows ARM64, and exercise renderer loss and state recovery on WKWebView. |
| Desktop features | [C# and typed JS/TS](../src/content/desktop/desktop-api.md#desktop-integration) cover activation, drops, appearance, placement, menus, shortcuts, indicators, data and startup. The [parity matrix](feature-parity.md) records Windows caption and frame checks, GTK menu visibility and live AppKit sheets. | Confirm physical drops over web content, multi-monitor positioning, compositor effects and shell UI. |
| App distribution | [Protocol and file declarations](../src/content/desktop/activation.md) for packaging and a Windows startup shortcut that verifies its target. The [signed MSIX fixture](../../eng/test-windows-msix-lifecycle.ps1) passed install, upgrade, activation and removal on all three Windows architectures. | Qualify Store delivery, release signatures and installer-specific sign-in workflows on disposable desktops. |
| Everyday workflow | [Doctor, compiler errors and binding watch](../src/content/reference/tooling.md) plus developer tools and frontend error reporting | Exercise project and package workflows on each supported RID. |
| CI | Windows and Linux test all four demos, generated bindings, local packages and publish variants. [Hosted package evidence](desktop-evidence.md#installed-packages-at-c60c63b) includes live WKWebView and package checks on Intel and Apple Silicon. | Run the new probes on their target hosts and record per-workflow results in the parity matrix. |

## Build order

| Step | Depends on | Result a developer can see |
| --- | --- | --- |
| [1. Platform checks](#platform-checks) | .NET 11 and native toolchains | A local page opens on each OS. A report records which senders each adapter can verify. |
| [2. App host](#app-host) | 1 | A plain HTML app runs from one project with the system webview and DI. |
| [3. Generated bindings](#generated-bindings) | 2 | A click calls an exported C# service through generated JS and TS bindings. |
| [4. Communication and permissions](#communication-and-permissions) | 3 | Two windows have different access, receive selected events and return typed results. |
| [5. Development tools](#development-tools) | 3 | Both development commands start one session with live updates. |
| [6. Interactive Razor](#interactive-razor) | 2 for hosting, 4 and 5 for integration | The same button works in a local Razor component with C# and DI. |
| [7. Vite](#vite) | 3 and 5 | A typed Vite app refreshes after edits and runs offline after publish. |
| [8. Desktop features](#desktop-features) | 2 for the native shell, 4 for window routing | A tray app keeps its state, supports custom menus and opens native dialogs. |
| [9. Publishing](#publishing) | 3 for early AOT builds, 4–8 for the full matrix | Per-platform releases run without developer tools. AOT results are recorded separately. |
| [10. Release candidate](#release-candidate) | 1–9 | A developer can install local release artifacts, create an app and publish it from a clean environment. |

Steps 4 and 5 can proceed together. Start the Razor and AOT experiments in step 1 so they can influence interop and package design. Build the first usable HTML route before expanding it to every template.

## Platform checks

**Build.** Create the .NET 11 solution and a small native test host. Start with Linux sender verification. Run the same fixture on Windows and macOS before freezing the native interface. Use two windows, a local page and two controlled test origins. No production service should be reachable in this experiment.

| Experiment | Evidence to collect | Decision |
| --- | --- | --- |
| Native messaging | Record the window, frame, origin and navigation known to the host for top-level pages, child frames and redirects. Send a message during replacement. | Enable privileged remote messages only where the host can prove their source and destination. Linux can ship remote display only. |
| Local isolation | Load a trusted page with an untrusted frame and navigate away mid-call. | If the frame can reach local bindings, restrict the content model or isolate the channel. Repeat before building on that transport. |
| Razor | Attach a minimal Hybrid host to each adapter. Render a counter, handle a click, load a local asset and dispose the page. | Record the file provider, framework script and dispatcher requirements. A regular .NET Razor build is required for v1. |
| Native AOT | Publish a small native callback sample, then try the Razor counter. Capture trim and AOT diagnostics by dependency. | Choose the interop approach that works in the published binary. Isolate any Razor-specific issue. |
| Development runner | Forward a test launch once, restart it and put a debugger breakpoint in app code. | Record which IDEs attach to the app. If necessary, supply an app debugging profile that uses the shared runner for frontend setup. |

**Exit check.** Produce a platform table showing verified, denied and unknown cases. Unknown sender identity always denies access. Keep the fixtures for regression testing. See the [adapter evidence and Linux limits](plan.md#system-backend).

## App host

**Build.** Implement the [builder, desktop host and webview boundary](architecture.md#window-and-engine-boundaries). Package the first native helpers by RID. Open a main window with a title and size, initialize DI and dispatch UI work on the platform thread. Add an asset manifest and a private local origin.

**Example.** Run the plain HTML project with `backend/Program.cs` and `frontend/index.html`. Load a stylesheet, a script and a nested image. Add a second window, close it, then close the first.

**Exit check.** All four desktop targets open the same app offline. The last close exits cleanly and callbacks stop. Verify a missing webview runtime produces an actionable error. Check that the asset provider cannot serve C# files, project settings or files outside its manifest. No Node.js installation or extra web root is needed.

**Asset check.** Run the [asset lookup cases](architecture.md#local-asset-delivery) against both embedded resources and a separate frontend folder on each engine. Test a second HTML page, a deep link with client routing enabled, a missing module, and a stylesheet with a query string. Check that the app can serve its own UI offline without opening a listening port.

## Generated bindings

**Build.** Implement the [contract reader and emitters](architecture.md#binding-generation). Generate dispatch, JSON inputs, JS and TS declarations together. Register only active exports at runtime. Add diagnostics for collisions, unsupported signatures and missing services. Run a small HTML Native AOT publish as soon as the generated dispatcher works.

**Example.** Start with `[JsFunction] Greet`. Add the [theme service](architecture.md#one-app-from-startup-to-a-button-click), expose its interface and call `settings.getTheme()`. Rename one export, exclude another, then delete a method and rebuild.

**Exit check.** Verify IntelliSense declarations and compile a TypeScript caller. An incorrect argument must fail type checking. Compare generated files against expected outputs on clean and incremental builds. Check that removed exports disappear, a DI-only service is private, direct calls to excluded methods fail, and the native binary returns the same result.

## Communication and permissions

**Build.** Add document-scoped sessions, per-window origin grants and a typed request and event router. Verify sender information before dispatch. Recheck the live destination before sending anything. End pending requests on reload, renderer loss or close. Keep the internal Razor transport separate.

**Example.** Run an editor and a preview at the same origin. Grant save only to the editor. Have C# request selected text, send a progress update to one window and broadcast another to both authorized subscribers.

**Exit check.** Run the [permission scenarios](plan.md#web-content-and-permissions) and [event and request checks](plan.md#typed-events-and-frontend-calls-in-v1). Verify denied calls never invoke the service. Test different ports, redirects, embedded frames, stale replies, duplicate handlers, cancellation, out-of-order results, timeouts and revocation during a queued broadcast. Record Linux remote capability separately from local success.

## Development tools

**Build.** Deliver an HTML starter through `dotnet new sharpite`, the project runner, a `sharpite dev` entry point and the `dotnet run` forwarding target. Add diagnostics for missing SDKs, browser runtimes and template-specific dependencies. Keep build, development and publish operations distinct.

**Example.** Start the same project with each command in turn. Change CSS, edit C#, change an exported signature and stop the app. Repeat from a directory with spaces and pass an application argument.

**Exit check.** Both entry points start the same workflow. Observe one app and one watcher, a reload after an HTML edit, updated bindings and no recursive launch. Check exit codes, Ctrl+C and failure cleanup. Confirm `dotnet run` works with only the project tooling and `dotnet build` starts no background process. Record debugger behavior separately from CLI success.

## Interactive Razor

**Build.** Deliver a Razor template using the Razor SDK and the optional Sharpite host. Map `frontend/App.razor` and its assets through the local file provider. Supply the host page, framework resources, dispatcher and navigation integration. Keep app-specific scripts optional.

**Example.** Run the settings button using injected C# services. Add a second component with a form and scoped styles. Navigate between components, open a second window and close it during a pending operation.

**Exit check.** Verify rendering, styles, DI, event callbacks, navigation, JS interop when invoked, cleanup and supported edits or a clean restart on every target. Run the published app offline with no Node.js tooling. Verify a remote page cannot use the component transport. Keep Native AOT results separate from the required regular Razor suite.

## Vite

**Build.** Add the Vite template and `@sharpite/vite`. Resolve the generated client and declarations, bind the development server to the current session, and invalidate changed imports. Stage only production assets on publish. Keep the HTML template independent.

**Example.** Run a TypeScript settings page, then use the same generated service in React, Vue and Svelte projects. These are standalone Vite apps. The [Razor Interop demo](../src/content/frontend/razor-interop.md) also tests embedding in both directions.

**Exit check.** Verify module updates, fallback reloads, C# contract changes and type checking. An occupied port or exited server must never grant bindings to another listener. Restart the C# host twice and check that one Vite server remains. Stop the session and verify cleanup. Launch the published app with the network disconnected and no Node.js runtime.

## Desktop features

The [desktop API reference](../src/content/desktop/desktop-api.md) lists implemented controls and remaining framework gaps.

**Build.** Deliver multiple windows, native menus, file and message dialogs, notifications and [the configurable system tray](plan.md#desktop-app-lifetime). Route actions to the correct window. Keep platform-specific capability failures visible to the app.

**Example.** A download continues while the main window is hidden. A secondary settings window can close independently. Use a native file picker, report progress to the dashboard and request a completion notification.

**Exit check.** Verify the following cases on each desktop. Automate the menu model and lifecycle tests. Record a native desktop check for actual menu rendering, notification permissions, focus and restoration.

| Configuration | What must happen |
| --- | --- |
| No tray | Last close exits. Closing one of two windows leaves the other usable. |
| `UseTray()` | Close hides the main window. **Open** restores its state. **Quit** exits even when hidden. |
| Tooltip or icon override only | Default **Open** and **Quit** remain. |
| Only **Open** or only **Quit** | The omitted action stays absent, including after the tray is rebuilt. |
| Renamed or replaced actions | Labels, order and callbacks match the configuration. Each click invokes exactly one handler. |
| Entirely custom menu | No default items or separators are injected. Verify the app's custom restore and exit paths. |
| Tray unavailable or lost | Verify the proposed fallback on the actual desktop. Record any environment where availability cannot be detected reliably. |

## Publishing

**Build.** Produce ordinary Release output first, then test `PublishAot` explicitly on each target OS. Package the selected native assets, web runtime, frontend assets and third-party notices. Exclude build tools, server URLs, development grants, watchers and unselected engines. Follow [.NET Native AOT publishing guidance](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/).

**Example.** Publish a self-contained HTML sample from a Windows x64 build host. For the second run, enable `<PublishAot>true</PublishAot>` in a separate sample configuration before restoring and publishing. Repeat with the other RIDs on suitable hosts. Keep each result in a separate output directory.

```sh
dotnet publish MyApp.csproj -c Release -r win-x64 --self-contained true
```

**Frontend packaging.** Publish each template in both modes. Test the default build in a clean folder with no frontend source tree or server. Check that no separate HTML, CSS or JS files are required. Add a conflicting file next to the executable and verify it cannot replace the embedded page.

**External mode.** Start the app from a different working directory. Replace the published stylesheet, relaunch and verify the new theme with an unchanged host binary. Replace a complete Vite output and index together. Check that a missing entry point, an incompatible contract or a link outside the asset root produces an actionable failure without a fallback to a different source.

**Independent options.** Verify regular and Native AOT builds with JavaScript obfuscation off and on. Confirm the default pipeline never invokes the obfuscator and development files remain unchanged.

**Transformed build.** Verify the generated client, typed events, callback names, dynamic imports, page styles, CSP and offline loading after [release transforms](architecture.md#release-transforms). Keep public source maps out of transformed releases and check that a requested transform failure fails the publish.

**Exit check.** Start the output on a clean target with the documented native prerequisites. Repeat the button, permission, event, window and tray checks. Investigate trim and AOT diagnostics, including dependencies. Do not silently substitute regular output for a requested native build. Document unsupported combinations and the working alternative.

## Release matrix

The entries below are planned tests. Record results for both embedded and external assets in each supported combination before making a support claim.

| Target | System engine | Regular Release | Opt-in Native AOT |
| --- | --- | --- | --- |
| `win-x64` | WebView2 | HTML, Vite, Razor | HTML, Vite and separate Razor qualification |
| `linux-x64` | WebKitGTK | HTML, Vite, Razor | HTML, Vite and separate Razor qualification |
| `osx-arm64` | WKWebView | HTML, Vite, Razor | HTML, Vite and separate Razor qualification |
| `osx-x64` | WKWebView | HTML, Vite, Razor | HTML, Vite and separate Razor qualification |

- **Every change.** Run contract snapshots, negative compilation tests, generated JS and TS tests, DI and lifecycle tests, and permission and request tests using a fake platform adapter.
- **Each platform build.** Run the real webview and local-content suite. Record OS, architecture, engine version, SDK, package versions and the remote permission result. Test Linux on the [proposed distributions](plan.md#desktop-v1).
- **Release candidate.** Test packages from a local feed in a clean consumer project. Run the published binaries outside the repository. Record the command, logs and expected versus observed behavior. Keep failures and unavailable hardware visible.
- **Release criteria.** Require the regular suite and target Native AOT support for HTML and Vite across the four RIDs. A missing required result keeps the release open. The agreed Linux exception applies only to remote bindings. If Razor AOT fails, keep regular Razor working and document the failure for a scope decision before promising that combination.

## Release candidate

**Build.** Assemble the NuGet libraries, CLI, template package, native assets and Vite plugin. Test version alignment, supported engine prerequisites and upgrade diagnostics. Write a quickstart for each frontend, a permissions guide, tray recipes and a compatibility table based on the results.

**Example.** A developer installs the candidate artifacts locally, creates a single app project, runs it with either command, adds one exposed service, chooses a custom tray menu and publishes to their desktop.

**Exit check.** Follow the quickstart from a clean environment with no source checkout. Confirm that the output launches and the example works. Retest a changed export after updating the package. Review licenses, notices, build provenance and remaining limitations before distribution. External publication is a separate release action.

## After v1

Keep the following work separate from the desktop v1 release. Each row gives the first useful proof and what it relies on.

| Work | Prerequisite | First proof |
| --- | --- | --- |
| [Bundled Chromium](../src/content/desktop/chromium.md) | Native shell, verified CEF runtime, separate helper | Windows and Linux x64 preview runs the four demos, including Vite development and published output. Qualify remote navigation, platform-specific controls and macOS distribution. |
| [Razor Interop](../src/content/frontend/razor-interop.md) | Interactive Razor and Vite hosts | All six combinations exercise typed props, callbacks, updates and remounts. Next, qualify complex forms, framework-specific HMR and automated component type generation. |
| Desktop installers | Verified per-RID publish output | Package, sign and test a clean install, upgrade and removal per OS. Record native prerequisites and data preservation. |
| Automatic updates | Signed release artifacts and a versioning policy | Verify update metadata and artifacts, reject a damaged package, interrupt an update, and demonstrate recovery to a working version. |
| Android | Portable contracts and document lifetime separate from desktop UI | Enable an optional Android target in the same project, reuse the page and service, handle activity recreation and test [WebView sender identity](https://developer.android.com/reference/androidx/webkit/WebViewCompat.WebMessageListener). Desktop builds must still work without the mobile workload. |
