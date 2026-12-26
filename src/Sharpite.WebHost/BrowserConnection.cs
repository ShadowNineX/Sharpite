using System.Buffers;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;

namespace Sharpite;

/// <summary>Authenticated browser document that owns the current scoped service invocation.</summary>
public sealed class BrowserClient
{
    private BrowserConnection? connection;

    internal void Attach(BrowserConnection owner) => connection = owner;
    private BrowserConnection Connection => connection ?? throw new InvalidOperationException("No browser document is active.");

    /// <summary>Gets the principal authenticated when the connection was accepted.</summary>
    public ClaimsPrincipal User => Connection.User;

    /// <summary>Emits an allowed event to the current document if it subscribed.</summary>
    /// <typeparam name="T">Generated event type.</typeparam>
    /// <param name="payload">Event data.</param>
    public void Emit<T>(T payload) where T : IEvent => Connection.Emit(payload);
}

internal sealed class BrowserConnection(IServiceProvider services, IReadOnlySet<Type> exports,
    IReadOnlySet<string> grants, ClaimsPrincipal user, WebSocket socket)
{
    private const int MessageLimit = 2_000_000;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Lock gate = new();
    private readonly Channel<string> output = Channel.CreateBounded<string>(new BoundedChannelOptions(64)
        { SingleReader = true, AllowSynchronousContinuations = false });
    private int queuedCharacters;
    private Document? document;
    internal ClaimsPrincipal User => user;

    internal void Emit<T>(T payload) where T : IEvent
    {
        lock (gate) document?.Emit(payload);
    }

    private void Post(Action action)
    {
        lock (gate)
        {
            if (document is not null) action();
        }
    }

    private void Send(string message)
    {
        if (Interlocked.Add(ref queuedCharacters, message.Length) > 4_000_000 || !output.Writer.TryWrite(message))
            socket.Abort();
    }

    internal async Task RunAsync(CancellationToken token)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(token);
        var writing = WriteAsync(session);
        try { await ReadAsync(session.Token); }
        catch (OperationCanceledException) when (session.IsCancellationRequested) { }
        catch (WebSocketException) { }
        catch (DecoderFallbackException) { socket.Abort(); }
        finally
        {
            Task cleanup;
            lock (gate)
            {
                var previous = document;
                document = null;
                cleanup = previous?.EndAsync() ?? Task.CompletedTask;
            }
            output.Writer.TryComplete();
            await session.CancelAsync();
            await Task.WhenAll(cleanup, CloseAsync(writing));
        }
    }

    private async Task CloseAsync(Task writing)
    {
        await writing;
        if (socket.State != WebSocketState.CloseReceived) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, limit.Token); }
        catch (OperationCanceledException) when (limit.IsCancellationRequested) { socket.Abort(); }
        catch (WebSocketException) { }
    }

    private async Task WriteAsync(CancellationTokenSource session)
    {
        try
        {
            await foreach (var message in output.Reader.ReadAllAsync(session.Token))
            {
                Interlocked.Add(ref queuedCharacters, -message.Length);
                await socket.SendAsync(Utf8.GetBytes(message).AsMemory(), WebSocketMessageType.Text, true, session.Token);
            }
        }
        catch (OperationCanceledException) when (session.IsCancellationRequested) { }
        catch (WebSocketException) { await session.CancelAsync(); }
    }

    private async Task ReadAsync(CancellationToken token)
    {
        var bytes = new ArrayBufferWriter<byte>(8192);
        while (!token.IsCancellationRequested)
        {
            var result = await socket.ReceiveAsync(bytes.GetMemory(8192), token);
            if (result.MessageType == WebSocketMessageType.Close) return;
            if (result.MessageType != WebSocketMessageType.Text || bytes.WrittenCount + result.Count > MessageLimit) break;
            bytes.Advance(result.Count);
            if (!result.EndOfMessage) continue;
            var message = BridgeScript.ReadMessage(Utf8.GetString(bytes.WrittenSpan), "");
            if (message is null) break;
            bytes.ResetWrittenCount();
            lock (gate)
            {
                if (document is null)
                {
                    if (message.Kind != "hello") break;
                    document = new(services, exports, grants, message.DocumentId!, Post, Send);
                    document.Services.GetRequiredService<BrowserClient>().Attach(this);
                }
                else if (document.Id == message.DocumentId) document.Receive(message);
                else break;
            }
        }
        socket.Abort();
    }
}
