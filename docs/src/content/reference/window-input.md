# Pointer pass-through and window focus

Use a borderless companion to show information over another window. Keep a tray action or keyboard shortcut in the host so the user can restore interaction even when the overlay ignores clicks.

```csharp
builder.Window("overlay", window => window.OwnedBy("main")
    .Borderless().Size(300, 180).Navigate("/overlay.html")
    .AllowWindowInputChanges());
```

The opt-in grant allows only the calling local page to change these two input settings. Existing `DesktopAccess.Window` and decoration grants do not enable them. Remote pages cannot use the grant.

```ts
import { desktop } from './sharpite/bindings.js';

await desktop.window.setIgnoreCursorEvents(true);
// Request keyboard focus changes separately on desktops that support them.
```

From a host action, call `overlay.SetIgnoreCursorEvents(false)` and `overlay.SetFocusable(true)` on the UI thread to restore the normal behavior. Restoring eligibility does not itself activate a window. A request can fail if the desktop cannot honor the operation. Keep the two changes independent in your error handling.

| Desktop | Pointer input | Keyboard focus |
| --- | --- | --- |
| Windows | Enables layered pass-through on the native window and restores its previous input style on disable. A window that already uses a conflicting layered style rejects the request. | Uses the non-activation style. Explicit activation by application code is still possible. |
| macOS | AppKit ignores mouse events for the window. | A regular window can stop accepting key and main status. Notch panels have separate focus behavior. |
| Linux X11 | A borderless GTK window can empty and restore its input region. Decorations owned by a window manager are outside that region. | GTK requests a policy from the window manager. Existing focus can remain until another window activates. |
| Linux native Wayland | A borderless GTK window can empty and restore its input region. The change takes effect when the compositor commits the surface. | The compositor owns keyboard focus. GTK 3's Wayland backend does not implement these focus hints. |

These controls do not grant access to input in other applications. An overlay does not need to read any events delivered to the window underneath it.

## Read or move the pointer

`window.GetCursorPositionAsync()` reads the pointer in the same desktop coordinates as the display API. The result uses physical pixels on Windows and desktop points on Linux and macOS.

`window.SetCursorPositionAsync(x, y)` uses logical coordinates from the top left of the content area. The window must be visible and active, and the pointer must already be inside it. Use the returned boolean to confirm the move. Native Wayland returns `null` for reads and `false` for moves.

Grant `AllowCursorPositionRead()` or `AllowWindowCursorPositionChanges()` independently to a trusted local page. The corresponding calls are `desktop.window.getCursorPosition()` and `desktop.window.setCursorPosition(x, y)`.

## Grab the cursor in the active window

Call `await window.SetCursorGrabAsync(true)` from a trusted host action while the cursor is over the active window. Windows confines it to the client rectangle. macOS holds it at its current position and the mouse can still produce relative movement. Linux returns `false` for this request. Call the same method with `false` to release the grab.

Press Escape to release the cursor. Losing foreground ownership, hiding or closing the window, and quitting also release it. An app must request a new grab after a release. Windows leaves an existing clip from another program in place. The Win32 clip API reports rectangles, so another program applying the identical rectangle is indistinguishable from the original grab.

Grant `AllowWindowCursorGrab()` to a trusted local page for `desktop.window.setCursorGrab(enabled)`. Its grab belongs to the current document and is released on retirement. Use a user-initiated control and provide a visible way to release it.

[Tauri cursor grab](https://docs.rs/tauri/2.13.1/tauri/window/struct.Window.html#method.set_cursor_grab) · [Win32 ClipCursor](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-clipcursor) · [Core Graphics cursor association](https://developer.apple.com/documentation/coregraphics/cgassociatemouseandmousecursorposition(_:)).

## Set the native content cursor

Call `await window.SetCursorIconAsync(WindowCursorIcon.Crosshair)` to request a system cursor over the window content. Pass `null` to return to the webview and desktop’s normal cursor selection, including CSS on the page. Shapes depend on the platform and theme. If a shape is unavailable, the call returns `false` and leaves the previous setting in place.

Use `await window.SetCursorVisibleAsync(false)` to hide the cursor over the window content and `true` to restore it. Changing visibility preserves the selected shape. The system continues to control the cursor outside the content area.

For a trusted local page, grant `AllowWindowCursorIconChanges()` for `desktop.window.setCursorIcon('crosshair')` and `AllowWindowCursorVisibilityChanges()` separately for `desktop.window.setCursorVisible(false)`. The document’s changes revert to the host settings on navigation. X11 Chromium uses a separately owned native child. Style its document cursor through CSS.

[Tauri cursor shapes](https://v2.tauri.app/reference/javascript/api/namespacewindow/#cursoricon) · [Win32 client cursor routing](https://learn.microsoft.com/en-us/windows/win32/menurc/wm-setcursor) · [AppKit NSCursor](https://developer.apple.com/documentation/appkit/nscursor).

## Start a resize from a custom handle

Call `await window.StartResizeDraggingAsync(WindowResizeEdge.BottomRight)` from C# while the user holds the primary mouse button inside an eligible window. Any of the four edges or four corners can start a native interactive resize on Windows and GTK Linux. The window must be visible, resizable, and under the pointer. The window manager completes the gesture after the call accepts it.

For a trusted local page, grant `AllowWindowResizeDragging()`. Call the generated method from the custom handle’s primary pointer-down handler. The result is `false` when the window or desktop cannot accept the request. Wayland also requires a compositor-accepted pointer grab. macOS exposes ordinary window resizing through its native frame and returns `false` for this directional request.

```ts
handle.addEventListener('pointerdown', event => {
  if (event.button === 0) void desktop.window.startResizeDragging('bottomRight');
});
```

[Tauri directional resizing](https://v2.tauri.app/reference/javascript/api/namespacewindow/#startresizedragging) · [GTK interactive resize](https://docs.gtk.org/gtk3/method.Window.begin_resize_drag.html) · [Tao platform support](https://docs.rs/tao/0.38.0/tao/window/struct.Window.html#method.drag_resize_window).
