# Sharpite cross-platform framework

Sharpite will let .NET 11 developers build apps with C# and a web UI. The first release targets Windows, macOS, and Linux. Android will follow in a later release.

Start here for the product decisions. The [implementation status](../src/content/reference/implementation.md) describes the working preview and its limits. The [technical design](architecture.md) shows how a single app uses the framework. The [roadmap](roadmap.md) gives the build order, dependencies, examples and release checks. Code samples in the design illustrate the intended API.

## In scope

### First release — Desktop framework

- Support four desktop targets — Windows x64, Linux x64, macOS Arm64, and macOS x64.
- Use one cross-platform app project with separate C# and UI folders. Keep platform-specific files optional. No template should require or create a `wwwroot` folder.
- Configure the app with a fluent C# API and dependency injection.
- Run plain HTML, CSS, and JavaScript without Vite or Node.js. Provide generated bindings and automatic page reloads during development.
- Offer a Vite workflow for JavaScript and TypeScript projects, including development mode with live frontend updates.
- Build the UI with interactive `.razor` components, C# event handlers, state, and dependency injection. Razor is optional for web projects.
- Display local app content and remote websites. Scope remote permissions to both the window and the exact origin.
- Embed local frontend assets by default. Allow an explicit publish option for external files that developers can replace separately.
- Ship Linux in v1 even if remote websites must run without native bindings. Keep local HTML and Razor support in scope.
- Generate bindings for asynchronous calls between C# and JavaScript or TypeScript in both directions. Return results and report errors to the caller.
- Send a typed event to one window or explicitly broadcast it to all authorized subscribers. Events require no reply.
- Let C# send typed requests to frontend handlers. Sharpite matches replies and handles errors, timeouts, and cancellation.
- Expose a single C# method with `[JsFunction]` or an interface or class with `.Expose<T>()`. Both produce the same kind of typed client. Support optional exclusions and custom names.
- Support Native AOT publishing as an opt-in feature. Leave it disabled by default.
- Offer optional JavaScript obfuscation for published apps. Leave it off by default and independent of Native AOT.
- Default to the `System` backend. Sharpite will integrate WebView2 on Windows, WKWebView on macOS, and WebKitGTK on Linux through its own native adapters.
- Support multiple windows in one app.
- Exit when the last window closes by default. With `UseTray()`, the main window hides on close and the tray provides **Open** and **Quit**. Developers can rename, remove or replace either action or both.
- Provide native menus and dialogs.
- Support desktop notifications.
- Provide a command-line tool and project templates.
- Start the same development session with either `sharpite dev` or `dotnet run`.

### End goal — Full framework

The full framework includes everything in v1. The first previews of [bundled Chromium](../src/content/desktop/chromium.md) and [Razor Interop](../src/content/frontend/razor-interop.md) are available for testing alongside the system backend.

- Let developers select a `Chromium` backend that bundles the engine with the app. Keep `System` as the default.
- Let interactive Razor components embed React, Vue, and Svelte components.
- Let React, Vue, and Svelte pages embed interactive Razor components.
- Package desktop apps for distribution.
- Deliver automatic app updates.
- Add Android support after the desktop release.

## App project and development workflow

**One app, one `.csproj`.** Developers share their C# services and frontend across platforms. Each template keeps the UI in its own folder, including interactive Razor. Sharpite handles the webview’s content root internally.

**Proposed layout.** A plain HTML app with one C# service would look like this.

```text
MyApp/
  MyApp.csproj
  backend/
    Program.cs
    Services/
      SettingsService.cs
  frontend/
    index.html
    main.js
    styles.css
```

