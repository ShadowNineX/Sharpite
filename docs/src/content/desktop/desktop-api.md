# Desktop APIs

[Multiple windows](#multiple-windows) · [File pickers](#file-pickers) · [Security and permissions](../getting-started/security.md) · [Window styling](../getting-started/development.md#custom-windows)

Sharpite exposes desktop features in C# through `SharpiteApp` and `Window`. A local HTML, Vite or Razor document can also use a generated `desktop` client. Calls use the permissions of the window that made the request. Window controls target that window. The separate `WindowManagement` and `AppLifecycle` grants let a page manage other windows or the entire app.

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

## Native title bar colors

Framed windows follow the system app theme by default. To give one window a fixed appearance, choose `TitleBarTheme.Light` or `TitleBarTheme.Dark` when you create it.

```csharp
builder.MainWindow(w => w.Title("Editor")
    .TitleBarTheme(TitleBarTheme.Dark)
    .AllowDesktop(DesktopAccess.Window));
```

Use `await app.MainWindow.SetTitleBarThemeAsync(TitleBarTheme.System)` to follow the desktop again. A local page with the `Window` grant can make the same change.

```ts
await desktop.window.setTitleBarTheme('system'); // 'system' | 'light' | 'dark'
```

This setting leaves `desktop.theme.get()` reporting the desktop preference. Style a custom borderless title bar in CSS. Windows honors high contrast, macOS applies the appearance to the native window, and X11 window managers can choose whether to honor the decoration hint. Native Wayland uses the desktop's decorations. A desktop that cannot apply a runtime override can reject the request.

## API reference

Event subscriptions such as `onChanged` and `onDropped` return unsubscribe functions. Other JS methods return promises. The table omits the `desktop.` prefix. C# methods that change the window dispatch to the UI thread. Await `GetStateAsync()` to read a fresh snapshot. The OS may finish a requested transition later.

| Grant | JavaScript and TypeScript | C# |
| --- | --- | --- |
| `Window` | `window.getState()`, `window.onChanged(callback)` | `window.GetStateAsync()`, `window.StateChanged` |
| `Window` | `window.setTitle(title)`, `window.setSize(width, height)`, `window.setPosition(x, y)` | `SetTitle`, `SetSize`, `SetPosition` |
| `Window` | `window.setTitleBarTheme(theme)` | `window.SetTitleBarThemeAsync(TitleBarTheme.System)` |
| `Window` | `window.setMinSize(width, height)`, `window.setMaxSize(width, height)` | `SetMinSize`, `SetMaxSize`. Pass `0, 0` to remove a runtime limit. |
| `Window` | `window.center()`, `window.focus()`, `window.show()`, `window.hide()`, `window.close()` | `Center`, `Focus`, `Show`, `Hide`, `Close` |
| `Window` | `window.minimize()`, `window.maximize()`, `window.restore()`, `window.toggleMaximize()` | `Minimize`, `Maximize`, `Restore`, `ToggleMaximize` |
| `Window` | `window.setAlwaysOnTop(enabled)`, `window.setResizable(enabled)` | `SetAlwaysOnTop`, `SetResizable` |
| `Window` | `window.setFullscreen(enabled)`, `window.toggleFullscreen()` | `SetFullscreen`, `ToggleFullscreen` |
| `WebView` | `webView.setZoom(percent)`, `webView.zoomIn()`, `webView.zoomOut()`, `webView.resetZoom()` | `SetZoom`, `ZoomIn`, `ZoomOut`, `ResetZoom`. Use 25–500 percent. |
| `WebView` | `webView.goBack()`, `webView.goForward()`, `webView.reload()`, `webView.print()` | `GoBack`, `GoForward`, `Reload`, `Print` |
| `Dialogs` | `dialogs.alert(title, message)`, `dialogs.confirm(title, message)` | `Alert`, `ConfirmAsync`. Cancel returns false. |
| `Dialogs` | `dialogs.pickFile(options?)`, `dialogs.pickFiles(options?)`, `dialogs.pickFolder(options?)` | `PickFileAsync`, `PickFilesAsync`, `PickFolderAsync`. Cancel returns null for a single path or an empty array for multiple paths. |
| `Dialogs` | `dialogs.saveFile(suggestedName, options?)` | `SaveFileAsync` returns a destination or null. Pass a filename without a directory. Saving the contents is up to the app. |
| `ClipboardRead` | `clipboard.readText()` | `app.ReadClipboardTextAsync()` returns text or null. |
| `ClipboardWrite` | `clipboard.writeText(text)`, `clipboard.clear()` | `app.WriteClipboardTextAsync(text)`, `app.ClearClipboardAsync()` |
| `Browser` | `browser.openUrl(url)` | `app.OpenUrlAsync(url)` accepts absolute HTTP or HTTPS addresses without credentials. |
| `Notifications` | `notifications.show(title, message)`, `notifications.send(title, message)` | `app.Notify(title, message)` or `await app.NotifyAsync(title, message)`. Use `send` or `NotifyAsync` for [submission feedback](#notification-feedback). |
| `Displays` | `screen.getDisplays()` | `window.GetDisplaysAsync()` lists bounds, work area, scale and current and primary display markers. |
| `AppInfo` | `app.getInfo()` | `app.Info` includes the application identity, version, platform, selected backend, process architecture and .NET version. |
| `AppLifecycle` | `app.show()`, `app.hide()`, `app.quit()` | `app.Show()`, `app.Hide()`, `app.Quit()` affect the whole application. |
| `WindowManagement` | `windows.list()`, `windows.focus(name)`, `windows.close(name)` | `app.ListWindowNames()`, `app.FocusWindow(name)`, `app.CloseWindow(name)` address local windows only. |
| `WindowManagement` | `windows.open(name, page, title, width, height)` | `app.OpenLocalWindow(...)` on the UI thread or `await app.OpenLocalWindowAsync(...)` from any thread opens a [display-only viewer](#managing-local-windows). |
| `Paths` | `paths.get()` | `app.Paths` returns home, desktop, documents, downloads, music, pictures, videos, application data, local application data and temporary directories. Unconfigured folders can be null. |

### Notification feedback

On Windows, set `AssemblyTitle` and [the app icon](../getting-started/development.md#app-icon) in your project file. Keep the SDK apphost enabled. Launch through `dotnet run` or `sharpite dev` so the shell sees your app's identity. Running `dotnet MyApp.dll` directly can show **.NET Host** as the sender. Without a tray, Sharpite creates a temporary notification icon.

`NotifyAsync` returns `NotificationResult.Submitted` when the host hands the request to the desktop, or `Unavailable` if it cannot submit it. `desktop.notifications.show()` rejects when submission is unavailable. `desktop.notifications.send(title, message)` resolves to `submitted`, `bannerMayBeHidden` or `unavailable`. On Windows, `BannerMayBeHidden` means the shell accepted the request while [reporting a state that can suppress banners](https://learn.microsoft.com/en-us/windows/win32/api/shellapi/ne-shellapi-query_user_notification_state), such as a full-screen application. Check Notification Center with **Win + N**. Only the OS decides whether to display a banner.

## File pickers

To let the user choose a ZIP, pass an extension filter and the system's Downloads location. The OS chooses where to start when the directory is missing or unavailable. Sharpite never creates the folder.

```csharp
var archive = await app.MainWindow.PickFileAsync(new FileDialogOptions
{
    Title = "Import a backup",
    InitialDirectory = app.Paths.Downloads,
    Extensions = ["zip"]
});
if (archive is null) return;
```

For a local page, grant `DesktopAccess.Dialogs`. Add `DesktopAccess.Paths` only if the page needs to look up directories itself.

```ts
import { desktop } from '@sharpite/bindings';

const { downloads } = await desktop.paths.get();
const archive = await desktop.dialogs.pickFile({
  title: 'Import a backup',
  initialDirectory: downloads,
  extensions: ['zip'],
});
if (archive !== null) console.log(archive);
```

`pickFiles` and `saveFile` take the same options. Pass a filename first when saving, for example `desktop.dialogs.saveFile('backup.zip', { extensions: ['zip'] })`. Use `desktop.dialogs.pickFolder({ initialDirectory: downloads })` or `app.MainWindow.PickFolderAsync(new FolderDialogOptions { InitialDirectory = app.Paths.Downloads })` to pick a directory.

Use an absolute local path for the starting folder. Pass extensions such as `['jpg', 'png']`, without wildcards, or omit the list to show all files. The picker groups the extensions into one filter. Check the selected file and its contents before importing it. Native filters guide selection and users may still enter a filename manually.

## Desktop integration

Use a stable ID for profile storage, activation, saved placement and the optional Windows startup shortcut. The identity returned by `desktop.app.getInfo()` includes the ID, display name and version. `AssemblyTitle` and `SharpiteIcon` control the built application's Windows shell metadata. `builder.Icon(path)` overrides the running window and default tray icon using an ICO on Windows or PNG elsewhere. Resolve relative paths from the app base directory and ship the file with the app.

```csharp
using Sharpite;

var builder = SharpiteApp.CreateBuilder(args)
    .Identity("org.example.editor", "Editor", "1.2.0")
    .UseSingleInstance().DeepLink("editor")
    .RecoverWebViews(maxRestarts: 1)
    .UseTray(t => t.HideOnClose(false))
    .MainWindow(w => w.Title("Editor").PersistState().Profile("work")
        .AcceptFileDrops()
        .Menu(m => m.Submenu("File", file => file
            .Item("Save", "Ctrl+S", () => Console.WriteLine("Save"))
            .Checkbox("Show preview", true, enabled => Console.WriteLine(enabled))
            .Separator().Quit()))
        .AllowDesktop(DesktopAccess.Theme | DesktopAccess.FileDrops
            | DesktopAccess.Menus | DesktopAccess.Activation));

using var app = builder.Build();
app.Error += error => Console.Error.WriteLine(error.Source);
app.Run();
```

```ts
import { desktop } from '@sharpite/bindings';

const stopTheme = desktop.theme.onChanged(theme => document.body.dataset.theme = theme);
document.body.dataset.theme = await desktop.theme.get();
const stopDrops = desktop.files.onDropped(path => console.log(path));
const stopCommands = desktop.menus.onSelected(id => console.log(id));
document.addEventListener("contextmenu", event => {
  event.preventDefault();
  void desktop.menus.popup([{ label: "Preview", id: "preview", checked: true }]);
});
// Call stopTheme(), stopDrops() and stopCommands() on component teardown.
```

Methods below are relative to the generated `desktop` client. Each row requires its own local `DesktopAccess` grant. A remote origin allowlist cannot grant these operations. Event registrations return an unsubscribe function. Unsupported operations reject with `desktop_unavailable` or throw `PlatformNotSupportedException` in C#. Desktop services may also reject an individual request.

| Grant | JS and TypeScript | C# and scope |
| --- | --- | --- |
| `Theme` | `theme.get()`, `theme.onChanged(fn)` | `app.GetThemeAsync()`, `app.ThemeChanged`. Light, dark or unknown. |
| `FileDrops` | `files.acceptsDrops()`, `files.onDropped(fn)` | Enable `w.AcceptFileDrops()` and subscribe to `window.FileDropped`. Each event contains one absolute path. Validate files before use. |
| `Activation` | `activation.getInitialArguments()`, `getInitialDeepLinks()`, `onActivated(fn)`, `onDeepLink(fn)` | [Single instance and protocol registration](activation.md). Arguments may contain sensitive data. |
| `Menus` | `menus.popup(items)`, `menus.onSelected(fn)` | `window.ShowContextMenuAsync(menu => …)`. A submenu has children. A selectable row has an ID. Cancellation emits no selection. |
| `Shortcuts` | `shortcuts.register(combo)`, `unregister(combo)`, `onPressed(fn)` | `builder.GlobalShortcut(combo, action)`, `app.RegisterGlobalShortcutAsync` and `UnregisterGlobalShortcutAsync`. Windows only. JS registrations belong to one document and expire on navigation. |
| `Taskbar` | `taskbar.setProgress(percent, state?)`, `setIndeterminateProgress()`, `clearProgress()`, `setBadge(text)`, `flash(enabled)` | `window.SetProgressAsync`, `SetIndeterminateProgressAsync`, `ClearProgressAsync`, `SetBadgeAsync`, `FlashAsync`. Progress state can be normal, paused or error. Platform support varies. |
| `AppActions` | `appActions.list()`, `getInitial()`, `setVisible(ids)`, `onInvoked(fn)` | Registered Windows Jump List and macOS Dock actions. See [application actions](activation.md#application-actions). |
| `Settings` | `settings.read(key)`, `write(key, value)`, `remove(key)`, `clear()` | `app.Settings` stores app-local JSON values. Grant only to trusted pages that need access to all settings. |
| `Window` | `window.setBackdrop(kind)` | `w.Backdrop(WindowBackdrop.Mica)` requests transparency. `window.SetBackdropAsync` changes the background at runtime. On [Windows 11 build 22621 and later](https://learn.microsoft.com/en-us/windows/win32/api/dwmapi/ne-dwmapi-dwm_systembackdrop_type), blur and Acrylic both request Desktop Acrylic. Mica requests the main window material. OS settings determine the visible effect. |
| `WindowState` | `windowState.save()`, `windowState.reset()` | `window.SaveStateAsync()`, `ResetStateAsync()`. Enable `w.PersistState()` for automatic restore and close-time save. Reset skips the next automatic save until reopened or explicitly saved. |
| `WebViewData` | `storage.getProfile()`, `storage.clear('cache' \| 'cookies' \| 'both')` | `window.Profile`, `window.ClearWebViewDataAsync(WebViewData.Cache)`. Acceptance starts asynchronous profile-wide clearing. Clearing cookies can sign out other windows in the same profile. |
| `DevTools` | `devTools.open()` | `w.OpenDevTools()` on first load, or `window.OpenDevToolsAsync()`. Windows and Linux only. |
| `Startup` | `startup.isEnabled()`, `setEnabled(enabled)` | `app.IsStartupEnabledAsync()`, `SetStartupEnabledAsync(enabled)`. Windows apphost only. Explicitly enabling creates a per-user Startup shortcut to that executable. Disabling checks the target before removal. No registry writes. |

Use `Ctrl`, `Shift`, `Alt` and `Super` with a letter, digit or F1 through F24. Window menu accelerators are local to the active window. Windows reserves the Windows key for global combinations. A global shortcut already owned by another app can fail. The tray and window menu support submenus, disabled entries and checkboxes. A custom tray menu replaces the defaults. With a secondary window still open, Open recreates a destroyed main window from its original definition.

Windows taskbars and the macOS Dock can show normal, paused and error progress. Percentages range from 0 to 100. Use the separate indeterminate and clear methods when a percentage is unavailable or the task finishes. Clearing progress preserves the badge.

Existing calls to `setProgress(-1)` and `setProgress(-2)` still clear progress and show indeterminate progress respectively. Omit the state argument when using these legacy values.

```csharp
await app.MainWindow.SetProgressAsync(50, TaskbarProgressState.Paused);
await app.MainWindow.SetIndeterminateProgressAsync();
await app.MainWindow.ClearProgressAsync();
```

Named profiles use an app ID and profile name. The unnamed profile keeps the engine default. On macOS named profiles require macOS 14 or later. Treat a shared profile as shared browser storage. Persistent placement is stored under the local application data directory in `Sharpite`, keyed by app ID and window name. An unavailable display falls back to centering. Wayland may ignore positioning requests.

### Diagnostics and recovery

If the app reports an incompatible native adapter, run `dotnet clean`, check that your Sharpite packages use matching versions and rebuild. [Doctor and binding watch](../reference/tooling.md) cover toolchain and compiler diagnostics.

Local development sessions report script errors and unhandled rejections. Use `builder.CaptureFrontendErrors()` to opt in outside development. `app.Error` receives local diagnostics, including navigation, native and renderer errors. Messages may include user data. Sharpite does not upload reports. `app.Stopping` signals background tasks on shutdown. Bound methods should observe their cancellation tokens so document scopes can be retired safely. By default disposal waits for them. `builder.ShutdownTimeout(TimeSpan.FromSeconds(5))` limits that wait, reports a timeout and leaves disposal running until work completes. An unhandled managed exception during `Run` can still terminate the process after the local error handler runs.

`RecoverWebViews(n)` permits up to `n` recreations per window name during this process. Recovery starts a fresh document from the window configuration. Persist unsaved changes separately. The default budget is zero. When the budget is exhausted the host exits with a failure code.

## Multiple windows

Each named window has its own native frame, page and desktop permissions. To open two windows at launch, configure both before `Build()`. This example uses the HTML starter with an extra `frontend/settings.html` file.

```csharp
using Sharpite;

using var app = SharpiteApp.CreateBuilder(args)
    .MainWindow(w => w.Title("Editor"))
    .Window("settings", w => w.Title("Settings").Size(720, 520).Navigate("/settings.html"))
    .Build();
app.Run();
```

To open Settings only when requested, omit the `.Window(...)` line. In a menu command or a service with an injected `SharpiteApp app`, run the lookup and creation together on the UI thread. Selecting Settings twice brings the existing window forward.

```csharp
app.Dispatch(() =>
{
    if (!app.FocusWindow("settings"))
        app.OpenWindow("settings", w => w.Title("Settings").Size(720, 520).Navigate("/settings.html"));
});
```

In a single-page app use `Navigate("/#/settings")` and render that route in your frontend. Use `app.TryGetWindow` to [send a request or event](../frontend/bindings.md) to one window, `app.BroadcastAsync` to reach subscribers and `app.CloseWindow("settings")` to request a close.

For a button in JavaScript, expose a C# method containing the command above when the new window needs bindings or interactive Razor. The built-in [`desktop.windows.open`](#managing-local-windows) creates a display-only viewer.

## Window lifetime

Configure initial placement with `Position(x, y)` or `Center()`. The last call wins. Other initial options include `MinSize`, `MaxSize`, `AlwaysOnTop`, `Resizable`, `Fullscreen`, `Borderless` and `TransparentBackground`. A window that can hide itself needs a way to show itself again, such as a tray menu.

Use `app.Windows` for a snapshot of all open windows, `app.OpenWindowAsync` from a worker thread and `app.OpenWindow` on the UI thread. The window can still be loading when the method returns. Register `app.WindowReady` before opening a window. A close handler can veto the request synchronously.

```csharp
var editor = await app.OpenWindowAsync("editor", w => w.Title("Notes").Size(860, 600));
editor.Closing += (_, e) => e.Cancel = hasUnsavedChanges;
editor.Closed += () => Console.WriteLine("Editor closed");
```

A canceled close also prevents hiding to the tray. Explicit app shutdown and fatal loads bypass the veto. A `Closed` handler can synchronously open a replacement window before the host checks whether to quit. State callbacks are coalesced, so read the initial state separately. Reloading, navigating and closing can retire the calling document before a promise resolves.

### Close to the tray

`UseTray()` adds Open and Quit. When a tray is available, closing the main window hides it. Use `HideOnClose(false)` for normal close behavior. Supplying a menu replaces the defaults, so you can rename or omit either action. Give users a way to restore a hidden window and quit the app.

### Customize the tray menu

```csharp
builder.UseTray(tray => tray
    .Tooltip("Notes")
    .Menu(menu => menu.Open("Show notes").Separator().Quit("Exit notes")));
```

On Windows 11 the tray menu uses WinUI 3 when Windows App Runtime 2 is available. If it cannot initialize, Sharpite uses a classic menu. Windows 10 uses the classic menu. The tray icon and its actions remain available through either path.

Assign an ID to a menu item when it needs later updates. `UpdateMenuItemAsync` and `UpdateTrayMenuItemAsync` change the label, enabled state or checkbox state while retaining the callback. `SetMenuAsync` and `SetTrayMenuAsync` replace the whole menu.

```csharp
builder.UseTray(tray => tray.Menu(menu => menu
    .Checkbox("Sync", true, enabled => Console.WriteLine(enabled)).Id("sync")
    .Quit()));

// After the app starts
await app.UpdateTrayMenuItemAsync("sync", isChecked: false);
```

### Persistent settings

`app.Settings` provides per-app local storage keyed by the stable app identity. Accessing the store does not write a file. The store creates its directory on the first write. String, Boolean and integer helpers cover common values. Generic `Read<T>` and `Write<T>` accept `JsonTypeInfo<T>` from your application's JSON serialization context. The store is also available through dependency injection.

```csharp
app.Settings.WriteString("theme", "dark");
string? theme = app.Settings.ReadString("theme");
app.Settings.WriteBoolean("showHints", true);
app.Settings.Remove("showHints");
```

Files are limited to 1 MiB and keys to 256 characters. The store synchronizes access within the process and replaces the file through a temporary file. It reports malformed or oversized files instead of overwriting them. It does not coordinate writes from separate processes. Settings are plain local data, so keep secrets in a suitable credential store.

Grant `DesktopAccess.Settings` only to a trusted local page. The grant permits reading, writing, removing and clearing all settings for the app. A missing key reads as `null` in JavaScript. Values must be JSON-compatible.

### Managing local windows

Give a trusted page `WindowManagement` to open a local HTML viewer or manage other local windows by name. Add `AppLifecycle` separately if the page should be able to hide or show **all** windows, including remote windows, or call `app.quit()` directly. Closing the last window through `windows.close()` can also end the app under its normal close policy. Neither `AppInfo` nor the single-window `Window` grant enables these operations.

```csharp
builder.UseTray().MainWindow(w => w.AllowDesktop(
    DesktopAccess.WindowManagement | DesktopAccess.AppLifecycle));
```

```ts
import { desktop } from '@sharpite/bindings';

document.querySelector('#show-preview')?.addEventListener('click', async () => {
  if (await desktop.windows.focus('preview')) return;
  await desktop.windows.open('preview', '/#/preview', 'Preview', 800, 600);
});

document.querySelector('#close-preview')?.addEventListener('click', async () => {
  await desktop.windows.close('preview');
});
```

In C#, `await app.OpenLocalWindowAsync("preview", "/#/preview", "Preview", 800, 600)` returns the new `Window`. The JavaScript promise resolves without a value when the host creates the window. Render the preview route using ordinary HTML and browser APIs. The viewer has no Sharpite bridge, exposed C# services, desktop grants or Razor renderer. Use the C# `OpenWindow` APIs above for trusted, host-connected pages. Use only trusted app content in viewers. A viewer shares the app origin and can share browser storage, service workers and messaging channels with windows in the same profile. Removing the host bridge does not isolate untrusted scripts.

- Use a unique name of 1–64 ASCII letters, digits, hyphens or underscores starting with a letter or digit. The builder reserves `main` and every configured window name even after closure.
- Use `/` or a root-relative `.html` or `.htm` asset, optionally with a hash route. Vite development accepts only `/` and `/index.html` plus an optional hash route. URLs, query strings, encoded paths, traversal and development source paths are rejected.
- Use a nonblank title of up to 256 characters without control characters and dimensions of 1–8192 logical pixels.
- `list()` includes hidden local windows in creation order. `focus()` shows the matching window. Both `focus()` and `close()` return false for absent or remote windows. True means the host found a matching local window. Close handlers and tray behavior still apply.

## Platform details

- Sizes are logical pixels. Desktop positions and display rectangles use physical pixels on Windows and desktop points on Linux and macOS. Match display rectangles to positions in the same coordinate system. Wayland can restrict placement, centering and focus. Some window managers ignore requests to stay on top.
- The [HTML example](../../../../samples/Sharpite.Demo/frontend/main.js) shows how to zoom, toggle fullscreen and pick a folder.
- Native pickers and print dialogs can stay open longer than the ordinary 30-second bridge deadline.
- Check [platform support](../reference/implementation.md) before relying on OS-specific behavior.
