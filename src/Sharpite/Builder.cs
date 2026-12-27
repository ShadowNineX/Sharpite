using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Diagnostics.Metrics;

namespace Sharpite;

/// <summary>Configures services, windows, and desktop features before building an app.</summary>
public sealed partial class SharpiteBuilder : IHostApplicationBuilder
{
    internal readonly HashSet<Type> Exports = [];
    internal readonly Dictionary<string, WindowOptions> Definitions = new(StringComparer.Ordinal)
    {
        ["main"] = new("main")
    };
    internal TrayOptions? Tray;
    internal bool RunWithoutWindows { get; private set; }
    internal Func<Window, IComponentHost>? ComponentFactory;
    /// <summary>Gets the app service registrations. Registration alone does not expose a service to JavaScript.</summary>
    public IServiceCollection Services => Host.Services;
    /// <summary>Gets the underlying application host builder for configuration and logging.</summary>
    public IHostApplicationBuilder Host => host;
    private readonly HostApplicationBuilder host;

    /// <summary>Creates a builder using the process arguments for activation.</summary>
    public SharpiteBuilder() : this(null) { }

    internal SharpiteBuilder(string[]? args, string? contentRoot = null)
    {
        Arguments = args?.ToArray() ?? System.Environment.GetCommandLineArgs().Skip(1).ToArray();
        host = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            ContentRootPath = contentRoot ?? AppContext.BaseDirectory
        });
        host.ConfigureContainer(new DefaultServiceProviderFactory(new ServiceProviderOptions { ValidateScopes = true }));
    }

    /// <summary>Gets the host configuration.</summary>
    public ConfigurationManager Configuration => host.Configuration;
    IConfigurationManager IHostApplicationBuilder.Configuration => Configuration;
    /// <summary>Gets the host environment.</summary>
    public IHostEnvironment Environment => host.Environment;
    /// <summary>Gets the logging configuration.</summary>
    public ILoggingBuilder Logging => host.Logging;
    /// <summary>Gets the metrics configuration.</summary>
    public IMetricsBuilder Metrics => host.Metrics;
    /// <summary>Gets properties shared with host configuration callbacks.</summary>
    public IDictionary<object, object> Properties => ((IHostApplicationBuilder)host).Properties;
    /// <summary>Configures a custom dependency injection container.</summary>
    /// <typeparam name="TContainerBuilder">The container builder type.</typeparam>
    /// <param name="factory">The service provider factory.</param>
    /// <param name="configure">Optional container configuration.</param>
    public void ConfigureContainer<TContainerBuilder>(IServiceProviderFactory<TContainerBuilder> factory, Action<TContainerBuilder>? configure = null) where TContainerBuilder : notnull =>
        host.ConfigureContainer(factory, configure);

    /// <summary>Configures registrations in the shared application service collection.</summary>
    /// <param name="configure">The service registration callback.</param>
    /// <returns>This builder.</returns>
    public SharpiteBuilder ConfigureServices(Action<IServiceCollection> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(Services);
        return this;
    }

    internal IHost BuildHost() => host.Build();
    /// <summary>Exposes the generated public contract of a registered service to permitted documents.</summary>
    /// <typeparam name="T">The registered service contract type.</typeparam>
    /// <returns>This builder.</returns>
    /// <example><code>builder.Services.AddSingleton&lt;ISettings, Settings&gt;();
    /// builder.Expose&lt;ISettings&gt;();</code></example>
    public SharpiteBuilder Expose<T>() { Exports.Add(typeof(T)); return this; }
    /// <summary>Registers a service and exposes the public methods of its contract to permitted documents.</summary>
    /// <typeparam name="TService">The contract that defines the generated JavaScript client.</typeparam>
    /// <typeparam name="TImplementation">The concrete type created by dependency injection.</typeparam>
    /// <param name="lifetime">Defaults to one service instance per connected document.</param>
    /// <returns>This builder.</returns>
    /// <remarks>Use <see cref="Expose{T}"/> for an existing registration or a custom factory.</remarks>
    /// <example><code>builder.Expose&lt;ISettings, Settings&gt;();</code></example>
    public SharpiteBuilder Expose<TService, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TImplementation>(
        ServiceLifetime lifetime = ServiceLifetime.Scoped)
        where TService : class
        where TImplementation : class, TService
    {
        Services.Add(ServiceDescriptor.Describe(typeof(TService), typeof(TImplementation), lifetime));
        return Expose<TService>();
    }

    /// <summary>Configures the main window, which exists by default.</summary>
    /// <param name="configure">Configuration applied to the main window.</param>
    /// <returns>This builder.</returns>
    public SharpiteBuilder MainWindow(Action<WindowOptions> configure) => Window("main", configure);
    /// <summary>Creates or updates a named window definition.</summary>
    /// <param name="name">Unique window name.</param>
    /// <param name="configure">Configuration applied to the window.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or whitespace.</exception>
    public SharpiteBuilder Window(string name, Action<WindowOptions> configure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!Definitions.TryGetValue(name, out var window))
            Definitions.Add(name, window = new(name));
        configure(window);
        return this;
    }
    /// <summary>Enables the system tray. By default its menu contains Open and Quit, and closing the main window hides it.</summary>
    /// <param name="configure">Optional tray configuration.</param>
    /// <returns>This builder.</returns>
    public SharpiteBuilder UseTray(Action<TrayOptions>? configure = null)
    {
        Tray = new();
        configure?.Invoke(Tray);
        return this;
    }
    /// <summary>Keeps the desktop host running after its last window closes normally.</summary>
    /// <param name="enabled">Whether the event loop and hosted services should continue without open windows.</param>
    /// <returns>This builder.</returns>
    /// <remarks>Open a window from the tray, an activation handler, or <see cref="SharpiteApp.OpenWindowAsync"/>.
    /// You can still stop the app with <see cref="SharpiteApp.Quit"/> or <see cref="SharpiteApp.Exit"/>.</remarks>
    public SharpiteBuilder KeepRunningWithoutWindows(bool enabled = true)
    {
        RunWithoutWindows = enabled;
        return this;
    }
    /// <summary>Builds the app and its root service provider.</summary>
    /// <returns>The app. Dispose it after its event loop ends.</returns>
    public SharpiteApp Build() => new(this);
}
