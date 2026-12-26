---
title: Window state persistence
---

# Window state persistence

Window state persistence is opt-in. `PersistState()` remembers normal size, position and maximized state; `PersistState(WindowStateParts)` selects individual parts. Existing applications do not write placement files unless they enable persistence or explicitly call a window's manual save API.

For a window that should be saved and restored only when the application requests it, disable both automatic operations while still selecting the parts it may persist:

```csharp
var builder = SharpiteApp.CreateBuilder(args)
    .MainWindow(window => window.PersistState(WindowStateParts.Size | WindowStateParts.Position))
    .Window("preview", window => window.ConfigureStatePersistence(
        WindowStateParts.Size | WindowStateParts.Visible,
        restoreOnStartup: false, saveOnClose: false));
using var app = builder.Build();
app.Run();
```

Once the windows are open, call `SaveWindowStatesAsync` or `RestoreWindowStatesAsync` from app code. These operations dispatch to the UI thread, consider only currently open windows with configured state parts, and return a dictionary of names to success flags. A filter narrows the operation further:

```csharp
var saved = await app.SaveWindowStatesAsync(new WindowStateBatchOptions
{
    Names = ["preview"],
    Parts = WindowStateParts.Size | WindowStateParts.Visible
});
bool savedPreview = saved.TryGetValue("preview", out var ok) && ok;
await app.RestoreWindowStatesAsync(new WindowStateBatchOptions { Names = ["preview"] });
```

`Names = null` selects all configured open windows. An empty list selects none. Requested parts are intersected with each window's configured parts; a selected window reports false when no requested part could be saved or restored. A partial batch save preserves other fields in a valid existing state file. Closed and unconfigured windows are omitted and no files are created for them. The existing per-window `SaveStateAsync`, `RestoreStateAsync` and `ResetStateAsync` remain available, including their manual behavior when automatic persistence is disabled.

The host retains normal bounds when a window is hidden, minimized, maximized or fullscreen. Return a window to normal before manually restoring geometry. On Windows, saved geometry is constrained to available display work areas; on other desktops the window manager may restrict placement. Native Wayland compositors can ignore absolute positions. A hidden main window is not restored hidden without an active tray, so the app remains reachable. Test the desired behavior on each target desktop.
