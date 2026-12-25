namespace Sharpite;

/// <summary>The browser engine used by all windows in this process.</summary>
public enum WebViewBackend
{
    /// <summary>Use the platform webview. No Chromium bundle is required.</summary>
    System,
    /// <summary>Launch the packaged Chromium Embedded Framework runtime.</summary>
    Chromium
}

public sealed partial class SharpiteBuilder
{
    internal WebViewBackend Backend;
    internal string? FixedWebView2Runtime { get; private set; }
    internal bool WebView2SingleSignOn { get; private set; }

    /// <summary>Selects the browser engine. Chromium requires the matching bundled runtime for the target platform.</summary>
    /// <param name="backend">The engine to use. The default is <see cref="WebViewBackend.System"/>.</param>
    /// <returns>This builder.</returns>
    public SharpiteBuilder UseBackend(WebViewBackend backend)
    {
        if (!Enum.IsDefined(backend)) throw new ArgumentOutOfRangeException(nameof(backend));
        Backend = backend;
        return this;
    }

    /// <summary>Allows WebView2 to use the primary Windows account for single sign-on.</summary>
    /// <param name="enabled">Whether to enable single sign-on for all WebView2 windows. Off by default.</param>
    /// <returns>This builder.</returns>
    /// <remarks>Requires the Windows system backend. Enable only if all content, including remote
    /// viewers, is trusted to use the signed-in account. Sharpite selects separate browser profiles
    /// for this mode. This option does not grant access to the Sharpite bridge.</remarks>
    public SharpiteBuilder UseWebView2SingleSignOn(bool enabled = true)
    {
        WebView2SingleSignOn = enabled;
        return this;
    }

    /// <summary>Uses a bundled Fixed Version WebView2 Runtime with the Windows system backend.</summary>
    /// <param name="directory">The runtime directory relative to the application base directory.</param>
    /// <returns>This builder.</returns>
    public SharpiteBuilder UseFixedWebView2Runtime(string directory = "webview2")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var segments = directory.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
            .Where(segment => segment != ".").ToArray();
        if (directory[0] is '/' or '\\' || segments.Length == 0 ||
            segments.Any(segment => segment.EndsWith('.') || segment.EndsWith(' ') ||
            segment.Any(character => char.IsControl(character) || character is '<' or '>' or ':' or '"' or '|' or '?' or '*')))
            throw new ArgumentException("Use a relative Windows directory below the application base directory.", nameof(directory));
        FixedWebView2Runtime = Path.Combine(segments);
        return this;
    }
}

public sealed partial class SharpiteApp
{
    /// <summary>Gets the browser engine selected for this application.</summary>
    public WebViewBackend Backend { get; }
}
