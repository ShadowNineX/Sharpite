using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Sharpite;

namespace StarterNamespace;

/// <summary>Registers the sample service with a Sharpite application.</summary>
public sealed class Plugin : ISharpitePlugin
{
    /// <summary>A stable identifier; change it before publishing your plugin.</summary>
    public string Id => "example.plugin";

    /// <summary>Optional permission metadata. Applications choose the windows and origins.</summary>
    public const string Permissions = """
        {"version":1,"permissions":[
          {"id":"example.plugin.read","operation":"invoke","effect":"allow","commands":["pluginGreeting.getMessage"]}
        ]}
        """;

    /// <summary>Registers services using this plugin's configuration section.</summary>
    public void ConfigureServices(IServiceCollection services, IConfigurationSection configuration) =>
        services.AddSingleton<IPluginGreeting>(new PluginGreeting(configuration["Greeting"] ?? "Hello from the plugin"));
}

/// <summary>A sample contract that an application may explicitly expose to a trusted page.</summary>
public interface IPluginGreeting
{
    /// <summary>Returns the configured greeting.</summary>
    string GetMessage();
}

internal sealed record PluginGreeting(string Message) : IPluginGreeting
{
    public string GetMessage() => Message;
}
