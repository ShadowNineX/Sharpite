using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sharpite;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(DesktopPaths))]
[JsonSerializable(typeof(AppInfo))]
[JsonSerializable(typeof(DisplayInfo[]))]
internal partial class DesktopJson : JsonSerializerContext;

public sealed partial class Window
{
    private static readonly Dictionary<string, DesktopMethod> DesktopMethods =
        DesktopMethod.All.ToDictionary(method => method.WireName, StringComparer.Ordinal);

    internal bool Permits(DesktopAccess capability) => Options.Remote is null &&
        capability != DesktopAccess.None && (Options.Access & capability) == capability;

    internal Export? ResolveDesktop(string name, Document sender)
    {
        if (!DesktopMethods.TryGetValue(name, out var method)) return null;
        var access = method.Group switch
        {
            "app" => DesktopAccess.AppInfo,
            "paths" => DesktopAccess.Paths,
            "screen" => DesktopAccess.Displays,
            "window" => DesktopAccess.Window,
            "webView" => DesktopAccess.WebView,
            "dialogs" => DesktopAccess.Dialogs,
            "clipboard" when method.Name == "clipboard.readText" => DesktopAccess.ClipboardRead,
            "clipboard" => DesktopAccess.ClipboardWrite,
            "browser" => DesktopAccess.Browser,
            "notifications" => DesktopAccess.Notifications,
            _ => DesktopAccess.None
        };
        if (!Permits(access)) return null;
        return new(null, true, async (_, args, token) =>
        {
            if (args.GetArrayLength() != method.Arity) throw new ArgumentException("Invalid argument count.");
            return await app.OnUiAsync(() =>
            {
                token.ThrowIfCancellationRequested();
                if (document != sender || !Permits(access)) throw new OperationCanceledException();
                return Execute(method.Name, args);
            }).ConfigureAwait(false);
        });
    }

    private JsonElement Execute(string method, JsonElement args)
    {
        string Text(int index = 0) => DesktopInput.Text(args[index].GetString() ?? throw new ArgumentException("Expected text."));
        int Number(int index = 0) => args[index].GetInt32();
        bool Flag() => args[0].GetBoolean();
        static JsonElement StringResult(string? value) => value is null ? JsonElement.Parse("null")
            : JsonSerializer.SerializeToElement(value, BridgeJson.Default.String);

        switch (method)
        {
            case "app.getInfo": return JsonSerializer.SerializeToElement(app.Info, DesktopJson.Default.AppInfo);
            case "paths.get": return JsonSerializer.SerializeToElement(app.Paths, DesktopJson.Default.DesktopPaths);
            case "screen.getDisplays": return JsonSerializer.SerializeToElement(Native.Displays(Id), DesktopJson.Default.DisplayInfoArray);
            case "window.getState": return JsonSerializer.SerializeToElement(Inspect(), BridgeJson.Default.WindowState);
            case "window.setTitle": SetTitle(Text()); break;
            case "window.setSize": SetSize(Number(), Number(1)); break;
            case "window.setMinSize": SetMinSize(Number(), Number(1)); break;
            case "window.setMaxSize": SetMaxSize(Number(), Number(1)); break;
            case "window.setPosition": SetPosition(Number(), Number(1)); break;
            case "window.center": Center(); break;
            case "window.focus": Focus(); break;
            case "window.show": Show(); break;
            case "window.hide": Hide(); break;
            case "window.minimize": Minimize(); break;
            case "window.maximize": Maximize(); break;
            case "window.restore": Restore(); break;
            case "window.toggleMaximize": ToggleMaximize(); break;
            case "window.close": Close(); break;
            case "window.setAlwaysOnTop": SetAlwaysOnTop(Flag()); break;
            case "window.setResizable": SetResizable(Flag()); break;
            case "window.setFullscreen": SetFullscreen(Flag()); break;
            case "window.toggleFullscreen": ToggleFullscreen(); break;
            case "webView.setZoom": SetZoom(Number()); break;
            case "webView.zoomIn": ZoomIn(); break;
            case "webView.zoomOut": ZoomOut(); break;
            case "webView.resetZoom": ResetZoom(); break;
            case "webView.goBack": GoBack(); break;
            case "webView.goForward": GoForward(); break;
            case "webView.reload": Reload(); break;
            case "webView.print": Print(); break;
            case "dialogs.alert": Native.sp_alert(Id, Text(), Text(1)); break;
            case "dialogs.confirm":
                return JsonSerializer.SerializeToElement(Native.Dialog(Id, DialogKind.Confirm, Text(), Text(1)).Length != 0,
                    BridgeJson.Default.Boolean);
            case "dialogs.pickFile": return StringResult(Native.PickFile(Id));
            case "dialogs.pickFiles":
                return JsonSerializer.SerializeToElement(Native.Dialog(Id, DialogKind.OpenFiles, "Open files", ""),
                    BridgeJson.Default.StringArray);
            case "dialogs.pickFolder": return StringResult(Native.Dialog(Id, DialogKind.OpenFolder, "Choose a folder", "").SingleOrDefault());
            case "dialogs.saveFile": return StringResult(Native.Dialog(Id, DialogKind.SaveFile, "Save file", DesktopInput.FileName(Text())).SingleOrDefault());
            case "clipboard.readText": return StringResult(Native.ReadClipboard());
            case "clipboard.writeText": SharpiteApp.WriteClipboard(Text()); break;
            case "clipboard.clear": SharpiteApp.WriteClipboard(null); break;
            case "browser.openUrl": SharpiteApp.OpenBrowser(Text()); break;
            case "notifications.show":
                if (app.SubmitNotification(Text(), Text(1)) == NotificationResult.Unavailable)
                    throw new PlatformNotSupportedException("The desktop notification service is unavailable.");
                break;
            default: throw new InvalidOperationException("Unknown desktop operation.");
        }
        return JsonElement.Parse("null");
    }
}
