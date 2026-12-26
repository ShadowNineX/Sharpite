using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Sharpite;

public sealed partial class WindowOptions
{
    internal readonly List<DesktopHttpRule> WebSocketRules = [];
    internal int SocketMessageLimit { get; private set; } = BinaryAssets.MaxInline;

    /// <summary>Bounds each incoming and outgoing WebSocket message for new connections in this window.</summary>
    /// <param name="bytes">Maximum payload size in bytes from 1 to 524288. Text uses UTF-8.</param>
    /// <returns>These options. This limit grants no access to WebSocket destinations.</returns>
    public WindowOptions WebSocketMessageLimit(int bytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bytes, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(bytes, BinaryAssets.MaxInline);
        SocketMessageLimit = bytes;
        return this;
    }

    /// <summary>Allows a local page to connect through the host WebSocket client.</summary>
    /// <param name="url">A WS or WSS origin, exact path, or path ending in a slash to include descendants.
    /// Put <c>*.</c> before a DNS host to match its subdomains.</param>
    /// <returns>These options.</returns>
    public WindowOptions AllowWebSocket(string url)
    {
        WebSocketRules.Add(DesktopHttpRule.Parse(url, [], allowed: true, webSocket: true));
        return this;
    }

    /// <summary>Excludes a destination from the local page's WebSocket grants.</summary>
    /// <param name="url">A scope in the same format as <see cref="AllowWebSocket"/>.</param>
    /// <returns>These options.</returns>
    public WindowOptions DenyWebSocket(string url)
    {
        WebSocketRules.Add(DesktopHttpRule.Parse(url, [], allowed: false, webSocket: true));
        return this;
    }
}

public sealed partial class Window
{
    private const int MaxWebSockets = 16;
    private bool PermitsWebSocket => IsLocalDesktopPage && Options.WebSocketRules.Any(rule => rule.Allowed);

    private Export ResolveWebSocket(DesktopMethod method, Document sender) => new(null, true, (_, args, token) =>
        method.Name is DesktopMethod.WebSocketConnect or "webSocket.sendBinary"
            ? throw new ArgumentException("Invalid WebSocket invocation.")
            : ExecuteWebSocket(method, sender, args, null, default, token))
    {
        BinaryIndex = method.Name == "webSocket.sendBinary" ? 1 : -1,
        InvokeInput = method.Name == "webSocket.sendBinary"
            ? (_, args, omitted, input, token) => ExecuteWebSocket(method, sender, args, omitted, input, token) : null,
        InvokeOptional = (_, args, omitted, token) => ExecuteWebSocket(method, sender, args, omitted, default, token),
        InvokeStream = method.Name == DesktopMethod.WebSocketConnect
            ? (_, args, omitted, _, token) => ConnectWebSocket(method, sender, args, omitted, token) : null
    };

    private async IAsyncEnumerable<BindingValue> ConnectWebSocket(DesktopMethod method, Document sender, JsonElement args,
        string? omitted, [EnumeratorCancellation] CancellationToken token)
    {
        method.SuppliedCount(args.GetArrayLength(), omitted);
        var request = args[0].Deserialize(DesktopJson.Default.DesktopWebSocketRequest)
            ?? throw new ArgumentException("Expected WebSocket connection options.");
        var id = Guid.NewGuid().ToString("N");
        using var connection = new DesktopWebSocket();
        var (rules, limit) = await app.OnUiAsync(() =>
        {
            token.ThrowIfCancellationRequested();
            if (document != sender || !PermitsWebSocket) throw new OperationCanceledException();
            if (sender.WebSockets.Count >= MaxWebSockets) throw new InvalidOperationException("Too many WebSocket connections.");
            var configured = Options.WebSocketRules.ToArray();
            if (!sender.WebSockets.TryAdd(id, connection)) throw new InvalidOperationException("WebSocket identifier in use.");
            return (configured, Options.SocketMessageLimit);
        }).ConfigureAwait(false);
        try
        {
            var opened = await connection.Connect(id, request, rules, limit, token).ConfigureAwait(false);
            yield return new(JsonSerializer.SerializeToElement(opened, DesktopJson.Default.DesktopWebSocketOpened));
            await foreach (var message in connection.Receive(token).ConfigureAwait(false)) yield return message;
        }
        finally { sender.WebSockets.TryRemove(id, out _); }
    }

    private async ValueTask<JsonElement> ExecuteWebSocket(DesktopMethod method, Document sender, JsonElement args,
        string? omitted, BinaryInput data, CancellationToken token)
    {
        method.SuppliedCount(args.GetArrayLength(), omitted);
        var id = args[0].GetString();
        var connection = await app.OnUiAsync(() =>
        {
            token.ThrowIfCancellationRequested();
            if (document != sender || !PermitsWebSocket) throw new OperationCanceledException();
            if (id is not { Length: 32 } || !sender.WebSockets.TryGetValue(id, out var current))
                throw new HttpScopeDeniedException();
            return current;
        }).ConfigureAwait(false);

        await (method.Name switch
        {
            "webSocket.sendText" => connection.SendText(args[1].GetString() ?? throw new ArgumentException("Expected text."), token),
            "webSocket.sendBinary" => connection.SendBinary(data.Bytes, token),
            "webSocket.close" => connection.Close(args[1].GetInt32(), args[2].GetString() ?? "", token),
            _ => throw new InvalidOperationException("Unknown WebSocket operation.")
        }).ConfigureAwait(false);
        return JsonSerializer.SerializeToElement((string?)null, BridgeJson.Default.String);
    }
}
