using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Sharpite;

public sealed partial class Window
{
    private Export? ResolveShell(DesktopMethod method, Document sender)
    {
        if (!IsLocalDesktopPage || Options.ShellGrants.Count == 0) return null;
        var opens = method.Name is DesktopMethod.ShellExecute or DesktopMethod.ShellSpawn;
        return new(null, true, (_, args, token) => ControlShellAsync(method, sender, args, null, default, token))
        {
            BinaryIndex = method.BinaryIndex,
            InvokeOptional = (_, args, omitted, token) => ControlShellAsync(method, sender, args, omitted, default, token),
            InvokeInput = method.BinaryIndex >= 0
                ? (_, args, omitted, input, token) => ControlShellAsync(method, sender, args, omitted, input, token) : null,
            InvokeStream = opens ? (_, args, omitted, _, token) => RunShellAsync(method, sender, args, omitted, token) : null
        };
    }

    private async IAsyncEnumerable<BindingValue> RunShellAsync(DesktopMethod method, Document sender, JsonElement args,
        string? omitted, [EnumeratorCancellation] CancellationToken token)
    {
        method.SuppliedCount(args.GetArrayLength(), omitted);
        var name = args[0].GetString() ?? throw new ArgumentException("Expected a command name.");
        var capture = method.Name == DesktopMethod.ShellExecute;
        var required = capture ? ShellAccess.Execute : ShellAccess.Spawn;
        var (command, granted) = await app.OnUiAsync(() =>
        {
            CheckShellSender(sender, token);
            var access = Options.ShellGrants.GetValueOrDefault(name);
            if ((access & required) == 0 || !app.ShellCommands.TryGetValue(name, out var registered))
                throw new ShellAccessException();
            return (registered, access);
        }).ConfigureAwait(false);

        if (args[1] is not { ValueKind: JsonValueKind.Array } values || values.GetArrayLength() > ShellCommand.ArgumentLimit)
            throw new ArgumentException("Expected a bounded argument list.");
        var arguments = values.Deserialize(BridgeJson.Default.StringArray)
            ?? throw new ArgumentException("Expected an argument list.");
        var start = command.Prepare(arguments);
        var id = capture ? null : Guid.NewGuid().ToString("N");
        sender.ReserveShellProcess();
        try
        {
            token.ThrowIfCancellationRequested();
            var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the registered command.");
            await using var child = new ShellProcess(process, capture ? ShellAccess.None : granted, token);
            if (id is not null && !sender.ShellProcesses.TryAdd(id, child))
                throw new InvalidOperationException("Command identifier in use.");
            try
            {
                var header = new ShellStarted(id, child.Pid);
                yield return new(JsonSerializer.SerializeToElement(header, DesktopJson.Default.ShellStarted));
                await foreach (var item in child.ReadOutput(capture, token).ConfigureAwait(false)) yield return item;
            }
            finally { if (id is not null) sender.ShellProcesses.TryRemove(id, out _); }
        }
        finally { sender.ReleaseShellProcess(); }
    }

    private async ValueTask<JsonElement> ControlShellAsync(DesktopMethod method, Document sender, JsonElement args,
        string? omitted, BinaryInput input, CancellationToken token)
    {
        method.SuppliedCount(args.GetArrayLength(), omitted);
        var id = args[0].GetString();
        var required = method.Name == "shell.kill" ? ShellAccess.Kill : ShellAccess.Write;
        var child = await app.OnUiAsync(() =>
        {
            CheckShellSender(sender, token);
            if (id is not { Length: 32 } || !sender.ShellProcesses.TryGetValue(id, out var active) ||
                (active.Access & required) == 0)
                throw new ShellAccessException();
            return active;
        }).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (required == ShellAccess.Kill) child.Kill();
        else await child.WriteAsync(input.Bytes, method.Name == "shell.closeInput", token).ConfigureAwait(false);
        return JsonSerializer.SerializeToElement((string?)null, BridgeJson.Default.String);
    }

    private void CheckShellSender(Document sender, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (document != sender || !IsLocalDesktopPage) throw new OperationCanceledException();
    }
}
