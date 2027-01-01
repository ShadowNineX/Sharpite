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

For an Android activity, use [intent filters and the mobile deep-link service](../frontend/bindings.md#android-deep-links).

Use `DeepLinkManifest` to generate the declaration your installer needs. These helpers return strings. Your packaging step installs them. Sharpite leaves the registry, desktop entries and default handlers untouched.

```csharp
var msix = DeepLinkManifest.Windows("myapp");
var desktopEntry = DeepLinkManifest.Linux("myapp", "/opt/myapp/MyApp");
var plist = DeepLinkManifest.MacOS("myapp");
```

- On Windows, set `protocols` in [generated MSIX metadata](../reference/publishing.md#generate-the-msix-manifest-and-artwork) or insert the Windows fragment in an authored MSIX application's `Extensions`. Declare `xmlns:uap10="http://schemas.microsoft.com/appx/manifest/uap/windows10/10"` and include `uap10` in the package's `IgnorableNamespaces`. The protocol declaration forwards the URL as one quoted command-line argument to the full-trust app. For unpackaged apps, use your installer to register the protocol and invoke the executable with the URL as one argument.
- On Linux, put the generated `Exec` and `MimeType` lines in a complete `[Desktop Entry]` file and install it through your packaging system.
- On macOS, list the scheme in the manifest for `sharpite bundle app` or add the generated dictionary to `CFBundleURLTypes` in your own bundle’s `Info.plist`. Finder open-URL Apple events received before main window readiness appear in `GetInitialDeepLinks()`. Read the getter in `WindowReady`. Later events raise `DeepLinkOpened`. [macOS packaging](../reference/publishing.md#package-for-macos).

## Handle links in a page

Local windows granted `DesktopAccess.Activation` can read `desktop.activation.getInitialArguments()` and `getInitialDeepLinks()`. Use `onActivated` and `onDeepLink` for subsequent launches. Up to 128 events per kind are buffered while a granted window waits for a listener. The buffer expires with the document.

## Open associated documents

Register each supported extension with `HandleFileExtension`. Read `GetInitialFiles()` when the main window is ready and subscribe to `FileOpened` for later opens. Use `UseSingleInstance()` to receive later Windows and Linux opens in the running process. macOS also delivers file opens from Finder to the running app through AppKit.

The initial list preserves the order and repetitions in the launch arguments. If AppKit also reports a file during startup, Sharpite adds its path only when the exact path is new. Later opens still raise events, including when you reopen the same document.

```csharp
using Sharpite;

var builder = SharpiteApp.CreateBuilder(args)
    .Identity("org.example.notes", "Notes")
    .UseSingleInstance()
    .HandleFileExtension("mynote");
using var app = builder.Build();
app.WindowReady += window =>
{
    if (window.Name == "main")
        foreach (var path in app.GetInitialFiles())
            Console.WriteLine(path);
};
app.FileOpened += path => Console.WriteLine(path);
app.Run();
```

Local windows with `DesktopAccess.Activation` can read `desktop.activation.getInitialFiles()` and subscribe to `desktop.activation.onFileOpened(callback)`. The paths are untrusted launch input. Validate the path and file contents in app code before using them. Receiving a path gives the page no filesystem grant.

Declare the same extensions in your installer metadata. Debian, RPM, Pacman, AppImage, macOS bundle and generated Windows MSIX metadata accept `fileAssociations`. See [file association packaging](../reference/publishing.md#register-file-associations).

## Application actions

Register actions to populate Windows Jump List tasks and the macOS Dock menu. Use a stable app identity and single-instance forwarding so a Windows task can reach the running instance.

```csharp
var builder = SharpiteApp.CreateBuilder(args)
    .Identity("org.example.myapp", "My App")
    .UseSingleInstance()
    .UseAppActions(actions => actions
        .Item("new", "New document", app => Console.WriteLine("New document"))
        .Item("open", "Open document"));

using var app = builder.Build();
app.AppActionInvoked += id => Console.WriteLine(id);
app.Run();
```

Register up to ten unique, case-sensitive IDs. An ID contains at most 64 ASCII letters, digits, hyphens or underscores. Labels are single-line and at most 128 characters. `InitialAppAction` reports a recognized action that launched the process. The optional callback runs for a recognized initial or later action. `AppActionInvoked` reports later actions. Treat launch arguments as untrusted input and validate any data your handler uses.

`SetVisibleAppActionsAsync` replaces the visible tasks with a subset of registered IDs in the requested order. Passing no IDs clears the menu. A trusted local page can use `DesktopAccess.AppActions` with `desktop.appActions.list()`, `getInitial()`, `setVisible(ids)` and `onInvoked(callback)`. The page can choose only among actions registered by the host. A remote page cannot receive this grant.
