using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Sharpite;

/// <summary>Registers a trusted, reusable desktop plugin in the application's managed host.</summary>
/// <remarks>Plugins are ordinary .NET dependencies. Register hosted services for startup and shutdown,
/// and explicitly expose a public service contract in the consuming app to generate page bindings.</remarks>
public interface ISharpitePlugin
{
    /// <summary>Gets the stable lowercase identifier used to select the plugin's configuration.</summary>
    string Id { get; }

    /// <summary>Registers plugin services before the application is built.</summary>
    /// <param name="services">The application's service collection.</param>
    /// <param name="configuration">The plugin's section under Plugins in host configuration.</param>
    void ConfigureServices(IServiceCollection services, IConfigurationSection configuration);
}

public sealed partial class SharpiteBuilder
{
    private readonly List<string> pluginIds = [];

    /// <summary>Gets a snapshot of successfully registered plugin identifiers in registration order.</summary>
    public IReadOnlyList<string> RegisteredPlugins => pluginIds.ToArray();

    /// <summary>Registers an explicitly selected plugin without exposing its services to web content.</summary>
    /// <param name="plugin">The trusted plugin to configure.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">The plugin identifier is invalid or already registered.</exception>
    /// <exception cref="InvalidOperationException">The host service collection has already been built.</exception>
    public SharpiteBuilder UsePlugin(ISharpitePlugin plugin)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        var id = plugin.Id;
        if (string.IsNullOrEmpty(id) || id.Length > 64 || id[0] is < 'a' or > 'z' ||
            id.Any(c => c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_' or '.')))
            throw new ArgumentException("Plugin identifiers must start with a lowercase ASCII letter and contain only lowercase letters, digits, dots, underscores or hyphens (maximum 64 characters).", nameof(plugin));
        if (pluginIds.Contains(id, StringComparer.Ordinal))
            throw new ArgumentException($"Plugin '{id}' is already registered.", nameof(plugin));
        if (Services.IsReadOnly)
            throw new InvalidOperationException("Register plugins before building the app.");

        // Stage registrations so a failing plugin cannot leave partially configured DI services.
        IServiceCollection staged = new ServiceCollection();
        foreach (var descriptor in Services) staged.Add(descriptor);
        plugin.ConfigureServices(staged, Configuration.GetSection($"Plugins:{id}"));
        Services.Clear();
        foreach (var descriptor in staged) Services.Add(descriptor);
        pluginIds.Add(id);
        return this;
    }
}

public sealed partial class SharpiteApp
{
    /// <summary>Gets the plugin identifiers registered by the application before build.</summary>
    public IReadOnlyList<string> RegisteredPlugins => builder.RegisteredPlugins;
}
