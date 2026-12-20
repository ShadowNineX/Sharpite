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

    /// <summary>Replaces the clipboard with an HTML fragment and a plain-text fallback.</summary>
    /// <param name="html">The HTML fragment that a rich-text target can paste.</param>
    /// <param name="plainText">Text for plain-text targets. Defaults to the HTML source.</param>
    public Task WriteClipboardHtmlAsync(string html, string? plainText = null) =>
        DispatchAsync(() => WriteClipboardHtml(html, plainText));

    /// <summary>Replaces the system clipboard with text marked as sensitive for clipboard managers.</summary>
    /// <remarks>Any app with clipboard access can still paste the text.</remarks>
    public Task WriteSensitiveClipboardTextAsync(string text) => DispatchAsync(() => WriteSensitiveClipboardText(text));

    /// <summary>Clears the system clipboard.</summary>
    public Task ClearClipboardAsync() => DispatchAsync(() => WriteClipboard(null));

    internal static void WriteClipboard(string? text)
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(5, 1, 2600)) WindowsClipboard.Write(text);
        else if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        else if (Native.sp_clipboard_write(text) == 0) throw new InvalidOperationException("The clipboard is unavailable.");
    }

    internal static void WriteClipboardHtml(string html, string? plainText) =>
        WriteClipboardFormats(plainText ?? html, DesktopInput.ClipboardText(html), sensitive: false);

    internal static void WriteSensitiveClipboardText(string text) => WriteClipboardFormats(text, null, sensitive: true);

    private static void WriteClipboardFormats(string text, string? html, bool sensitive)
    {
        DesktopInput.ClipboardText(text);
        if (OperatingSystem.IsWindowsVersionAtLeast(5, 1, 2600)) WindowsClipboard.WriteFormats(text, html, sensitive);
        else if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        else if (Native.sp_clipboard_write_formats(text, html, sensitive ? 1 : 0) == 0)
            throw new InvalidOperationException("The clipboard is unavailable.");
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
