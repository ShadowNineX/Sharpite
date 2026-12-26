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
