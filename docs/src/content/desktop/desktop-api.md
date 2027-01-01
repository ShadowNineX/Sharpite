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

## Control browser permissions

Browser APIs such as `getUserMedia()` use their engine's permission system. A Sharpite clipboard grant does not grant browser clipboard access, and browser notification permission does not expose host notifications. Leave the policy unset to preserve the webview's existing behavior.

```csharp
builder.MainWindow(w => w
    .SetWebViewPermission(WebViewPermission.Camera, WebViewPermissionDecision.Deny)
    .SetWebViewPermission(WebViewPermission.Microphone, WebViewPermissionDecision.Deny));
```

Set `Default` to remove an override before the window opens. `Deny` blocks the requested capability. `Allow` can skip the browser prompt for a trusted page. The requesting origin and the current document must match the configured origin, including its port. After a remote window navigates elsewhere it cannot take an allow decision with it. For a combined camera and microphone request, either denial wins and both must be allowed to grant it without a browser prompt. Operating system settings still apply.

| System backend | Supported overrides | Requirements |
| --- | --- | --- |
| Windows WebView2 | `Camera`, `Microphone`, `Geolocation`, `Notifications`, `ClipboardRead` | Explicit allow decisions require [nonpersistent permission handling](https://learn.microsoft.com/en-us/microsoft-edge/webview2/reference/win32/icorewebview2permissionrequestedeventargs3). If that setting is unavailable Sharpite denies the request. |
| Linux WebKitGTK | `Camera`, `Microphone` | Grant only to a trusted packaged app page. WebKitGTK reports the top-level URI for the [permission request](https://webkitgtk.org/reference/webkit2gtk/stable/signal.WebView.permission-request.html). Keep the built-in restrictions on frames. Neither screen capture nor remote grants are enabled by this policy. |
| macOS 12+ WKWebView | `Camera`, `Microphone` | Only a main frame with matching security origins can receive a grant. Supply purpose strings for `NSCameraUsageDescription` and `NSMicrophoneUsageDescription` as applicable through the bundle's [additional property list](../reference/publishing.md). System privacy prompts can occur before the browser decision. |

Set the policy before opening the window. Windows and Linux separate the configured browser profile by app, origin, profile name and permission choices so a policy change does not inherit the previous profile's grants. This also separates cookies and site storage. Other sites and default-handled permissions remain subject to browser settings and saved choices.

Explicit overrides require a matching native adapter. Unsupported permissions, operating systems and the optional Chromium backend reject configured overrides. Grants are unavailable for display-only content and local development sessions. A permission decision never changes the app's binding allowlist.

## Disable WebView2 general autofill

Use this option before opening a window with the Windows system webview.

```csharp
builder.MainWindow(w => w.DisableWebView2GeneralAutofill());
```

WebView2 applies the setting to the whole browsing profile. Sharpite uses a separate profile key so windows with normal autofill keep their own settings and site data. Windows with the same app ID, profile name and browser policies can share the disabled profile. The option affects suggestions for fields such as names, addresses and phone numbers. Password handling remains governed by WebView2's separate password setting. An adapter or runtime that cannot apply the option reports a startup error. [WebView2 settings](https://learn.microsoft.com/en-us/microsoft-edge/webview2/reference/win32/icorewebview2settings4).

## Use WebView2 overlay scrollbars

Opt in before opening a window with the Windows system webview.

```csharp
builder.MainWindow(w => w.UseWebView2OverlayScrollbars());
```

Fluent scrollbars overlay the page and leave its full layout width available. Page CSS can change their appearance. WebView2 runtime version 125.0.2535.41 or later supports this style. Older runtimes can retain their default scrollbars. Sharpite separates the browsing profile by scrollbar choice, so two windows with different choices can run side by side. [WebView2 environment option](https://learn.microsoft.com/en-us/microsoft-edge/webview2/reference/win32/icorewebview2environmentoptions8) · [Tauri scrollbar configuration](https://v2.tauri.app/reference/config/#scrollbarstyle).

## Open a private browser session

```csharp
builder.Window("private", w => w.UsePrivateBrowserSession());
```

Each private window starts with its own browser session. Its cookies, local storage and IndexedDB are separate from regular windows and from other private windows, even when they use the same profile name. The option requires the system webview on Windows, Linux or macOS.

WebKitGTK and WKWebView use nonpersistent data stores. On Windows, Sharpite uses an isolated WebView2 InPrivate controller, which can create a user data folder on disk. Files explicitly saved or downloaded by the app follow the usual filesystem rules.

## Open a window in WebView2 InPrivate mode

```csharp
builder.Window("private", w => w.UseWebView2InPrivateMode());
```

InPrivate mode requires the Windows system webview and a runtime that supports InPrivate controller options. Sharpite verifies the setting before loading the page. It uses a separate WebView2 user data folder, which WebView2 may create on disk. A window sharing the same private profile can share the browsing session. Sharpite omits Windows account sign-in for InPrivate windows. [WebView2 profile documentation](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/multi-profile-support).

## Block browser downloads

Set `DisableBrowserDownloads()` in the window options to cancel downloads started by a system webview. Sharpite registers the policy before navigation. Each window has its own setting, including when it shares a browser profile with another window. App-owned HTTP transfers use their own permissions. [WebKitGTK download event](https://webkitgtk.org/reference/webkit2gtk/stable/signal.WebContext.download-started.html).

On macOS 11.3 and later, WKWebView cancels actions marked as downloads, attachment responses and navigation responses it cannot display. Pages can still fetch data through their normal web APIs. [Apple WKNavigationDelegate](https://developer.apple.com/documentation/webkit/wknavigationdelegate).

### Block browser downloads in WebView2

The Windows-specific `DisableWebView2Downloads()` option uses the same WebView2 policy. Existing apps can continue using it. [WebView2 download event](https://learn.microsoft.com/en-us/microsoft-edge/webview2/reference/win32/icorewebview2_4#add_downloadstarting).

## Choose destinations for browser downloads

Use the trusted C# window option `HandleBrowserDownloads(chooseDestination, completed)` with WebView2, WebKitGTK, or WKWebView on macOS 11.3 and later. The first callback receives the source URL and suggested file name before the download starts. Return an unused absolute path in an existing directory controlled by your app to accept the download, or return `null` to cancel. Choose the file name from your own rules. A page or server can supply the suggested name.

The optional completion callback receives the accepted path and the result reported by the webview. WebView2 can resume an interrupted transfer after reporting the interruption. Both callbacks run on the UI thread, and the window must still be open to receive them. Choose either this policy or `DisableBrowserDownloads()` for a window. [WebView2 DownloadStarting](https://learn.microsoft.com/en-us/microsoft-edge/webview2/reference/win32/icorewebview2_4#add_downloadstarting) · [WebKitGTK Download](https://webkitgtk.org/reference/webkit2gtk/stable/class.Download.html) · [Apple WKDownloadDelegate](https://developer.apple.com/documentation/webkit/wkdownloaddelegate).

## Change the system webview background

After the window is ready, call `await window.SetWebViewBackgroundColorAsync(31, 77, 149)` from C# to set the color beneath page content in WebView2 on Windows or WebKitGTK on Linux. An opaque CSS background covers this color. Windows uses opaque color for any nonzero alpha. Linux retains the supplied alpha, with visible transparency depending on the window and compositor. Use `TransparentBackground()` in the window options before setting the alpha to zero. [WebView2 background color](https://learn.microsoft.com/en-us/microsoft-edge/webview2/reference/win32/icorewebview2controller2#put_defaultbackgroundcolor) · [WebKitGTK background color](https://webkitgtk.org/reference/webkit2gtk/stable/method.WebView.set_background_color.html).

## Change the native window background

After the window is ready, call `await window.SetWindowBackgroundColorAsync(31, 77, 149)` to set its native client color. Page content or an opaque webview can cover that color.

On Windows, the Win32 frame paints the RGB color and ignores alpha. On Linux, the GTK 3 system adapter paints RGBA. Non-opaque colors on Linux require `TransparentBackground()` and an RGBA visual from the display. [Win32 background painting](https://learn.microsoft.com/en-us/windows/win32/winmsg/wm-erasebkgnd) · [GTK application painting](https://docs.gtk.org/gtk3/method.Widget.set_app_paintable.html).

### Change the native window background on macOS

In an app using WKWebView, `SetWindowBackgroundColorAsync()` sets the AppKit window's sRGB color. Configure `TransparentBackground()` to use a non-opaque color or let the native color show through transparent page content. [AppKit window background color](https://developer.apple.com/documentation/appkit/nswindow/backgroundcolor).

## Disable macOS link previews

Call `DisableMacLinkPreviews()` on a window's options to disable WKWebView link previews for that window. Other windows keep the system default, which allows force-click link previews. Pass `false` to restore the default in the window configuration.

This setting requires the macOS system webview. Sharpite applies it before the initial navigation and reports a startup error if the native adapter cannot apply it. [Apple's WKWebView documentation](https://developer.apple.com/documentation/webkit/wkwebview/allowslinkpreview?changes=l_7&language=objc) describes the default behavior.

## Disable browser accelerator keys in WebView2

Call `DisableWebView2BrowserAcceleratorKeys()` on a window's options to disable browser-specific shortcuts such as reload, find, print and developer tools. WebView2 keeps movement and text-editing shortcuts enabled. Other windows keep the default behavior, and this option does not change the selected browser profile. Pass `false` to restore the default in the window configuration.

This setting requires the Windows system webview and a WebView2 runtime that supports `ICoreWebView2Settings3`. Sharpite applies and checks it before the first navigation; an unsupported runtime or adapter reports a startup error. See [Microsoft's accelerator-key documentation](https://learn.microsoft.com/en-us/microsoft-edge/webview2/reference/win32/icorewebview2settings3?view=webview2-1.0.3719.77).

## Configure native CSS drag regions in WebView2

Use `options.UseWebView2NonClientRegions()` before opening a trusted local top-level Windows window to opt into WebView2's native `app-region: drag` support. Use `app-region: no-drag` for interactive content within a draggable area. Pass `false` to disable the native WebView2 setting, or omit the option to keep automatic selection for supported borderless windows.

The explicit choice requires a WebView2 Runtime that exposes the non-client region setting. Sharpite reads it back before the first navigation. Embedded native child windows and external or display-only pages cannot opt in. Sharpite's existing drag and custom caption-button helpers use their existing behavior independently of this option. [Microsoft WebView2 non-client regions](https://learn.microsoft.com/en-us/microsoft-edge/webview2/reference/win32/icorewebview2settings9?view=webview2-1.0.2478.35).

## Allow pinch-to-zoom in a macOS webview

Use `AllowMacMagnification()` on a window's options to enable WebKit's pinch-to-zoom before the first navigation. Pass `false` to disable magnification or `null` to keep WebKit's default. The setting is specific to the configured WKWebView. [Apple `allowsMagnification`](https://developer.apple.com/documentation/webkit/wkwebview/allowsmagnification).

## Allow history swipe gestures in a macOS webview

Call `WindowOptions.AllowMacSwipeNavigation()` before creating a window to enable back and forward history gestures in its WKWebView. Pass `false` to disable them. Omit the option or pass `null` to keep WebKit's default. The setting applies to the macOS system webview and is independent of pinch-to-zoom. [Wails 3.2.0 webview options](https://github.com/wailsapp/wails/blob/v3.2.0/v3/pkg/application/webview_window_options.go#L831-L836) · [WebKit](https://developer.apple.com/documentation/webkit/wkwebview/allowsbackforwardnavigationgestures).

## Set a minimum font size in a macOS webview

Set `options.UseMacWebViewMinimumFontSize(14)` before opening a window to give its system WKWebView a text size floor of 14 points. The setting accepts finite nonnegative numbers, including fractional points. Omit the option or pass `null` to keep WebKit's default. A configured value requires the macOS system webview. [Apple minimum font size](https://developer.apple.com/documentation/webkit/wkpreferences/minimumfontsize).

## Set macOS inactive webview scheduling

Use `UseMacInactiveSchedulingPolicy(MacInactiveSchedulingPolicy.Throttle)` on a window's options to select how WKWebView schedules work while it is idle and detached from the view hierarchy. The choices are `Suspend`, `Throttle` and `None` (normal scheduling). Pass `null` to leave WebKit's default unchanged. The setting is per window and requires the macOS 14 or later system webview.

WebKit decides when a view qualifies as detached and idle. Media playback and capture are among the exemptions. Actual timing depends on the view's activity and the system power state. [Apple's inactive scheduling documentation](https://developer.apple.com/documentation/webkit/wkpreferences/inactiveschedulingpolicy-swift.property).

## Inspect a macOS webview in Safari

On macOS 13.3 and later, call `await window.SetMacWebInspectorAllowedAsync(true)` from your running app's C# host. Select the app's webview in Safari's **Develop** menu to attach Web Inspector. Call `GetMacWebInspectorAllowedAsync()` to read the setting or pass `false` to revoke access and close an attached inspector. The setting is per window and independent of the page's desktop grants. [Apple WKWebView inspection](https://developer.apple.com/documentation/webkit/wkwebview/isinspectable).

## Hide transient windows on focus loss or Escape

Configure a top-level palette or tray companion with either or both policies before it opens.

```csharp
builder.Window("palette", window => window
    .OwnedBy("main")
    .HideOnFocusLost()
    .HideOnEscape());
```

Focus moves inside the palette or to its owned windows keep it open. An unmodified Escape press dismisses the focused palette. Both policies hide the native window without firing its close handlers. Call `Show()` or `FocusWindow("palette")` to use the same window and page again.

The system webviews on Windows, macOS and GTK 3 support these options. On Linux, focus loss follows the compositor's activation policy. On Windows, the Chromium backend also supports focus-loss dismissal. Escape dismissal requires input from the system webview. [Wails 3.2.0 transient window options](https://github.com/wailsapp/wails/blob/v3.2.0/v3/pkg/application/webview_window_options.go#L237-L245).

## Set the macOS activation policy

For an app using the macOS system webview, call `builder.UseMacActivationPolicy(MacActivationPolicy.Accessory)` before startup to omit its Dock icon while retaining the ability to activate windows. `Regular` is the default. `Prohibited` starts without opening configured windows. Switch to `Regular` or `Accessory` before opening them.

Trusted C# code can read the current policy with `GetMacActivationPolicyAsync()` and request a change with `SetMacActivationPolicyAsync(policy)`. Close all Sharpite windows before requesting `Prohibited`. The setter returns whether AppKit accepted the request. This API is available only through the macOS system host. [AppKit activation policies](https://developer.apple.com/documentation/appkit/nsapplication/activationpolicy-swift.enum).

## Accept the first click in a macOS webview

Call `AcceptMacFirstMouse()` on a window's options to let the initial click on an inactive window also reach its webview. Pass `false` to restore the normal WKWebView behavior in the window configuration. Other windows keep their own settings.

The opt-in requires the macOS system webview and a matching native adapter. AppKit decides which view receives each mouse event; this option does not synthesize input. See [Apple's first-mouse documentation](https://developer.apple.com/documentation/appkit/nsview/acceptsfirstmouse%28for%3A%29?changes=_5_1%2C_5_1&language=objc%2Cobjc).

## Disable browser zoom shortcuts in WebView2

```csharp
builder.MainWindow(w => w.DisableWebView2ZoomControls());
```

In the Windows system webview, this blocks Ctrl+plus, Ctrl+minus, and Ctrl+mouse wheel. Apps can still change page zoom with `SetZoom`. The setting applies to this window, and windows can share the same browsing profile regardless of their zoom controls. Sharpite checks the setting before loading the page. [WebView2 zoom controls](https://learn.microsoft.com/en-us/microsoft-edge/webview2/reference/win32/icorewebview2settings#get_iszoomcontrolenabled).

## Configure swipe navigation and password saving in WebView2

Use `AllowWebView2SwipeNavigation(false)` to turn off touch gestures that navigate the window's browser history. The page can still scroll, and the window keeps its configured browsing profile. Pass `true` to enable the gestures or `null` to keep WebView2's default. [WebView2 swipe navigation](https://learn.microsoft.com/en-us/microsoft-edge/webview2/reference/win32/icorewebview2settings6).

Use `EnableWebView2PasswordAutosave()` to allow prompts for saving new passwords, or pass `false` to disable those prompts. Each explicit setting uses its own profile, separate from the default profile and the opposite setting. Existing saved credentials remain where they were stored. Pass `null` to use the usual profile and its WebView2 settings. Sharpite verifies both options before navigating. [WebView2 password autosave](https://learn.microsoft.com/en-us/microsoft-edge/webview2/reference/win32/icorewebview2settings4).

## Display a page without JavaScript

Disable page scripts before opening a window. This supports static HTML and CSS, including pages rendered by the operating system webview and by the optional Chromium backend.

```csharp
builder.Window("reference", w => w.Navigate("/reference.html").DisablePageJavaScript());
```

Sharpite omits its JavaScript bridge in that window. Generated bindings, browser-side application logic, interactive Razor and JavaScript frame controls are unavailable there. Host-directed navigation and window operations remain available. Other windows keep their own script settings. Use a matching native adapter or Chromium helper when enabling the option. [Tauri webview configuration](https://v2.tauri.app/reference/config/#javascriptdisabled).

## Set a system webview user agent

Set the user agent before opening a window. Pass `null` to restore the engine default in the window configuration.

```csharp
builder.MainWindow(w => w.UseWebViewUserAgent("ExampleApp/1.0 (desktop)"));
```

WebView2, WebKitGTK and WKWebView apply the setting before navigation. The value must contain 1 to 1024 printable ASCII characters without outer spaces. WebView2 uses a separate profile key for the custom value so windows with different choices do not share worker identity. Windows with the same app, profile name and user agent can reuse that profile. The optional Chromium helper rejects this option. [WebView2 user agent](https://learn.microsoft.com/en-us/microsoft-edge/webview2/reference/win32/icorewebview2settings2) · [WKWebView user agent](https://developer.apple.com/documentation/webkit/wkwebview/customuseragent) · [Tauri webview configuration](https://v2.tauri.app/reference/config/#useragent).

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

### Set Windows 11 frame colors

Use `UseWindowsFrameColors` from C# to set the native caption, caption text, and border colors for a decorated window. A palette can specify different colors for active and inactive windows in light and dark mode. Each omitted color or state uses the system defaults. Windows high contrast takes precedence.

```csharp
var palette = new WindowsFramePalette(
    DarkActive: new WindowsFrameColors(Caption: new(24, 42, 63), Text: new(240, 246, 252)));
builder.MainWindow(w => w.TitleBarTheme(TitleBarTheme.Dark).UseWindowsFrameColors(palette));
```

Call `await window.SetWindowsFrameColorsAsync(palette)` on an open window to change its colors. Pass `null` to restore the system colors. The method returns `false` when the window or its native color controls are unavailable, including for a borderless or fullscreen window.

### Hide the Windows caption icon

Set `w.UseWindowsCaptionIcon(false)` when configuring a top-level Windows 11 window to use a transparent caption icon from startup. From trusted C#, call `await window.SetWindowsCaptionIconVisibleAsync(false)` to hide the icon of an open window. Pass `true` to restore the current icon. The title bar retains its icon space and system menu.

The app's large icon and standard small-icon lookup remain available. Shell surfaces using the alternate small-icon lookup can receive the transparent icon while the caption icon is hidden.

### Shape a Windows window

From trusted C#, call `SetWindowsShapeAsync` to set the drawing and pointer input region of a top-level Windows window. Pass up to 1,024 rectangles with nonnegative origins and positive dimensions. Their union defines the region, using physical pixels relative to the upper-left outer window corner.

```csharp
await window.SetWindowsShapeAsync([new(0, 0, 320, 160), new(0, 160, 240, 80)]);
await window.SetWindowsShapeAsync([]); // Restore the rectangular window.
```

Coordinates stay fixed as the window moves, resizes or changes DPI. The region can clip the native frame. Use a borderless window to draw controls inside the region. The method returns whether Windows accepted the update.

### Apply a PNG alpha mask on Windows

Opt in when you configure a borderless, top-level WebView2 window. Supply an optional startup PNG path relative to the application base directory. The mask stretches over the client area on resize. Zero-alpha pixels pass pointer hits to the window below, and translucent pixels blend with the desktop and still receive input.

```csharp
var preview = app.OpenWindow("preview", window => window
    .Borderless()
    .UseWindowsMask("masks/preview.png"));

// After the preview window is ready:
await preview.SetWindowsMaskAsync("masks/compact.png");
await preview.SetWindowsMaskAsync(null); // Remove the alpha mask.
```

Deploy PNG files next to the executable at the configured paths. Masks can be up to 4,096 pixels on either axis and 8 MiB on disk. A shape with too many separate hit regions is rejected. Use `UseWindowsMask()` to open a composition-enabled window without an initial mask. Apply updates from trusted C# after the window is ready. A missing, invalid or unsupported replacement returns `false` and leaves the existing mask in place.

PNG masking requires Windows 10 version 1903 or later and the Windows system backend. It uses its own drawing and input region, so that window cannot also use `SetWindowsShapeAsync`, whole-window cursor passthrough, native menus, backdrops or native decorations. Native CSS non-client regions require a regular WebView2 window. To forward browser file drops to the page inside the mask, also call `UseWebView2FileDrops()` on a local JavaScript window. Fully transparent pixels leave drop handling to the window below.

For overlays that users should move by grabbing the visible shape, call `UseWindowsMask("masks/preview.png", draggable: true)`. The visible interior handles native window movement outside fullscreen. Resize edges stay usable, and transparent holes still pass input through. Use the default mode when the page needs pointer clicks in the interior.

### Shape a Linux window on X11

From trusted C#, use `SetLinuxShapeAsync` on a borderless GTK 3 system-webview window. Pass up to 1,024 rectangles in window-relative logical pixels. The shape clips both drawing and pointer input. Pass an empty list to restore the full window. The method returns `false` on Wayland or if a scaled rectangle exceeds the X11 coordinate range.

## Toggle native window decorations

Use `window.SetDecorations(false)` to switch a live window to custom chrome. Pass `true` to restore the native frame. The bridge updates `data-sharpite-borderless` on the local page so its [custom window controls](../getting-started/development.md#custom-windows) can follow the change.

A local page needs `AllowWindowDecorations()` to change decorations. Grant `DesktopAccess.Window` separately if the page also reads window state or uses other window controls.

```csharp
builder.MainWindow(w => w.Title("Editor")
    .AllowDesktop(DesktopAccess.Window)
    .AllowWindowDecorations());
```

```ts
await desktop.window.setDecorations(false);
const state = await desktop.window.getState();
```

`WindowState.IsDecorated` in C# and `isDecorated` in the generated client report the frame state when the adapter can determine it. A backend can report an unknown state or reject a change when the requested frame is unavailable. On GTK the field reports the application's decoration request. An X11 window manager or Wayland compositor can keep drawing its own frame, particularly when the window is already visible. Use `WindowStateParts.Decorations` to remember the frame selection across runs. [GTK window decorations](https://docs.gtk.org/gtk3/method.Window.set_decorated.html) · [AppKit window styles](https://developer.apple.com/documentation/appkit/nswindow/stylemask-swift.struct).

On Windows and macOS, changing decorations in fullscreen updates the frame the window will use when it leaves fullscreen. On Windows, a WebView2 window that starts with native decorations uses Sharpite's local-page drag handling if it switches to a borderless frame at runtime.

## Read a macOS window's effective theme

Trusted C# can call `window.GetMacEffectiveThemeAsync()` to read the AppKit appearance for an individual window, including inherited appearance. Give a local window `.AllowMacWindowThemeRead()` to expose `desktop.window.getMacEffectiveTheme()` to its page. The result is `light`, `dark`, `unknown` if AppKit cannot classify the appearance, or `null` when the window or native feature is unavailable. Use `desktop.theme.get()` for the app's existing system theme read. [AppKit appearance inheritance](https://developer.apple.com/documentation/AppKit/NSAppearanceCustomization) · [Tauri 2.13.1 window theme](https://github.com/tauri-apps/tauri/blob/tauri-v2.13.1/packages/api/src/window.ts#L901-L919).

## Choose a macOS title-bar style

Set `UseMacTitleBarStyle` when configuring a decorated macOS window. AppKit supplies the native close, minimize, and zoom controls.

```csharp
builder.MainWindow(w => w
    .UseMacTitleBarStyle(MacTitleBarStyle.HiddenInsetUnified)
    .AllowMacTitleBarStyleChanges());
```

`Visible` is the standard title bar. `Transparent` shows the window background and keeps the content below the title area. `Overlay` extends the content into the title area. `Hidden` also hides the title text. `HiddenInset` and `HiddenInsetUnified` use AppKit toolbar styles to inset the controls. Both inset styles require macOS 11 or later.

Call `window.SetMacTitleBarStyleAsync(style, hideTitle, extendContent)` from the host. The last two arguments independently override the style's title-text and content-layout defaults. For example, choose `Visible` with `extendContent: true` to keep standard title-bar chrome and extend web content underneath it. The style remains configured when the frame is temporarily borderless.

Grant `AllowMacTitleBarStyleChanges()` for `desktop.window.setMacTitleBarStyle(style, { hideTitle, extendContent })` on a trusted local page. Pass a boolean as the second argument to override title visibility alone.

## Place a window by its work area or tray icon

Use a work-area anchor to place a normal window on its current display. The work area accounts for reserved desktop space such as the taskbar or Dock. Sharpite uses the visible frame and keeps it within the work area when it fits. Pass `false` as the second argument to preserve the requested alignment without constraining it.

```csharp
bool placed = await app.MainWindow.PlaceAsync(WindowAnchor.BottomRight);
```

```ts
const placed = await desktop.window.place('bottomRight');
```

The available work-area anchors are `topLeft`, `topCenter`, `topRight`, `leftCenter`, `center`, `rightCenter`, `bottomLeft`, `bottomCenter` and `bottomRight`. The `tray` anchor places the window beside the application's icon toward that display's work area. For explicit alignment use `trayLeft`, `trayCenter` or `trayRight` to prefer the icon's upper side, or `trayBottomLeft`, `trayBottomCenter` or `trayBottomRight` to start below it.

The call returns `false` if the window is minimized, maximized or fullscreen, if the tray icon's bounds are unavailable, or if the desktop cannot place windows by coordinates. For example, native Wayland leaves absolute placement to the compositor, and X11 needs a tray host that embeds the icon to provide its bounds. A `true` result reports that the desktop accepted the request. Use the window state event to observe the resulting position.

## Observe Windows window moves

Subscribe to `window.WindowsMoved` in the C# host to receive the top-level window's outer-frame coordinates in physical pixels. The UI-thread event reports committed programmatic and interactive moves. During window setup, call `options.DebounceWindowsMoves()` to deliver the last position after 50 milliseconds of quiet, or supply a delay from 1 to 65,535 milliseconds. Omit the option or pass zero for immediate delivery. Moving a window across the primary display's left or top edge can produce negative coordinates.

The debounce applies to `WindowsMoved`. Other state subscribers, including local pages with the window grant, still receive the existing coalesced window-state updates.

## Observe GTK window moves on X11

Subscribe to `window.LinuxX11Moved` in the C# host to receive position changes from GTK 3 under X11 or XWayland. The UI-thread event uses the same logical coordinates as `WindowState`. Call `options.DebounceLinuxX11Moves()` to deliver the most recent position after 50 milliseconds of quiet, or supply a delay from 1 to 65,535 milliseconds. Omit the option or pass zero to deliver each observed position without a debounce delay. Native Wayland does not provide global window coordinates. [GTK window position](https://docs.gtk.org/gtk3/method.Window.get_position.html).

## Choose a macOS window level

Set `options.UseMacWindowLevel(MacWindowLevel.ModalPanel)` before opening a macOS system window to choose its AppKit stacking layer. The named levels include `Normal`, `Floating`, `TornOffMenu`, `ModalPanel`, `MainMenu`, `Status`, `PopUpMenu`, and `ScreenSaver`. Choose the layer that matches the window's role. AppKit gives floating palettes and torn-off menus the same native level.

An explicit layer takes precedence over startup always-on-top. Omit the option or pass `null` to use the normal startup policy. Use the existing runtime topmost or bottom placement controls to change ordering later. The notch panel manages its own stack level. [Apple NSWindow levels](https://developer.apple.com/documentation/appkit/nswindow/level-swift.struct).

## macOS notch notification windows

Configure a window with `window.MacNotch(new MacNotchOptions { Width = 660, Height = 92, Animated = true })` to create a macOS notification panel attached to the camera housing. It starts hidden; call `Show()` and `Hide()` to reuse its webview, and `Close()` to destroy it. Width and height describe the web content in points. The panel owns its frame, position and resize policy. `AnimationDuration` defaults to 420 milliseconds; hiding takes two thirds of that time.

`DisplayId` accepts a Core Graphics display ID. When omitted, or if the selected display is disconnected, the panel uses the primary display. On displays without a camera housing it appears at the top center of the visible work area. Each panel is independent and the most recently shown or hovered panel appears in front. Hovering focuses its webview without activating the app. A transparent canvas exposes the native black shape, but WebKit may draw an opaque page background because Sharpite uses public macOS APIs. Notch windows require macOS and the system webview.

## Choose a macOS backdrop material

Configure a translucent native backdrop with `window.Backdrop(WindowBackdrop.Blur).MacTranslucentMaterial(MacBackdropMaterial.Sidebar)` in your window options. `Default` and `Auto` retain AppKit's default material. Semantic materials such as `Sidebar` and `WindowBackground` follow the system appearance. The material setting is ignored for other backdrop types and on other platforms. Use transparent page backgrounds to reveal the effect. WebKit may still draw an opaque page background. Change or remove the backdrop later with `SetBackdropAsync`.

## Change a window icon

From trusted C#, call `await window.SetIconAsync("assets/status.ico")` on Windows or `await window.SetIconAsync("assets/status.png")` on Linux. Ship the [icon file](../reference/icons.md) with the app. Relative paths resolve from the application base directory. Windows sets the large and small window icons, and Linux sets the GTK window icon. On Linux, the desktop shell decides where to display it.

An explicit icon on a top-level window survives changes to the shared application icon. Call `await window.SetIconAsync()` to restore the current application icon. The result is `false` if the file cannot be loaded, the window is unavailable, or the platform does not support the operation. A failed change leaves the previous icon in place. The tray and executable icons stay unchanged.

## Set a macOS window shadow

Use `UseMacWindowShadow(false)` in the window options to create an AppKit window without a shadow. Omit the option or pass `null` to use the native default. Trusted C# can call `await window.SetShadowAsync(enabled)` and read the native setting with `await window.GetShadowAsync()`. A Mac notch panel manages its own shadow.

Give a trusted local page `AllowWindowShadowChanges()` to use `desktop.window.setShadow()` and `desktop.window.getShadow()` in that window. The setter returns whether AppKit applied the value. The getter returns `null` when the setting is unavailable. [Apple NSWindow shadow](https://developer.apple.com/documentation/appkit/nswindow/hasshadow).

## Position standard macOS window buttons inside app content

In a decorated macOS window, use `UseMacTrafficLightPosition(new MacTrafficLightPosition(24, 56))` to place the close, minimize and zoom group with the close button at that exact logical point measured from the top-left of the window. By default Sharpite uses a full-size overlay title bar and hides the title text for this workflow. If you choose a title-bar style explicitly, use a transparent full-size title bar with the title hidden.

AppKit's standard button factory supplies the controls. Keep the entire group inside the AppKit content layout area and reserve space for it in your page. The installed window controls return during fullscreen, tab grouping and other modes that own the window chrome. Trusted C# can call `SetMacTrafficLightPositionAsync(position)` to move the group and pass `null` to restore the usual installed controls. [AppKit standard button factory](https://developer.apple.com/documentation/appkit/nswindow/standardwindowbutton(_:for:)).

## Set a Windows frame shadow

On an undecorated Windows window, configure `UseWindowsWindowShadow(true)` before startup or call `await window.SetShadowAsync(true)` at runtime. Windows uses a native frame around the client area and can add a visible border and rounded corners. Decorated windows keep the system shadow. The setter retains an explicit preference for the window when it returns to an undecorated frame after a decoration change or fullscreen.

`GetShadowAsync()` and the granted `desktop.window.getShadow()` report the current frame policy. The desktop compositor controls its visible appearance. Use `AllowWindowShadowChanges()` to grant the local frontend setter and getter. [Tauri Windows shadow behavior](https://docs.rs/tauri/2.13.1/tauri/window/struct.Window.html#method.set_shadow) · [Microsoft window corners](https://learn.microsoft.com/en-us/windows/apps/desktop/modernize/ui/apply-rounded-corners).

## Navigate an open window

Use the C# host to direct an existing window to a new page. For example, inside a menu callback, call `app.MainWindow.Navigate("/orders.html?filter=ready")`. This asks the native browser to navigate and leaves the window's configuration in effect. Wait for `app.WindowReady` before sending events to the new document. A committed replacement cancels requests from the retired document.

Local windows accept root-relative paths on their existing asset origin. Private upload and binary response paths are reserved. A remote window accepts an absolute HTTPS destination subject to the existing navigation checks. The destination gets only the bindings already granted to its exact origin. The host method does not grant navigation access to a page.

Use `await window.GetStateAsync()` to inspect `CanGoBack` and `CanGoForward` before calling `window.GoBack()` or `window.GoForward()`. These values describe native browser history. [Chromium may skip entries](https://chromium.googlesource.com/chromium/src/+/refs/heads/main/docs/history_manipulation_intervention.md) created by scripts without user interaction. A page's `history.length` alone cannot tell you whether the browser's Back command is available.

### Observe webview document titles

Subscribe to `app.DocumentTitleChanged` before `app.Run()` to receive title changes from the top-level page. The handler receives the originating `Window` and the title as plain text on the UI thread.

```csharp
app.DocumentTitleChanged += (window, title) =>
{
    if (window.Name == "main")
        window.SetTitle(title);
};
```

Calling `SetTitle` is optional. The app controls the window caption, and each webview continues to report its own document title, including pages with JavaScript disabled.

## API reference

Event subscriptions such as `onChanged` and `onDropped` return unsubscribe functions. Other JS methods return promises. The table omits the `desktop.` prefix. C# methods that change the window dispatch to the UI thread. Await `GetStateAsync()` to read a fresh snapshot. The OS may finish a requested transition later.

| Grant | JavaScript and TypeScript | C# |
| --- | --- | --- |
| `Window` | `window.getState()`, `window.onChanged(callback)` | `window.GetStateAsync()`, `window.StateChanged` |
| `Window` | `window.setTitle(title)`, `window.setSize(width, height)`, `window.setPosition(x, y)` | `SetTitle`, `SetSize`, `SetPosition` |
| `Window` | `window.place(anchor, constrain?)` | `PlaceAsync(WindowAnchor, constrain)` |
| `Window` | `window.setTitleBarTheme(theme)` | `window.SetTitleBarThemeAsync(TitleBarTheme.System)` |
| `AllowWindowDecorations()` | `window.setDecorations(enabled)` | `window.SetDecorations(enabled)` applies the native frame request. |
| `Window` | `window.setMinSize(width, height)`, `window.setMaxSize(width, height)` | `SetMinSize`, `SetMaxSize`. Pass `0, 0` to remove a runtime limit. |
| `Window` | `window.setSizeConstraints(constraints?)` | `SetSizeConstraints`, `WindowOptions.SizeConstraints` |
| `Window` | `window.center()`, `window.focus()`, `window.show()`, `window.hide()`, `window.close()` | `Center`, `Focus`, `Show`, `Hide`, `Close` |
| `Window` | `window.minimize()`, `window.maximize()`, `window.restore()`, `window.toggleMaximize()` | `Minimize`, `Maximize`, `Restore`, `ToggleMaximize` |
| `Window` | `window.setAlwaysOnTop(enabled)`, `window.setResizable(enabled)` | `SetAlwaysOnTop`, `SetResizable` |
| `Window` | `window.setFullscreen(enabled)`, `window.toggleFullscreen()` | `SetFullscreen`, `ToggleFullscreen` |
| `WebView` | `webView.setZoom(percent)`, `webView.zoomIn()`, `webView.zoomOut()`, `webView.resetZoom()` | `SetZoom`, `ZoomIn`, `ZoomOut`, `ResetZoom`. Use 25–500 percent. |
| `WebView` | `webView.goBack()`, `webView.goForward()`, `webView.reload()`, `webView.print()` | `GoBack`, `GoForward`, `Reload`, `Print` |
| `Dialogs` | `dialogs.alert(title, message, severity?)`, `dialogs.confirm(title, message, severity?)` | `Alert`, `ConfirmAsync`. Cancel returns false. |
| `Dialogs` | `dialogs.pickFile(options?)`, `dialogs.pickFiles(options?)`, `dialogs.pickFolder(options?)`, `dialogs.pickFolders(options?)` | `PickFileAsync`, `PickFilesAsync`, `PickFolderAsync`, `PickFoldersAsync`. Cancel returns null for a single path or an empty array for multiple paths. |
| `Dialogs` | `dialogs.saveFile(suggestedName, options?)` | `SaveFileAsync` returns a destination or null. Pass a filename without a directory. Saving the contents is up to the app. |
| `Dialogs` with file picker grants | `dialogs.pickFileWithAccess(options?)`, `dialogs.pickFilesWithAccess(options?)`, `dialogs.pickFolderWithAccess(options?)`, `dialogs.pickFoldersWithAccess(options?)`, `dialogs.saveFileWithAccess(suggestedName, options?)` | Enable `AllowPickedFiles`, `AllowPickedFolders`, or `AllowSaveFiles` for the relevant picker. The result carries a document-scoped `desktop.fs` grant. |
| `ClipboardRead` | `clipboard.readText()` | `app.ReadClipboardTextAsync()` returns text or null. |
| `ClipboardWrite` | `clipboard.writeText(text)`, `clipboard.clear()` | `app.WriteClipboardTextAsync(text)`, `app.ClearClipboardAsync()` |
| `AllowClipboardHtml()` | `clipboard.writeHtml(html, plainText?)` | `app.WriteClipboardHtmlAsync(html, plainText)` writes an HTML fragment and a plain-text fallback. |
| `AllowSensitiveClipboardText()` | `clipboard.writeSensitiveText(text)` | `app.WriteSensitiveClipboardTextAsync(text)` writes pasteable text with the platform's sensitivity marker. |
| `AllowClipboardImageRead()` | `clipboard.readImage()` | `app.ReadClipboardImageAsync()` returns an image or null. |
| `AllowClipboardImageWrite()` | `clipboard.writeImage(width, height, rgba)` | `app.WriteClipboardImageAsync(image)` replaces the system clipboard with an image. |
| `Browser` | `browser.openUrl(url)` | `app.OpenUrlAsync(url)` accepts absolute HTTP or HTTPS addresses without credentials. |
| `AllowOpenerPath` | `opener.openPath(path)`, `opener.reveal(pathOrPaths)` | `app.OpenPathAsync(path)`, `app.RevealPathsAsync(paths)` |
| `AllowOpenerUrl` | `opener.openUrl(url)` | `app.OpenExternalUriAsync(url)` |
| `AllowOpenerPathWith`, `AllowOpenerUrlWith` | `opener.openPathWith(path, handler)`, `opener.openUrlWith(url, handler)` | `app.OpenPathWithAsync(path, handler)`, `app.OpenExternalUriWithAsync(url, handler)` |
| `AllowFileRoot` | `fs.roots()`, `fs.stat()`, `fs.readDir()`, `fs.readFile()`, `fs.readTextFile()`, `fs.readChunks()`, `fs.open()`, `fs.writeFile()`, `fs.writeTextFile()`, `fs.truncate()`, `fs.mkdir()`, `fs.copyFile()`, `fs.rename()`, `fs.remove()`, `fs.watch()` | `builder.AddFileRoot(name, directory)` defines a root. `WindowOptions.AllowFileRoot` grants operations to a local page. |
| `AllowFileAssets` | `fs.assetUrl(root, path)`, `fs.revokeAssetUrl(url)` | Creates and revokes a document-scoped webview resource URL for a readable file. |
| `LogWrite` | `log.trace`, `log.debug`, `log.info`, `log.warn`, `log.error`, `log.critical` | Write to a service's `ILogger` or resolve `ILoggerFactory` from the host. |
| `LogRead` | `log.onEntry(callback)` | `builder.ForwardLogsToWebViews()` enables live delivery to granted windows. |
| `UpdaterCheck` | `updater.isAvailable()`, `updater.check()` | `builder.UseUpdateFeed(...)` chooses the signed manifest for the current package. |
| `UpdaterInstall` | `updater.download(id, signal?)`, `updater.onProgress(callback)`, `updater.discard(id)`, `updater.install(id)` | Stages and installs the release checked by this document. See [check for updates from your UI](../reference/publishing.md#check-for-updates-from-your-ui). |
| `AllowWebSocket` | `webSocket.connect(url, options?)` | `WindowOptions.AllowWebSocket` and `DenyWebSocket` scope host connections for the local page. |
| `Notifications` | `notifications.show(title, message)`, `notifications.send(title, message)` | `app.Notify(title, message)` or `await app.NotifyAsync(title, message)`. Use `send` or `NotifyAsync` for [submission feedback](#notification-feedback). |
| `Displays` | `screen.getDisplays()`, `screen.getDisplayAt(x, y)` | `window.GetDisplaysAsync()` lists displays and `window.GetDisplayAtAsync(x, y)` locates one by desktop coordinates. |
| `AppInfo` | `app.getInfo()`, `app.getFrameworkVersion()` | `app.Info` includes the application identity, version, platform, selected backend, process architecture and .NET version. `SharpiteApp.FrameworkVersion` gives the framework version. |
| `OsInfo` | `os.getInfo()` | `app.OsInfo` includes the OS family, architecture, version, current culture, newline and executable extension. Linux reports the kernel version. An invariant culture returns `null`. |
| `HostName` | `os.getHostName()` | `OsInfo.GetHostName()` returns the local machine's host name or `null` if unavailable. Grant this separately when a trusted local page needs the host name. |
| `AppLifecycle` | `app.show()`, `app.hide()`, `app.quit()` | `app.Show()`, `app.Hide()`, `app.Quit()` affect the whole application. |
| `AppExit` | `app.exit(code?)` | `app.Exit(code)` requests graceful shutdown with a process exit status. |
| `AppRestart` | `app.restart()` | `app.RestartAsync()` requests a fresh process for the current app. |
| `WindowManagement` | `windows.list()`, `windows.focus(name)`, `windows.close(name)` | `app.ListWindowNames()`, `app.FocusWindow(name)`, `app.CloseWindow(name)` address local windows only. |
| `WindowManagement` | `windows.open(name, page, title, width, height)` | `app.OpenLocalWindow(...)` on the UI thread or `await app.OpenLocalWindowAsync(...)` from any thread opens a [display-only viewer](#managing-local-windows). |
| `Paths` | `paths.get()` | `app.Paths` returns home, desktop, documents, downloads, music, pictures, videos, application data, local application data and temporary directories. Unconfigured folders can be null. |

### Choose a Windows message dialog icon

Pass `'info'`, `'warning'`, or `'error'` as the third argument to `desktop.dialogs.alert` or `desktop.dialogs.confirm`. The page needs the `Dialogs` grant. In C#, use `await window.AlertAsync(title, message, DialogMessageKind.Warning)` or pass the same enum to `ConfirmAsync`. Windows selects the native dialog icon, GTK selects the message type and AppKit selects the alert style. Leave severity unset to use the platform's default.

### Choose native message dialog buttons and captions

Call `window.ShowMessageAsync` from trusted C# to show an owned Windows task dialog, Linux GTK dialog, or macOS AppKit sheet with logical button results. Choose OK, OK and Cancel, Yes and No, or Yes, No and Cancel. To use custom captions, give every role in the selected set a nonempty label on one line.

```csharp
var result = await window.ShowMessageAsync("Save changes?", "This report has unsaved edits.",
    new DialogMessageOptions
    {
        Buttons = DialogMessageButtons.YesNoCancel,
        Severity = DialogMessageKind.Warning,
        ButtonCaptions = new Dictionary<DialogMessageResult, string>
        {
            [DialogMessageResult.Yes] = "Save",
            [DialogMessageResult.No] = "Discard edits",
            [DialogMessageResult.Cancel] = "Keep editing",
        },
    });
```

In this example, **Save** returns `DialogMessageResult.Yes`. The captions can change without changing the result roles. Dismissing the dialog returns `Cancel`. The standard Sharpite Windows app manifest enables the required Common Controls version 6. [Microsoft task dialogs](https://learn.microsoft.com/en-us/windows/win32/api/commctrl/nf-commctrl-taskdialogindirect).

### Copy HTML and sensitive text

Grant `AllowClipboardHtml()` to copy formatted content from a local page. Pass an HTML fragment and a plain-text fallback. If you omit the fallback, plain-text paste uses the HTML source. Windows, Linux and macOS support both formats. Each representation is limited to 4 MiB of UTF-8 text.

```ts
await desktop.clipboard.writeHtml('<strong>Build complete</strong>', 'Build complete');
```

Grant `AllowSensitiveClipboardText()` for a separate, user-initiated copy action. Windows sends an exclusion format for clipboard history and cloud sync. Linux sends the KDE sensitive-content hint and skips clipboard-manager storage requests. macOS sends the concealed pasteboard marker. Clipboard applications decide how to honor those markers. The text is still available to applications that can read the system clipboard. [Windows clipboard formats](https://learn.microsoft.com/en-us/windows/win32/dataxchg/clipboard-formats) · [macOS pasteboard markers](https://nspasteboard.org/).

### Copy and paste images

Grant `AllowClipboardImageRead()` for paste and `AllowClipboardImageWrite()` for copy. The grants apply independently to the local page. Text clipboard grants cover the text methods and clearing.

```csharp
builder.MainWindow(w => w.AllowClipboardImageRead().AllowClipboardImageWrite());
```

In copy and paste handlers, use a canvas's two-dimensional rendering context to exchange pixels with the clipboard. To copy an image loaded by the page, draw it on the canvas first.

```js
import { desktop } from '/sharpite/bindings.js';

async function copyCanvas(context) {
  const image = context.getImageData(0, 0, context.canvas.width, context.canvas.height);
  await desktop.clipboard.writeImage(image.width, image.height, image.data);
}

async function pasteCanvas(context) {
  const image = await desktop.clipboard.readImage();
  if (image === null) return;

  context.canvas.width = image.width;
  context.canvas.height = image.height;
  const pixels = new Uint8ClampedArray(image.rgba);
  context.putImageData(new ImageData(pixels, image.width, image.height), 0, 0);
}
```

Supply positive pixel dimensions and exactly `width * height * 4` bytes in RGBA order. Rows run from top to bottom with no padding, and color channels use straight alpha. The JavaScript write method accepts an `ArrayBuffer` or an `ArrayBufferView`. A read returns `{ width, height, rgba }` with an `ArrayBuffer` for the pixels, or `null` when the clipboard has no image. Sharpite limits an image to 64 MiB including the eight bytes for its dimensions. JavaScript transfers the pixels in chunks, so the same limit applies on webviews that use inline binary delivery. A write replaces the system clipboard after all pixels have arrived.

C# uses the same layout through `new ClipboardImage(width, height, rgba)`, where `rgba` is a `ReadOnlyMemory<byte>`. Call `app.WriteClipboardImageAsync(image)` to copy it. Use `app.ReadClipboardImageAsync()` to retrieve a `ClipboardImage` and access `Width`, `Height` and `Rgba`.

### Decode images in the host or a local page

Use `DesktopImage.Decode(encoded)` to decode PNG or ICO bytes the host already has, or construct a `DesktopImage` from existing RGBA pixels. Call `DecodePng` or `DecodeIco` to require a specific format.

```csharp
DesktopImage image = DesktopImage.Decode(encodedBytes);
var clipboardImage = new ClipboardImage(image.Width, image.Height, image.Rgba);
```

PNG support covers grayscale, indexed, RGB and alpha color formats up to 4096 pixels per side, including packed samples, 16-bit samples, palette transparency, and Adam7 interlacing. ICO support covers PNG frames and uncompressed 1-, 4-, 8-, 16-, 24- and 32-bit bitmap frames. Sharpite selects the supported frame with the best color depth, then the largest pixel area, then the earliest directory entry. Pixels are tightly packed, top-down RGBA with straight alpha. Input without transparency becomes opaque, and legacy ICO transparency follows the frame mask.

Grant `AllowImageDecoding()` to decode bytes in a local page. To decode a file by name, also grant read access to a [named or picker-owned filesystem root](#work-with-files-in-a-named-root).

```csharp
builder.AddFileRoot("images", imageDirectory)
    .MainWindow(window => window.AllowImageDecoding().AllowFileRoot("images", FileRootAccess.Read));
```

```ts
const fromFile = await desktop.image.fromFile('images', 'preview.ico');
const fromBytes = await desktop.image.fromBytes(new Uint8Array(encodedBytes));
const pixels = desktop.image.fromRgba(fromBytes.width, fromBytes.height, fromBytes.rgba);
```

`fromRgba` validates and copies the pixel buffer in the page. Encoded file decoding is limited to 16 MiB. Byte decoding uses the host's binary input transport, with a 16 MiB limit on raw uploads or 512 KiB with inline delivery. The host streams the decoded pixels back in chunks. An invalid or unsupported encoding reports `invalid_image`, and an unavailable permission reports `forbidden`. Wait for the previous decode to finish before starting another one in the same app.

### Notification feedback

For buttons, replies, scheduling and removal, use the [host notification API](../reference/notifications.md). The existing title and message calls below remain available with their original grants.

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

`pickFiles` and `saveFile` also accept the title, starting directory and extensions. Pass a filename first when saving, for example `desktop.dialogs.saveFile('backup.zip', { extensions: ['zip'] })`. Use `pickFolder()` or `PickFolderAsync()` for one directory, and `pickFolders()` or `PickFoldersAsync()` for several. Both folder pickers accept a title and an initial directory.

On Windows, pass `SuggestedName` in C# or `suggestedName` in JavaScript to prefill the filename in a single-file Open dialog. Give the basename only, such as `backup.zip`, and select the starting folder with `InitialDirectory`. The user still chooses a file before Sharpite returns a result or grants access.

On Windows, Linux, and macOS, use `Filters` in C# or `filters` in JavaScript to offer named extension groups in Open and Save dialogs. For example, `filters: [{ name: 'Images', extensions: ['png', 'jpg'] }, { name: 'Archives', extensions: ['zip'] }]` adds two choices. Use either named groups or the flat extension list. The dialog accepts up to 16 groups and 64 extensions in total. The first group is selected initially. In Flatpak, the desktop portal controls how the choices are displayed.

Use an absolute local path for the starting folder. Pass extensions such as `['jpg', 'png']`, without wildcards, or omit the list to show all files. The picker groups the extensions into one filter. Check the selected file and its contents before importing it. Native filters guide selection and users may still enter a filename manually.

### Use a selection from the local page

Enable the specific scoped pickers the page needs. These pickers return an opaque root and a relative path for `desktop.fs` operations. The page can use the selection in the document that opened the picker. A new document must obtain its own selection.

```csharp
builder.MainWindow(w => w.AllowDesktop(DesktopAccess.Dialogs)
    .AllowPickedFiles(FileRootAccess.Read)
    .AllowPickedFolders(FileRootAccess.Read, allowRecursive: true)
    .AllowSaveFiles());
```

```ts
const chosen = await desktop.dialogs.pickFileWithAccess({ extensions: ['txt'] });
if (chosen) {
  const text = await desktop.fs.readTextFile(chosen.root, chosen.path);
  console.log(chosen.name, text);
}

const destination = await desktop.dialogs.saveFileWithAccess('report.txt');
if (destination) {
  await desktop.fs.writeTextFile(destination.root, destination.path, 'Report\n');
}
```

- A file or save grant covers the selected filename. A save grant starts with `Write`. Configure `AllowSaveFiles(FileRootAccess.ReadWrite)` if the page should also read the destination.
- A folder grant uses an empty path for the folder itself. By default it covers entries immediately inside the selected folder. To access the full tree, enable `allowRecursive: true` for the required operations and pass `{ recursive: true }` to `pickFolderWithAccess()`. Choose folders whose contents and parent directories are under trusted local control.
- Each selection returns `root`, `path`, `name`, and `kind`. Single selections resolve to `null` on cancellation. `pickFilesWithAccess()` and `pickFoldersWithAccess()` return a separate grant for each selected item and resolve to an empty array on cancellation.

### Preview a local file

Enable `AllowFileAssets()` to let a local page create asset URLs for files it can already read. This works with named roots and picker grants.

```csharp
builder.MainWindow(w => w.AllowDesktop(DesktopAccess.Dialogs)
    .AllowPickedFiles(FileRootAccess.Read)
    .AllowFileAssets());
```

```ts
const chosen = await desktop.dialogs.pickFileWithAccess({ extensions: ['png', 'jpg'] });
if (chosen) {
  const image = new Image();
  image.src = await desktop.fs.assetUrl(chosen.root, chosen.path);
  document.body.append(image);
}
```

The URL uses a separate resource origin and stays valid in the document that created it until navigation or `fs.revokeAssetUrl(url)`. It supports `GET`, `HEAD`, and byte ranges. Whole-file `GET` responses stream from disk. Each requested range returns up to 1000 KiB. A page that processes a whole file incrementally can read from the Fetch response's `body`.

If the frontend sets its own Content Security Policy, allow the asset origin in the directives that use it, such as `img-src`, `media-src`, and `connect-src`. WebView2 and Chromium use `https://sharpite-assets.localhost`. System WebKit uses `sharpite-asset://localhost`.

## Desktop integration

Use a stable ID for profile storage, activation, saved placement and the optional sign-in startup entry. The identity returned by `desktop.app.getInfo()` includes the ID, display name and version. `AssemblyTitle` and `SharpiteIcon` control the built application's Windows shell metadata. `builder.Icon(path)` overrides the running window and default tray icon using an ICO on Windows or PNG elsewhere. Resolve relative paths from the app base directory and ship the file with the app.

Use `SharpiteApp.FrameworkVersion` in C# or `await desktop.app.getFrameworkVersion()` from a local page granted `DesktopAccess.AppInfo` to identify the installed Sharpite framework. The returned version includes any prerelease suffix and omits build metadata such as the source revision. The application version and .NET runtime version remain available through `app.Info.Version` and `app.Info.RuntimeVersion`.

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
| `AllowFileDragEvents()` | `files.onDragChanged(fn)`, `files.onDropTarget(fn)` | Enable `w.TrackFileDrags()` and subscribe to `window.FileDragChanged` for grouped native phases in trusted C#. |
| `Activation` | `activation.getInitialArguments()`, `getInitialDeepLinks()`, `onActivated(fn)`, `onDeepLink(fn)` | [Single instance and protocol registration](activation.md). Arguments may contain sensitive data. |
| `Menus` | `menus.popup(items)`, `menus.onSelected(fn)` | `window.ShowContextMenuAsync(menu => …)`. A submenu has children. A selectable row has an ID. Cancellation emits no selection. |
| `Shortcuts` | `shortcuts.register(accelerator, signal?)`, `registerMany(accelerators, signal?)`, `isRegistered()`, `list()`, `unregister()`, `unregisterMany()`, `unregisterAll()`, `onPressed(fn)`, `onReleased(fn)` | See [Register global shortcuts](#register-global-shortcuts). |
| `Taskbar` | `taskbar.setProgress(percent, state?)`, `setIndeterminateProgress()`, `clearProgress()`, `setBadge(text)`, `flash(enabled)`, `requestUserAttention(level)` | `window.SetProgressAsync`, `SetIndeterminateProgressAsync`, `ClearProgressAsync`, `SetBadgeAsync`, `FlashAsync`, `RequestUserAttentionAsync`. Progress state can be normal, paused or error. Platform support varies. |
| `AppActions` | `appActions.list()`, `getInitial()`, `setVisible(ids)`, `onInvoked(fn)` | Registered Windows Jump List and macOS Dock actions. See [application actions](activation.md#application-actions). |
| `Settings` | `settings.read(key)`, `write(key, value)`, `remove(key)`, `clear()` | `app.Settings` stores app-local JSON values. Grant only to trusted pages that need access to all settings. |
| `Window` | `window.setBackdrop(kind)` | `w.Backdrop(WindowBackdrop.Mica)` requests transparency. `window.SetBackdropAsync` changes the background at runtime. On [Windows 11 build 22621 and later](https://learn.microsoft.com/en-us/windows/win32/api/dwmapi/ne-dwmapi-dwm_systembackdrop_type), blur and Acrylic both request Desktop Acrylic. Mica requests the main window material. OS settings determine the visible effect. |
| `WindowState` | `windowState.save()`, `windowState.restore()`, `windowState.reset()` | `window.SaveStateAsync()`, `RestoreStateAsync(parts?)`, `ResetStateAsync()`. See [Choose which window state to restore](#choose-which-window-state-to-restore). |
| `WebViewData` | `storage.getProfile()`, `storage.clear('cache' \| 'cookies' \| 'both')` | `window.Profile`, `window.ClearWebViewDataAsync(WebViewData.Cache)`. |
| `AllowFullWebViewDataClearing()` | `storage.clearAll()` | `window.ClearAllWebViewDataAsync()`. Uses the system desktop webview. |
| `DevTools` | `devTools.open()` | `w.OpenDevTools()` on first load, or `window.OpenDevToolsAsync()`. Windows and Linux only. |
| `Startup` | `startup.isEnabled()`, `setEnabled(enabled)` | `app.IsStartupEnabledAsync()`, `SetStartupEnabledAsync(enabled)`. Use a stable installed application. See [Start when the user signs in](#start-when-the-user-signs-in). |

### Track file drags and drop targets

Configure the window with `TrackFileDrags()` to observe `window.FileDragChanged` in C#. Its `Enter` and `Drop` events contain grouped absolute paths. `Enter`, `Over` and `Drop` contain physical coordinates relative to the webview’s top-left corner. `Leave` ends the gesture without coordinates. Import files only after `Drop` and validate them before use.

To receive drag events in a trusted local page, also configure `AllowFileDragEvents()`. This grant can expose file paths while the user is still hovering. The subscription applies to that document for the duration of a drag it saw enter. File reading still requires its usual scope. `DesktopAccess.FileDrops` continues to grant the separate `onDropped()` stream of committed paths.

Mark a DOM element with `data-file-drop-target` and use `desktop.files.onDropTarget(handler)` to accept a grouped drop over that element or its children. The helper adds `data-file-drop-hover` to the closest marked element while the drag is over it. The handler receives CSS viewport coordinates, the paths, and the target's ID and classes. Call the returned unsubscribe function when tearing down the component.

```ts
const stopDrop = desktop.files.onDropTarget(({ paths, target }) => {
  if (target.id === 'import-zone') void importDroppedFiles(paths);
});
```

The system adapters handle native file drags through Windows OLE, GTK, and AppKit. Desktop integration and optional Chromium event routing vary with the platform and compositor. [Tauri drag event shape](https://v2.tauri.app/reference/javascript/api/namespacewebview/#dragdropevent) · [Wails file drop zones](https://v3.wails.io/features/drag-and-drop/files/#define-drop-zones).

For a local Windows WebView2 window that uses HTML drag and drop, choose `UseWebView2FileDrops()` for committed disk-file drops. It keeps in-page drag and drop and file inputs available. Trusted C# receives committed paths through `Window.FileDropped`. Grant `DesktopAccess.FileDrops` when the trusted local page also needs those paths through `desktop.files.onDropped()`. Choose `TrackFileDrags()` when the workflow needs native enter, movement and leave events instead. [Wails 3.2.0 WebView2 file drops](https://github.com/wailsapp/wails/blob/v3.2.0/v3/pkg/application/webview_window_windows.go#L2644-L2657) · [WebView2 file objects](https://learn.microsoft.com/en-us/microsoft-edge/webview2/reference/javascript/webview#postmessagewithadditionalobjects).

Window menu accelerators are local to the active window. Use `Ctrl`, `Shift`, `Alt` and `Super` with a letter, digit or F1 through F24. The tray and window menu support submenus, disabled entries and checkboxes. A custom tray menu replaces the defaults. With a secondary window still open, Open recreates a destroyed main window from its original definition.

Windows taskbars and the macOS Dock can show normal, paused and error progress. Percentages range from 0 to 100. Use the separate indeterminate and clear methods when a percentage is unavailable or the task finishes. Clearing progress preserves the badge.

Existing calls to `setProgress(-1)` and `setProgress(-2)` still clear progress and show indeterminate progress respectively. Omit the state argument when using these legacy values.

```csharp
await app.MainWindow.SetProgressAsync(50, TaskbarProgressState.Paused);
await app.MainWindow.SetIndeterminateProgressAsync();
await app.MainWindow.ClearProgressAsync();
```

### Change the running application's icon

Call `await app.SetIconAsync(path)` from trusted C# after startup. Supply an ICO on Windows or a PNG on Linux and macOS. Relative paths start at the application base directory. Call `await app.SetIconAsync()` to restore the original icon. An invalid image leaves the previous icon in use and returns `false`.

On Windows and Linux, the shared icon applies to top-level windows that follow the application default, including newly opened windows. Explicit window icons keep their own icon until reset. macOS updates the application and Dock icon. [Wails application icon](https://wails.io/reference/application/).

### Resolve packaged resources

`desktop.paths.get()` includes `resource`, the packaged resource directory. On Windows and Linux it uses the application base directory. In a macOS application bundle it uses `Contents/Resources`. Use `app.ResolveResource(relativePath)` in C# or `desktop.paths.resolveResource(relativePath)` in a local window with the Paths grant. Both resolve relative paths lexically and reject paths outside the resource directory. Resolution performs no file access and follows no symbolic links.

### Show progress and a numeric badge on Linux

Call `builder.UseLinuxLauncher("org.example.notes.desktop")` with the exact basename installed by your package. The existing progress and badge APIs then update the app-wide launcher entry on Linux. For a trusted local page, grant `DesktopAccess.Taskbar` to use the same operations through `desktop.taskbar`. Use `setProgress(37)` for 37 percent, `setBadge("91")` for a numeric count, and `clearProgress()` or `setBadge("")` to clear each independently.

The Linux adapter sends progress and count over the session bus. The desktop shell must support the Unity LauncherEntry protocol to display them. Linux progress uses the supplied percentage for normal, paused and error states. Indeterminate progress is unavailable on this launcher. [Tauri 2.13.1 platform behavior](https://docs.rs/tauri/2.13.1/tauri/window/struct.Window.html#method.set_progress_bar).

Named profiles use an app ID and profile name. The unnamed profile keeps the engine default. On macOS named profiles require macOS 14 or later. Treat a shared profile as shared browser storage. Persistent placement is stored under the local application data directory in `Sharpite`, keyed by app ID and window name. An unavailable display falls back to centering. Wayland may ignore positioning requests.

### Clear a browsing profile

Await `window.ClearAllWebViewDataAsync()` in the host or opt a trusted local window into `desktop.storage.clearAll()` with `AllowFullWebViewDataClearing()`. This operation uses WebView2 on Windows, WebKitGTK on Linux and WKWebView on macOS. The call completes after the webview reports that it cleared the profile. It affects cookies, caches and site storage such as localStorage and IndexedDB across windows that share the profile. Use a named profile for a workflow that needs independent clearing. Reload the page if it still displays information held in memory.

Closing the window or stopping the app cancels the caller's wait. A timeout ends the wait if the webview does not report completion within two minutes. An accepted clearing request can still finish after its caller stops waiting. Use the existing `storage.clear('cache' | 'cookies' | 'both')` operation to request the selected kinds only.

### Manage cookies in a system webview profile

Trusted C# can call `GetWebViewCookiesAsync()` to enumerate the profile or pass an HTTP or HTTPS URL to filter it. Results can include HTTP-only cookies, so handle their values as credentials. The cookie operations have no frontend grant. Every system webview sharing the same browser profile sees its changes.

```csharp
await window.SetWebViewCookieAsync(new WebViewCookie(
    "view", "compact", "app.example.com", "/preferences", Secure: true));

var cookies = await window.GetWebViewCookiesAsync(new Uri("https://app.example.com/preferences"));
var cookie = cookies.Single(item => item.Name == "view" && item.Path == "/preferences");
await window.DeleteWebViewCookieAsync(cookie.Name, cookie.Domain, cookie.Path);
```

Preserve the domain and path from enumeration for exact deletion. A null expiration creates a session cookie. An explicit SameSite `None` cookie must also be secure. The browser manages storage and may apply its own cookie policy. On Linux, whole-profile enumeration and exact deletion require WebKitGTK 2.42 or later. [Tauri 2.13.1 cookie APIs](https://docs.rs/tauri/2.13.1/tauri/webview/struct.Webview.html#method.cookies) · [WebKitGTK cookie manager](https://webkitgtk.org/reference/webkit2gtk/stable/class.CookieManager.html).

### Register global shortcuts

Global shortcuts can fire when the app is in the background. Use `builder.GlobalShortcut(combo, action)` to register a managed shortcut at startup. At runtime, use `app.RegisterGlobalShortcutAsync` for one shortcut or `RegisterGlobalShortcutsAsync(accelerators, onPressed)` for several. The batch callback receives the accelerator that was pressed. Query those registrations with `IsGlobalShortcutRegisteredAsync` or `GetRegisteredGlobalShortcutsAsync`. Release managed shortcuts with `UnregisterGlobalShortcutAsync`, `UnregisterGlobalShortcutsAsync` or `UnregisterAllGlobalShortcutsAsync`.

Pass a release callback as the third argument to `builder.GlobalShortcut(accelerator, pressed, released)`, `app.RegisterGlobalShortcutAsync(accelerator, pressed, released)` or `app.RegisterGlobalShortcutsAsync(accelerators, pressed, released)`. Both batch callbacks receive the original accelerator string. Unregistering the shortcut or stopping the app ends delivery for that registration.

Grant `AllowDesktop(DesktopAccess.Shortcuts)` to a window with a trusted local page that needs its own shortcuts. Each document can register, inspect and remove its shortcuts and receive their press and release events. Its registrations and event delivery end when the document retires. `list()`, `onPressed(fn)` and `onReleased(fn)` use the accelerator spelling supplied at registration. `unregisterMany()` and `unregisterAll()` return the number of shortcuts removed.

```ts
const accelerators = ['Ctrl+Alt+Shift+F8', 'Ctrl+Alt+Shift+F9'];
await desktop.shortcuts.registerMany(accelerators);
const stopPress = desktop.shortcuts.onPressed(combo => console.log('Pressed', combo));
const stopRelease = desktop.shortcuts.onReleased(combo => console.log('Released', combo));
console.log(await desktop.shortcuts.list());
// When the feature closes:
stopPress();
stopRelease();
await desktop.shortcuts.unregisterMany(accelerators);
```

The host allows up to 128 active shortcuts. Batches validate accelerator strings before making native calls. A registration batch checks for duplicate combinations and attempts to release all entries it added if a native registration fails. If the OS refuses a rollback, the affected entry remains visible to its owner. Use `Ctrl`, `Shift`, `Alt` and `Super` with a letter, digit or a supported function key. Letters and digits require a modifier. The OS may reserve combinations or reject a key that is already in use.

- Windows 10 and later use Win32 hotkey messages for presses and sample the trigger key while it is active to detect releases. Sampling runs on the event loop, so delivery can be delayed. A release followed by another press of the same trigger key in a different chord can fall between samples. Windows can report an up state when the input desktop is inaccessible. Session lock and disconnect notifications discard pending releases. Windows logo key combinations can be reserved by the OS. [Windows global shortcuts](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-registerhotkey) · [Win32 key state](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-getasynckeystate).
- Linux uses the active keyboard map on native X11 at registration. Releasing the trigger key ends the shortcut even if the modifiers go up first. Holding the trigger through autorepeat produces one press and release pair. `Alt` and `Super` must each map to an unambiguous X11 modifier when used. Release and re-register shortcuts after changing the keyboard map. Wayland sessions use the [Global Shortcuts portal](#approve-global-shortcuts-on-wayland). [XKB autorepeat](https://xorg.freedesktop.org/releases/current/doc/libX11/XKB/xkblib.html).
- macOS uses the press and release events from Carbon hotkeys. `Super` or `Cmd` maps to Command and `Alt` maps to Option. The adapter resolves letters using the active keyboard layout at registration, with ANSI key positions as a fallback. Digits use the physical number row and function keys range from F1 through F20. Existing hotkeys keep their physical key when the layout changes. The system can share a hotkey with another app.

### Approve global shortcuts on Wayland

Native Wayland and XWayland need a desktop portal that implements Global Shortcuts. The compositor controls approval and can assign a different chord. Registration completes when the portal confirms the shortcut. Queries, lists and callbacks use the accelerator you requested, as does removal. Portal activation and deactivation produce press and release callbacks for the owning app or document. The frontend still needs `DesktopAccess.Shortcuts` in its trusted local window and receives `desktop_unavailable` when the portal denies or cannot bind the shortcut. Pass an `AbortSignal` as the second argument to `register` or `registerMany` to cancel a registration that is waiting for approval. [XDG Global Shortcuts portal](https://flatpak.github.io/xdg-desktop-portal/docs/doc-org.freedesktop.portal.GlobalShortcuts.html).

Set a valid GIO application ID with `builder.Identity("org.example.editor", "Editor")`. On desktops that require host app registration, install a matching `org.example.editor.desktop` entry. Sharpite's Linux bundlers name the entry from `package` in the bundle manifest. Match it to the app ID when the desktop requires this registration. An AppImage contains its launcher metadata, and the host registry needs the matching entry to be visible to the desktop. [GIO application IDs](https://docs.gtk.org/gio/type_func.Application.id_is_valid.html) · [Linux packaging](../reference/publishing.md#package-for-debian-and-ubuntu) · [XDG host app registry](https://flatpak.github.io/xdg-desktop-portal/docs/doc-org.freedesktop.host.portal.Registry.html).

Sharpite opens one portal session per accelerator so a shortcut can be removed individually. A batch requests each shortcut in turn, which can bring up multiple approval prompts. The owner's list updates after all shortcuts in the batch are confirmed. If a batch fails, Sharpite closes the sessions added by that batch. Builder registrations start once the event loop is running, and startup failures reach `app.Error` with the source `shortcuts`. Revocation or closure by the portal removes the shortcut from its owner's list. Navigation closes a retiring document's sessions, and exit closes remaining sessions. Register shortcuts on each app launch and let the desktop handle any saved approval or key choice.

### Start when the user signs in

Use `builder.Identity(...)` with a stable app ID and run from an installed app at a stable path. `WithStartupArguments` sets the fixed argument list written when startup is enabled. Pass each argument as a separate, well-formed Unicode string without a NUL character and handle those flags in your app. The default is an empty argument list. Use non-sensitive values because the arguments are stored in the user's sign-in entry.

```csharp
builder.Identity("org.example.editor", "Editor")
    .WithStartupArguments("--from-startup", "--workspace", "My Notes")
    .MainWindow(w => w.AllowDesktop(DesktopAccess.Startup));
```

Grant `DesktopAccess.Startup` to a trusted local window that offers a launch-at-sign-in preference. Read `desktop.startup.isEnabled()` when opening the preference, and call `desktop.startup.setEnabled(enabled)` when the user changes it. In C#, call `app.IsStartupEnabledAsync()` and `app.SetStartupEnabledAsync(enabled)`. Both methods return the app's registered state for the current user, so disabling returns `false`. The desktop's settings and policies decide whether to launch the app at a future sign-in.

After changing the configured arguments, enable startup again to update the existing entry for the same installation. Queries and removal also accept that installation's previously configured argument list. A conflicting or externally edited entry can cause the operation to fail and stays in place.

On Windows, Sharpite creates a Shell Link to the stable apphost in the user's Startup folder and encodes the configured arguments for the Windows command line. Existing Sharpite zero-argument shortcuts remain compatible. [Windows startup applications](https://support.microsoft.com/en-us/windows/experience/startup-boot/configure-startup-applications-in-windows) · [Shell Link arguments](https://learn.microsoft.com/en-us/windows/win32/api/shobjidl_core/nf-shobjidl_core-ishelllinkw-setarguments).

On Linux, Sharpite writes a `Sharpite-<storage-key>.desktop` entry in `$XDG_CONFIG_HOME/autostart`. If the variable is absent or relative, Sharpite uses `~/.config/autostart`. Use the installed apphost or original AppImage at a printable ASCII path that excludes `=` and `%`. Arguments can contain Unicode, literal percent signs, tabs, carriage returns and line feeds. When arguments or the executable path contain a backslash, dollar sign or backtick, Sharpite uses a private adjacent launcher that passes the configured values literally.

The launcher directory must have a stable absolute path through real directories owned by the current user or root. Its pathname must use printable ASCII and exclude `=`, `%`, backslashes, dollar signs and backticks. Group-writable and other-writable ancestors are refused, except for root-owned sticky directories such as `/tmp`. The desktop session must process XDG autostart entries for sign-in launch. [XDG autostart specification](https://specifications.freedesktop.org/autostart/latest/) · [XDG base directory specification](https://specifications.freedesktop.org/basedir/latest/) · [Desktop Entry `Exec` key](https://specifications.freedesktop.org/desktop-entry/latest/exec-variables.html) · [systemd XDG issue](https://github.com/systemd/systemd/issues/36044).

On macOS, use the main executable of an installed `.app` at a stable local path. Install the app before enabling startup if you distribute it on a mounted disk image. Sharpite writes a per-user LaunchAgent in `~/Library/LaunchAgents` for the graphical login session. The executable path comes first in `ProgramArguments`, followed by each argument as a separate string. Use characters supported by XML property lists. Sharpite associates the entry with the installed bundle identifier. Review the system's Login Items and background activity controls when testing sign-in. [Apple LaunchAgents guide](https://developer.apple.com/library/archive/documentation/MacOSX/Conceptual/BPSystemStartup/Chapters/CreatingLaunchdJobs.html) · [Login Items settings](https://support.apple.com/guide/mac-help/open-items-automatically-when-you-log-in-mh15189/mac).

### Diagnostics and recovery

If the app reports an incompatible native adapter, run `dotnet clean`, check that your Sharpite packages use matching versions and rebuild. [Doctor and binding watch](../reference/tooling.md) cover toolchain and compiler diagnostics.

Local development sessions report script errors and unhandled rejections. Use `builder.CaptureFrontendErrors()` to opt in outside development. `app.Error` receives local diagnostics, including navigation, native and renderer errors. Messages may include user data. Sharpite does not upload reports. `app.Stopping` signals background tasks on shutdown. Bound methods should observe their cancellation tokens so document scopes can be retired safely. By default disposal waits for them. `builder.ShutdownTimeout(TimeSpan.FromSeconds(5))` limits that wait, reports a timeout and leaves disposal running until work completes. An unhandled managed exception during `Run` can still terminate the process after the local error handler runs.

`RecoverWebViews(n)` permits up to `n` recreations per window name during this process. Recovery starts a fresh document from the window configuration. Persist unsaved changes separately. The default budget is zero. When the budget is exhausted the host exits with a failure code.

### Log from the frontend and host

Grant `LogWrite` to send frontend messages through the host's .NET logging pipeline. Messages use the `Sharpite.Frontend` category and include the window name. Configure console output, severity and category filters with `builder.Logging`. Use `AddLogFile()` for a rotating local file and `ForwardLogsToWebViews()` to send live entries to windows with `LogRead`. [Logging in .NET](https://learn.microsoft.com/en-us/dotnet/core/extensions/logging/overview).

```csharp
using Microsoft.Extensions.Logging;
using Sharpite;

var builder = SharpiteApp.CreateBuilder(args).Identity("org.example.editor", "Editor");
var logs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "org.example.editor", "logs", "editor.jsonl");
builder.AddLogFile(logs, maxBytes: 2 * 1024 * 1024, archives: 3)
    .ForwardLogsToWebViews()
    .MainWindow(w => w.AllowDesktop(DesktopAccess.LogWrite | DesktopAccess.LogRead));
builder.Logging.AddFilter("Sharpite.Frontend", LogLevel.Information);
```

```ts
import { desktop } from '@sharpite/bindings';

const stop = desktop.log.onEntry(entry => console.log(`[${entry.category}] ${entry.message}`));
await desktop.log.info('Document opened', { keyValues: { kind: 'template' } });
// Call stop() when the log view unmounts.
```

`onEntry()` receives live entries from the host and other granted windows. It returns an unsubscribe function. Each entry contains its UTC timestamp, severity, category, event ID and name, message, and structured fields. The optional `file`, `line` and `keyValues` fields can add context to a frontend entry.

The file destination writes JSON Lines. Its default maximum is 4 MiB per file with three numbered archives. A single record larger than the configured maximum is skipped. Use a distinct path for each app process that needs its own file writer. Both the file and webview destinations bound their pending queues and discard the oldest queued entry when full. Disposing the app flushes queued file entries.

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

### Group macOS windows into native tabs

Set `UseMacWindowTabbing` on related independent, decorated, opaque windows before opening them. Give those windows the same identifier. AppKit draws the tab bar and manages tab selection.

```csharp
.MainWindow(w => w.Title("Editor")
    .UseMacWindowTabbing(MacWindowTabbingMode.Preferred, "documents"))
.Window("notes", w => w.Title("Notes").Navigate("/notes.html")
    .UseMacWindowTabbing(MacWindowTabbingMode.Preferred, "documents"))
```

`Automatic` follows the system tabbing preference, `Preferred` asks AppKit to group compatible windows, and `Disallowed` opts a window out of automatic grouping. Each tab retains its own webview and grants. Tab membership is managed by AppKit and is outside window-state persistence. A window in a multi-window tab group declines [simple fullscreen](#enter-fullscreen-in-the-current-macos-space).

## Window lifetime

Configure initial placement with `Position(x, y)` or `Center()`. The last call wins. Other initial options include `MinSize`, `MaxSize`, `AlwaysOnTop`, `Resizable`, `Fullscreen`, `Borderless` and `TransparentBackground`. A window that can hide itself needs a way to show itself again, such as a tray menu.

Use `app.Windows` for a snapshot of all open windows, `app.OpenWindowAsync` from a worker thread and `app.OpenWindow` on the UI thread. The window can still be loading when the method returns. Register `app.WindowReady` before opening a window. A close handler can veto the request synchronously.

```csharp
var editor = await app.OpenWindowAsync("editor", w => w.Title("Notes").Size(860, 600));
editor.Closing += (_, e) => e.Cancel = hasUnsavedChanges;
editor.Closed += () => Console.WriteLine("Editor closed");
```

A canceled close also prevents hiding to the tray. Explicit app shutdown and fatal loads bypass the veto. A `Closed` handler can synchronously open a replacement window before the host checks whether to quit. State callbacks are coalesced, so read the initial state separately. Reloading, navigating and closing can retire the calling document before a promise resolves.

### Observe and guard application shutdown

Use `ShouldQuit` for a synchronous last-chance save or confirmation decision. Return `false` to keep the application running; a later quit request can try again. `OnShutdown` runs once after an ordinary or forced quit is accepted, and `PostShutdown` runs once after application cleanup completes.

```csharp
var app = SharpiteApp.CreateBuilder(args)
    .ShouldQuit(() => !editor.HasUnsavedChanges)
    .OnShutdown(() => editor.FlushRecoveryState())
    .PostShutdown(() => Console.WriteLine("Sharpite stopped"))
    .Build();
```

Callbacks run synchronously on the shutdown path, so keep them short and do not call back into the app after `PostShutdown` starts. A `ShouldQuit` exception is reported and treated as a veto; exceptions from `OnShutdown` and `PostShutdown` are reported but do not prevent native teardown. Fatal host or renderer failures, and operating-system shutdown, bypass `ShouldQuit` so teardown cannot be blocked by application policy. Closing the final normal window also uses this forced path after the native window is already gone; use an explicit `Quit()` or `Exit()` request when a vetoable save decision is required.

### Keep the app running without windows

Call `builder.KeepRunningWithoutWindows()` before building the app. Closing the final window releases its document and window resources while the app continues to run its hosted services and receive activation events. Use `OpenWindow` on the UI thread or `OpenWindowAsync` elsewhere to open a fresh window in response to an app action, activation or a tray item. The app can reuse the previous window name.

Users need a way to reopen a window or exit. For example, expose both actions in a tray menu. `Quit()`, `Exit(code)` and restart still shut down the running instance. If you also use `UseTray()`, its default hide-on-close behavior for the main window takes precedence. Choose `HideOnClose(false)` when the window should close and release its document.

### Show a window on all workspaces

Call `await window.SetVisibleOnAllWorkspacesAsync(true)` to request visibility across macOS Spaces or Linux X11 workspaces. Pass `false` to restore ordinary placement. The result reports whether the adapter accepted the request. Linux requires an X11 window manager that supports workspace hints. Windows, native Wayland and macOS notch panels return `false`.

Grant `AllowWindowWorkspaceChanges()` to let a trusted local page call `desktop.window.setVisibleOnAllWorkspaces(visible)` on its own window. The grant is separate from general window controls.

### Set a Windows taskbar overlay icon

Use `window.SetTaskbarOverlayIconAsync("icons/busy.ico")` to set an overlay, or pass `null` to clear it. To let a local page select an app-owned icon, configure `AllowTaskbarOverlayIcon("busy", "icons/busy.ico")` and call `desktop.taskbar.setOverlayIcon("busy")`. A page can only select registered names or clear its own overlay. Icons and text badges share the shell overlay slot, so the latest successful update takes precedence.

### Request desktop attention

Call `await window.RequestUserAttentionAsync(WindowAttention.Informational)` from your C# host for a brief notification, or pass `WindowAttention.Critical` for sustained attention. Pass `null` to withdraw a request. Requests leave foreground focus where it is. The method returns `false` when the native window is unavailable.

Local pages with the `DesktopAccess.Taskbar` grant can call `await desktop.taskbar.requestUserAttention('informational')`, pass `'critical'`, or pass `null`. The existing `desktop.taskbar.flash(enabled)` call still accepts a boolean.

Windows flashes the taskbar briefly for informational requests and flashes the caption and taskbar for critical requests until the window receives focus. On macOS, AppKit requests attention through the app’s Dock icon. On Linux GTK 3, both levels set the same urgency hint. Whether it is visible depends on the window manager and session.

### Hide a window from the taskbar

Use `await window.SetTaskbarVisibleAsync(false)` for a secondary window that users open through your app, such as a tool palette. Pass `true` to restore its taskbar entry. The window stays open.

Grant `AllowWindowTaskbarChanges()` to let a trusted local page call `await desktop.window.setTaskbarVisible(false)` on its own window. Keep a way to reach the window, such as a menu command. The method reports whether the platform accepted the request. Windows and X11 window managers with taskbar hint support can accept it. macOS and native Wayland return `false`.

<a id="disable-input-to-a-windows-window"></a>

### Disable window input

Use `await window.SetInputEnabledAsync(false)` to suspend keyboard and pointer input to a window and its child controls. Restore input with `await window.SetInputEnabledAsync(true)` from the host or another window. `await window.GetInputEnabledAsync()` reads the native state and returns `null` if the window or platform is unavailable.

Grant `AllowWindowEnabledChanges()` to let a trusted local page use `desktop.window.setInputEnabled(enabled)` and `desktop.window.getInputEnabled()` on its own window. The setter reports whether the native host confirmed the state. Keep a host-side recovery action when allowing a page to disable its own input.

GTK applies the state to the window's native widgets. The Linux window manager controls any decorations it draws. On macOS, AppKit blocks input with a window-modal sheet. Restore input through Sharpite to end its sheet. An existing sheet from another workflow remains under that workflow's control.

### Request Windows capture protection

Use `await window.SetContentProtectedAsync(true)` to ask Windows to exclude the window from supported screen captures. Pass `false` to restore ordinary capture. `await window.GetContentProtectedAsync()` returns the reported capture affinity or `null` when Windows cannot read it.

Grant `AllowWindowContentProtectionChanges()` to make the equivalent local-page methods available for their own window. Windows versions before Windows 10 version 2004 fall back to displaying the window's content only on a monitor. Windows enforces this policy for supported capture APIs. [Microsoft capture affinity documentation](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-setwindowdisplayaffinity).

### Request the legacy macOS window sharing policy

On macOS, the same methods set and read the window's AppKit sharing policy. Passing `true` requests `NSWindowSharingNone`; passing `false` restores the standard read-only sharing policy. The local-page methods require the same `AllowWindowContentProtectionChanges()` grant. A successful result reports the native property value, not whether capture is blocked.

Apple describes `NSWindowSharingNone` as a legacy value and advises against using it to hide content from capture. Modern capture tools, including ScreenCaptureKit, may still capture the window. Do not rely on this setting to protect sensitive content or prevent privileged capture. See [Apple's sharing policy documentation](https://developer.apple.com/documentation/appkit/nswindow/sharingtype-swift.enum/none?changes=__6&language=objc) and the [Tauri ScreenCaptureKit issue](https://github.com/tauri-apps/tauri/issues/14200).

### Control the Windows title-bar buttons

Use `SetMinimizableAsync`, `SetMaximizableAsync` and `SetClosableAsync` to change the corresponding controls in the native Windows frame. Each setter returns whether the frame accepted the request. The matching `GetMinimizableAsync`, `GetMaximizableAsync` and `GetClosableAsync` methods read the policy of an open window.

Grant `AllowWindowCaptionButtonChanges()` to give a local page access to the matching `desktop.window` getters and setters for its own window. A custom title bar can use these getters to reflect the native policy. The host can still minimize, maximize or close a window programmatically.

### Control the title-bar buttons on macOS and Linux

On macOS, the same methods control the close, minimize and green zoom buttons on titled windows. The green button is also used to enter fullscreen.

On Linux, `SetClosableAsync` requests GTK's close-button hint and `GetClosableAsync` reads that hint. The window manager decides how to present its frame. Native minimize and maximize button controls are unavailable on GTK. [Tauri's desktop window policies](https://docs.rs/tauri/2.13.1/tauri/window/struct.Window.html#method.set_closable).

### Keep a Windows window behind ordinary windows

Use `await window.SetAlwaysOnBottomAsync(true)` to keep a Windows window at the bottom of the window stack. Pass `false` to release the request. Setting always-on-top switches the window out of bottom placement. `GetAlwaysOnBottomAsync()` reads the current policy.

Grant `AllowWindowBottomPlacementChanges()` if a local page should read or change its own window's bottom placement with `desktop.window.getAlwaysOnBottom()` and `desktop.window.setAlwaysOnBottom(enabled)`.

The same methods use AppKit's window level on macOS and the window manager's below-state hint on compatible X11 desktops. X11 applies the hint asynchronously. Read the resulting state after submission. Native Wayland has no corresponding GTK stacking request. [GTK keep-below policy](https://docs.gtk.org/gtk3/method.Window.set_keep_below.html) · [Tauri 2.13.1 window ordering](https://docs.rs/tauri/2.13.1/tauri/window/struct.Window.html#method.set_always_on_bottom).

### Find the display containing a desktop point

Use `await window.GetDisplayAtAsync(x, y)` or `await desktop.screen.getDisplayAt(x, y)` to look up a point in the desktop coordinates returned by display enumeration. Windows uses physical pixels, and Linux and macOS use desktop points. Left and top edges belong to a display, right and bottom edges do not. A point outside all displays returns `null`. Where displays overlap, Sharpite prefers the primary display, then the window's current display, then compares display names and geometry.

### Enter fullscreen on a Windows display

Use `await window.SetFullscreenOnMonitorAsync(x, y)` with a point inside the target rectangle from `GetDisplaysAsync()`. On Windows you can pick a different display while fullscreen, and `SetFullscreen(false)` restores the original window placement.

### Enter fullscreen on Linux and macOS

The GTK 3 and AppKit adapters use desktop points from `GetDisplaysAsync()`. A point outside all displays returns `false`. A `true` result means the native adapter submitted the request. Use `GetStateAsync().IsFullscreen` to observe entry or exit, which the window manager or AppKit completes asynchronously.

On macOS, use a visible, titled and resizable window and leave fullscreen before selecting another display. Sharpite restores the earlier position when AppKit exits fullscreen after moving the window to the selected display. On Linux, display selection and windowed geometry after exit depend on the compositor or window manager.

Grant `AllowWindowFullscreenPlacement()` for `desktop.window.setFullscreenOnMonitor(x, y)`. The page uses the separate `DesktopAccess.Displays` grant if it needs to look up displays itself. Keep an accessible way to leave fullscreen.

### Enter fullscreen in the current macOS Space

Use `await window.SetSimpleFullscreenAsync(true)` to fill the display of a visible, independent macOS window in its current Space. AppKit hides the menu bar and Dock while that window has keyboard focus. Pass `false` to restore the windowed frame, or use ordinary `SetFullscreen(false)` to leave either fullscreen mode. The same-space mode is available at runtime and restores windowed placement on the next launch.

Windows and Linux use ordinary fullscreen for the same call. The result reports whether the native frame accepted the request. Read `GetStateAsync().IsFullscreen` for the current fullscreen state. Grant `AllowWindowSimpleFullscreen()` for `desktop.window.setSimpleFullscreen(enabled)` on a trusted local page. Keep a window or host action available to leave fullscreen.

### Close to the tray

`UseTray()` adds Open and Quit. When a tray is available, closing the main window hides it. Use `HideOnClose(false)` for normal close behavior. Supplying a menu replaces the defaults, so you can rename or omit either action. Give users a way to restore a hidden window and quit the app.

### Customize the tray menu

```csharp
builder.UseTray(tray => tray
    .Tooltip("Notes")
    .Menu(menu => menu.Open("Show notes").Separator().Quit("Exit notes")));
```

On Windows 11, Sharpite uses the native WinUI 3 menu flyout when Windows App Runtime 2 is installed for the app process architecture. The flyout follows the Windows theme and supports disabled commands, checkboxes and submenus. Open it by right-clicking the tray icon or by focusing the icon and pressing Shift+F10.

For framework-dependent deployments, provide the matching x64, x86 or ARM64 runtime. Sharpite builds with Windows App SDK 2.7.2. Windows 10 and systems where WinUI cannot initialize use the classic Windows menu. [Microsoft Windows App Runtime downloads](https://learn.microsoft.com/windows/apps/windows-app-sdk/downloads/#windows-app-sdk-2x).

Assign an ID to a menu item when it needs later updates. `UpdateMenuItemAsync` and `UpdateTrayMenuItemAsync` change the label, enabled state or checkbox state while retaining the callback. `SetMenuAsync` and `SetTrayMenuAsync` replace the whole menu.

Use `await app.SetTrayTooltipAsync("Sync complete")` from trusted C# to update the visible tray icon's tooltip in place. Pass `null` to clear the tooltip. Windows uses up to 127 UTF-16 code units. The GTK Wayland adapter publishes a tooltip update through StatusNotifierItem, and the panel controls how it appears. [Tauri tray tooltip](https://v2.tauri.app/reference/javascript/api/namespacetray/#settooltip) · [Wails tray tooltips](https://v3.wails.io/features/menus/systray/#platform-specific-features).

Use `OnActivated` to run a managed callback when the user activates the icon itself. For example, restore the main window with `builder.UseTray(tray => tray.OnActivated((app, _) => app.FocusWindow("main")))`. The callback runs on the UI thread and receives the pointer or keyboard source when the platform provides it. Secondary activation opens the tray menu.

On Windows, add `ShowMenuOnLeftClick()` to open the existing tray menu on both left and right clicks. When the menu is empty, the left click follows `OnActivated`. Keyboard activation follows `OnActivated`, and Shift+F10 opens the menu. [Tauri tray menu click behavior](https://v2.tauri.app/learn/system-tray/#add-a-menu).

On Linux, X11 requires an XEmbed tray host. Native Wayland uses a StatusNotifierItem host, which draws the icon and menu and reports activation without the input source. If no host is available, closing the main window follows the regular close behavior. If a host disconnects, Sharpite restores a window that was hidden to the tray. [StatusNotifierItem specification](https://specifications.freedesktop.org/status-notifier-item/latest-single/).

```csharp
builder.UseTray(tray => tray.Menu(menu => menu
    .Checkbox("Sync", true, enabled => Console.WriteLine(enabled)).Id("sync")
    .Quit()));

// After the app starts
await app.UpdateTrayMenuItemAsync("sync", isChecked: false);
```

### Add headings to native menus

Use `MenuBuilder.SectionHeader(label)` to label a group of commands in an application, context, or tray menu. Native macOS 14 and later use an AppKit section header. Windows, Linux, and older macOS use a disabled row. A section header never runs a command. [AppKit menu section headers](https://developer.apple.com/documentation/macos-release-notes/appkit-release-notes-for-macos-14) · [Tauri predefined menu items](https://v2.tauri.app/reference/javascript/api/namespacemenu/#predefinedmenuitemkind).

A local page with the `Menus` grant can add section headings to its context menu. Supply a label and `sectionHeader: true` without command properties.

```ts
await desktop.menus.popup([
  { label: 'Text layout', sectionHeader: true },
  { label: 'Wrap lines', id: 'wrap', checked: true },
  { label: 'Show line numbers', id: 'line-numbers', checked: false },
]);
```

### Show and hide a window menu bar

From trusted C# on Windows or Linux GTK, use `await window.SetMenuVisibleAsync(false)` to hide the configured menu bar. Pass `true` to restore it. Items, keyboard shortcuts and callbacks stay configured while the bar is hidden. Replacing the menu while it is hidden keeps the new bar hidden.

`await window.GetMenuVisibleAsync()` returns `false` when the window has no attached menu bar and `null` when the operation is unavailable. The setter returns `false` for an unconfigured window or when the platform does not support the operation.

### Use standard macOS application menu actions

In a trusted C# menu, use `MenuBuilder.ApplicationRole(role)` for the standard About panel, Hide, Hide Others, or Show All. These items use AppKit's application actions and keep the standard Command+H and Command+Option+H shortcuts for the two Hide commands. You can supply an app-specific label.

```csharp
builder.MainWindow(window => window.Menu(menu => menu.Submenu("Notes", appMenu => appMenu
    .ApplicationRole(ApplicationMenuRole.About, "About Notes")
    .Separator()
    .ApplicationRole(ApplicationMenuRole.Hide, "Hide Notes")
    .ApplicationRole(ApplicationMenuRole.HideOthers)
    .ApplicationRole(ApplicationMenuRole.ShowAll)
    .Separator()
    .Quit())));
```

These roles also work in native context and tray menus configured in C#. Use the existing `Quit()` command when users need to shut down the app.

### Use standard Windows menu actions

On Windows 10 and later, add `ApplicationMenuRole.About` and `ApplicationMenuRole.Hide` to a trusted C# window, context, or tray menu. About shows the app name and version in a native Task Dialog. A custom app manifest without Common Controls v6 uses an informational message box. Hide hides the invoking window while keeping it open. In a tray menu, Hide targets the main window when it is open, and About can open when no main window is present. Hide Others and Show All appear as disabled entries on Windows.

### Use About in a GTK menu

The GTK 3 adapter supports `ApplicationMenuRole.About` in trusted C# window, context, and tray menus. It opens the native About dialog with the app name and version. A window or context menu uses its invoking window as the parent. A tray menu uses the visible main window when one is available and can open the dialog on its own when the app is resident. Other application roles and adapters without About support display disabled entries. [GTK About dialog](https://docs.gtk.org/gtk3/class.AboutDialog.html).

### Customize an About item

Use `MenuBuilder.About` in a trusted C# window, context, or tray menu to set metadata for that one item. The optional label changes the menu text. Omit metadata fields to use the platform's defaults where available.

```csharp
builder.MainWindow(window => window.Menu(menu => menu.Submenu("Help", help => help
    .About(new AboutMetadata
    {
        Name = "Notes",
        Version = "2.1.0",
        Copyright = "© 2026 Notes contributors",
        Authors = ["Notes contributors"],
        Comments = "A desktop notebook."
    }, "About Notes"))));
```

Windows, macOS, and GTK 3 show the optional name, version, and copyright. Windows also displays the short version, authors, comments, license, and website as plain text. The AppKit About panel uses the short version, credits, and optional RGBA icon. GTK 3 displays the short version and optional RGBA icon, and displays comments, authors, license, and credits together as plain text. On GTK, the configured HTTP or HTTPS website opens in the default browser when the user explicitly activates its link. The remaining fields display as text. [GTK About link activation](https://docs.gtk.org/gtk3/signal.AboutDialog.activate-link.html).

### Keep macOS native fullscreen when Escape is pressed

Set `options.PreventMacEscapeFromExitingFullscreen()` before opening a macOS system window to suppress AppKit's Escape cancellation command while the window uses native fullscreen. Key dispatch still follows AppKit and WebKit's responder path. Call `SetFullscreen(false)` or use the standard fullscreen control to leave fullscreen explicitly.

Omit the option or pass `false` for standard AppKit behavior. Current-space fullscreen and transient window dismissal follow their own existing settings. [Wails 3.2.0 AppKit cancel command](https://github.com/wailsapp/wails/blob/v3.2.0/v3/pkg/application/webview_window_darwin.m#L123-L129).

### Choose which window state to restore

`w.PersistState()` saves and restores normal size, position and maximized state. Pass `WindowStateParts` to select the state you want to carry across runs. For example, restore the user's window size and fullscreen choice while letting the desktop place the window on each launch.

```csharp
builder.MainWindow(w => w.Title("Editor")
    .PersistState(WindowStateParts.Size | WindowStateParts.Fullscreen));
```

The selectable parts are `Size`, `Position`, `Maximized`, `Visible`, `Fullscreen` and `Decorations`. `All` enables all six and `None` disables automatic persistence. Sharpite uses the app identity and window name to find the stored state, so each named window can have its own selection. Stored state from earlier versions supplies whatever values were present in the file. A selected part with no saved value uses the app's normal launch behavior. Wayland compositors can ignore a restored absolute position.

Restoring a hidden main window requires an active tray. Keep a tray action that reopens the window. A native window can appear briefly before its saved hidden state is applied.

Call `window.SaveStateAsync()` to save immediately or `window.ResetStateAsync()` to clear saved state. `window.RestoreStateAsync()` applies the configured parts and returns whether any saved state could be applied. Pass an explicit selection to override the default for that call. When automatic persistence is off, the managed default uses size, position and maximized state. Return a window to its normal state before restoring saved geometry manually.

Grant `DesktopAccess.WindowState` to expose `desktop.windowState.save()`, `.restore()` and `.reset()` to a local page. The frontend `restore()` uses the host's automatic persistence selection and resolves to `false` if none of its saved parts can be applied. Reset skips the next automatic save until the window reopens or you explicitly save.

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

### Named JSON stores

Use named stores for independent sets of preferences, cached metadata or workspace state. Register a store with `AddStore` or open one in C# on demand with `app.OpenStore`. `app.GetStore` returns the shared instance for an existing name. Names can contain lowercase ASCII letters, digits and hyphens, must begin with a letter or digit and are limited to 64 characters. Each store has its own file in the app's local data directory.

```csharp
builder.AddStore("preferences", new JsonStoreOptions
{
    Defaults = new Dictionary<string, JsonElement> { ["theme"] = JsonElement.Parse("\"system\"") }
});
builder.MainWindow(w => w.AllowStore("preferences"));
builder.Window("preview", w => w.Navigate("/preview.html").AllowStore("preferences", JsonStoreAccess.Read));
```

Grant only the names each local document needs. `Read` allows reads and change notifications. `Write` allows editing, saving and reloading. `AllowStore` grants both by default. `list()` returns the registered stores available to the calling document.

```ts
import { desktop } from '@sharpite/bindings';

const stop = desktop.stores.onChanged(change => {
  if (change.store === 'preferences' && Object.hasOwn(change.updated, 'theme')) {
    console.log(change.updated.theme);
  }
});
await desktop.stores.write('preferences', 'theme', 'dark');
await desktop.stores.save('preferences');
stop();
```

Use `read`, `has` and `entries` to inspect a store. `has` distinguishes a missing key from an explicit JSON null. `remove` deletes a key, `clear` removes all entries and `reset` restores the configured defaults. Each edit emits a change with `updated` values and `removed` keys. Edits from C# use the same notifications.

Stores load on first access. By default, file entries overlay the configured defaults. Set `UseDefaultsOnLoad` to `false` to use an existing file exactly. Set `StartFromDefaults` to begin from defaults and replace the old file on the next save. `reload(name)` overlays disk entries on the current state. `reload(name, true)` replaces it with the file contents and discards buffered edits. Reloading emits no change event.

The host saves edits about 100 ms after the last change by default. Set `AutoSaveDelay` to a different delay or to `null` to batch edits and call `Save` explicitly. Graceful app disposal flushes pending edits, including before a Sharpite restart. Named stores use atomic file replacement and a 1 MiB serialized limit. Use a single-instance app when several launches would write the same store file.

### Query a registered database

Use `AddDatabase` to register a connection factory and named SQL statements in C#. Database and statement names contain up to 64 lowercase ASCII letters, digits or hyphens and begin with a letter or digit. The app references its ADO.NET provider. Return a new closed `DbConnection` on every factory call. Sharpite opens and disposes that connection for the request. The provider controls pooling, credentials and whether to create a database. Keep those settings in the host and pass only the database name, statement name and declared parameter values from the page.

This example uses `Microsoft.Data.Sqlite` to create a local notes database in the app's data directory. [Microsoft.Data.Sqlite package](https://www.nuget.org/packages/Microsoft.Data.Sqlite/) · [SQLite connection modes](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/connection-strings).

```csharp
using System.Data;
using Microsoft.Data.Sqlite;

var dataDirectory = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ExampleNotes");
Directory.CreateDirectory(dataDirectory);
var connectionString = new SqliteConnectionStringBuilder
{
    DataSource = Path.Combine(dataDirectory, "notes.db"),
    Mode = SqliteOpenMode.ReadWriteCreate
}.ToString();

builder.AddDatabase("notes", () => new SqliteConnection(connectionString), database =>
{
    database.UseMigrationDialect(DatabaseDialect.Sqlite);
    database.AddMigration(1, "CREATE TABLE notes (id INTEGER PRIMARY KEY, title TEXT NOT NULL)");
    database.Select("get-note", "SELECT id, title FROM notes WHERE id = @id",
        new DatabaseParameter("id", DbType.Int32));
    database.Execute("add-note", "INSERT INTO notes (id, title) VALUES (@id, @title)",
        new DatabaseParameter("id", DbType.Int32), new DatabaseParameter("title", DbType.String));
});

builder.MainWindow(w => w.AllowDatabase("notes", DatabaseAccess.Select | DatabaseAccess.Execute,
    "get-note", "add-note"));
```

Grant `AllowDatabase` to a trusted local window. The grant limits the database, operations and named statements available to that document. Omitting the statement names grants all registered statements for the selected operations on that database. Each parameter declaration and case-sensitive JSON key uses the SQL placeholder name without `@`. Supply a value for every declaration. Use `AllowNull` to permit an explicit `null`. Keep the SQL registered with `Select` read-only and use provider credentials with the permissions the app needs.

```ts
import { desktop } from '@sharpite/bindings';

const affected = await desktop.sql.execute('notes', 'add-note', { id: 1, title: 'First note' });
const rows = await desktop.sql.select('notes', 'get-note', { id: 1 });
console.log(affected, rows[0]?.title);
```

`select()` returns `readonly DatabaseRow[]`, with each row keyed by column name. `execute()` returns the provider's affected-row count. The optional parameter object defaults to `{}`. Pass an `AbortSignal` as the fourth argument to cancel a request, using `undefined` in the parameter position for statements that take no values. Cancellation of an active command follows the provider's capabilities. A write can already have committed when cancellation arrives.

The generated `DatabaseValue` type is `boolean | number | string | null`. Values are validated against the declared `DbType` before opening a connection.

| Parameter type | JSON value |
| --- | --- |
| Boolean | A boolean. |
| 8-, 16- or 32-bit integer, `Single` or `Double` | A finite number within the declared type's range. |
| `Int64` or `UInt64` | An integer within JavaScript's safe integer range, or a decimal digit string in the full .NET type's range. |
| `Decimal`, `Currency` or `VarNumeric` | An invariant decimal string such as `'12.50'` that fits .NET decimal exactly. |
| Text or XML | A string. |
| `Binary` | Base64 text such as `'AQID'`. |
| `Guid` | A hyphenated GUID string. |
| Date or time | A date like `'2026-03-01'` or a time like `'12:30:00'`. |
| `DateTime`, `DateTime2` or `DateTimeOffset` | An ISO 8601 date and time. Use `Z` or omit the offset for `DateTime` and `DateTime2`. Supply `Z` or an explicit offset for `DateTimeOffset`. |

Results use the provider's CLR column types. The bridge returns 64-bit integers, `BigInteger` and decimals as invariant strings, including SQLite `INTEGER` results. It emits dates, times and GUIDs as strings, binary values as base64 and SQL nulls as JSON `null`. Use unique column aliases in joins and convert provider-specific values to supported scalars in the registered query.

A statement can declare up to 64 parameters. The bridge caps results at 1,024 rows and 128 columns. Parameters and results each have a 256 KiB JSON limit. Grant failures return `forbidden`, payload and result limits return `database_limit`, and invalid parameters or provider errors return `call_failed`. For larger result sets, register a parameterized query that reads one page at a time.

#### Choose a provider and migration dialect

For SQLite, use `Microsoft.Data.Sqlite` and return `new SqliteConnection(connectionString)` as in the example. A `:memory:` connection creates a separate database on each open. Use a file for persistent data or use a named, shared in-memory database with a separate host connection kept open across calls. [SQLite provider versions](https://www.nuget.org/packages/Microsoft.Data.Sqlite/) · [Shared SQLite databases in memory](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/in-memory-databases).

For PostgreSQL, use `Npgsql` and pass `dataSource.CreateConnection` from an app-owned `NpgsqlDataSource`. For MySQL, use `MySqlConnector` and return `new MySqlConnection(connectionString)` or pass `dataSource.CreateConnection` from an app-owned `MySqlDataSource`. Keep a shared data source alive until the app shuts down so its connections can be pooled. [Npgsql usage](https://www.npgsql.org/doc/basic-usage.html) · [Npgsql versions](https://www.nuget.org/packages/Npgsql/) · [MySqlConnector data sources](https://mysqlconnector.net/api/mysqlconnector/mysqldatasourcetype/) · [MySqlConnector versions](https://www.nuget.org/packages/MySqlConnector/).

To apply schema changes through Sharpite, select `DatabaseDialect.Sqlite`, `DatabaseDialect.PostgreSql` or `DatabaseDialect.MySql` and register SQL with `AddMigration`. The first allowed call prepares the database. Call `await app.InitializeDatabaseAsync("notes")` from C# to prepare it before the UI starts. This reports migration failures through a sanitized `InvalidOperationException` that can include the registered database name and migration version. Migrations use unique positive version numbers and run in ascending order. The applied history in `__sharpite_schema_migrations` must match the beginning of the configured list, including the exact SQL text. Keep applied definitions and append new versions. Let the host manage transactions, and run operations that need a separate transaction policy, such as `CREATE INDEX CONCURRENTLY`, through your own deployment workflow. [PostgreSQL index creation](https://www.postgresql.org/docs/current/sql-createindex.html).

SQLite and PostgreSQL apply pending migrations and journal updates transactionally. MySQL migrations require a selected schema and session autocommit. MySQL can commit a schema change during a migration, so Sharpite first records that the migration is in progress. A failed or interrupted migration can leave partial changes. Sharpite blocks further calls that encounter an incomplete migration. Restore a consistent database and journal from backup or reconcile them before resuming. [MySQL DDL and transactions](https://dev.mysql.com/doc/refman/8.4/en/atomic-ddl.html).

### Send HTTP requests from the host

Use `desktop.http.fetch()` when a local page needs the host to make an HTTP request. The host resolves the destination and sends the request outside the webview. Configure the allowed URLs and methods for that window in C#.

```csharp
builder.MainWindow(w => w
    .AllowHttp("https://api.example.com/v1/", "GET", "POST")
    .DenyHttp("https://api.example.com/v1/internal/"));
```

```ts
import { desktop } from '@sharpite/bindings';

const controller = new AbortController();
const response = await desktop.http.fetch('https://api.example.com/v1/items', {
  signal: controller.signal,
});
if (!response.ok) throw new Error(`Request failed with status ${response.status}`);
const items = await response.json();
```

An origin matches all its paths. A path with a trailing slash matches its base path and descendants. A path without a trailing slash matches that exact path. `https://*.example.com/` matches subdomains of `example.com`. The scheme and port must match. Query parameters may accompany a matching request. Omitting methods matches any supported method. `DenyHttp` takes precedence over `AllowHttp`.

The host checks each followed redirect against the destination rules and limits chains to ten redirects. A change of origin drops caller-supplied headers and prevents replay of a request body. Use `redirect: 'manual'` to inspect a redirect response or `redirect: 'error'` to fail on a redirect. The host uses normal TLS validation and makes requests without the webview's cookies.

HTTP error statuses return a `Response` with the original status and body. A denied destination rejects with `forbidden`. Read `response.body` to consume the response as a stream. Use an `AbortSignal` to cancel throughout the request and response, or cancel the response body when it is no longer needed. Replacing the document also cancels its requests.

Request bodies can use the normal `Request` body types, including JSON strings, forms and bytes. Sharpite buffers each request body before sending it. The limit is 16 MiB with the raw binary transport and 512 KiB with the inline transport. The response is streamed in bounded chunks.

### Upload and download files

Use the host to transfer files that are too large to pass through the webview bridge. A local page needs the transfer direction, a matching HTTP grant and a readable source or writable destination. Pass the file's root name and relative path. A document-owned file selection from the native picker can also supply the filesystem grant.

```csharp
builder.AddFileRoot("outbox", outboxDirectory)
    .AddFileRoot("inbox", inboxDirectory)
    .MainWindow(w => w.AllowFileRoot("outbox", FileRootAccess.Read)
        .AllowFileRoot("inbox", FileRootAccess.Write)
        .AllowHttp("https://api.example.com/upload", "POST")
        .AllowHttp("https://api.example.com/export", "GET", "POST")
        .AllowFileTransfers(FileTransferAccess.Upload | FileTransferAccess.Download));
```

```ts
const controller = new AbortController();
const receipt = await desktop.http.uploadFile('outbox', 'report.zip', 'https://api.example.com/upload', {
  headers: { 'Content-Type': 'application/zip' },
  signal: controller.signal,
  onProgress: progress => console.log(progress.transferred, progress.total),
});

const saved = await desktop.http.downloadFile('inbox', 'latest.csv', 'https://api.example.com/export', {
  replace: false,
  signal: controller.signal,
});
```

Uploads send the file as the raw request body. They default to `POST` and also accept `PUT` or `PATCH` when the HTTP grant includes that method. The receipt includes status, final URL, file byte count and response text. Downloads default to `GET`. Supply a string `body` of up to 512 KiB in UTF-8 to send a `POST` request instead. The download result includes status, final URL and bytes written.

Progress includes the bytes in the last chunk, the accumulated bytes, the total when available, the average bytes per second and the upload attempt number. A same-origin redirect that replays an upload starts a new attempt. The host checks redirect destinations and methods again before following them.

The destination's parent directory must exist. Downloads replace an existing file by default. Use `replace: false` to require a new file. The host spools incoming bytes to temporary disk storage and commits the destination after the response completes. An interrupted or unsuccessful download leaves an existing destination intact. The temporary file and destination staging file both need space during the final copy.

An `AbortSignal` cancels a transfer, and replacing the page cancels its active requests. HTTP error statuses reject with an error such as `transfer_http_404`.

### Open local files and reveal them in the file manager

Open an existing file or folder in its default application, or select one or more items in the desktop file manager. Give each local window explicit path grants and choose the operations it needs.

```csharp
builder.MainWindow(w => w
    .AllowOpenerPath(reportPath, OpenerAccess.Open | OpenerAccess.Reveal)
    .AllowOpenerPath(exportsDirectory, OpenerAccess.Reveal, includeDescendants: true)
    .DenyOpenerPath(privateExports, OpenerAccess.Reveal, includeDescendants: true));
```

```ts
const opened = await desktop.opener.openPath(reportPath);
const revealed = await desktop.opener.reveal([reportPath, summaryPath]);
```

Grants match an exact, case-sensitive absolute path by default. Windows accepts drive-qualified paths and normalizes the drive letter. Use `includeDescendants: true` to grant a directory and its descendants. Denies take precedence. Sharpite resolves existing links in paths configured by the host and checks the requested paths for links introduced after configuration. Grant `Open` only where the local page should be able to launch the default handler. Use `Reveal` on its own when a page only needs to show files in the desktop file manager.

A reveal takes up to 64 paths and verifies the entire selection before contacting the desktop. `true` means the request was accepted. `false` means an item was missing or the desktop could not accept the request, such as a Linux desktop without a FileManager1 service. Requests outside the window's grants reject with `forbidden`. C# host code can call `OpenPathAsync` and `RevealPathsAsync` directly.

### Open scoped external URLs

Grant a local window individual URLs it can open in the desktop's default handler. URL grants are independent of file opener grants and `DesktopAccess.Browser`.

```csharp
builder.MainWindow(w => w
    .AllowOpenerUrl("https://support.example.com/guides", includeDescendants: true)
    .DenyOpenerUrl("https://support.example.com/guides/internal", includeDescendants: true)
    .AllowOpenerUrl("mailto:support@example.com"));
```

```ts
const accepted = await desktop.opener.openUrl('mailto:support@example.com');
```

An exact grant includes any query and fragment. Descendant grants require a URL with an authority and no query or fragment. They match the same scheme, authority and port and stay within the configured path. Deny rules take precedence. Embedded credentials, local-file URLs and browser-internal schemes are rejected. A valid URL outside the grants rejects with `forbidden`. The result indicates whether the desktop accepted the request. The system chooses the handler. Trusted C# host code can call `OpenExternalUriAsync` directly.

### Open with a registered application

Register a trusted absolute application path from C# under a case-sensitive name. Use an installed `.exe` on Windows, a `.desktop` file on Linux, or an `.app` bundle on macOS. Pair the name with each path or URL the local window can open. Use the same exact or descendant scope rules as the default opener. Named denies take precedence for that application.

```csharp
builder.RegisterOpener("reader", readerApplicationPath);
builder.MainWindow(w => w
    .AllowOpenerPathWith("reader", reportsDirectory, includeDescendants: true)
    .DenyOpenerPathWith("reader", privateDirectory, includeDescendants: true)
    .AllowOpenerUrlWith("reader", "https://support.example.com/guide"));
```

```ts
const requested = await desktop.opener.openPathWith(reportPath, 'reader');
const opened = await desktop.opener.openUrlWith('https://support.example.com/guide', 'reader');
```

The page supplies the registered name and a target. The host chooses the application path. Keep application paths under trusted control. Windows matches the executable to a handler registered for the URL scheme or file extension. Its named file route requires an existing file with an extension. The selected Linux desktop entry or macOS app must accept the requested target. A missing or incompatible application returns `false`. A valid request outside its named grants rejects with `forbidden`. Trusted C# code can call `OpenPathWithAsync` and `OpenExternalUriWithAsync` directly. [Tauri Opener 2.7.3](https://v2.tauri.app/release/opener/v2.7.3/).

### Remember native file selections

Opt in per named local window with `PersistPickedFileSelections()`. A successful scoped native open or save dialog saves the selection in private application data. The selection retains its original read, write, watch and directory-depth limits. The regular dialog APIs that return paths continue to use their existing behavior.

```csharp
builder.MainWindow(w => w.AllowDesktop(DesktopAccess.Dialogs)
    .AllowPickedFiles(FileRootAccess.Read)
    .AllowPickedFolders(FileRootAccess.Read, allowRecursive: true)
    .PersistPickedFileSelections());
```

```ts
const remembered = await desktop.fs.restoreSelections();
const item = remembered.find(entry => entry.kind === 'file' && entry.selection);
if (item?.selection) {
  const { root, path } = item.selection;
  const contents = await desktop.fs.readTextFile(root, path);
}
```

Use a stable app identity and window name across launches. A restored selection gets a fresh document root token. The remembered ID stays stable and is also returned as `persistentId` on new scoped picks. If the path is missing, redirected through a new link, or outside current picker policy, the entry has `selection: null`. A recursive folder can reopen with a shallower grant when the app narrows its policy. A saved destination can reopen before its file exists.

Call `desktop.fs.forgetSelection(id)` to remove the record and revoke the calling document's roots, open file operations, watches and asset URLs for it. Restoring again or reopening the app will skip a forgotten selection. A separate process that already restored it still owns its current document grants until that document ends. An app with `AllowFileAssets()` can issue a fresh asset URL for a restored readable file.

### Work with files in a named root

Register an existing app-controlled directory, then give the local page only the operations it needs. Keep the root and its parent directories under trusted local control. Each request uses a root name and a relative path with `/` separators. Pass an empty path to list, inspect or watch the root itself. Sharpite checks the grant before accessing a path, rejects parent traversal and symbolic links, and keeps absolute host paths out of directory entries and watch events.

```csharp
var workspace = Directory.CreateDirectory(Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "org.example.editor", "workspace"));

builder.AddFileRoot("workspace", workspace.FullName)
    .MainWindow(w => w.AllowFileRoot("workspace", FileRootAccess.ReadWrite | FileRootAccess.Watch));
```

```ts
import { desktop } from '@sharpite/bindings';

await desktop.fs.mkdir('workspace', 'drafts', true);
await desktop.fs.writeTextFile('workspace', 'drafts/note.txt', 'First draft\n');
const note = await desktop.fs.readTextFile('workspace', 'drafts/note.txt');

const changes = desktop.fs.watch('workspace', 'drafts', true);
await changes.next(); // The first item reports that the watcher is ready.
await desktop.fs.writeTextFile('workspace', 'drafts/note.txt', 'More notes\n', 'append');
for await (const change of changes) {
  console.log(change.kind, change.path);
  break; // Leaving the loop releases the watcher.
}
```

- `Read` enables metadata, listings and file reads. `stat()` returns `null` for a missing item. `readTextFile()` decodes UTF-8. `readFile()` returns an `ArrayBuffer` up to the bridge limit of 16 MiB for binary assets or 512 KiB for inline delivery. Use `readChunks()` to stream larger files with backpressure.
- `Write` enables directory creation and file writes. `writeFile()` accepts an `ArrayBuffer` or a typed-array view. Write modes are `replace` (the default), `create` (fail if the path exists) and `append`. Writes use a temporary sibling file and commit only after the new contents are ready. `copyFile()` also requires `Read` and keeps an existing destination unless you opt into replacement.
- `Delete` enables removal and, combined with `Write`, renaming. `rename()` stays within the named root and requires an unused destination. `remove()` returns `false` for a missing item. Recursive directory removal requires an explicit `true`. The root itself is protected from removal or rename.
- `Watch` and `Read` together enable file and directory change streams. An `overflow` item tells the page to rescan. Breaking out of the loop, calling `return()` or retiring the document releases the watcher.

Text operations are limited to 512 KiB of UTF-8, excluding transport encoding. The binary write limit is 16 MiB with raw uploads and 512 KiB with inline delivery. Listings hold up to 4096 entries. A denied operation rejects with `forbidden`, a missing required file with `fs_not_found`, and a filesystem error with `fs_io`.

#### Watch one or more paths

Pass one path or a list of paths under the same root to `fs.watch()`. Directory watches are nonrecursive unless you pass `{ recursive: true }` or the boolean `true`. A file watch follows the pathname, so it continues reporting changes when the file is replaced or recreated. You can also watch a file that has yet to be created if its parent directory exists.

```ts
const changes = desktop.fs.watch('workspace', ['settings.json', 'drafts'], {
  recursive: true,
  debounceMs: 200,
});
await changes.next(); // All paths are ready.
for await (const change of changes) {
  console.log(change.kind, change.path, change.oldPath);
}
```

By default, the stream delivers changes as the host receives them. Set `debounceMs` to collect updates in delivery windows of up to 30 seconds and collapse consecutive identical reports. The first item is `ready`. Its path is empty for a group or the root itself. A rename exposes both paths when both are covered by the watch. A move across the watch boundary reports the affected watched path. Operating systems can report moves as separate creation and deletion events. Each document can hold up to 16 watched paths across its streams.

#### Open a file handle

Use `fs.open()` to seek, patch, or write a file in bounded chunks. The default access is `read`. Request `write` or `readWrite` for updates and grant the corresponding permissions on the root. The path must exist unless you specify `create: 'ifMissing'` or `create: 'exclusive'`. Exclusive creation fails when the path exists. Creation and `truncate: true` require write access. In-place writes and truncation require a regular file with one hard link.

```ts
const file = await desktop.fs.open('workspace', 'drafts/note.txt', { access: 'readWrite', append: true });
try {
  await file.write(new TextEncoder().encode('More notes\n'));
  await file.seek(0);
  console.log(new TextDecoder().decode(await file.read(4096)));
} finally {
  await file.close();
}
```

Each `read(length)` or `write(chunk)` transfers up to 512 KiB. Read results can be shorter at end of file, and an empty buffer signals that no bytes remain. For large writes, await each `write(chunk)` as the data arrives. The handle serializes its operations in call order. `stat()` and `seek(offset, 'end')` require read access. `truncate(length)` resizes the open file and preserves its current position. Use `fs.truncate(root, path, length)` to resize an existing file without keeping a handle. Both truncate methods default to zero bytes.

With `append: true`, the operating system writes at the end of the open file for each write, even if another handle extends the file. The default access for append is `write`. Use `readWrite` to also read or inspect the file. Appending preserves the handle's read and seek position. Append handles reject `truncate: true` when opened and `truncate()` after opening.

Handle writes take effect as their calls complete. Use `writeFile()` for an atomic replacement within the whole-file transfer limit. Each document can hold up to 16 handles. Close a handle to wait for queued operations and release it. Document retirement also releases its handles.

### Open WebSockets from the host

Grant the local page access to the WS or WSS destinations it needs. `AllowWebSocket` and `DenyWebSocket` match scheme, host, port and path independently of HTTP grants. A trailing slash includes the base path and its descendants. Use `*.` before a DNS host to match subdomains. A matching deny wins, and the client rejects redirects before another destination can be contacted.

```csharp
builder.MainWindow(w => w
    .AllowWebSocket("wss://updates.example.com/events/")
    .DenyWebSocket("wss://updates.example.com/events/internal/"));
```

```ts
import { desktop } from '@sharpite/bindings';

const controller = new AbortController();
const socket = await desktop.webSocket.connect('wss://updates.example.com/events/live', {
  protocols: ['events.v1'],
  signal: controller.signal,
});

await socket.send('subscribe');
for await (const message of socket.messages) {
  if (message.type === 'text') console.log(message.data);
  if (message.type === 'close') console.log(message.code, message.reason);
}
```

The host uses standard TLS validation, sends no webview cookies, and rejects request headers that override the destination or control the WebSocket handshake. Use the `protocols` option for subprotocol negotiation and read `socket.protocol` for the result. The `headers` option supplies other request headers.

`send()` accepts text, `ArrayBuffer` or a typed-array view. Incoming `text` and `binary` items contain complete messages, including reassembled fragments. The limit is 512 KiB per message and 16 concurrent connections per document. Read messages with one iterator to apply backpressure. A pending read can stay open while the server is idle.

Set `window.WebSocketMessageLimit(65536)` in C# to reduce the incoming and outgoing limit for new connections in that window. This setting grants no network access. The page can lower the limit further with `maxMessageSize` in the connection options. Both limits use bytes, including UTF-8 encoding for text. An oversized inbound message ends the stream with `binary_limit`.

| Connection option | Range | Effect |
| --- | --- | --- |
| `readBufferSize` | 256 to 131072 bytes | Size of the host's read buffer, capped by the message limit. The default is 16 KiB. |
| `sendFragmentSize` | 256 to 524288 bytes | Split larger writes into fragments without changing the message boundary. |
| `maxWriteBufferSize` | 1 byte to 16 MiB | Bound outstanding sends in this client. The default is 16 MiB. A full queue rejects the new send with `write_buffer_full`. At most 32 writes can be pending. |
| `keepAliveIntervalMs`, `keepAliveTimeoutMs` | 1000 to 300000 ms each | Configure the .NET heartbeat. Supply both to request automatic PING and detect a missing PONG. Keep reading messages so the client can process control frames. Omit both to use the runtime defaults. |

Call `await socket.close()` to send a close frame, then keep reading for the peer's `close` item. Call `socket.abort()`, abort the original signal, or exit the `for await` loop to stop immediately. Sharpite also closes the connection when its document is replaced or retired.

### Run a registered command

Register an executable in C# and grant operations by name to the local windows that need it. Provide an absolute path for an installed tool or a path relative to the installed app for a bundled sidecar. Sharpite uses an argument list and launches the executable directly.

```csharp
var executable = OperatingSystem.IsWindows() ? "sidecars/catalog-info.exe" : "sidecars/catalog-info";
builder.RegisterCommand("catalogInfo", executable, command =>
{
    command.FixedArguments = ["--summary"];
    command.ValidateArguments = args => args is ["books"] or ["music"];
});
builder.MainWindow(window => window.AllowCommand("catalogInfo", ShellAccess.Execute));
```

The page can supply only the arguments accepted by the validator. A registration without a validator accepts an empty argument list. The executable, fixed arguments, working directory and environment come from the host configuration. Set `WorkingDirectory` to change the default executable directory and add values to `Environment` to pass them explicitly. The child receives Windows `SystemRoot` when available. A registered executable runs with the app user's operating-system permissions.

```ts
const result = await desktop.shell.execute('catalogInfo', { args: ['books'] });
const description = new TextDecoder().decode(result.stdout);
if (result.code !== 0) console.error(new TextDecoder().decode(result.stderr));
```

Grant `ShellAccess.Spawn` to receive a process with a PID and an async `events` iterator. Read `stdout` and `stderr` events as byte chunks and the final `exit` event as the operating-system exit code. Consume the iterator while the child runs so it can continue writing output. `ShellAccess.Write` grants `write()` and `closeInput()`. `ShellAccess.Kill` grants an explicit `kill()` call and lets you continue reading through the exit event. Returning from the iterator, calling `abort()`, aborting the supplied `AbortSignal` or unloading the page ends the document-owned process session.

Each document can run up to eight commands at a time. `execute()` collects up to 4 MiB across both output streams. Use `spawn()` for larger output or interactive input. Input writes accept strings or byte views up to 64 KiB per call.

Publish the sidecar for the same OS and architecture as the app. Set `SharpiteSidecarDirectory` to the prepared directory. Sharpite copies the full tree under `sidecars/` in both build and publish output, including runtime files used by self-contained sidecars.

```xml
<PropertyGroup>
  <SharpiteSidecarDirectory>tools</SharpiteSidecarDirectory>
</PropertyGroup>
```

Preserve executable permissions when packaging for Linux or macOS. The command registration resolves the path from the installed app directory when the host is built.

### Exiting with a status code

Grant `DesktopAccess.AppExit` to a trusted local page to allow `desktop.app.exit(42)`. Both `desktop.app.exit()` and `app.Exit()` use zero by default. Supply an integer in the signed 32-bit range. Values from 0 to 255 have portable process status semantics.

Sharpite stops the desktop host and its hosted services through the normal shutdown path. The calling page closes during shutdown. The first accepted exit or restart request determines the outcome. Dispose the app after `Run()` returns as usual. If your entry point returns an integer, return `Environment.ExitCode` after disposal to pass the requested status to the operating system. [Exit code behavior in .NET](https://learn.microsoft.com/en-us/dotnet/api/system.environment.exitcode).

### Restarting the app

Save pending edits before calling `await app.RestartAsync()` in C#. The task completes once the request is scheduled. Sharpite closes the windows, stops hosted services, disposes document scopes and the service provider, and releases single-instance ownership before launching a replacement. A shutdown or launch failure can propagate from `app.Run()`.

Grant `DesktopAccess.AppRestart` to a trusted local page to allow `desktop.app.restart()`. The call takes no arguments. Save any pending changes first because the calling document closes during shutdown. The replacement receives the original process arguments and the working directory captured when the app was built. Standard apphost executables and `dotnet app.dll` launches are supported. In `sharpite dev`, the supervisor starts the replacement after the child exits and keeps the existing development server alive.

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
- Use `SetSizeConstraints` or `WindowOptions.SizeConstraints` to set independent limits on the content area. Once configured, the paired minimum and maximum setters also use content dimensions. Each call to `setSizeConstraints` replaces all four limits. Omitted dimensions use the system default, and `null` clears every app-set limit. For example, `await desktop.window.setSizeConstraints({ minWidth: 480, maxHeight: 720 })` leaves the other two dimensions free.
- The [HTML example](../../../../samples/Sharpite.Demo/frontend/main.js) shows how to zoom, toggle fullscreen and pick a folder.
- Native pickers and print dialogs can stay open longer than the ordinary 30-second bridge deadline.
- Check [platform support](../reference/implementation.md) before relying on OS-specific behavior.
