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

    /// <summary>Selects the browser engine. Chromium requires the matching bundled runtime for the target platform.</summary>
    /// <param name="backend">The engine to use. The default is <see cref="WebViewBackend.System"/>.</param>
    /// <returns>This builder.</returns>
    public SharpiteBuilder UseBackend(WebViewBackend backend)
    {
        if (!Enum.IsDefined(backend)) throw new ArgumentOutOfRangeException(nameof(backend));
        Backend = backend;
        return this;
    }
}

public sealed partial class SharpiteApp
{
    /// <summary>Gets the browser engine selected for this application.</summary>
    public WebViewBackend Backend { get; }
}
