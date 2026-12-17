using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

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
        WebViewJson.Configure(builder.Services, options.JsonContexts);
        builder.Services.AddSingleton<IComponentAssets, RazorAssets>();
        builder.ComponentFactory = window => new RazorComponentHost(window, component, selector, options.Components);
        return builder;
    }
}
