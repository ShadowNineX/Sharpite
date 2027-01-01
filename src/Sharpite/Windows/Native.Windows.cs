using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Sharpite;

[Flags]
internal enum WebView2StartOptions
{
    None = 0,
    SingleSignOn = 1,
    DisableGeneralAutofill = 2,
    FluentOverlayScrollbars = 4,
    DisableJavaScript = 8,
    InPrivate = 16,
    DisableDownloads = 32,
    DisableZoomControls = 64,
    DisableBrowserAcceleratorKeys = 128,
    UniquePrivateProfile = 256,
    DisableSwipeNavigation = 512,
    EnableSwipeNavigation = 1024,
    DisablePasswordAutosave = 2048,
    EnablePasswordAutosave = 4096,
    DisableNonClientRegions = 8192,
    EnableNonClientRegions = 16384,
    CompositionMask = 32768,
    NonClientRegions = DisableNonClientRegions | EnableNonClientRegions,
}

internal static partial class Native
{
    [SupportedOSPlatformGuard("windows10.0.14393")]
    internal static bool Windows => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial nint sp_webview_module();
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf16)]
    internal static partial int sp_webview_attach(int id, nint parent, string url, string initJs,
        int transparent, int borderless, string folder, int width, int height);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf16)]
    internal static partial int sp_webview_attach_with_runtime(int id, nint parent, string url, string initJs,
        int transparent, int borderless, string folder, int width, int height, string runtime);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf16)]
    internal static partial int sp_webview_attach_with_sso(int id, nint parent, string url, string initJs,
        int transparent, int borderless, string folder, int width, int height, string? runtime);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf16)]
    internal static partial int sp_webview_attach_without_autofill(int id, nint parent, string url, string initJs,
        int transparent, int borderless, string folder, int width, int height, string? runtime, int singleSignOn);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf16)]
    internal static partial int sp_webview_attach_with_options(int id, nint parent, string url, string initJs,
        int transparent, int borderless, string folder, int width, int height, string? runtime, WebView2StartOptions options);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf16)]
    internal static partial int sp_webview_attach_with_user_agent(int id, nint parent, string url, string initJs,
        int transparent, int borderless, string folder, int width, int height, string? runtime, WebView2StartOptions options, string userAgent);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial void sp_webview_detach(int id);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial void sp_webview_bounds(int id, int moved, int width, int height);

    internal static nint sp_win32_dispatch() => Windows ? WindowsHost.Dispatcher : 0;
    internal static nint sp_win32_window(int id) => Windows && WindowsHost.Find(id) is { } frame ? (nint)frame.Handle : 0;

    internal static int sp_create_window(int id, string title, int width, int height, string url,
        string initJs, int transparent, int borderless, string profile, TitleBarTheme theme, int ownerId = 0,
        WebView2StartOptions webView2Options = WebView2StartOptions.None, bool disablePageJavaScript = false, string? userAgent = null,
        nint nativeOwner = 0, NativeChildBounds? nativeChild = null, bool? windowsShadow = null, int cooperativeOwnerProcessId = 0,
        WindowsFramePalette? windowsPalette = null, bool captionIconVisible = true, bool maskDraggable = false)
    {
        if (Windows)
        {
            if (disablePageJavaScript) webView2Options |= WebView2StartOptions.DisableJavaScript;
            return WindowsHost.Create(id, title, width, height, url, initJs, transparent, borderless, profile, theme, ownerId,
                webView2Options, userAgent, nativeOwner, nativeChild, windowsShadow, cooperativeOwnerProcessId, windowsPalette,
                captionIconVisible, maskDraggable);
        }
        if (nativeOwner != 0 || nativeChild is not null || windowsShadow is not null || cooperativeOwnerProcessId != 0) return 0;
        if (userAgent is not null)
        {
            try
            {
                return sp_create_window_with_user_agent(id, title, width, height, url, initJs, transparent, borderless, profile,
                    theme, userAgent, disablePageJavaScript ? 1 : 0);
            }
            catch (EntryPointNotFoundException ex)
            {
                throw new InvalidOperationException("The loaded Sharpite native adapter does not support a custom user agent.", ex);
            }
        }
        if (!disablePageJavaScript)
            return sp_create_window_native(id, title, width, height, url, initJs, transparent, borderless, profile, theme);
        try
        {
            return sp_create_window_without_javascript(id, title, width, height, url, "", transparent, borderless, profile, theme);
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new InvalidOperationException("The loaded Sharpite native adapter does not support disabling page JavaScript.", ex);
        }
    }

    internal static void sp_maximize_region(int id, int left, int top, int right, int bottom, int toggle)
    {
        if (Windows) WindowsHost.Find(id)?.MaximizeRegion(left, top, right, bottom, toggle);
    }

    internal static int sp_inspect(int id, out NativeWindowInfo info)
    {
        if (!Windows) return sp_inspect_native(id, out info);
        info = new() { Zoom = 100 };
        if (WindowsHost.Find(id) is not { } frame) return 0;
        if (!WindowsHost.Chromium && sp_inspect_native(id, out info) == 0) return 0;
        info.Fullscreen = frame.Fullscreen ? 1 : 0;
        info.Resizable = frame.Resizable ? 1 : 0;
        return 1;
    }

    internal static int sp_extra(int id, Feature feature, int value, string text)
    {
        if (Windows)
        {
            if (feature == Feature.Focusable)
                return value is 0 or 1 && WindowsHost.Find(id)?.SetFocusable(value == 1) == true ? 1 : 0;
            if (feature == Feature.IgnoreCursorEvents)
                return value is 0 or 1 && WindowsHost.Find(id)?.SetIgnoreCursorEvents(value == 1) == true ? 1 : 0;
            if (feature == Feature.Owner) return WindowsHost.SetOwner(id, value) ? 1 : 0;
            if (feature == Feature.TitleBarTheme)
                return WindowsHost.Find(id)?.ApplyTheme((TitleBarTheme)value) == true ? 1 : 0;
            if (feature == Feature.Drops) return WindowsHost.SetDrops(id, value != 0) ? 1 : 0;
            if (WindowsHost.Chromium) return 0;
        }
        return sp_extra_native(id, feature, value, text);
    }
}
