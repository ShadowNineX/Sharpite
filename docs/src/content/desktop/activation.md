# Single-instance activation and deep links

Choose a stable app ID, pass the command-line arguments to `SharpiteApp.CreateBuilder(args)` and opt in to forwarding.

## Forward launches

```csharp
using Sharpite;

var builder = SharpiteApp.CreateBuilder(args)
    .Identity("org.example.myapp", "My App")
    .UseSingleInstance()
    .DeepLink("myapp");
using var app = builder.Build();
app.Activated += arguments => { /* handle a later launch */ };
app.DeepLinkOpened += link => { /* validate and handle the URL */ };
var initial = app.GetInitialArguments();
// Read initial links after native startup (for example, in WindowReady).
app.Run();
```

Subsequent launches forward their full argument list to the first instance for the same app ID and OS user, then exit. Callbacks run on the UI thread after the main window is ready. `activation.activated` and `activation.deepLink` are also broadcast to eligible subscribed web documents. Treat every argument and URL as untrusted input. Scheme recognition does not register a handler or validate application-specific URL contents.

Forwarded launches are limited to 128 arguments and 64 KiB in total. The activation endpoint only accepts clients from the same user. If forwarding fails, startup reports an error.

## Register a protocol

Use `DeepLinkManifest` to generate the declaration your installer needs. These helpers return strings. Your packaging step installs them. Sharpite leaves the registry, desktop entries and default handlers untouched.

```csharp
var msix = DeepLinkManifest.Windows("myapp");
var desktopEntry = DeepLinkManifest.Linux("myapp", "/opt/myapp/MyApp");
var plist = DeepLinkManifest.MacOS("myapp");
```

- On Windows, insert the Windows fragment in the MSIX application's `Extensions`, with the `uap` namespace declared. For unpackaged apps, use your installer to register the protocol and invoke the executable with the URL as one argument.
- On Linux, put the generated `Exec` and `MimeType` lines in a complete `[Desktop Entry]` file and install it through your packaging system.
- On macOS, add the generated dictionary to `CFBundleURLTypes` in the bundle’s `Info.plist`. Finder open-URL Apple events received before main window readiness appear in `GetInitialDeepLinks()`. Read the getter in `WindowReady`. Later events raise `DeepLinkOpened`.

## Handle links in a page

Local windows granted `DesktopAccess.Activation` can read `desktop.activation.getInitialArguments()` and `getInitialDeepLinks()`. Use `onActivated` and `onDeepLink` for subsequent launches. Up to 128 events per kind are buffered while a granted window waits for a listener. The buffer expires with the document.
