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
