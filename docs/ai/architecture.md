# Sharpite technical design

[Product decisions](plan.md) · [Build order and release checks](roadmap.md)

An app author should be able to start with one .NET 11 project, an ordinary C# service and a page. This design proposes the package names, APIs and internals needed to make that work. The [product plan](plan.md#in-scope) records the agreed behavior.

## One app from startup to a button click

Consider a settings window that reads the user's preferred theme. The plain HTML template supplies the content root and chooses the system webview. The developer only configures what the app needs.

**Proposed `backend/Program.cs`**

```csharp
using Microsoft.Extensions.DependencyInjection;
using Sharpite;

var builder = SharpiteApp.CreateBuilder(args);
builder.Services.AddSingleton<IThemeSettings, SettingsService>();

builder
    .Expose<IThemeSettings>()
    .MainWindow(window => window.Title("Settings").Size(940, 640))
    .UseTray();

using var app = builder.Build();
app.Run();
```

**Proposed `backend/Services/SettingsService.cs`**

```csharp
public interface IThemeSettings
{
    Task<string> GetThemeAsync();
}

public sealed class SettingsService : IThemeSettings
{
    public Task<string> GetThemeAsync() => Task.FromResult("dark");
    public Task ResetAllAsync() => Task.CompletedTask;
}
```

**Plain HTML.** A `<button id="theme">Read theme</button>` and a module script loading `./main.js` are enough. Sharpite serves the generated client at a reserved local path.

```js
import { themeSettings as settings } from "./sharpite/bindings.js";

const button = document.querySelector("#theme");
button.addEventListener("click", async () => {
    button.textContent = await settings.getTheme();
});
```

**Vite.** Change the import to `import { themeSettings as settings } from "@sharpite/bindings"`. The plugin and the editor resolve the same generated declarations. A production build uses the same service contract.

**Interactive Razor.** The Razor template registers `App.razor` as the root component. Its C# event handler resolves the same service directly. A Razor-only app can omit `Expose<IThemeSettings>()` when no JavaScript client needs it.

```razor
@inject IThemeSettings Settings

<button @onclick="ReadTheme">@label</button>

@code {
    private string label = "Read theme";
    private async Task ReadTheme() => label = await Settings.GetThemeAsync();
}
```

