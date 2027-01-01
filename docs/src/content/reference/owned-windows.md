# Owned windows

Use `OwnedBy` for a nonmodal inspector or palette. Define the owner first. The default `main` window is available before additional window definitions.

```csharp
using var app = SharpiteApp.CreateBuilder(args)
    .MainWindow(w => w.Title("Drawing"))
    .Window("palette", w => w.OwnedBy("main").Navigate("/palette.html").Size(300, 450))
    .Build();
app.Run();
```

While the app is running, call `app.OpenWindow("colors", w => w.OwnedBy("palette").Navigate("/colors.html"))` on the UI thread. A companion may itself own another window. Names are case-sensitive. An unknown, closing or self-referencing owner fails before a new window opens. Use `window.Owner` to read the relationship.

Windows uses a Win32 owner. GTK sets the transient parent, so placement and stacking depend on the window manager. AppKit adds a child above its parent and moves the child with it. These are separate native windows. No page, event subscription, binding authorization or desktop grant is inherited from the owner.

Canceling the owner's `Closing` event keeps the relationship. A close that hides the main window in the tray also retains ownership. On an accepted close Sharpite detaches the companions and requests a normal close for each. A companion can cancel its own close and continue independently with a null owner. App shutdown bypasses these cancellation handlers.

## Use a native Windows owner

Trusted host code can call `app.OpenWindow("tool", w => w.OwnedByNativeWindow(ownerHwnd))` on the Sharpite UI thread. The handle must identify a live top-level window created by the same process on that thread; it must not be a Sharpite window. Use `OwnedBy` for an owner managed by Sharpite. A native owner requires WebView2 and cannot be combined with `OwnedBy`.

Keep the owner alive through creation. When Windows destroys the owned window after its native owner closes, Sharpite raises `Closed` without a cancellable `Closing` notification. `Window.Owner` tracks Sharpite windows and is null for a native owner.

## Use a cooperative Windows owner

For an owner on another UI thread or in a cooperating process, call `OwnedByNativeWindow(ownerHwnd, expectedProcessId, ownerLifetime)`. Supply the expected process ID from the owner and a cancellable token that your host signals when it retires the owner window or the owner process exits. Both UI threads must continue pumping messages. Keep the owner HWND live until Sharpite finishes creating the window.

Windows can detach an owned window when its owner on another UI thread closes. The lifetime token lets Sharpite retire its own window on the app UI thread. It raises `Closed` without a cancellable `Closing` notification. This workflow requires Windows WebView2 and creates a top-level window. [Win32 owned windows](https://learn.microsoft.com/en-us/windows/win32/winmsg/window-features#owned-windows) · [Microsoft cross-thread window relationships](https://devblogs.microsoft.com/oldnewthing/20130412-00/?p=4683).

## Embed a WebView2 child in a native Windows window

Trusted host code on the Sharpite UI thread can embed a companion in a live, non-Sharpite parent HWND that the same process created on that thread.

```csharp
var preview = app.OpenWindow("preview", w => w.EmbedInNativeWindow(parentHwnd, 12, 12, 480, 320));
await preview.SetNativeChildBoundsAsync(12, 12, 600, 400);
```

The coordinates and size use logical pixels relative to the parent's client area. Update them when the host layout or DPI changes. Windows clips the child to its parent, and the host keeps the HWND alive for the life of the child. Destroying the parent forces removal and fires `Closed` without a cancellable `Closing` event. The child uses WebView2 and cannot use top-level placement, fullscreen, caption buttons or owned-window configuration. [Win32 child windows](https://learn.microsoft.com/en-us/windows/win32/winmsg/window-features#child-windows).

You can open the child while the parent is hidden. The webview becomes visible when the parent is shown. If you call `Hide()` on the child, it stays hidden until you call `Show()` on it.
