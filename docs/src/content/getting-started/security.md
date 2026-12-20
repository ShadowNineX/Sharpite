# Security

Treat JavaScript that runs in a local app window as part of your desktop application. It can call the C# functions you export. A script loaded from a third party runs with the same access as the rest of that page.

## What a page can access

| Page | Your C# exports | Built-in desktop APIs |
| --- | --- | --- |
| Local app window | Available to the connected document | Only the capabilities granted to that window |
| Local viewer opened by `desktop.windows.open` | No bridge | None |
| Remote HTTPS page | Only explicitly allowed origin and member pairs on supported backends | None |

A remote page never hosts interactive Razor. The Linux System backend disables the remote bridge entirely. A [local viewer](../desktop/desktop-api.md#managing-local-windows) can share origin and storage with other windows. Use it only for trusted app content.

## Limit calls into C#

Start with `DesktopAccess.None`, the default. Give the local window only the APIs its page uses. This window can open a folder picker and copy the selected path. It cannot read the clipboard through the built-in API.

```csharp
using Sharpite;

using var app = SharpiteApp.CreateBuilder(args)
    .MainWindow(w => w.AllowDesktop(
        DesktopAccess.Dialogs | DesktopAccess.ClipboardWrite))
    .Build();
app.Run();
```

In a Vite app, connect a button with `id="copy-path"` to the picker.

```ts
import { desktop } from '@sharpite/bindings';

document.querySelector('#copy-path')?.addEventListener('click', async () => {
  const path = await desktop.dialogs.pickFolder();
  if (path !== null) await desktop.clipboard.writeText(path);
});
```

The [desktop API reference](../desktop/desktop-api.md#api-reference) lists the grant for each method. Repeated `AllowDesktop` calls add permissions.

Grant `Settings` only to pages you trust with every saved preference. The settings file contains plain JSON. Keep credentials in an appropriate secret store. With `AppActions`, a page can show or hide tasks that C# registered. Treat a task ID like any other launch argument. Check authorization inside the handler before performing a sensitive action.

Use `AllowStore` to grant access to one named store. Read access covers current values and change events. Write access covers edits, saves and reloads. [Named JSON stores](../desktop/desktop-api.md#named-json-stores).

Grant `LogWrite` for frontend messages. `LogRead` requires the app to enable the webview log destination and gives the page access to live entries from the host and other windows. Grant it only to pages trusted with those records. Keep credentials and user content out of the app's logs. [Frontend and host logging](../desktop/desktop-api.md#log-from-the-frontend-and-host).

Grant `UpdaterCheck` to trusted local pages that display releases from the app's configured feed. Grant `UpdaterInstall` only to a page that may stage an update and shut down the app to install it. The host chooses the feed and verifies the signed release before staging. Update IDs expire when the document retires. [Frontend updater](../reference/publishing.md#check-for-updates-from-your-ui).

Grant `AllowHttp` only for destinations the local page needs. Specify an exact origin and path scope where possible, and use `DenyHttp` to exclude routes from a broader grant. Sharpite checks the destination again at every followed redirect. Host-backed requests use host DNS and proxy settings and are outside the webview's CORS checks. [Host-backed HTTP](../desktop/desktop-api.md#send-http-requests-from-the-host).

Native file transfers also require `AllowFileTransfers` for the direction and a readable source or writable destination. The host checks both grants before transferring a file and stages downloads before committing them. [Scoped file transfers](../desktop/desktop-api.md#upload-and-download-files).

Use `AllowOpenerPath` for designated files or app-controlled directories. An `Open` grant lets the page launch the default handler for matching paths. Use a `Reveal` grant to select files without opening them. Treat each grant as authority to ask the desktop to act on those files, and keep the granted directories under the control of the app or user who chose them. [Local file opener](../desktop/desktop-api.md#open-local-files-and-reveal-them-in-the-file-manager).

Use `AddFileRoot` for directories controlled by the app. A local page must have a separate `AllowFileRoot` grant for that root and operation. Restrict destructive operations with the `Delete` bit. The path checks constrain the page's requests. Keep the root and its parent directories under trusted control, since the local filesystem can change between checks and operations. [Scoped filesystem API](../desktop/desktop-api.md#work-with-files-in-a-named-root).

Grant host-backed WebSocket URLs separately with `AllowWebSocket` and `DenyWebSocket`. These connections use the host's network settings and standard TLS validation. The host rejects handshake redirects and releases each connection when its local document retires. [Host-backed WebSockets](../desktop/desktop-api.md#open-websockets-from-the-host).

Grant named executable access with `AllowCommand`. The app controls the executable, validates page-supplied arguments and supplies the environment. The window grant controls which commands the local page can execute, spawn, write to or terminate. Child sessions and their input handles belong to the calling document. [Registered commands](../desktop/desktop-api.md#run-a-registered-command).

`PersistPickedFileSelections()` remembers native picker grants for one named local window. The store is separate from application settings and protected from the generated filesystem API. Restoration rechecks the path and intersects the saved grant with current picker permissions. [Remembered selections](../desktop/desktop-api.md#remember-native-file-selections).

Grant `OsInfo` for local operating system details. A page needs the separate `HostName` grant to read the machine's network name.

Your own exports are a separate route to C#. Registering a dependency in `builder.Services` keeps it internal. Adding `[JsFunction]` or `Expose<T>()` makes a contract available to the bridge. A service that reads a file or launches a process must check the request itself, even when the page has no desktop grants. Validate inputs and the user's authority in C# before doing the work. TypeScript declarations help the editor and cannot enforce these checks at runtime.

## Navigation and remote allowlists

Local windows keep top-level navigation on the app origin. To open a normal website outside your app, validate the destination and use `app.OpenUrlAsync` or the [Browser grant](../desktop/desktop-api.md#api-reference).

Use a separate window definition when you need to display an HTTPS site in the app. Calling `Navigate` alone gives that page no C# access. If the site needs an exported function, grant its exact generated name to an origin you control. This example assumes the app exports `catalog.read`.

```csharp
builder.Window("catalog", w => w
    .Navigate("https://catalog.example.org/items")
    .AllowOrigin("https://catalog.example.org", "catalog.read"));
```

- **Navigation** can continue to other HTTPS origins. `AllowOrigin` controls bridge access. It does not block outgoing requests or redirects.
- **Origins** include the scheme, host and effective port. Omit the route. Every page on the granted origin can use the grant, including pages outside `/items`. A subdomain needs its own entry.
- **Members** are case-sensitive method, event or request names. Pass all permitted names for an origin in one call. A later call for the same origin replaces its list. Use the names in your [generated client](../reference/tooling.md#export-bindings-to-a-directory).
- **Document changes** retire the prior document's calls, streams and subscriptions. Register listeners when each page loads and observe cancellation in long-running C# methods.

Serve the generated client with your remote site if it needs the bindings. The local `/sharpite/bindings.js` asset belongs to the desktop app. Test the page with and without a grant, after redirects and in an ordinary browser without the desktop host.

## Content Security Policy

For local HTML, the Windows and Linux System adapters, bundled Chromium and the Sharpite Vite development plugin set this Content Security Policy (CSP).

```text
frame-src 'none'; child-src 'none'; object-src 'none'; frame-ancestors 'none'
```

This limits framing and embedded content. It leaves script sources and network destinations unspecified. The macOS System adapter does not supply this header. Remote sites set their own response headers.

For a plain HTML app with local scripts and styles and no network calls, put a stricter policy early in `<head>`, before loading assets. Test it with your actual app and browser backends.

```html
<meta http-equiv="Content-Security-Policy"
      content="default-src 'self'; base-uri 'none'; object-src 'none'; frame-src 'none'; connect-src 'none'">
```

This example blocks inline scripts, inline styles and network requests from page scripts. Vite development needs a connection for hot reload. The Razor starter uses a base URL and inline startup code. Adapt the policy for those cases. A meta policy cannot set `frame-ancestors`. See [MDN's CSP guide](https://developer.mozilla.org/en-US/docs/Web/HTTP/Guides/CSP) and [frame-ancestors reference](https://developer.mozilla.org/en-US/docs/Web/HTTP/Reference/Headers/Content-Security-Policy/frame-ancestors).

Use `connect-src 'self'` to let binary bindings use Sharpite's private app origin. Each transfer uses a one-time ticket scoped to the calling document. Sharpite checks the binding grant before it issues an upload ticket. Unused transfers expire after 30 seconds, and replacing the document revokes its tickets. [Returning binary data](../frontend/bindings.md#return-binary-data) · [Sending binary data](../frontend/bindings.md#send-binary-data).

## Before shipping

- Ship trusted assets. Protect [external files](../reference/publishing.md#frontend-assets) against modification. The binding manifest checks compatibility only.
- Keep secrets out of the frontend and distributed binaries. Native AOT and JavaScript obfuscation do not protect credentials.
- Keep the system webview updated. For [bundled Chromium](../desktop/chromium.md#ship-the-app), distribute browser updates with the app and leave the sandbox enabled.
- Review logs for personal data before sharing them. [Report a framework vulnerability privately](https://github.com/ShadowNineX/Sharpite/security/advisories/new) and follow the [security policy](../../../../SECURITY.md).
