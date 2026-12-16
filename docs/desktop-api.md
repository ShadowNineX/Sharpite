# Desktop APIs

[Developer guide](development.md) · [Window styling](development.md#custom-windows) · [Review notes](desktop-review.md)

Sharpite exposes desktop features in C# through `SharpiteApp` and `Window`. A local HTML, Vite or Razor document can also use a generated `desktop` client. The client always targets the window that made the call.

## Give a page the capabilities it needs

```csharp
using Sharpite;

using var app = SharpiteApp.CreateBuilder(args)
    .MainWindow(w => w.Title("Editor")
        .Size(1000, 720).MinSize(560, 400).Center()
        .AllowDesktop(DesktopAccess.Window | DesktopAccess.Dialogs
            | DesktopAccess.ClipboardWrite))
    .Build();

app.WindowReady += window => Console.WriteLine($"Ready: {window.Name}");
app.Run();
```

```js
import { desktop } from "/sharpite/bindings.js";

const { window: editor, dialogs, clipboard } = desktop;
const unsubscribe = editor.onChanged(state => {
  document.querySelector("#dimensions").textContent = state.width + " × " + state.height;
});

document.querySelector("#choose").onclick = async () => {
  const path = await dialogs.pickFolder();
  if (path === null) return;
  await editor.setTitle("Editor · " + path);
  await clipboard.writeText(path);
};

// Call unsubscribe() when the component unmounts.
```

For Vite, import from `@sharpite/bindings`. Use `sharpite bindings` to refresh the declarations. If your app already exports `desktop`, the built-in client uses `sharpiteDesktop` with trailing underscores as needed to avoid another conflict. The generated declaration in `obj/Sharpite/types/bindings.d.ts` shows the actual export.

Each window starts with `DesktopAccess.None`. Calls to `AllowDesktop` accumulate flags. Ungranted operations reject with `forbidden`. An ungranted state subscription receives no events. Remote documents cannot acquire these APIs, even through `AllowOrigin`. A C# service that you export separately has its own permission boundary. Review what that service does before granting access to it.

## API reference

All JS methods below return promises except `onChanged`, which returns an unsubscribe function. The table omits the `desktop.` prefix. C# methods that change the window dispatch to the UI thread. Await `GetStateAsync()` to read a fresh snapshot. The OS may finish a requested transition later.

| Grant | JavaScript and TypeScript | C# |
| --- | --- | --- |
| `Window` | `window.getState()`, `window.onChanged(callback)` | `window.GetStateAsync()`, `window.StateChanged` |
| `Window` | `window.setTitle(title)`, `window.setSize(width, height)`, `window.setPosition(x, y)` | `SetTitle`, `SetSize`, `SetPosition` |
| `Window` | `window.setMinSize(width, height)`, `window.setMaxSize(width, height)` | `SetMinSize`, `SetMaxSize`. Pass `0, 0` to remove a runtime limit. |
| `Window` | `window.center()`, `window.focus()`, `window.show()`, `window.hide()`, `window.close()` | `Center`, `Focus`, `Show`, `Hide`, `Close` |
| `Window` | `window.minimize()`, `window.maximize()`, `window.restore()`, `window.toggleMaximize()` | `Minimize`, `Maximize`, `Restore`, `ToggleMaximize` |
| `Window` | `window.setAlwaysOnTop(enabled)`, `window.setResizable(enabled)` | `SetAlwaysOnTop`, `SetResizable` |
| `Window` | `window.setFullscreen(enabled)`, `window.toggleFullscreen()` | `SetFullscreen`, `ToggleFullscreen` |
| `WebView` | `webView.setZoom(percent)`, `webView.zoomIn()`, `webView.zoomOut()`, `webView.resetZoom()` | `SetZoom`, `ZoomIn`, `ZoomOut`, `ResetZoom`. Use 25–500 percent. |
| `WebView` | `webView.goBack()`, `webView.goForward()`, `webView.reload()`, `webView.print()` | `GoBack`, `GoForward`, `Reload`, `Print` |
| `Dialogs` | `dialogs.alert(title, message)`, `dialogs.confirm(title, message)` | `Alert`, `ConfirmAsync`. Cancel returns false. |
| `Dialogs` | `dialogs.pickFile()`, `dialogs.pickFiles()`, `dialogs.pickFolder()` | `PickFileAsync`, `PickFilesAsync`, `PickFolderAsync`. Cancel returns null for a single path or an empty array for multiple paths. |
| `Dialogs` | `dialogs.saveFile(suggestedName)` | `SaveFileAsync` returns a destination or null. Pass a filename without a directory. Saving the contents is up to the app. |
| `ClipboardRead` | `clipboard.readText()` | `app.ReadClipboardTextAsync()` returns text or null. |
| `ClipboardWrite` | `clipboard.writeText(text)`, `clipboard.clear()` | `app.WriteClipboardTextAsync(text)`, `app.ClearClipboardAsync()` |
| `Browser` | `browser.openUrl(url)` | `app.OpenUrlAsync(url)` accepts absolute HTTP or HTTPS addresses without credentials. |
| `Notifications` | `notifications.show(title, message)` | `app.Notify(title, message)` or `await app.NotifyAsync(title, message)`. Windows requires an active tray icon. |
| `Displays` | `screen.getDisplays()` | `window.GetDisplaysAsync()` lists bounds, work area, scale and current and primary display markers. |
| `AppInfo` | `app.getInfo()` | `app.Info` includes entry assembly name and version, platform, process architecture and .NET version. |
| `Paths` | `paths.get()` | `app.Paths` returns home, desktop, documents, pictures, application data, local application data and temporary directories. Unconfigured folders can be null. |

### Notification feedback

`NotifyAsync` returns `NotificationResult.Submitted` when the host hands the request to the desktop, or `Unavailable` if it cannot submit it. The JavaScript promise rejects when submission is unavailable. On Windows, `BannerMayBeHidden` means the shell accepted the request while [reporting a state that can suppress banners](https://learn.microsoft.com/en-us/windows/win32/api/shellapi/ne-shellapi-query_user_notification_state), such as a full-screen application. Check Notification Center with **Win + N**. Only the OS decides whether to display a banner.

## Window lifetime

Configure initial placement with `Position(x, y)` or `Center()`. The last call wins. Other initial options include `MinSize`, `MaxSize`, `AlwaysOnTop`, `Resizable`, `Fullscreen`, `Borderless` and `TransparentBackground`. A window that can hide itself needs a way to show itself again, such as a tray menu.

C# owns application lifetime. Use `app.Windows` for a snapshot of open windows, `app.OpenWindowAsync` from a worker thread and `app.OpenWindow` on the UI thread. The window can still be loading when the method returns. Register `app.WindowReady` before opening a window. A close handler can veto the request synchronously.

```csharp
var editor = await app.OpenWindowAsync("editor", w => w.Title("Notes").Size(860, 600));
editor.Closing += (_, e) => e.Cancel = hasUnsavedChanges;
editor.Closed += () => Console.WriteLine("Editor closed");
```

A canceled close also prevents hiding to the tray. Explicit app shutdown and fatal loads bypass the veto. A `Closed` handler can synchronously open a replacement window before the host checks whether to quit. State callbacks are coalesced, so read the initial state separately. Reloading, navigating and closing can retire the calling document before a promise resolves.

## Platform details

- Sizes are logical pixels. Desktop positions and display rectangles use physical pixels on Windows and desktop points on Linux and macOS. Match display rectangles to positions in the same coordinate system. Wayland can restrict placement, centering and focus. Some window managers ignore requests to stay on top.
- The HTML [demo](../samples/Sharpite.Demo/frontend/main.js) uses the generated client for zoom, fullscreen and picking a folder. Run `dotnet run --project samples/Sharpite.Demo -- --borderless --transparent --no-tray` to try it.
- Native pickers and print dialogs can stay open longer than the ordinary 30-second bridge deadline. Private app data is never needed for the hosted clipboard test. The dedicated `--test-clipboard` smoke flag replaces and clears the clipboard and is intended only for disposable desktops.
- The Windows and Linux adapters have live smoke checks. AppKit and WKWebView changes still need a macOS build and interaction tests. Keep the managed package and native adapter from the same build.

## Comparison and remaining gaps

The shared window controls follow the operations available in [Electron BrowserWindow](https://www.electronjs.org/docs/latest/api/browser-window), [Wails Window](https://v3.wails.io/reference/window/) and [Tauri Window](https://v2.tauri.app/reference/javascript/api/namespacewindow/). The comparison also covered [Electron displays](https://www.electronjs.org/docs/latest/api/screen), [Wails dialogs](https://v3.wails.io/reference/dialogs/), [Tauri clipboard](https://v2.tauri.app/plugin/clipboard/), [Tauri dialogs](https://v2.tauri.app/plugin/dialog/), [Tauri paths](https://v2.tauri.app/reference/javascript/api/namespacepath/) and [Tauri opener](https://v2.tauri.app/plugin/opener/).

This preview covers common desktop operations. Further work includes global shortcuts, file drops and deep links, single-instance activation, custom protocol registration, native theme events, advanced menus, notification actions, more dialog options, updater support and browser session management. The C# host can implement application-specific file and process operations using .NET and expose narrowly scoped services. The built-in JS client provides no general filesystem or shell execution capability.
