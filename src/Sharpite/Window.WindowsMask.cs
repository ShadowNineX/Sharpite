using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

public sealed partial class WindowOptions
{
    internal bool WindowsMaskEnabled { get; private set; }
    internal bool WindowsMaskDraggable { get; private set; }
    internal string? WindowsMaskPath { get; private set; }

    /// <summary>Enables per-pixel PNG masking on a borderless Windows WebView2 window.</summary>
    /// <param name="pngPath">An optional initial PNG path, relative to the application base directory.</param>
    /// <returns>These options.</returns>
    /// <remarks>The PNG is scaled to the client area. Fully transparent pixels let pointer input reach the window below.
    /// Pass null to start without a mask and apply one later from trusted host code.</remarks>
    public WindowOptions UseWindowsMask(string? pngPath = null) => UseWindowsMask(pngPath, draggable: false);

    /// <summary>Enables per-pixel PNG masking with an optional native window drag area.</summary>
    /// <param name="pngPath">An optional initial PNG path, relative to the application base directory.</param>
    /// <param name="draggable">Whether the visible mask interior behaves as a native caption outside fullscreen.</param>
    /// <returns>These options.</returns>
    /// <remarks>Drag mode reserves pointer clicks in the visible interior for native window movement. Resize edges
    /// and transparent holes keep their normal behavior. An unmasked window uses its full interior.</remarks>
    public WindowOptions UseWindowsMask(string? pngPath, bool draggable)
    {
        WindowsMaskPath = ResolveWindowsMaskPath(pngPath);
        WindowsMaskEnabled = true;
        WindowsMaskDraggable = draggable;
        return this;
    }

    internal static string? ResolveWindowsMaskPath(string? path)
    {
        if (path is null) return null;
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Path.GetFullPath(path, AppContext.BaseDirectory);
    }
}

public sealed partial class Window
{
    private const int WindowsMaskByteLimit = 8 * 1024 * 1024;
    private long windowsMaskRequest;

    /// <summary>Replaces or clears the PNG alpha mask on a composition-enabled Windows window.</summary>
    /// <param name="pngPath">The PNG path relative to the application base directory, or null to clear the mask.</param>
    /// <returns>True when the change was applied. A failed operation preserves the previous mask.</returns>
    /// <remarks>Enable masking through <see cref="WindowOptions.UseWindowsMask(string)"/> before opening the window.
    /// Apply changes after the window is ready.</remarks>
    public async Task<bool> SetWindowsMaskAsync(string? pngPath)
    {
        if (!Options.WindowsMaskEnabled || !Native.Windows || app.Backend != WebViewBackend.System) return false;
        string? path = WindowOptions.ResolveWindowsMaskPath(pngPath);
        long request = Interlocked.Increment(ref windowsMaskRequest);
        byte[]? png = null;
        if (path is not null)
        {
            try { png = await Task.Run(() => ReadWindowsMask(path)).ConfigureAwait(false); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
        }

        return await app.OnUiAsync(() =>
        {
            if (request != Volatile.Read(ref windowsMaskRequest) || !app.IsCurrentWindow(this)) return false;
            try { return Native.sp_webview_set_alpha_mask(Id, png, (nuint)(png?.Length ?? 0)) != 0; }
            catch (EntryPointNotFoundException) { return false; }
        }).ConfigureAwait(false);
    }

    private void CheckWindowsMask()
    {
        if (!Options.WindowsMaskEnabled) return;
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362) || app.Backend != WebViewBackend.System)
            throw new PlatformNotSupportedException("PNG window masking requires the Windows WebView2 system backend on Windows 10 version 1903 or later.");
        if (!Options.Frameless || nativeChild is not null || Options.Items is not null || Options.Surface != WindowBackdrop.None ||
            Options.WindowsWindowShadow is not null || UsesWebView2FileDrops ||
            (webView2Options & WebView2StartOptions.EnableNonClientRegions) != 0)
            throw new InvalidOperationException("PNG masking requires a borderless top-level window without a native menu, backdrop, shadow, browser file drops or WebView2 non-client regions.");
    }

    private bool PrepareWindowsMask()
    {
        if (Options.WindowsMaskPath is not { } path) return false;
        byte[] png = ReadWindowsMask(path);
        try
        {
            if (Native.sp_webview_prepare_alpha_mask(Id, png, (nuint)png.Length) != 0) return true;
            throw new InvalidOperationException("The native WebView2 adapter could not prepare the initial PNG mask.");
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new PlatformNotSupportedException("The native WebView2 adapter does not support PNG window masking.", ex);
        }
    }

    private static byte[] ReadWindowsMask(string path)
    {
        using var file = File.OpenRead(path);
        long length = file.Length;
        if (length is < 8 or > WindowsMaskByteLimit)
            throw new IOException("A window mask must be a PNG file of at most 8 MiB.");
        var png = new byte[(int)length];
        file.ReadExactly(png);
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (!png.AsSpan().StartsWith(signature))
            throw new IOException("A window mask must use the PNG format.");
        return png;
    }
}

internal static partial class Native
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_webview_prepare_alpha_mask(int id, [In] byte[] png, nuint length);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial void sp_webview_cancel_alpha_mask(int id);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_webview_set_alpha_mask(int id, [In] byte[]? png, nuint length);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_webview_composition_cursor(int id);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial void sp_webview_composition_shutdown();
}
