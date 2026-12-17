using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebView;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;

namespace Sharpite;

/// <summary>Adds interactive Razor component hosting to a Sharpite app.</summary>
public static class RazorBuilderExtensions
{
    /// <summary>Registers a root component for each local window document.</summary>
    /// <typeparam name="TComponent">The root Razor component type.</typeparam>
    /// <param name="builder">The app builder.</param>
    /// <param name="selector">CSS selector for the root element; defaults to <c>#app</c>.</param>
    /// <returns>The same builder.</returns>
    /// <remarks>Register component dependencies in <see cref="SharpiteBuilder.Services"/> before building the app. Remote windows do not host the component.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="selector"/> is empty or whitespace.</exception>
    /// <example><code>builder.UseRazor&lt;App&gt;("#app");</code></example>
    public static SharpiteBuilder UseRazor<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TComponent>(
        this SharpiteBuilder builder, string selector = "#app")
        where TComponent : IComponent
        => UseRazor<TComponent>(builder, _ => { }, selector);

    /// <summary>Hosts a Razor root and exports selected components for JavaScript in each local window.</summary>
    /// <typeparam name="TComponent">The Razor root component type.</typeparam>
    /// <param name="builder">The app builder.</param>
    /// <param name="configure">Declares components JavaScript may mount.</param>
    /// <param name="selector">CSS selector for the Razor root.</param>
    /// <returns>The same builder.</returns>
    public static SharpiteBuilder UseRazor<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TComponent>(
        this SharpiteBuilder builder, Action<RazorOptions> configure, string selector = "#app")
        where TComponent : IComponent
        => Register(builder, configure, typeof(TComponent), selector);

    /// <summary>Lets a local JavaScript app mount exported Razor components without a fixed root.</summary>
    /// <param name="builder">The app builder.</param>
    /// <param name="configure">Declares components JavaScript may mount.</param>
    /// <returns>The same builder.</returns>
    public static SharpiteBuilder UseRazor(this SharpiteBuilder builder, Action<RazorOptions> configure)
        => Register(builder, configure, null, "#app");

    private static SharpiteBuilder Register(SharpiteBuilder builder, Action<RazorOptions> configure,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] Type? component, string selector)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);
        ArgumentException.ThrowIfNullOrWhiteSpace(selector);
        var options = new RazorOptions();
        configure(options);
        builder.Services.AddLogging();
        builder.Services.AddBlazorWebView();
        builder.ComponentFactory = window => new RazorComponentHost(window, component, selector, options.Components);
        return builder;
    }
}

internal sealed class RazorComponentHost : WebViewManager, IComponentHost
{
    private static readonly byte[] Script = LoadScript();
    private readonly Window window;

    public RazorComponentHost(Window window,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] Type? component, string selector,
        JSComponentConfigurationStore components)
        : base(window.Services, Dispatcher.CreateDefault(), window.BaseUri,
            new WindowFileProvider(window), components, "index.html")
    {
        this.window = window;
        if (component is not null)
            _ = ObserveAsync(Dispatcher.InvokeAsync(() => AddRootComponentAsync(component, selector, ParameterView.Empty)));
    }

    public void Receive(Uri uri, string message) =>
        _ = ObserveAsync(Dispatcher.InvokeAsync(() => MessageReceived(uri, message)));

    private static async Task ObserveAsync(Task operation)
    {
        try { await operation.ConfigureAwait(false); }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Sharpite Razor failed to dispatch a component operation ({ex.GetType().Name}).");
            if (Diagnostics.Enabled) Console.Error.WriteLine(ex);
        }
    }

    public byte[]? ReadAsset(string path) => path.TrimStart('/') switch
    {
        "_framework/blazor.webview.js" => Script,
        "_framework/blazor.modules.json" => "[]"u8.ToArray(),
        _ => null
    };

    protected override void SendMessage(string message) => window.SendComponentMessage(this, message);
    protected override void NavigateCore(Uri absoluteUri) => window.NavigateComponent(this, absoluteUri);

    private static byte[] LoadScript()
    {
        using var stream = typeof(RazorComponentHost).Assembly.GetManifestResourceStream("Sharpite.Razor.Script")
            ?? throw new InvalidOperationException("The Blazor WebView script was not embedded.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}

internal sealed class WindowFileProvider(Window window) : IFileProvider
{
    public IDirectoryContents GetDirectoryContents(string subpath) => NotFoundDirectoryContents.Singleton;
    public IChangeToken Watch(string filter) => NullChangeToken.Singleton;
    public IFileInfo GetFileInfo(string subpath)
    {
        var path = subpath.TrimStart('/');
        var bytes = window.ReadAsset(path);
        return bytes is null ? new NotFoundFileInfo(path) : new MemoryFileInfo(path, bytes);
    }
}

internal sealed class MemoryFileInfo(string name, byte[] bytes) : IFileInfo
{
    public bool Exists => true;
    public long Length => bytes.Length;
    public string? PhysicalPath => null;
    public string Name => name;
    public DateTimeOffset LastModified => DateTimeOffset.UnixEpoch;
    public bool IsDirectory => false;
    public Stream CreateReadStream() => new MemoryStream(bytes, writable: false);
}
