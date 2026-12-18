# Security

Treat JavaScript that runs in a local app window as part of your desktop application. It can call the C# functions you export. A script loaded from a third party runs with the same access as the rest of that page.

## What a page can access

| Page | Your C# exports | Built-in desktop APIs |
| --- | --- | --- |
| Local app window | Available to the connected document | Only the flags granted to that window |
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
- **Document changes** retire the prior document's calls and subscriptions. Register listeners when each page loads and observe cancellation in long-running C# methods.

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

## Before shipping

- Ship trusted assets. Protect [external files](../reference/publishing.md#frontend-assets) against modification. The binding manifest checks compatibility only.
- Keep secrets out of the frontend and distributed binaries. Native AOT and JavaScript obfuscation do not protect credentials.
- Keep the system webview updated. For [bundled Chromium](../desktop/chromium.md#ship-the-app), distribute browser updates with the app and leave the sandbox enabled.
- Review logs for personal data before sharing them. [Report a framework vulnerability privately](https://github.com/ShadowNineX/Sharpite/security/advisories/new) and follow the [security policy](../../../../SECURITY.md).
