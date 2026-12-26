using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

/// <summary>A capability requested through the browser's own web APIs.</summary>
public enum WebViewPermission
{
    /// <summary>Capture audio from a microphone.</summary>
    Microphone,
    /// <summary>Capture video from a camera.</summary>
    Camera,
    /// <summary>Read geographic location in WebView2.</summary>
    Geolocation,
    /// <summary>Use the web Notifications API in WebView2.</summary>
    Notifications,
    /// <summary>Read the system clipboard using the WebView2 browser API.</summary>
    ClipboardRead
}

/// <summary>Policy for a webview permission request. The OS can independently restrict access.</summary>
public enum WebViewPermissionDecision
{
    /// <summary>Leave the request to the webview, including its normal prompting behavior.</summary>
    Default,
    /// <summary>Allow requests from the configured origin while its document is current.</summary>
    Allow,
    /// <summary>Deny requests in this window, including requests from other origins.</summary>
    Deny
}

public sealed partial class WindowOptions
{
    internal WebViewPolicy WebPermissions { get; private set; }

    /// <summary>Configures a native browser permission for this system webview.</summary>
    /// <param name="permission">The browser capability. This is separate from Sharpite desktop grants.</param>
    /// <param name="decision">The decision to apply, or Default to remove an override.</param>
    /// <returns>This configuration.</returns>
    /// <remarks>Windows supports all five permissions. WKWebView on macOS 12 and later and
    /// WebKitGTK support camera and microphone. On Linux, only packaged app pages can receive
    /// an allow decision. Never grant untrusted content silent access to a device.</remarks>
    public WindowOptions SetWebViewPermission(WebViewPermission permission, WebViewPermissionDecision decision)
    {
        if (!Enum.IsDefined(permission)) throw new ArgumentOutOfRangeException(nameof(permission));
        if (!Enum.IsDefined(decision)) throw new ArgumentOutOfRangeException(nameof(decision));
        WebPermissions = WebPermissions.With(permission, decision);
        return this;
    }
}

// Capture by value when the window opens. Later changes to the builder cannot
// widen a running window's authority or change the profile it was assigned.
internal readonly record struct WebViewPolicy(
    WebViewPermissionDecision Microphone, WebViewPermissionDecision Camera,
    WebViewPermissionDecision Geolocation, WebViewPermissionDecision Notifications,
    WebViewPermissionDecision ClipboardRead)
{
    internal WebViewPolicy With(WebViewPermission kind, WebViewPermissionDecision decision) => kind switch
    {
        WebViewPermission.Microphone => this with { Microphone = decision },
        WebViewPermission.Camera => this with { Camera = decision },
        WebViewPermission.Geolocation => this with { Geolocation = decision },
        WebViewPermission.Notifications => this with { Notifications = decision },
        WebViewPermission.ClipboardRead => this with { ClipboardRead = decision },
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    internal bool UsesWindowsFeatures => Geolocation != 0 || Notifications != 0 || ClipboardRead != 0;
    internal bool AllowsCapture => Camera == WebViewPermissionDecision.Allow || Microphone == WebViewPermissionDecision.Allow;
    internal bool GrantsAccess => AllowsCapture || Geolocation == WebViewPermissionDecision.Allow ||
        Notifications == WebViewPermissionDecision.Allow || ClipboardRead == WebViewPermissionDecision.Allow;
    internal string Fingerprint => $"{(int)Microphone}{(int)Camera}{(int)Geolocation}{(int)Notifications}{(int)ClipboardRead}";

    internal WebViewPermissionDecision Decide(string kind) => kind switch
    {
        "microphone" => Microphone,
        "camera" => Camera,
        "camera+microphone" when Microphone == Camera => Camera,
        "camera+microphone" when Microphone == WebViewPermissionDecision.Deny ||
            Camera == WebViewPermissionDecision.Deny => WebViewPermissionDecision.Deny,
        "camera+microphone" => WebViewPermissionDecision.Default,
        "geolocation" => Geolocation,
        "notifications" => Notifications,
        "clipboard-read" => ClipboardRead,
        _ => WebViewPermissionDecision.Deny
    };
}

public sealed partial class Window
{
    private readonly WebViewPolicy webPermissions;
    private readonly Uri permissionOrigin;

    private void CheckWebViewPermissions()
    {
        if (webPermissions == default) return;
        if (app.Backend != WebViewBackend.System)
            throw new PlatformNotSupportedException("Browser permission overrides require the system webview.");
        if (!Native.Windows && webPermissions.UsesWindowsFeatures)
            throw new PlatformNotSupportedException("Geolocation, notifications and clipboard read overrides require WebView2.");
        if (OperatingSystem.IsMacOS() && !OperatingSystem.IsMacOSVersionAtLeast(12))
            throw new PlatformNotSupportedException("WKWebView media permission overrides require macOS 12 or later.");
        if (webPermissions.GrantsAccess && (Options.DisplayOnly || Options.Remote is null && app.Assets.DevelopmentRoot is not null))
            throw new InvalidOperationException("Browser grants are unavailable for display-only content and local development sessions.");
        if (OperatingSystem.IsLinux() && webPermissions.AllowsCapture &&
            (Options.Remote is not null || Options.ResourceSchemeName is not null || app.LocalhostOrigin is not null))
            throw new InvalidOperationException("WebKitGTK media grants require a packaged local app page.");
        try
        {
            if (Native.sp_webview_permission_version() == 1) return;
        }
        catch (EntryPointNotFoundException) { }
        throw new PlatformNotSupportedException("Update the Sharpite native adapter to configure browser permissions.");
    }

    internal int BrowserPermission(string kind, string source)
    {
        if (kind == "enabled") return webPermissions == default ? 0 : 1;
        var decision = webPermissions.Decide(kind);
        if (decision != WebViewPermissionDecision.Allow) return (int)decision;
        // A remote window can navigate away. Neither the old document nor an
        // unrelated subframe may borrow the configured origin's grant.
        return location is { UserInfo.Length: 0 } current && WebOrigin.Matches(current, permissionOrigin) &&
            Uri.TryCreate(source, UriKind.Absolute, out var request) && request.UserInfo.Length == 0 &&
            WebOrigin.Matches(request, permissionOrigin)
            ? (int)WebViewPermissionDecision.Allow : (int)WebViewPermissionDecision.Deny;
    }
}

internal static partial class Native
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_webview_permission_version();
}
