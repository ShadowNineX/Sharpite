# Reusable desktop plugins

A desktop plugin is a trusted .NET library that registers services with Sharpite's host. Use a project reference while developing it, or distribute it as a normal NuGet package. No runtime assembly scanning, download or script execution is involved in registering it. This keeps plugins compatible with regular builds and lets applications qualify their own Native AOT dependencies.

## Define a plugin

Put the implementation and its public contract into a library referencing the matching Sharpite version. Give it a stable ID (lowercase ASCII letters, digits, dots, underscores or hyphens, starting with a letter).

```csharp
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Sharpite;

public sealed class NotesPlugin : ISharpitePlugin
{
    public string Id => "example.notes";

    public void ConfigureServices(IServiceCollection services, IConfigurationSection configuration)
    {
        services.AddSingleton<INotes>(new Notes(configuration["Title"] ?? "Notes"));
    }
}

public interface INotes
{
    string GetTitle();
}

internal sealed record Notes(string Title) : INotes
{
    public string GetTitle() => Title;
}
```

The callback receives the shared service registrations and only the corresponding `Plugins:example.notes` configuration section. Use ordinary .NET DI registration patterns to register classes, options and hosted services. Duplicate plugin IDs are rejected before registration. If registration throws, the staged service registrations are discarded; keep registration side-effect-free, since changes to external resources cannot be rolled back.

## Install in the consuming app

Reference the plugin project or package, then select it explicitly in `backend/Program.cs`:

```csharp
using Sharpite;

var builder = SharpiteApp.CreateBuilder(args);
builder.Configuration["Plugins:example.notes:Title"] = "Notebook";
builder.UsePlugin(new NotesPlugin());
builder.Expose<INotes>();
using var app = builder.Build();
app.Run();
```

Calling `UsePlugin` alone does not generate JavaScript commands, authorize an origin or grant desktop permissions. Call `Expose<INotes>()` in the consuming app so the binding generator sees the contract and emits the same typed API as for a local service. A plugin that only runs managed background work does not need `Expose`. See [binding generation](../frontend/bindings.md#choose-between-jsfunction-and-expose) and [security](../getting-started/security.md) for per-window and remote-content policy. A plugin is trusted application code, not a sandbox for untrusted libraries.

`RegisteredPlugins` on the builder and app reports the successfully registered IDs in order, for diagnostics. Configure plugins before `Build`.

## Lifecycle

Register an `IHostedService` for background initialization and cleanup, using the existing .NET application host. Its `StartAsync` runs before the primary desktop event loop; its `StopAsync` runs when that loop exits. A secondary launch forwarded to an existing app does not start another hosted-service instance. App disposal releases DI resources. Building an app without running it does not start its hosted services. Do not access native windows in `StartAsync`, since the desktop host has not started yet.

The managed plugin registration and lifecycle are tested independently of a graphical session. Native desktop integration and Native AOT qualification of a particular plugin remain the plugin author's responsibility.
