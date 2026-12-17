using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;

namespace Sharpite;

/// <summary>Configures services, windows, and desktop features before building an app.</summary>
public sealed partial class SharpiteBuilder
{
    internal readonly HashSet<Type> Exports = [];
    internal readonly Dictionary<string, WindowOptions> Definitions = new(StringComparer.Ordinal)
    {
        ["main"] = new("main")
    };
    internal TrayOptions? Tray;
    internal Func<Window, IComponentHost>? ComponentFactory;
    /// <summary>Gets the app service registrations. Registration alone does not expose a service to JavaScript.</summary>
    public IServiceCollection Services { get; } = new ServiceCollection();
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
    /// <summary>Builds the app and its root service provider.</summary>
    /// <returns>The app. Dispose it after its event loop ends.</returns>
    public SharpiteApp Build() => new(this);
}
