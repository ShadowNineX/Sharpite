# Platform support

Sharpite is in **development preview**. The Windows and Linux test suites exercise all seven starters and both browser backends. API and packaging changes are still possible. Check the [release notes](https://github.com/ShadowNineX/Sharpite/releases) before upgrading.

## What runs today

| Platform | Default system webview | Bundled Chromium |
| --- | --- | --- |
| Windows x64 | WebView2 Evergreen | Supported |
| Windows x86 | 32-bit managed apps with WebView2. Test on x64 Windows with WOW64 using [the x86 workflow](publishing.md#publish-a-32-bit-windows-app). | Unavailable |
| Windows ARM64 | WebView2 Evergreen. Native ARM64 CI covers source builds, Native AOT and MSIX packaging. | Unavailable |
| Linux x64 | GTK 3 and WebKitGTK 4.1 on Wayland or X11 | [Native Wayland](../desktop/chromium.md#native-wayland) or X11. Requires a working Chromium sandbox. |
| Linux ARM64 | GTK 3 and WebKitGTK 4.1. Ubuntu CI exercises X11, Wayland, Native AOT, installed NuGet packages, Debian, RPM and extracted AppImages. | Unavailable |
| macOS Intel and Apple Silicon | WKWebView. macOS 15 CI exercises installed NuGet packages, app bundles, activation and mounted disk images. | Unavailable |

See [desktop requirements](../getting-started/development.md#desktop-requirements) for the runtime dependencies. The [Chromium guide](../desktop/chromium.md) covers browser selection, download size and deployment.

## Windows account single sign-on

WebView2 starts with Windows account single sign-on disabled. If every window in your app can be trusted with account-backed browsing, opt in before `Build()`.

```csharp
var builder = SharpiteApp.CreateBuilder(args);
if (OperatingSystem.IsWindows())
    builder.UseWebView2SingleSignOn();
using var app = builder.Build();
app.Run();
```

This setting applies to **all windows**, including remote viewers, with either Evergreen or a [Fixed Version runtime](publishing.md). WebView2 can use the primary Windows account for eligible Microsoft Entra ID and Microsoft account sites. System policy, account availability and site configuration still apply. The setting grants no Sharpite bridge permissions. See [Microsoft's WebView2 environment options](https://learn.microsoft.com/en-us/microsoft-edge/webview2/reference/win32/icorewebview2environmentoptions#put_allowsinglesignonusingosprimaryaccount).

Sharpite uses separate browser data directories for account-enabled profiles. Calling `UseWebView2SingleSignOn(false)` before building restores the usual profile selection. Neither mode deletes stored browser data. Avoid overriding `WEBVIEW2_USER_DATA_FOLDER` with a shared directory across modes. Selecting this option with bundled Chromium or on another OS causes `Build()` to fail.

## Choose a frontend

All frontends support managed publishing. HTML, Vite, React, Vue and Svelte also support opt-in Native AOT. For interactive Razor and [Razor Interop](../frontend/razor-interop.md), [Native AOT is in preview](publishing.md#interactive-razor-preview) with the System backend on Windows and Linux x64 starting in 0.1.6.

## Window behavior

Use the System backend for [transparent windows](../getting-started/development.md#custom-windows) on Windows and Linux. Linux transparency requires a compositor. macOS transparency is unverified. Windows 11 can show Snap Layouts on a custom maximize button. On Linux, your window manager controls snapping, focus and placement.

Linux tray icons use an XEmbed tray manager on X11 or a StatusNotifierItem host on Wayland. Provide an in-app way to quit if you customize the tray menu. See the [desktop API table](../desktop/desktop-api.md#desktop-integration) for individual controls and permissions.

## Add asset middleware

Use `UseAssetMiddleware` on the builder to wrap the app's local asset handler. Middleware can serve a generated resource, rewrite a request to a packaged file, or add headers to the response from the next handler. The first registered middleware runs first and receives the final response on the way back.

```csharp
using System.Net;

builder.UseAssetMiddleware(next => async (window, request, token) =>
{
    if (request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath == "/app-status")
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("Ready")
        };

    var response = await next(window, request, token);
    response.Headers.Add("X-App-Window", window.Name);
    return response;
});
```

In the page, `fetch('/app-status')` reads the generated resource from the app origin. Middleware runs on background threads and receives a cancellation token. Pass it to asynchronous work. Dispose any response you replace. Sharpite disposes the returned response and the request after processing them.

Middleware runs in trusted local windows for packaged assets, source-directory development and Vite development. With middleware enabled, Vite pages keep the app origin so relative requests go through the same handlers as packaged apps. Sharpite forwards requests that reach the fallback to the launcher's loopback Vite server and rewrites redirects back to the app origin when they target that server. On WebKitGTK, `fetch()` receives the redirect status and `Location` for a custom-scheme response. Follow that URL explicitly if needed.

Vite's hot-reload socket connects directly to the loopback server. If your Vite Content Security Policy uses `connect-src`, allow that loopback socket. In bundled Chromium, these Vite windows use an in-memory browser profile with loopback permission for the local app origin. Vite continues serving display-only windows directly.

Sharpite handles its framework resources and scoped file URLs through their existing routes. Middleware buffers request bodies up to 16 MiB. The webview supplies the available request headers and body. Closing the window cancels pending middleware work. Chromium also propagates canceled resource requests from the page.

Return `StreamContent` or custom `HttpContent` to produce the response incrementally. On Chromium and WebKit, the webview can start reading while the producer is still running. On WebView2, Sharpite stages generated bodies in a temporary file before returning the resource response. The file is deleted when the response stream closes. The same content types support a declared length or an unknown length, and `HEAD` reports available metadata without running the body producer. [WebView2 resource responses](https://learn.microsoft.com/en-us/microsoft-edge/webview2/reference/win32/icorewebview2webresourceresponse).

## Register a resource scheme

Use `RegisterResourceScheme` to serve files or generated content from a named origin inside the webview. A handler receives the originating window, an `HttpRequestMessage`, and a cancellation token. It returns an `HttpResponseMessage` that Sharpite reads and disposes.

```csharp
using System.Net;

builder.RegisterResourceScheme("reports", async (window, request, token) =>
{
    if (request.RequestUri?.AbsolutePath != "/summary")
        return new HttpResponseMessage(HttpStatusCode.NotFound);

    var report = await LoadReportAsync(token);
    return new HttpResponseMessage(HttpStatusCode.OK)
    {
        Content = new StringContent(report)
    };
});

using var app = builder.Build();
var summaryUrl = new Uri(app.GetResourceOrigin("reports"), "summary");
```

Return the URL from a [generated binding](../frontend/bindings.md) and pass it to the browser's `fetch()` or a resource element. Use `GetResourceOrigin` for the backend's address. WebView2 and Chromium use `https://reports.sharpite-resource.localhost/`. System WebKit uses `sharpite-res-reports://localhost/`. Requests stay inside the webview and work from packaged pages and local Vite development pages. If the frontend supplies a Content Security Policy, allow the resource origin in the directives that use it, such as `connect-src` or `img-src`.

Use `window.NavigateResource("reports", "/dashboard")` to load a trusted app window from the scheme. Its handler supplies the HTML and the page can use its generated bindings and configured capabilities. Subresource requests can stay on that scheme or use another registered origin.

Sharpite answers CORS preflights for the owning local page and rejects requests that report another origin. Remote and display-only windows have no access to the handlers. Named schemes use the same request body limit and response streaming behavior as asset middleware.

## Remote content

Remote pages start without access to C#. Grant only specific methods to exact HTTPS origins you control. For example, pair `Navigate("https://example.org/")` with `AllowOrigin("https://example.org", "settings.read")` on a window. The Linux System backend disables the remote bridge. Remote content never gets desktop bindings or a Razor host.

Test redirects and navigation between trusted and untrusted pages before deploying an app that grants remote access. The built-in JavaScript client has no general filesystem or shell access. Review the [security guide](../getting-started/security.md) for Content Security Policy, desktop permissions and bridge allowlists.
