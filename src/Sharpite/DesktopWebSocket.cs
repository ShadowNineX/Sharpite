using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Sharpite;

internal sealed record DesktopWebSocketRequest(string Url, string[][] Headers, string[] Protocols,
    int? MaxMessageSize = null, int? ReadBufferSize = null, int? SendFragmentSize = null,
    int? KeepAliveIntervalMs = null, int? KeepAliveTimeoutMs = null);
internal sealed record DesktopWebSocketOpened(string Id, string Protocol);
internal sealed record DesktopWebSocketClosed(int? Code, string Reason);

internal sealed class DesktopWebSocket : IDisposable
{
    private int messageLimit = BinaryAssets.MaxInline;
    private int readSize = 16 * 1024;
    private int fragmentSize = BinaryAssets.MaxInline;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly HttpMessageInvoker Transport = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        Credentials = null,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        MaxResponseHeadersLength = 32
    });
    private readonly ClientWebSocket socket = new();
    private readonly HttpMessageInvoker transport;
    private readonly SemaphoreSlim writer = new(1);
    private readonly CancellationTokenSource closeDeadline = new();

    internal DesktopWebSocket(HttpMessageInvoker? transport = null) => this.transport = transport ?? Transport;

    internal async Task<DesktopWebSocketOpened> Connect(string id, DesktopWebSocketRequest request,
        DesktopHttpRule[] rules, int windowLimit, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrEmpty(request.Url);
        var uri = DesktopHttpRule.ParseDestination(request.Url, webSocket: true);
        DesktopHttp.CheckScope(uri, "GET", rules);
        if (windowLimit is < 1 or > BinaryAssets.MaxInline ||
            request.MaxMessageSize is < 1 or > BinaryAssets.MaxInline ||
            request.ReadBufferSize is < 256 or > 131072 ||
            request.SendFragmentSize is < 256 or > BinaryAssets.MaxInline ||
            request.KeepAliveIntervalMs is < 1000 or > 300000 ||
            request.KeepAliveTimeoutMs is < 1000 or > 300000)
            throw new ArgumentOutOfRangeException(nameof(request), "Invalid WebSocket limits or heartbeat timings.");
        messageLimit = Math.Min(windowLimit, request.MaxMessageSize ?? BinaryAssets.MaxInline);
        readSize = Math.Min(messageLimit, request.ReadBufferSize ?? readSize);
        fragmentSize = request.SendFragmentSize ?? fragmentSize;
        if (request.KeepAliveIntervalMs is int interval) socket.Options.KeepAliveInterval = TimeSpan.FromMilliseconds(interval);
        if (request.KeepAliveTimeoutMs is int timeout) socket.Options.KeepAliveTimeout = TimeSpan.FromMilliseconds(timeout);
        DesktopHttp.ValidateHeaders(request.Headers);
        if (request.Protocols is null || request.Protocols.Length > 16 ||
            request.Protocols.Any(protocol => string.IsNullOrEmpty(protocol) || protocol.Length > 128))
            throw new ArgumentException("Supply at most 16 valid WebSocket subprotocols.");
        foreach (var protocol in request.Protocols) socket.Options.AddSubProtocol(protocol);
        foreach (var header in request.Headers) socket.Options.SetRequestHeader(header[0], header[1]);

        using var connect = CancellationTokenSource.CreateLinkedTokenSource(token);
        connect.CancelAfter(TimeSpan.FromSeconds(10));
        await socket.ConnectAsync(uri, transport, connect.Token).ConfigureAwait(false);
        return new(id, socket.SubProtocol ?? "");
    }

    internal async IAsyncEnumerable<BindingValue> Receive([EnumeratorCancellation] CancellationToken token)
    {
        var buffer = new byte[readSize];
        using var receive = CancellationTokenSource.CreateLinkedTokenSource(token, closeDeadline.Token);
        while (true)
        {
            using var message = new MemoryStream();
            ValueWebSocketReceiveResult frame;
            do
            {
                frame = await socket.ReceiveAsync(buffer.AsMemory(), receive.Token).ConfigureAwait(false);
                if (frame.MessageType == WebSocketMessageType.Close) break;
                if (message.Length + frame.Count > messageLimit) throw new BinaryLimitException();
                message.Write(buffer, 0, frame.Count);
            } while (!frame.EndOfMessage);

            if (frame.MessageType == WebSocketMessageType.Close)
            {
                var status = socket.CloseStatus;
                var reason = socket.CloseStatusDescription ?? "";
                await CloseOutput(status ?? WebSocketCloseStatus.Empty, reason, token).ConfigureAwait(false);
                var closed = new DesktopWebSocketClosed(status is null or WebSocketCloseStatus.Empty ? null : (int)status, reason);
                yield return new(JsonSerializer.SerializeToElement(closed, DesktopJson.Default.DesktopWebSocketClosed));
                yield break;
            }

            if (frame.MessageType == WebSocketMessageType.Binary)
                yield return new(default, new BinaryResult(message.GetBuffer().AsMemory(0, (int)message.Length)));
            else yield return new(JsonSerializer.SerializeToElement(Utf8.GetString(message.GetBuffer(), 0, (int)message.Length), BridgeJson.Default.String));
        }
    }

    internal Task SendText(string text, CancellationToken token)
    {
        if (text.Length > messageLimit || Utf8.GetByteCount(text) > messageLimit) throw new BinaryLimitException();
        return Send(Utf8.GetBytes(text), WebSocketMessageType.Text, token);
    }

    internal Task SendBinary(ReadOnlyMemory<byte> data, CancellationToken token)
    {
        if (data.Length > messageLimit) throw new BinaryLimitException();
        return Send(data, WebSocketMessageType.Binary, token);
    }

    private async Task Send(ReadOnlyMemory<byte> data, WebSocketMessageType type, CancellationToken token)
    {
        await writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (socket.State != WebSocketState.Open) throw new InvalidOperationException("The socket is closing or closed.");
            while (data.Length > fragmentSize)
            {
                await socket.SendAsync(data[..fragmentSize], type, endOfMessage: false, token).ConfigureAwait(false);
                data = data[fragmentSize..];
            }
            await socket.SendAsync(data, type, endOfMessage: true, token).ConfigureAwait(false);
        }
        finally { writer.Release(); }
    }

    internal Task Close(int code, string reason, CancellationToken token)
    {
        if (code != 1000 && (code < 3000 || code > 4999) || Utf8.GetByteCount(reason) > 123)
            throw new ArgumentException("Use WebSocket close code 1000 or 3000–4999 and at most 123 UTF-8 bytes for the reason.");
        return CloseOutput((WebSocketCloseStatus)code, reason, token);
    }

    private async Task CloseOutput(WebSocketCloseStatus code, string reason, CancellationToken token)
    {
        await writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var state = socket.State;
            if (state is WebSocketState.Open or WebSocketState.CloseReceived)
                await socket.CloseOutputAsync(code, reason, token).ConfigureAwait(false);
            if (state == WebSocketState.Open) closeDeadline.CancelAfter(TimeSpan.FromSeconds(5));
        }
        finally { writer.Release(); }
    }

    public void Dispose()
    {
        socket.Dispose();
        closeDeadline.Dispose();
    }
}
