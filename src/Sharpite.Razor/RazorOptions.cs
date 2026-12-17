using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

namespace Sharpite;

/// <summary>Declares the Razor components a local frontend may create from JavaScript.</summary>
public sealed class RazorOptions : IJSComponentConfiguration
{
    private readonly HashSet<string> names = new(StringComparer.Ordinal);

    internal JSComponentConfigurationStore Components { get; } = new();
    JSComponentConfigurationStore IJSComponentConfiguration.JSComponents => Components;

    /// <summary>Exports a component under a unique, case-sensitive name for use with mountRazor.</summary>
    /// <typeparam name="TComponent">The Razor component type to expose.</typeparam>
    /// <param name="name">The name to use in JavaScript.</param>
    /// <returns>The same options instance for chaining.</returns>
    /// <exception cref="ArgumentException">The name is blank or already registered.</exception>
    public RazorOptions Export<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TComponent>(
        string name) where TComponent : IComponent
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!names.Add(name))
            throw new ArgumentException($"A Razor component named '{name}' is already exported.", nameof(name));
        this.RegisterForJavaScript<TComponent>(name, "Blazor.sharpiteReady");
        return this;
    }
}
