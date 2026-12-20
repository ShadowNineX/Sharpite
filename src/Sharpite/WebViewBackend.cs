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

    /// <summary>Selects the browser engine. Chromium requires the matching bundled runtime for the target platform.</summary>
    /// <param name="backend">The engine to use. The default is <see cref="WebViewBackend.System"/>.</param>
    /// <returns>This builder.</returns>
    public SharpiteBuilder UseBackend(WebViewBackend backend)
    {
        if (!Enum.IsDefined(backend)) throw new ArgumentOutOfRangeException(nameof(backend));
        Backend = backend;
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
