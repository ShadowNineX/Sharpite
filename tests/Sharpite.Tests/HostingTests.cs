using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks host integration and service lifetime.</summary>
public class HostingTests
{
    /// <summary>The builder implements the host contract and accepts a custom container factory.</summary>
    [Fact]
    public void BuilderImplementsHostContract()
    {
        var builder = new SharpiteBuilder();
        IHostApplicationBuilder hostBuilder = builder;
        Assert.Equal(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory),
            Path.TrimEndingDirectorySeparator(hostBuilder.Environment.ContentRootPath));
        hostBuilder.Configuration["test"] = "configured";
        hostBuilder.ConfigureContainer(new DefaultServiceProviderFactory(), null);
        using var app = builder.Build();
        Assert.Equal("configured", app.Services.GetRequiredService<IConfiguration>()["test"]);
    }

    /// <summary>Disposing an app that never ran does not start its hosted services.</summary>
    [Fact]
    public void UnrunAppDoesNotStartHostedServices()
    {
        var probe = new HostedProbe();
        var builder = new SharpiteBuilder();
        builder.Services.AddSingleton<IHostedService>(probe);
        using (builder.Build()) { }
        Assert.False(probe.Started);
        Assert.False(probe.Stopped);
    }

    /// <summary>Failed startup stops services that already started and preserves the original failure.</summary>
    [Fact]
    public void PartialStartupStopsServicesAndPreservesFailure()
    {
        var probe = new HostedProbe();
        var builder = SharpiteApp.CreateBuilder([]);
        builder.Services.AddSingleton<IHostedService>(probe);
        builder.Services.AddSingleton<IHostedService>(new FailingService());
        using var app = builder.Build();
        var error = Assert.Throws<InvalidOperationException>(app.Run);
        Assert.Equal("startup failed", error.Message);
        Assert.True(probe.Started);
        Assert.True(probe.Stopped);
    }

    private sealed class FailingService : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("startup failed");
        public Task StopAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("shutdown failed");
    }

    private sealed class HostedProbe : IHostedService
    {
        public bool Started { get; private set; }
        public bool Stopped { get; private set; }
        public Task StartAsync(CancellationToken cancellationToken) { Started = true; return Task.CompletedTask; }
        public Task StopAsync(CancellationToken cancellationToken) { Stopped = true; return Task.CompletedTask; }
    }
    /// <summary>Services share the host container and are disposed once.</summary>
    [Fact]
    public async Task HostSharesServicesAndDisposesSingletonOnce()
    {
        var builder = SharpiteApp.CreateBuilder([]);
        builder.Host.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Example"] = "value" });
        builder.ConfigureServices(services => services.AddSingleton<TrackedService>());
        var app = builder.Build();
        var tracked = app.Services.GetRequiredService<TrackedService>();
        Assert.Same(app, app.Services.GetRequiredService<SharpiteApp>());
        Assert.Equal("value", app.Services.GetRequiredService<IConfiguration>()["Example"]);
        Assert.NotNull(app.Services.GetRequiredService<ILoggerFactory>());
        await app.DisposeAsync();
        Assert.Equal(1, tracked.Disposals);
    }

    private sealed class TrackedService : IDisposable
    {
        public int Disposals { get; private set; }
        public void Dispose() => Disposals++;
    }
}