**Expected result.** Clicking the button displays `dark`. A call to `resetAll` from JavaScript fails because the app exported only the interface. Hiding the window through the tray preserves the label. Selecting **Open** restores it. [Menu overrides](plan.md#desktop-app-lifetime) can remove either default action or both.

## Architecture and ownership

![Build outputs and runtime path from a webview through the permission check to a .NET service](bridge.svg)

The build generates both ends of a call from one C# contract. At runtime the native adapter supplies information about the sender. The host checks that information before it resolves a service. A generated client is a convenience for callers. It grants no permissions.

### Framework repository

This is the framework's own layout. A consumer still has [one app project](plan.md#app-project-and-development-workflow). Start with folders for related code. Split assemblies or packages only where an optional dependency, build tool or deployment boundary warrants it.

```text
Sharpite/
  Sharpite.slnx
  global.json
  Directory.Build.props
  src/
    Sharpite/                Builder, desktop host, DI, bridge, permissions and interop
    Sharpite.Razor/          Optional interactive component host
    Sharpite.Build/          MSBuild integration
    Sharpite.Generator/      Roslyn contract reader and C#, JS and TS emitters
    Sharpite.Cli/            Development sessions and diagnostics
  rust/
    src/abi.rs               Shared C ABI for the managed host
    src/win32/               WebView2 and Windows interop
    src/macos/               AppKit and WKWebView
    src/linux/               GTK and WebKitGTK
    windows/                 WinUI, updater, MSI actions and test helpers
    chromium/                Optional CEF process on Windows and Linux
  web/
    runtime/                 Transport, subscriptions and request handlers
    vite/                    Vite integration
    obfuscate/               Optional JavaScript transformation
  templates/                 HTML, Vite and Razor variants
  samples/                   Sharpite.Demo, Sharpite.ViteDemo and Sharpite.RazorDemo
  tests/                     xUnit v3 runtime and generator suites
  eng/                       Build, desktop smoke tests and package validation
  docs/
```

| Proposed deliverable | Responsibility and dependencies |
| --- | --- |
| `Sharpite` NuGet | The app reference includes the desktop host, bridge, policy, DI, app build integration and system adapters. Choose native assets by runtime identifier (RID) from [NuGet runtime folders](https://learn.microsoft.com/en-us/nuget/create-packages/native-files-in-net-packages). |
| `Sharpite.Razor` | Add the [WebView component package](https://www.nuget.org/packages/Microsoft.AspNetCore.Components.WebView/) and Hybrid adapter to the Razor template only. |
| `Sharpite.Build` | Ship [MSBuild targets](https://learn.microsoft.com/en-us/nuget/concepts/msbuild-props-and-targets), a versioned generator and the development runner as build tools. Keep these out of the shipped application. |
| `Sharpite.Cli` and `Sharpite.Templates` | Provide the `sharpite` command and `dotnet new sharpite`. Both launch paths select the runner version from the app's package. |
| `@sharpite/vite` | Optional TypeScript plugin for Vite. Bun restores the web development dependencies. The host injects the compiled runtime into permitted documents. |

Pin a tested .NET 11 SDK for framework builds. Keep managed package versions together and record native toolchain versions, licenses and hashes per RID. Resolve tools from the project during development. A published app must start without the SDK or Sharpite CLI.

## Window and engine boundaries

| Owner | Owns | Lifetime ends when |
| --- | --- | --- |
| App host | Root service provider, UI loop, tray, shared services and native application menu | The last window is destroyed or the app explicitly quits. A hidden tray window is still alive. |
| Window | Native window, webview, window ID and controls | The window is destroyed |
| Document | Verified page, navigation generation, bridge session, subscriptions and outstanding calls | The page is replaced, the renderer fails or the window closes |
| Invocation | Validated arguments, request ID, deadline and cancellation | One completion, cancellation or failure wins |

- **Threading.** Enter the native event loop on the required UI thread. Initialize Windows COM appropriately before creating WebView2. Queue UI changes through a dispatcher. Never block a native callback on an asynchronous service or JavaScript response.
- **Services.** Use standard [.NET DI scopes](https://learn.microsoft.com/en-us/dotnet/core/extensions/dependency-injection/service-lifetimes). Share singleton services across windows. Give a document an explicit scope for bridge calls. Tie Razor’s component scope to its page. Do not rely on two independent scopes sharing scoped instances. Cancel work before disposing its scope.
- **Tray.** Hide preserves the document. Destroy invalidates it. An explicit quit bypasses close-to-tray, stops new calls, ends pending work, detaches callbacks and disposes resources once. Define the tray menu in managed code and rebuild it from that exact definition after a native restart.
- **Backend.** Keep app menus, dialogs, notifications and tray operations on a desktop host interface. A separate webview interface handles navigation, content, messaging and rendering. Choose `System` by default. The [Chromium backend](../src/content/desktop/chromium.md) uses the same native shell and routes browser operations to a sandboxed CEF helper. The [Razor Interop adapters](../src/content/frontend/razor-interop.md) run on either engine.
- **Native boundary.** Start with small OS-specific helpers exporting a versioned C interface. Use [source-generated interop](https://learn.microsoft.com/en-us/dotnet/standard/native-interop/best-practices), explicit ownership of buffers and handles, and defined callback lifetimes. Reject an incompatible helper before opening a window. Verify each platform can unregister callbacks before disposal.

## Binding generation

Use one build-time description of the public methods, events, requests and serializable types. The build tool and application have different jobs. The tool describes what the app could expose. Runtime registration and permissions determine what the active document may use.

1. **Read contracts.** After resolving references, use Roslyn symbols for explicit `Expose<T>()` calls, `[JsFunction]` methods, events and requests. Resolve aliases and interface inheritance. Use the project's references, defines and nullable context. Require a statically identifiable contract and constant public names. Diagnose unsupported dynamic registrations at their source.
2. **Choose exports.** Honor optional rename and exclusion attributes, including exclusions on exposed classes. Exclude object members and unrelated implementation methods. Require DI for instance services. A static marked method needs no service registration. An inactive conditional registration must remain unavailable even when its client was generated.
3. **Normalize names and types.** For example, `IThemeSettings.GetThemeAsync` maps to `themeSettings.getTheme`. Strip a conventional interface prefix and the asynchronous suffix, then apply camel case. Preserve explicit names. Reject two members that map to the same public name and identify both source locations.
4. **Emit before compilation.** Write dispatcher source, [JSON context inputs](https://learn.microsoft.com/en-us/dotnet/standard/serialization/system-text-json/source-generation), a versioned contract, JavaScript and TypeScript declarations under an intermediate folder unique to the project, target and configuration. Feed the C# sources to compilation so the JSON generator sees them. Keep the metadata used for generation out of public web assets.
5. **Deliver the client.** Mount the generated JavaScript at `/sharpite/bindings.js` for plain HTML. The Vite plugin resolves `@sharpite/bindings` through a [virtual module](https://vite.dev/guide/api-plugin) and the template maps the same name to generated declarations for TypeScript. Validate IDE completion with a clean checkout. Reserve the generated path and report collisions.
6. **Keep outputs in sync.** Track source membership, references, settings and tool versions as [incremental build inputs](https://learn.microsoft.com/en-us/visualstudio/msbuild/incremental-builds?view=visualstudio). Rewrite only changed outputs, remove stale exports after a deletion, and refresh clients after a successful build. Detect contract version mismatches before dispatch. Do not run frontend tools during IDE project evaluation.

### Proposed data contract

| C# input or result | JavaScript and TypeScript representation |
| --- | --- |
| `string`, `bool`, small integers, finite floating point | `string`, `boolean`, `number`. Reject out-of-range values. |
| `long`, `ulong`, `decimal` | Decimal strings to preserve precision. Generate a documented type alias. |
| `Guid`, `DateTimeOffset`, named enum | Canonical string, ISO timestamp with offset, string union respectively |
| Record or DTO, nullable field, array, string-keyed dictionary | Named object, explicit `null`, array, string-keyed object |
| `T`, `Task<T>`, `ValueTask<T>` | `Promise<T>` on the frontend. A method without a result returns `Promise<void>`. |
| `CancellationToken` | Host-supplied cancellation. Keep it out of the public JSON payload. |

Reject unbound generics, ambiguous overloads, by-reference arguments and unsupported object graphs with a fix at the declaration. Test missing values separately from explicit nulls. Round-trip boundary values through both generated clients and the published native host.

## Calls and permissions

**A settings read.** A page requests `themeSettings.getTheme`. The host uses the native adapter's window, document and frame evidence to evaluate the request. The generated dispatcher resolves `IThemeSettings` and calls `GetThemeAsync`. Before replying, the host rechecks the target document and permission. A replacement page cannot inherit a reply.

| Message | Route and completion |
| --- | --- |
| JavaScript to C# call | Validate the member and payload. Complete the matching promise once with a result or a sanitized error. |
| C# to frontend request | Target one window and one registered handler. Return a result or a distinct missing-handler, timeout, cancellation or navigation failure. |
| Targeted event | Deliver only to authorized subscribers of the named event in that window. |
| Explicit broadcast | Recheck every recipient independently at delivery time. A denied recipient cannot block allowed ones. |
| Unsubscribe, cancellation or document teardown | Retire the matching registrations or requests. Ignore late replies and tolerate repeated cleanup. |

Use a version, message kind, correlation ID, contract member and typed payload. Bind each outstanding ID to the host's document generation and direction. Keep trusted origin, frame and window identity outside page-controlled JSON. Bound message size, queue length and outstanding requests. Return stable error codes and a safe message. Keep internal exceptions and local paths in host diagnostics.

### Content sources

- **Local.** Serve a manifest of permitted embedded or external files from a private app origin. Normalize requested paths, reject traversal and keep pages away from source files and build settings. Limit navigation and embedded content in privileged views. Treat scripts loaded into a trusted document as part of that document.
- **Remote.** Require the [window and exact origin](plan.md#web-content-and-permissions) plus an explicit grant for each kind of action. The host must verify the top-level sender and the current destination. Deny when uncertain. Open new windows without inherited grants. Revoke the old session on navigation and check again before delivering queued messages.
- **Linux.** Prove the sender belongs to the top-level document. If the adapter cannot, allow remote display only. For local content, restrict untrusted frames and navigation or isolate the bridge until the same test passes. An embedded remote page reaching a local binding blocks release.
- **Razor.** Keep the Hybrid transport restricted to the local host page. Do not expose it through the public service registry. Route assets and messages through a custom [WebViewManager](https://raw.githubusercontent.com/dotnet/aspnetcore/v11.0.0/src/Components/WebView/WebView/src/WebViewManager.cs) and dispatcher. Test component styles, framework scripts, navigation, JS interop and disposal.
- **Development.** Only trust a session-owned loopback server while its process and session remain valid. Bind a specific address and port, require a private startup handshake, reject a preoccupied port and revoke access on server exit. Check the [Vite server settings](https://vite.dev/config/server-options) for strict port, hosts and HMR. Publish no development grants.

## Local asset delivery

**Publish setting.** Embed local assets by default. To put the same files in a separate folder, set the asset mode in the app project. The proposed property accepts `Embedded` and `External`. Omit it for the default. Reject unknown values at build time.

```xml
<PropertyGroup>
  <SharpiteAssetMode>External</SharpiteAssetMode>
</PropertyGroup>
```

| Mode | Published output | What happens when the UI changes |
| --- | --- | --- |
| `Embedded` | UI resources inside the application | Republish the app. Ignore loose files next to it. |
| `External` | A separate `frontend/` directory in the publish output, with a matching asset manifest | Replace the approved files or deploy a compatible output folder and manifest together. Load the new version on the next launch. |

Use the same logical paths and in-process webview handler for either source. Choose the source at publish time, independently of development mode, JavaScript obfuscation and Native AOT. Keep filenames relative to the app origin so each adapter can choose its own scheme.

| Webview request | Lookup in a published HTML app |
| --- | --- |
| `/` | Serve `index.html` as HTML. |
| `/settings.html` | Serve that page directly. Multiple HTML files are valid. |
| `/styles.css?v=2` | Look up `styles.css` and return CSS. Keep the query out of the resource key. |
| `/sharpite/bindings.js` | Serve the generated JavaScript module from the reserved path. |
| `/orders/42` | For a client-side router, use the configured host page on an unmatched document navigation. Otherwise report a missing page. |
| `/assets/missing.js` | Return a missing-resource response. Never send the HTML shell as a script. |

**Build.** Resolve approved files, normalize URL paths and fail on duplicate or reserved keys. For Vite, complete binding generation and the production frontend build first. For Razor, gather the host page, framework resources, scoped styles and referenced static assets. Keep source maps, package metadata, secrets, project files and dependency trees out of the public manifest.

**Embedded storage.** Prototype [MSBuild embedded resources with explicit logical names](https://learn.microsoft.com/en-us/dotnet/core/resources/manifest-file-names#logicalname-metadata) and a generated path index. Set names before resource compilation. Avoid making a frontend build depend on an already published app. If Razor assets arrive late, test a separate resource assembly or an equivalent build stage. Include only required output and check for duplicate loose files. Verify [manifest resource streams](https://learn.microsoft.com/en-us/dotnet/api/system.reflection.assembly.getmanifestresourcestream?view=net-11.0) in both regular and Native AOT builds.

**External storage.** For a folder publish, resolve `frontend/` from the [installed app base directory](https://learn.microsoft.com/en-us/dotnet/api/system.appcontext.basedirectory?view=net-11.0), independently of the working directory. Publish only the selected output files. Keep the index private to the host. A replacement Vite build with new hashed filenames must supply its updated index. A change to a Razor component still requires recompiling the component.

**Trust and failure rules.** A script in the external folder runs with the local page's native access. Deploy the folder with the same write restrictions as the host executable. Keep user downloads and other untrusted content elsewhere. Verify the manifest version, contract compatibility and entry point before activating the bridge. Reject paths and links that escape the approved folder. If required files are missing, report the path and recovery step without switching to another directory, a remote site or an embedded copy.

**Runtime.** Match only the reserved app origin. Resolve exact keys first, then directory indexes and the configured client-side navigation fallback. Reject malformed or escaping paths, including links outside the development root. Return the resource stream, MIME type and appropriate status. Support cancellable reads and test range requests for media. A missing local asset must never fall through to the network.

| Adapter | Proposed implementation |
| --- | --- |
| Windows | Intercept the reserved host using [WebView2 WebResourceRequested](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/working-with-local-content#loading-local-content-by-handling-the-webresourcerequested-event). Respond from a stream. |
| macOS | Register a private scheme through [WKURLSchemeHandler](https://developer.apple.com/documentation/webkit/wkurlschemehandler). Handle cancellation when the page changes. |
| Linux | Register a private scheme using [WebKitGTK's URI scheme API](https://webkitgtk.org/reference/webkit2gtk/stable/method.WebContext.register_uri_scheme.html). Check origin and module loading behavior on both distributions. |

Verify ES modules, relative URLs, fetch, fonts, storage, navigation and permissions on each engine. A private scheme alone establishes no sender identity. Keep remote websites outside this lookup path.

## Release transforms

**Proposed project settings.** Omitting both settings leaves Sharpite's transforms disabled. These options apply only to a Release publish. A Vite project keeps its own normal [production minification settings](https://vite.dev/config/build-options#build-minify).

```xml
<PropertyGroup Condition="'$(Configuration)' == 'Release'">
  <SharpiteObfuscateJavaScript>true</SharpiteObfuscateJavaScript>
  <SharpiteMinifyHtmlCss>true</SharpiteMinifyHtmlCss>
</PropertyGroup>
```

- **Plain HTML.** Transform staged copies of application scripts before indexing the resources. Keep the standard template independent of Node.js. Evaluate an optional build package with a compatible JavaScript parser and a redistributable license. Fail clearly if an explicitly requested transform is unavailable.
- **Vite.** Apply the optional transform to app code through the plugin before [bundle hashes and references are finalized](https://rollupjs.org/plugin-development/#renderchunk). Verify the selected [Vite bundler hook](https://rolldown.rs/reference/Interface.Plugin#renderchunk) with lazy imports and asset manifests. Avoid a second transformation over the final output.
- **Razor.** Restrict changes to app-owned static scripts. Preserve the Hybrid host, its framework scripts, generated bridge names, serialized keys, imported symbols and callback names. Do not transform remote code.
- **Output.** Keep notices, significant HTML whitespace, selectors and module paths intact. Exclude public inline and external [source maps](https://developer.chrome.com/docs/devtools/javascript/source-maps) for transformed builds. Do not weaken the app's [script policy](https://developer.mozilla.org/en-US/docs/Web/HTTP/Reference/Headers/Content-Security-Policy/script-src) to accommodate a transform. Compare byte size, startup and diagnostics before selecting a tool.

## Development and publishing

**One runner.** `dotnet run` forwards the app path, configuration, arguments and completed build to the versioned runner through the [.NET 11 launch hook](plan.md#development-mode). `sharpite dev` resolves that runner and builds first. Both use a child launch that bypasses forwarding. A C# restart must preserve a single watcher and, where needed, a single Vite server. A project with only the NuGet reference should support `dotnet run` without a global tool.

| Workflow | During development | During publish |
| --- | --- | --- |
| HTML | Watch the approved frontend files. Reload the page after a save. | Package the approved assets and generated binding client. |
| Vite | Launch the project's Vite server. Reload the affected module or page when the contract changes. | Generate bindings first, run the production frontend build, stage its output and exclude development files. |
| Razor | Try .NET Hot Reload for supported edits. Restart cleanly for other edits. | Compile components, include the host page and static assets, and verify offline startup. |

Use a single frontend choice in the app project. Let templates supply the corresponding build inputs. Exclude dependency trees and generated outputs from C# source globs and reload watches. Treat a missing entry point, missing native prerequisite or failed frontend build as an actionable diagnostic. Test paths with spaces, argument forwarding, cancellation, child failure and debugger attachment to the app process.

**Native AOT.** Leave `PublishAot` disabled by default. Qualify the opted-in build against the same examples and permission tests as the regular build. [Microsoft's Native AOT compatibility table](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/native-aot?view=aspnetcore-11.0) gives no guarantee for this custom Hybrid host. Track each frontend and RID separately in the [release matrix](roadmap.md#release-matrix).
