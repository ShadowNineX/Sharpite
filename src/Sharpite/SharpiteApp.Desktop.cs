namespace Sharpite;

public sealed partial class SharpiteApp
{
    /// <summary>Gets a snapshot of open windows, including hidden windows, in creation order.</summary>
    public IReadOnlyList<Window> Windows => windows.Values.OrderBy(window => window.Id).ToArray();

    /// <summary>Creates a named window on the UI thread, including from a background service.</summary>
    /// <remarks>The returned window may still be loading. Subscribe to <see cref="WindowReady"/> before opening it.</remarks>
    public Task<Window> OpenWindowAsync(string name, Action<WindowOptions> configure) =>
        OnUiAsync(() => OpenWindow(name, configure));

    /// <summary>Reads plain text from the clipboard or returns null when no text is available.</summary>
    public Task<string?> ReadClipboardTextAsync() => OnUiAsync(ReadClipboard);

    internal static string? ReadClipboard()
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(5, 1, 2600)) return WindowsClipboard.Read();
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        return Native.ReadClipboard();
    }

    /// <summary>Replaces the system clipboard contents with text.</summary>
    public Task WriteClipboardTextAsync(string text) => DispatchAsync(() => WriteClipboard(DesktopInput.Text(text)));

    /// <summary>Clears the system clipboard.</summary>
    public Task ClearClipboardAsync() => DispatchAsync(() => WriteClipboard(null));

    internal static void WriteClipboard(string? text)
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(5, 1, 2600)) WindowsClipboard.Write(text);
        else if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        else if (Native.sp_clipboard_write(text) == 0) throw new InvalidOperationException("The clipboard is unavailable.");
    }

    /// <summary>Opens an HTTP or HTTPS address in the user's default browser.</summary>
    /// <param name="url">An absolute URL without embedded credentials.</param>
    public Task OpenUrlAsync(string url) => DispatchAsync(() => OpenBrowser(url));

    internal static void OpenBrowser(string url)
    {
        var address = DesktopInput.WebUrl(url);
        if (OperatingSystem.IsWindowsVersionAtLeast(10)) { WindowsShell.OpenUrl(address); return; }
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (Native.sp_open_url(address) == 0)
            throw new InvalidOperationException("Could not open the default browser.");
    }
}