| Template | Files inside `frontend/` | Tooling |
| --- | --- | --- |
| Plain HTML | `index.html`, `main.js`, `styles.css` | Sharpite loads the files directly. |
| Vite | `index.html`, `package.json`, `vite.config.ts`, `src/main.ts` | Use `frontend/` as the [Vite project root](https://vite.dev/config/shared-options.html#root). |
| Interactive Razor | `App.razor`, `Components/`, `assets/` | Sharpite supplies the host page and maps assets through [WebViewManager](https://raw.githubusercontent.com/dotnet/aspnetcore/v11.0.0/src/Components/WebView/WebView/src/WebViewManager.cs). No Node.js tooling is required. |

Add folders such as `platforms/Windows/` only when needed. Keep generated bindings and staged assets under the project’s intermediate output directory in `obj/`. Expose the client to the frontend through a stable import path. Only serve the selected web assets and generated client. Keep C# sources, build settings and intermediate files private.

### Development mode

**Two commands, one session.** From the app folder, either `sharpite dev` or `dotnet run` starts the same development workflow. Both commands launch the app, watch for changes, refresh bindings when exported signatures change, and stop the tools they started on exit.

| Frontend | When a developer saves a change | Published app |
| --- | --- | --- |
| Plain HTML | Sharpite watches HTML, CSS, and JavaScript and refreshes the page. | Load the app’s static files and generated JavaScript bindings. |
| Vite | Vite updates affected modules where supported, otherwise it reloads the page. | Load the production build without a development server. |
| Interactive Razor | Use .NET Hot Reload where supported, with a restart for other changes. Verify this in the custom host. | Run C# components in the app and serve their local assets. |

**Proposed launch path.** The [.NET 11 SDK](https://github.com/dotnet/sdk/blob/v11.0.100/src/Tasks/Microsoft.NET.Build.Tasks/targets/Microsoft.NET.Sdk.targets#L1271-L1281) lets a project set the command and arguments that [`dotnet run` launches](https://github.com/dotnet/sdk/blob/v11.0.100/src/Cli/dotnet/Commands/Run/RunCommand.cs#L520-L534). Use the `ComputeRunArguments` hook to forward the default run to the project’s Sharpite CLI. Reuse the initial build. A direct `sharpite dev` run performs that build itself.

Sharpite owns the session. When it launches the app through [`dotnet watch`](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-watch), bypass the forwarding hook for that child process and its restarts. Pass app arguments through unchanged and propagate the exit code. Keep `dotnet build` and `dotnet publish` free of watchers and development servers. Use `dotnet new sharpite` for templates.

**Proposed Vite lifecycle.** Start one server per development session. Verify it belongs to that session before connecting the webview and enabling bindings. Shut down the server Sharpite started when the session ends. Publishing must exclude development features and permissions.

**Verification.** Run each command separately against all three templates. Confirm a single app and at most one Vite server, even after a C# restart. Check that Ctrl+C leaves no processes behind. Test F5 separately by setting a breakpoint in a C# service and verifying that the debugger attaches to the app. The CLI handoff alone does not establish IDE support.

## Desktop app lifetime

**Ordinary windows.** Closing one of two windows leaves the other running. Closing the last window ends the app by default.

**Tray apps.** One call enables the tray icon, close-to-tray behavior and a default menu.

```csharp
builder.UseTray();
```

| Action | Default behavior with `UseTray()` |
| --- | --- |
| Close the main window | Hide the window. Keep its webview, UI state and subscriptions alive. |
| Close a secondary window | Close that window and end its subscriptions and pending requests. |
| Choose **Open** | Restore and focus the existing main window. |
| Choose **Quit** | Exit even when the main window is hidden. Dispose services and remove the tray icon. |

**The developer owns the menu.** Developers can rename, replace or remove **Open** and **Quit** independently. They can supply a menu with neither action. Changing just the icon or tooltip preserves the defaults. Menu customization and close behavior are independent.

**Proposed API.** Calling `Menu` supplies the complete menu in the order shown. Use the built-in actions with optional labels, or add custom actions. Omitting an item removes it. In this example the developer renames **Open**, replaces **Quit** with a pause command and keeps the existing close behavior.

```csharp
builder.UseTray(tray => tray
    .Tooltip("Downloads")
    .Menu(menu => menu
        .Open("Show downloads")
        .Item("Pause all", () => downloads.PauseAll())));
```

| Menu configuration | Visible actions |
| --- | --- |
| No `Menu` call | **Open**, **Quit** |
| `menu => menu.Quit("Exit")` | **Exit** only |
| `menu => menu.Item("Pause all", () => downloads.PauseAll())` | **Pause all** only |
| `menu => menu.Open("Show").Quit("Exit")` | **Show**, **Exit** |

Sharpite must preserve the developer’s choices when the system recreates the tray. Apps that omit **Open** or **Quit** can offer another way to restore or exit, such as a custom action or an app command.

**Proposed fallback.** If the desktop cannot provide a usable tray, keep normal close behavior. If the tray disappears while the window is hidden, restore the window when Sharpite detects the loss. Verify detection on each desktop. A custom menu that omits either default still counts as a working tray.

**Framework references.** [Wails v3](https://v3.wails.io/features/menus/systray/) lets a tray icon toggle an attached window. Its [lifecycle guide](https://v3.wails.io/concepts/lifecycle/) shows how to intercept a close request and hide the window. Tauri also separates [canceling a close request](https://v2.tauri.app/reference/javascript/api/namespacewindow/#oncloserequested) from [tray actions to show, focus or quit](https://v2.tauri.app/learn/system-tray/). Sharpite combines these actions in `UseTray()`.

**Verification.** Check that an ordinary app exits on the last close. Hide and restore a tray app twice during a download. Confirm an unsaved draft survives and each update arrives once. Quit while hidden and confirm the process exits. Repeat without a usable tray. Rebuild each example menu, check the exact labels and order, and invoke each action once. Removed items must stay absent.

## Frontend workflows

**Plain HTML.** Start with `index.html`, a stylesheet, and a JavaScript module. Import the generated client from a local URL that Sharpite provides. No `package.json`, npm install, or frontend build is required. Switching to Vite preserves the service calls.

**Vite.** A proposed Sharpite plugin would expose the same generated client through an import such as `@sharpite/bindings`. It would refresh those imports when the C# contract changes. The .NET build owns generation so the plain HTML workflow remains independent of Vite. See the [Vite plugin API](https://vite.dev/guide/api-plugin) and [build integration guide](https://vite.dev/guide/backend-integration).

**C# and Razor.** A developer should be able to handle a button click in C#, call an injected service, and update the window without writing JavaScript. The proposed [Blazor Hybrid model](https://learn.microsoft.com/en-us/aspnet/core/blazor/hybrid/?view=aspnetcore-11.0) would run the components in the desktop process and render them in the webview. Sharpite would adapt [.NET 11’s WebViewManager](https://learn.microsoft.com/en-us/dotnet/api/microsoft.aspnetcore.components.webview.webviewmanager?view=aspnetcore-11.0) to handle navigation, local assets, messages, and UI thread dispatch on each platform, including Linux.

### Exposing C# services in v1

Registering a service for dependency injection alone keeps it private to .NET. Developers choose which functions to export. Neither path requires a separate module class.

**One function.** Mark an ordinary C# method. Sharpite generates a JavaScript function and its TypeScript declaration at build time. The example uses a static method so the app developer needs no registration code.

```csharp
public static class Greetings
{
    [JsFunction]
    public static string Greet(string name) => $"Hello, {name}!";
}
```

In a plain HTML app, a module script could use the following import. The path is illustrative.

```javascript
import { greet } from "./sharpite/bindings.js";

const message = await greet("Alex");
```

**A whole service.** Use fluent registration for an existing interface or class. Attributes can rename or exclude individual methods.

```csharp
builder.Services.AddSingleton<IThemeSettings, SettingsService>();
builder.Expose<IThemeSettings>();
```

Suppose `IThemeSettings` declares methods to read and save the theme. The implementation also has a `ResetAllAsync` method. Exposing the interface keeps that extra method private to the desktop app. A developer exposing the class directly can exclude the method with an attribute.

| Frontend | Proposed way to read the theme |
| --- | --- |
| Interactive Razor | Inject `IThemeSettings` and call `await Settings.GetThemeAsync()` in C#. |
| HTML or Vite | Import the generated client and call `await settings.getTheme()` in JavaScript or TypeScript. |

**Permission check.** Exporting a service does not grant remote sites permission to call it. The host must reject a direct request for an excluded method such as `ResetAllAsync`, even if the caller bypasses the generated client.

**Design references.** The [CheatEngine.SDK generator](https://github.com/CheatEngineNet/CheatEngine.SDK/blob/421054787390d54c710e0c12c16eb5252bad44ac/src/CheatEngine.SDK.SourceGenerators.LuaBindings/README.md#L8-L45) exports a C# implementation with `[LuaFunction]` and generates a caller for a `[LuaGlobal]` partial method. [CheatEngine.Client’s module](https://github.com/CheatEngineNet/CheatEngine.Client/blob/1312d6a2ddeb662176a0effabd1d682461084a2b/src/CheatEngine.Client.Templates/content/CheatEngine.Plugin/Modules/PluginLuaModule.cs#L5-L15) and [fluent builder](https://github.com/CheatEngineNet/CheatEngine.Client/blob/1312d6a2ddeb662176a0effabd1d682461084a2b/src/CheatEngine.Client.Extensions.DependencyInjection/CheatEngineClientBuilder.cs#L98-L118) coordinate registration and cleanup. Sharpite should handle that lifecycle internally. Reject duplicate export names with a diagnostic that identifies both declarations.

**Proposed build process.** Read explicit exports before compiling the application. Generate the C# code that routes calls to services, inputs for JSON serialization, a JavaScript client, and TypeScript declarations from the same method list. This avoids relying on one [Roslyn source generator](https://github.com/dotnet/roslyn/blob/main/docs/features/source-generators.md) to read another’s output during the same compilation. See the [build and runtime contracts](architecture.md#binding-generation).

### Typed events and frontend calls in v1

JavaScript and TypeScript call C# through generated clients. C# sends events for notifications and typed requests when it needs a frontend result. The API names below are illustrative.

**Framework references.** [Wails v3](https://v3.wails.io/contributing/binding-system/) generates frontend bindings from backend services. Go can send events or execute JavaScript in a window. [Tauri v2 commands](https://v2.tauri.app/develop/calling-rust/) are called from JavaScript with `invoke`. [Tauri’s frontend communication guide](https://v2.tauri.app/develop/calling-frontend/) covers events, channels for ordered updates, and JavaScript evaluation. Neither standard workflow generates backend methods by scanning frontend exports.

**Typed requests.** Each request targets one handler in one window. Sharpite matches each reply to its original call, including when replies arrive out of order. It reports handler errors, timeouts, and cancellation to the caller. A late reply cannot complete another request.

| Action | Example | Expected behavior |
| --- | --- | --- |
| Report progress | `await window.EmitAsync(new DownloadProgress(75))` | Subscribers in the target window receive the update. They do not need to reply. |
| Read a selection | `await window.RequestAsync(new GetSelectedText())` | One handler in the targeted editor returns its selected text or reports an error. |

For example, a developer declares the request in C# as `public sealed record GetSelectedText : IRequest<string>;`. Sharpite generates a typed helper so a JavaScript or TypeScript editor can supply the handler.

```typescript
requests.getSelectedText.handle(() => window.getSelection()?.toString() ?? "");
```

**Targeted events and explicit broadcasts.** A download window can receive its own progress updates. If a dashboard also shows progress, the developer can explicitly broadcast to all authorized windows with active subscriptions. Requests still target one window.

**Proposed event API.** Declare an event once in C# and generate a typed frontend subscription helper.

```csharp
public sealed record DownloadProgress(int Percent) : IEvent;
```

| Intended audience | Proposed call |
| --- | --- |
| Only the download window | `await window.EmitAsync(new DownloadProgress(75));` |
| All authorized subscribers across windows | `await app.BroadcastAsync(new DownloadProgress(75));` |

Both windows use the same generated subscription. Calling the returned function removes just that subscription.

```typescript
const unsubscribe = events.downloadProgress.on(({ percent }) => updateBar(percent));
```

**Event checks.** Subscribe the download window and the dashboard. Send a targeted update and verify that only the download window receives it. Broadcast and verify both receive it once. Reload the dashboard, revoke its permission, or close it. Check that the old subscription gets no further updates, including queued messages. A new page must qualify and subscribe again.

**Request checks.** Start two requests in the same editor and reply in reverse order. Then cancel one request, let another time out, and reload the editor during a third. Each caller should receive exactly one outcome. Ignore all replies that arrive after a call ends.

### Mixing Razor with React, Vue, and Svelte after v1

Support both directions in stages. Start with a Razor page hosting JavaScript components, then support JavaScript pages hosting Razor components.

| Stage | Page owner | Embedded component | Example interaction |
| --- | --- | --- | --- |
| 1 | Razor | A React, Vue, or Svelte chart | C# supplies the data. A click on a chart point sends the order ID back to C#. |
| 2 | React, Vue, or Svelte | A Razor order details panel | The page passes an order ID. The panel loads details through a C# service and tells the page when the order changes. |

**Proposed API.** In a Razor dashboard, a developer could write `<SalesChart Data="@sales" OnSelected="ShowOrder" />` for a chart built in Vue. In a React dashboard, `<OrderDetails orderId={selectedId} />` could display a C# component. The component names and syntax are illustrative.

**Proposed design.** Each embedded component gets its own element. Only its framework updates the contents. Sharpite could generate typed wrappers for explicitly selected components and handle updates, events, and cleanup when a component leaves the page. Use this integration for trusted app code. Keep access for remote sites separate from the internal Razor message channel.

**Proposed check for each stage.** Run the same dashboard with React, Vue, and Svelte in turn. Change the selected order, verify the displayed data changes, then remove and restore the component. One click should still produce exactly one callback, with no callbacks from the removed instance.

**Web UI inside Razor.** [Blazor’s guidance on embedding external UI](https://learn.microsoft.com/en-us/aspnet/core/blazor/javascript-interoperability/call-javascript-from-dotnet?view=aspnetcore-11.0#javascript-libraries-that-render-ui) fits the mounting APIs in [React](https://react.dev/reference/react-dom/client/createRoot), [Vue](https://vuejs.org/guide/essentials/application.html#multiple-application-instances), and [Svelte](https://svelte.dev/docs/svelte/imperative-component-api).

**Razor inside web UI.** .NET 11 has [JavaScript APIs for adding and updating Razor components](https://github.com/dotnet/aspnetcore/blob/v11.0.0/src/Components/Web.JS/src/Rendering/JSRootComponents.ts). The [documented examples](https://learn.microsoft.com/en-us/aspnet/core/blazor/components/js-spa-frameworks?view=aspnetcore-11.0) use other Blazor hosts. Verify mounting, updates, event callbacks, and cleanup with the Hybrid host on each desktop platform.

## Web content and permissions

Loading a website does not grant it access to native services. Developers must explicitly trust a remote site and choose what it can call.

| Content | Access to C# |
| --- | --- |
| Embedded frontend | Can use the bindings the app exposes. |
| External local frontend | Use only the selected app asset folder. Treat its scripts as trusted app code because they can use the exposed bindings. |
| Local development server | Can use bindings during development only. |
| Trusted remote website | Can use only the bindings the developer grants it, provided Sharpite can verify the sender. |
| Other remote websites | No access. |

**Permissions apply per window and origin.** Grants for C# methods, events, and requests require both the designated window and the exact origin (scheme, host, and port). Opening the same website in another window grants it nothing by default. A new page must qualify for access again after navigation.

| Window | Page | Example access |
| --- | --- | --- |
| Editor | `https://app.example` | Read and save documents. |
| Preview | `https://app.example` | Read documents only, through its own grant. |
| Editor after a redirect | `https://help.example` | No native access. |

**Proposed enforcement.** Restrict remote access to the top-level page. Check the source before each native call and the destination before sending any data. Deny access if the engine cannot verify the page. When a document is replaced or its window closes, end its requests and subscriptions. See [WebView2 guidance on checking origins](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/security) and [Tauri’s window permissions](https://v2.tauri.app/security/capabilities/).

## Supported platforms

### Desktop v1

The four architecture targets are settled. The suggested test environments below follow [the .NET 11 support list](https://raw.githubusercontent.com/dotnet/core/main/release-notes/11.0/supported-os.md). Confirm compatibility by running published apps on each target.

| Proposed test environment | Architecture | Webview requirement |
| --- | --- | --- |
| Windows 11 | `win-x64` | Check for the [Evergreen WebView2 Runtime](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/distribution). |
| macOS 15 and later supported releases | `osx-arm64` | Use the system WKWebView on Apple silicon. |
| macOS 15 and later supported Intel releases | `osx-x64` | Use the system WKWebView on Intel Macs. |
| Linux | `linux-x64` | Test WebKitGTK 4.1 on [Ubuntu 24.04 LTS](https://packages.ubuntu.com/en/noble/libs/libwebkit2gtk-4.1-0) and [Debian 13](https://packages.debian.org/trixie/libwebkit2gtk-4.1-0). |

For each target, verify all three frontend workflows and native permissions, and check the optional Native AOT path separately. [Native AOT requires a build environment for each target OS](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/cross-compile).

### Android after v1

**Optional target in the same project.** When Android support ships, developers can enable [`net11.0-android`](https://learn.microsoft.com/en-us/dotnet/standard/frameworks#os-specific-tfms) in their existing app project. Keep Android startup and platform resources in `platforms/Android/`. Desktop builds must work without the Android workload.

**Proposed design.** Keep C# services, generated bindings, events, and permission checks independent of desktop windows, menus, and the tray. An Android host could reuse those parts and the app’s web UI with [Android WebView](https://developer.android.com/develop/ui/views/layout/webapps/webview).

**Lifecycle and permissions.** Android can [recreate an activity](https://developer.android.com/guide/components/activities/activity-lifecycle). Keep app state separate from each view. When the old view goes away, end its requests and evaluate permissions for the new view. Check whether the installed WebView can supply the [sender’s origin and main-frame status](https://developer.android.com/reference/androidx/webkit/WebViewCompat.WebMessageListener).

## Publishing

### Local HTML and assets

**Embedded by default.** Publishing includes the local UI in the application. No separate frontend folder is required. A nearby file cannot override an embedded resource.

**External files on request.** Developers can publish the same UI as a separate folder and replace its contents without recompiling the C# host. For example, changing `styles.css` can update the theme on the next launch. Treat the folder as trusted application code. Changing a C# contract still requires a matching host and client.

**Same URLs in both modes.** A link to `./styles.css` in `frontend/index.html` works unchanged. The webview requests the stylesheet from a private app origin. Sharpite supplies the bytes and the CSS content type. The published app needs no listening HTTP server for local pages.

| Workflow | Development source | Local files to package in either mode |
| --- | --- | --- |
| Plain HTML | Watch the approved files in `frontend/` and reload on save. | HTML, CSS, JS, images, fonts and the generated JS client. |
| Vite | Use the development server and its hot module updates. | The production build output, including generated client code used by the app. |
| Interactive Razor | Render components in .NET and serve their local assets. | The host page, required framework files and static assets. Components compile into the .NET app. |

Remote pages continue to load from their configured URLs under the [remote permission rules](#web-content-and-permissions). Embedding packages the UI with the app. It does not conceal the UI or promise that the entire [native distribution is one file](https://learn.microsoft.com/en-us/dotnet/core/deploying/single-file/overview).

**Precedents.** [Wails v3](https://v3.wails.io/contributing/asset-server/) embeds the production frontend with Go's `go:embed` and serves requests through its asset handler. [Tauri v2](https://v2.tauri.app/reference/config/#frontenddist) embeds files from a local `frontendDist` directory and uses `index.html` as the entry point. Its [app protocol handler](https://docs.rs/tauri/latest/src/tauri/protocol/tauri.rs.html) retrieves the embedded assets. During development Tauri can use a configured [`devUrl` or its built-in server](https://v2.tauri.app/reference/config/#devurl).

See [asset lookup and routing](architecture.md#local-asset-delivery) for the proposed project setting, folder location, platform hooks and missing-file handling.

### Frontend optimization

**JavaScript obfuscation is off by default.** Developers may turn it on for release publishing. Leave normal development, debugging, live reload and the original source files untouched. AOT and JavaScript obfuscation work independently.

**Proposed controls.** Use a separate option for conservative HTML and CSS minification. Minification reduces file size. The webview still constructs an inspectable [document tree](https://developer.mozilla.org/en-US/docs/Web/API/Document_Object_Model). Neither embedding nor obfuscation protects secrets. Keep authorization checks in the host and secrets off the client.

### Native AOT

**Native AOT is off by default.** Developers can opt in to compile the C# host to native code for a specific operating system and CPU. This can make casual inspection of C# harder. Native binaries can still be analyzed, and HTML and JavaScript remain visible. See [.NET Native AOT deployment](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/).

**Proposed approach.** Use the same C# API in both modes. Resolve explicitly registered services through dependency injection. Generate calls to those services and [JSON serialization metadata](https://learn.microsoft.com/en-us/dotnet/standard/serialization/system-text-json/reflection-vs-source-generation) at build time. Test a published native app alongside a regular build, including allowed and denied calls.

**Preview results.** HTML and Vite pass Native AOT smoke tests on Windows and Linux using the native C API. The initial Razor AOT counter failed during Blazor WebView message deserialization. The source preview adds generated JSON metadata and publish checks for Razor and Razor Interop. See [implementation status](../src/content/reference/implementation.md) for the remaining platform checks.

## System backend

**Use direct native adapters.** Sharpite owns the three platform integrations behind one public `System` backend. The fluent API, bindings, permission rules, and window management stay in C#. The adapters supply native windows, local resource loading, navigation events, and information about the sender of each message.

**Why own the adapters?** The [webview/webview binding callback](https://github.com/webview/webview/blob/master/core/include/webview/api.h#L180-L197) omits the sending page and frame. Even with that library, Sharpite would need platform integrations to enforce remote permissions and supply [Blazor’s WebViewManager](https://raw.githubusercontent.com/dotnet/aspnetcore/v11.0.0/src/Components/WebView/WebView/src/WebViewManager.cs) with a reliable source URI.

**Design reference.** [Tauri’s architecture](https://v2.tauri.app/concept/architecture/) separates [Tao’s native windows and event loop](https://docs.rs/tao/latest/tao/) from [Wry’s webview integration](https://docs.rs/wry/latest/wry/struct.WebViewBuilder.html). For Sharpite, the proposed split keeps windows, menus, tray icons, and the app lifetime independent of the selected web engine. The Chromium preview reuses that window model.

**Proposed distribution.** Use [source-generated .NET interop](https://learn.microsoft.com/en-us/dotnet/standard/native-interop/pinvoke-source-generation) for C functions. Ship any required native helper libraries [in NuGet packages by OS and CPU](https://learn.microsoft.com/en-us/nuget/create-packages/native-files-in-net-packages). App developers should be able to use prebuilt adapters without compiling Sharpite’s native code.

| Platform | What the engine exposes | What remains to verify |
| --- | --- | --- |
| Windows | [WebView2 message source](https://learn.microsoft.com/en-us/microsoft-edge/webview2/reference/win32/icorewebview2webmessagereceivedeventargs) identifies the document URI. | Verify top-level messages and navigation with Native AOT enabled. |
| macOS | [WKScriptMessage](https://raw.githubusercontent.com/WebKit/WebKit/main/Source/WebKit/UIProcess/API/Cocoa/WKScriptMessage.h) carries [frame and origin information](https://raw.githubusercontent.com/WebKit/WebKit/main/Source/WebKit/UIProcess/API/Cocoa/WKFrameInfo.h). | Check delivery during redirects and window replacement. |
| Linux | The ordinary [WebKitGTK message signal](https://webkitgtk.org/reference/webkit2gtk/stable/signal.UserContentManager.script-message-received.html) omits the sending frame. A [web process extension](https://webkitgtk.org/reference/webkit2gtk-web-extension/stable/class.Frame.html) can inspect frames. | Prove that the host can reliably associate each call with the correct page. Direct integration alone does not establish this. |

**Linux can ship with remote bindings disabled.** If the adapter cannot distinguish a trusted page from an embedded frame, remote websites can still render. Disable native calls, events, and requests for those remote pages even when the app has configured a grant. Bundled HTML and Razor apps retain their local bindings. Verify that an embedded remote frame cannot use the local page’s access.

**When to enable remote bindings on Linux.** Verify the sender and pass the window, frame, and navigation tests below. [Tauri documents the same limitation](https://v2.tauri.app/security/capabilities/#remote-api-access) on Linux. [Wry’s message handler](https://docs.rs/wry/latest/wry/struct.WebViewBuilder.html#method.with_ipc_handler) uses the main page URL for messages from embedded frames there.

**Proposed first check.** Open the editor and preview from the permissions example. Confirm that only the editor can save. Redirect the editor while a request is pending and verify the new page receives neither the reply nor subsequent events. Repeat with an embedded frame and after reopening a window. Start with Linux because sender verification remains uncertain.

## Open questions

- The [roadmap](roadmap.md) tracks three engineering questions. Can each system webview verify a message sender? What needs to change for Razor to run under Native AOT? Can IDE debuggers attach to the app through the CLI handoff?
- The Razor Interop preview uses explicit Razor exports and typed component adapters. Should component prop declarations also be generated from Razor parameters?
