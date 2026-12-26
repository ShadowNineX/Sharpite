# Reusable desktop plugins

A desktop plugin is a trusted .NET library that registers services with Sharpite's host. Use a project reference while developing it, or distribute it as a normal NuGet package. No runtime assembly scanning, download or script execution is involved in registering it. This keeps plugins compatible with regular builds and lets applications qualify their own Native AOT dependencies.

## Start a plugin project

Install the matching `Sharpite.Templates` package, then run `dotnet new sharpite-plugin -n MyPlugin`. The generated .NET library contains a plugin and a sample greeting contract. Change its example plugin ID to a stable, unique ID before publishing, then use `dotnet pack` to produce a NuGet package. Register the plugin in the consuming app with `UsePlugin(new Plugin())`. The sample contract is available to JavaScript only if that app separately calls `Expose<IPluginGreeting>()`. Keep remote-origin grants and window binding policies as narrow as the application needs, and grant desktop APIs separately. The plugin runs as trusted application code.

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

## Confirm an action with Touch ID on macOS

Register [Apple LocalAuthentication](https://developer.apple.com/documentation/localauthentication/lacontext) before building the app. Give the service just the operations it needs.

```csharp
builder.UseMacBiometrics(BiometricAccess.Check | BiometricAccess.Authenticate);
```

Inject `IBiometrics` into the backend service that performs the protected operation. Check readiness without a prompt, bring the app to the foreground and authenticate immediately before performing the action. Supply a localized reason.

```csharp
var status = await biometrics.CheckStatusAsync(cancellationToken: token);
if (!status.IsAvailable) throw new BiometricUnavailableException();
await biometrics.AuthenticateAsync("Unlock the local notebook",
    new BiometricOptions { CancelTitle = "Cancel" }, token);
// Open the notebook here, only after authentication succeeds.
```

The default policy requires biometrics. To allow the system to use a device credential as well, grant `BiometricAccess.DeviceCredential`, check with `allowDeviceCredential: true` and set `AllowDeviceCredential = true` on the prompt. A credential fallback can succeed without a fingerprint. macOS owns the prompt and the credentials. Other desktop hosts report unavailable.

The service accepts one prompt at a time. Cancellation and shutdown dismiss the prompt. Handle denied access, cancellation, unavailable hardware, a busy prompt and failed authentication separately. Start a fresh check for each protected operation.

For a trusted page that needs direct access, also call `builder.Expose<IBiometrics>()` and limit the binding to that page. The generated `biometrics.checkStatus(false)` and `biometrics.authenticate('Confirm this action')` use the same grants. Keep the decision to release sensitive data in the backend. A page can change its own display state.

## Password-protected secret snapshots

`SecretVault` is a backend-only, password-protected store of named byte values. Create a snapshot once, or open an existing snapshot with the same password. Choose a private, application-controlled directory and a strong password supplied through an appropriate trusted UI or operating-system credential facility. The password bytes remain the caller's responsibility and should be cleared after use.

```csharp
using System.Security.Cryptography;
using Sharpite;

// Obtain all three inputs from trusted backend code.
try
{
    using var vault = SecretVault.Open(snapshotPath, passwordBytes);
    vault.Set("service-token", valueBytes);
    vault.Save();
}
finally
{
    CryptographicOperations.ZeroMemory(passwordBytes);
    CryptographicOperations.ZeroMemory(valueBytes);
}
```

For first use, call `SecretVault.Create(snapshotPath, passwordBytes)` instead of `Open`. Create fails if the snapshot exists. Open fails for an incorrect password or modified encrypted data. Only one cooperating unlocked instance may hold a snapshot at a time. The adjacent `.lock` file coordinates access. Keep the parent directory private and create it before opening the vault.

`Get` returns a new byte array or `null`. Clear that copy when finished. `Set` and `Remove` change memory until `Save`. Locking or disposing clears the vault’s buffers and discards unsaved changes. The snapshot is limited to 16 MiB, entries to 1 MiB, and names to 1024 UTF-8 bytes.

The store uses PBKDF2-SHA256 and AES-256-GCM with random salt and nonces. It writes its own snapshot format through a temporary file in the same directory. It cannot import IOTA Stronghold files or recover lost passwords. Protect backups and keep passwords and values out of logs. Managed memory, caller copies, process dumps, swap and backups may retain sensitive data. A process with access to the directory can restore an older snapshot. This API offers no hardware-backed isolation.

Keep password entry, unlock and token use in trusted backend code. Expose a narrow service only to an authorized page. For example, use the following service to report whether one fixed account is configured. Keep the unlocked vault alive for the lifetime of the service and dispose it on shutdown. See [binding generation](../frontend/bindings.md#choose-between-jsfunction-and-expose) and [security](../getting-started/security.md).

```csharp
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Sharpite;

// After trusted code has opened vault, register only this capability for the page.
builder.Services.AddSingleton(vault);
builder.Services.AddSingleton<IAccountStatus, AccountStatus>();
builder.Expose<IAccountStatus>();

public interface IAccountStatus
{
    bool IsConfigured();
}

public sealed class AccountStatus(SecretVault vault) : IAccountStatus
{
    public bool IsConfigured()
    {
        var value = vault.Get("service-token");
        if (value is null) return false;
        CryptographicOperations.ZeroMemory(value);
        return true;
    }
}
```
