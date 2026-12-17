# Platform support

Choose the browser and publishing mode that fit your users' desktops.

## What runs today

| Platform | Default system webview | Bundled Chromium |
| --- | --- | --- |
| Windows x64 | WebView2 Evergreen | Supported |
| Linux x64 | GTK 3 and WebKitGTK 4.1 | X11 or XWayland. Requires a working Chromium sandbox. |
| macOS Intel and Apple Silicon | WKWebView. The adapters compile, but interactive behavior is unverified. | Unavailable |

See [desktop requirements](../getting-started/development.md#desktop-requirements) for the runtime dependencies. The [Chromium guide](../desktop/chromium.md) covers browser selection, download size and deployment.

## Choose a frontend

HTML, Vite, React, Vue and Svelte apps support managed publishing and opt-in Native AOT. Interactive Razor and [Razor Interop](../frontend/razor-interop.md) use managed publishing.

## Window behavior

Use the System backend for [transparent windows](../getting-started/development.md#custom-windows) on Windows and Linux. Linux transparency requires a compositor. macOS transparency is unverified. Windows 11 can show Snap Layouts on a custom maximize button. On Linux, your window manager controls snapping, focus and placement.

Linux tray icons require an X11 tray manager. Provide an in-app way to quit if you customize the tray menu. See the [desktop API table](../desktop/desktop-api.md#desktop-integration) for individual controls and permissions.

## Remote content

Remote pages start without access to C#. Grant only specific methods to exact HTTPS origins you control. For example, pair `Navigate("https://example.org/")` with `AllowOrigin("https://example.org", "settings.read")` on a window. The Linux System backend disables the remote bridge. Remote content never gets desktop bindings or a Razor host.

Test redirects and navigation between trusted and untrusted pages before deploying an app that grants remote access. The built-in JavaScript client has no general filesystem or shell access. Expose narrowly scoped C# services for operations your app needs.
