using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks explicit desktop plugin registration and managed lifecycle.</summary>
public sealed class PluginTests
{
    /// <summary>Configuration is scoped, existing services are respected, and bindings remain explicit.</summary>
    [Fact]
    public void RegistrationIsScopedAndDoesNotExposeServices()
    {
        var builder = SharpiteApp.CreateBuilder([]);
        builder.Configuration["Plugins:example.notes:Title"] = "Notebook";
        builder.Configuration["Plugins:other:Title"] = "Other";
        var original = new Marker("existing");
        builder.Services.AddSingleton(original);
        Assert.Same(builder, builder.UsePlugin(new ExamplePlugin("example.notes")));
        Assert.Equal(["example.notes"], builder.RegisteredPlugins);
        Assert.Empty(builder.Exports);
        builder.UsePlugin(new ExamplePlugin("other"));
        builder.Expose<INotes>();
        using var app = builder.Build();
        Assert.Equal(["example.notes", "other"], app.RegisteredPlugins);
        Assert.Same(original, app.Services.GetRequiredService<Marker>());
        Assert.Equal(["Notebook", "Other"], app.Services.GetServices<INotes>().Select(n => n.Title()));
        Assert.Contains(typeof(INotes), app.Exports);
        Assert.Throws<InvalidOperationException>(() => builder.UsePlugin(new ExamplePlugin("later")));
    }

    /// <summary>Duplicate and invalid identifiers never invoke the plugin.</summary>
    [Fact]
    public void DuplicateAndInvalidIdsAreRejected()
    {
        var builder = SharpiteApp.CreateBuilder([]);
        builder.UsePlugin(new ExamplePlugin("notes"));
        var duplicate = new ExamplePlugin("notes");
        Assert.Throws<ArgumentException>(() => builder.UsePlugin(duplicate));
        Assert.Equal(0, duplicate.Calls);
        foreach (var id in new[] { "", "Notes", " notes", "notes:private", "../notes", "1notes", new string('a', 65) })
        {
            var invalid = new ExamplePlugin(id);
            Assert.Throws<ArgumentException>(() => builder.UsePlugin(invalid));
            Assert.Equal(0, invalid.Calls);
        }
        Assert.Equal(["notes"], builder.RegisteredPlugins);
    }

    /// <summary>A failed registration does not change the service collection or reserve its name.</summary>
    [Fact]
    public void FailedRegistrationLeavesBuilderUnchanged()
    {
        var builder = SharpiteApp.CreateBuilder([]);
        var before = builder.Services.ToArray();
        var error = Assert.Throws<InvalidOperationException>(() => builder.UsePlugin(new FailingPlugin()));
        Assert.Equal("plugin failed", error.Message);
        Assert.Equal(before, builder.Services.ToArray());
        Assert.Empty(builder.RegisteredPlugins);
        builder.UsePlugin(new ExamplePlugin("failure"));
        Assert.Equal(["failure"], builder.RegisteredPlugins);
    }

    /// <summary>Plugin hosted services are not started by build, and startup failure stops begun services.</summary>
    [Fact]
    public void PluginsFollowTheExistingHostLifecycle()
    {
        var probe = new HostedProbe();
        var builder = SharpiteApp.CreateBuilder([]).UsePlugin(new HostedPlugin(probe));
        using var app = builder.Build();
        Assert.False(probe.Started);
        Assert.False(probe.Stopped);
        Assert.Throws<InvalidOperationException>(app.Run);
        Assert.True(probe.Started);
        Assert.True(probe.Stopped);
    }

    /// <summary>Plugin contract that a consuming app can choose to expose.</summary>
    public interface INotes
    {
        /// <summary>Gets the configured title.</summary>
        string? Title();
    }

    private sealed record Notes(string? Value) : INotes
    {
        public string? Title() => Value;
    }

    private sealed record Marker(string Value);

    private sealed class ExamplePlugin(string id) : ISharpitePlugin
    {
        public string Id => id;
        public int Calls { get; private set; }
        public void ConfigureServices(IServiceCollection services, IConfigurationSection configuration)
        {
            Calls++;
            services.TryAddSingleton(new Marker("plugin"));
            services.AddSingleton<INotes>(new Notes(configuration["Title"]));
        }
    }

    private sealed class FailingPlugin : ISharpitePlugin
    {
        public string Id => "failure";
        public void ConfigureServices(IServiceCollection services, IConfigurationSection configuration)
        {
            services.Clear();
            throw new InvalidOperationException("plugin failed");
        }
    }

    private sealed class HostedPlugin(HostedProbe probe) : ISharpitePlugin
    {
        public string Id => "hosted";
        public void ConfigureServices(IServiceCollection services, IConfigurationSection configuration)
        {
            services.AddSingleton<IHostedService>(probe);
            services.AddSingleton<IHostedService>(new FailingService());
        }
    }

    private sealed class HostedProbe : IHostedService
    {
        public bool Started { get; private set; }
        public bool Stopped { get; private set; }
        public Task StartAsync(CancellationToken cancellationToken) { Started = true; return Task.CompletedTask; }
        public Task StopAsync(CancellationToken cancellationToken) { Stopped = true; return Task.CompletedTask; }
    }

    private sealed class FailingService : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("plugin startup failed");
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
