# Isolate IPC messages

Use `WindowOptions.UseIpcIsolation` to check a page's incoming messages in a separate trusted process. This can keep validation code independent of frontend dependencies. It is opt-in. The page cannot select the executable, supply its startup arguments, read its responses or opt out of the checks.

## Set up the worker

The worker can be a separate executable or a mode of the same packaged app. Start the filter before constructing your app, logging to stdout or claiming single-instance ownership. This example uses a normal apphost and allows one generated command. It accepts a single string argument, trims it, and replaces the arguments before dispatch.

```csharp
using Sharpite;
using System.Text.Json;

if (args is ["--filter"])
{
    return IpcIsolation.Run(message =>
    {
        if (message.WindowName != "main" ||
            message.SourceOrigin is not ("sharpite://localhost" or "https://sharpite.localhost") ||
            message.Operation != "invoke" || message.Command != "greet" ||
            message.Omitted is not null || message.Binary is not null ||
            message.Data is not { ValueKind: JsonValueKind.Array } argsJson ||
            argsJson.GetArrayLength() != 1 || argsJson[0].ValueKind != JsonValueKind.String)
            return IpcDecision.Deny;
        var name = argsJson[0].GetString()!.Trim();
        if (name.Length is 0 or > 80) return IpcDecision.Deny;
        return IpcDecision.Replace(JsonSerializer.SerializeToElement(new[] { name }));
    });
}

using var app = SharpiteApp.CreateBuilder(args)
    .MainWindow(window => window.UseIpcIsolation(Environment.ProcessPath!, "--filter"))
    .Build();
app.Run();
return 0;
```

With `dotnet MyApp.dll`, the executable is the .NET host. Supply the absolute path to the entry DLL before `"--filter"`. Use source-generated JSON metadata if publishing with Native AOT. Treat all command-line arguments and inputs as untrusted, even in worker mode. The worker must only inspect and transform messages. Never perform privileged operations in the worker itself.

## What crosses the boundary

The host checks the committed origin, the bridge secret and the document identity before forwarding an operation. It passes the trusted window name, origin and platform alongside the page's message kind, command and data. A private pair of inherited pipes carries length-prefixed messages in order. Only the child can return a decision on its output pipe. The transport relies on OS handle ownership and process integrity. It uses no listening port or page-visible key.

- Return `IpcDecision.Allow` to leave a message unchanged. Denied calls and streams receive `forbidden`. A denied result fails the waiting host request.
- An invocation or stream replacement must keep the original argument count. The filter cannot change the command, omission mask, routing, correlation ID, binary encoding or permissions. It can replace results and Razor strings. Raw upload bytes arrive after admission. Validate the bytes in the receiving service.
- The worker sees `invoke`, `stream`, `subscribe`, `result`, `failure`, `window`, `razor` and `clientError`. This includes generated desktop commands. Explicitly allow the control messages your UI needs. Avoid expensive work on the input path. Drag and resize gestures are timing-sensitive.
- The host handles the handshake, cancellation, unsubscribe and stream demand directly. Cleanup remains available when the worker fails. Canceled queued calls cannot be dispatched. Outgoing events and host requests retain their [binding policy](../desktop/binding-policy.md).
- Normal permissions, schema checks and binding policies still apply to admitted payloads. Register a worker separately on every window that needs it. The standalone browser server uses its own authenticated transport.

## Lifetime and failure

Each document starts its worker on the first filtered message. A committed navigation ends the old session. The queue holds at most 256 messages and four million UTF-16 code units in total. Each check has a ten-second deadline including queue time. A crash, incomplete response, protocol failure or active worker timeout denies pending and future operations for that document. Handle an app error with source `isolation` and offer a reload if appropriate.

Use a trusted executable in a protected application directory. Standard input and output are reserved for the filter, stderr is discarded, and the worker runs with the application's OS privileges and environment. It has no OS sandbox or protection against a compromised host. Keep it free of side effects, subprocesses, credentials and network activity. On shutdown it can receive EOF or be terminated. Do not rely on a final callback for persistence.
