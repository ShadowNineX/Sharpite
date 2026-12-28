using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Sharpite;

/// <summary>Controls the native frame of a decorated macOS window.</summary>
public enum MacTitleBarStyle
{
    /// <summary>Displays the standard macOS title bar.</summary>
    Visible = 0,
    /// <summary>Shows the window background through the title bar and keeps the content below it.</summary>
    Transparent = 1,
    /// <summary>Extends web content under a transparent title bar.</summary>
    Overlay = 2,
    /// <summary>Extends content under the native window controls and hides the title text.</summary>
    Hidden = 3,
    /// <summary>Uses the standard AppKit toolbar to inset the native window controls.</summary>
    HiddenInset = 4,
    /// <summary>Uses AppKit's unified toolbar to inset the native window controls.</summary>
    HiddenInsetUnified = 5
}

public sealed partial class WindowOptions
{
    internal (MacTitleBarStyle Style, bool? HideTitle, bool? ExtendContent)? MacTitleBar { get; private set; }
    internal bool MacTitleBarStyleChanges { get; private set; }

    /// <summary>Chooses the initial AppKit title-bar style.</summary>
    /// <param name="style">The requested style, or null to leave the existing style in place.</param>
    /// <param name="hideTitle">Whether to hide the title text. Null uses the style's default.</param>
    /// <param name="extendContent">Whether the content occupies the full frame. Null uses the style's default.</param>
    /// <returns>This configuration.</returns>
    /// <remarks>Only a decorated macOS window displays the title bar. The inset styles require macOS 11 or later.</remarks>
    public WindowOptions UseMacTitleBarStyle(MacTitleBarStyle? style, bool? hideTitle = null, bool? extendContent = null)
    {
        if (style is { } value && !Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(style));
        MacTitleBar = style is not null || hideTitle is not null || extendContent is not null
            ? (style ?? MacTitleBarStyle.Visible, hideTitle, extendContent)
            : null;
        return this;
    }

    /// <summary>Allows a trusted local page to change its window's AppKit title-bar style.</summary>
    /// <returns>This configuration.</returns>
    public WindowOptions AllowMacTitleBarStyleChanges()
    {
        MacTitleBarStyleChanges = true;
        return this;
    }
}

internal static partial class Native
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_mac_title_bar_prepare(int id, int style, int hideTitle, int extendContent);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial void sp_mac_title_bar_cancel(int id);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_mac_title_bar_apply(int id, int style, int hideTitle, int extendContent);
}

public sealed partial class Window
{
    /// <summary>Requests a native title-bar style for the macOS window.</summary>
    /// <param name="style">The requested style.</param>
    /// <param name="hideTitle">Whether to hide the title text. Null uses the style's default.</param>
    /// <param name="extendContent">Whether the content occupies the full frame. Null uses the style's default.</param>
    /// <returns>Whether the window accepted the request.</returns>
    /// <remarks>A borderless window uses the new style when decorations return.</remarks>
    public Task<bool> SetMacTitleBarStyleAsync(MacTitleBarStyle style, bool? hideTitle = null, bool? extendContent = null)
    {
        if (!Enum.IsDefined(style)) throw new ArgumentOutOfRangeException(nameof(style));
        return app.OnUiAsync(() => ApplyMacTitleBarStyle(style, hideTitle, extendContent));
    }

    private bool PrepareMacTitleBar()
    {
        var titleBar = Options.MacTitleBar;
        if (titleBar is null && Options.MacTrafficLights is not null)
            titleBar = (MacTitleBarStyle.Overlay, true, true);
        if (titleBar is not { } config) return false;
        if (!OperatingSystem.IsMacOS() || app.Backend != WebViewBackend.System)
            throw new PlatformNotSupportedException("The native title-bar style requires the macOS system webview.");
        if (IsMacNotch) throw new InvalidOperationException("A notch panel cannot have a title-bar style.");
        try
        {
            if (Native.sp_mac_title_bar_prepare(Id, (int)config.Style, NativeStyleOverride(config.HideTitle),
                NativeStyleOverride(config.ExtendContent)) == 0)
                throw new InvalidOperationException("Could not prepare the macOS title-bar style.");
            return true;
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new PlatformNotSupportedException("The native adapter does not support macOS title-bar styles.", ex);
        }
    }

    private bool ApplyMacTitleBarStyleFromPage(MacTitleBarStyle style, JsonElement? options)
    {
        if (options is not { } value) return ApplyMacTitleBarStyle(style, null, null);
        if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            return ApplyMacTitleBarStyle(style, value.GetBoolean(), null);
        if (value.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Expected a title visibility flag or title-bar options.");
        return ApplyMacTitleBarStyle(style,
            value.TryGetProperty("hideTitle", out var hideTitle) ? hideTitle.GetBoolean() : null,
            value.TryGetProperty("extendContent", out var extendContent) ? extendContent.GetBoolean() : null);
    }

    private bool ApplyMacTitleBarStyle(MacTitleBarStyle style, bool? hideTitle, bool? extendContent)
    {
        if (!OperatingSystem.IsMacOS() || app.Backend != WebViewBackend.System) return false;
        try { return Native.sp_mac_title_bar_apply(Id, (int)style, NativeStyleOverride(hideTitle), NativeStyleOverride(extendContent)) != 0; }
        catch (EntryPointNotFoundException) { return false; }
    }

    private static int NativeStyleOverride(bool? value) => value is null ? -1 : value.Value ? 1 : 0;
}
