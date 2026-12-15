using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace Sharpite;

internal sealed record Envelope(string Kind, string Name = "", long Id = 0, JsonElement? Data = null,
    string? Error = null, string? DocumentId = null, string? Secret = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(Envelope))]
[JsonSerializable(typeof(string))]
internal partial class BridgeJson : JsonSerializerContext;

/// <summary>One document owns one permission set, DI scope and correlation namespace.</summary>
internal sealed class Document(IServiceProvider services, IReadOnlySet<Type> exposed,
    IReadOnlySet<string>? grants, string id, Action<Action> post, Action<string> send)
{
    private readonly AsyncServiceScope scope = services.CreateAsyncScope();
    private readonly Dictionary<long, (CancellationTokenSource Source, Task Completion)> calls = [];
    private readonly ConcurrentDictionary<long, (string Name, TaskCompletionSource<JsonElement> Reply)> requests = [];
    private readonly HashSet<string> subscriptions = new(StringComparer.Ordinal);
    private long nextRequest;
    private bool ended;
    internal string Id => id;
    private bool Allowed(string name) => !ended && (grants is null || grants.Contains(name));

    internal void Send(Envelope message)
    {
        if (!ended)
            send(JsonSerializer.Serialize(message with { DocumentId = Id }, BridgeJson.Default.Envelope));
    }

    internal void Receive(Envelope message)
    {
        if (ended || message.Name is null) return;
        var (kind, name, key, data, _, _, _) = message;
        if (!Allowed(name))
        {
            if (kind == "invoke") Send(new("reply", name, key, Error: "forbidden"));
            return;
        }
        switch (kind)
        {
            case "subscribe" when GeneratedBindings.IsEvent(name): subscriptions.Add(name); break;
            case "unsubscribe": subscriptions.Remove(name); break;
            case "cancel":
                if (calls.TryGetValue(key, out var call)) _ = call.Source.CancelAsync();
                break;
            case "invoke":
                if (key <= 0 || calls.ContainsKey(key)) break;
                if (GeneratedBindings.Find(name, exposed) is not { } target ||
                    data is not { ValueKind: JsonValueKind.Array } args || calls.Count >= 256)
                {
                    Send(new("reply", name, key, Error: "invalid_call"));
                    return;
                }
                var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var operation = Task.Run(() => InvokeAsync(target, args, key, name, cancellation.Token));
                calls.Add(key, (cancellation, operation));
                break;
            case "result" or "failure":
                if (!requests.TryGetValue(key, out var pending) || pending.Name != name) break;
                if (kind == "result") pending.Reply.TrySetResult(data ?? JsonElement.Parse("null"));
                else pending.Reply.TrySetException(new InvalidOperationException(
                    data is { ValueKind: JsonValueKind.String } reason && reason.GetString() == "no_handler"
                        ? "Frontend handler missing." : "Frontend handler failed."));
                break;
        }
    }

    private async Task InvokeAsync(Export target, JsonElement args, long key, string name, CancellationToken token)
    {
        Envelope reply;
        try
        {
            token.ThrowIfCancellationRequested();
            var value = await target.Invoke(scope.ServiceProvider, args, token).ConfigureAwait(false);
            reply = new("reply", name, key, value);
        }
        catch (OperationCanceledException) { reply = new("reply", name, key, Error: "cancelled"); }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Sharpite binding '{name}' failed ({ex.GetType().Name}).");
            reply = new("reply", name, key, Error: "call_failed");
        }
        post(() =>
        {
            if (calls.Remove(key, out var call)) call.Source.Dispose();
            if (Allowed(name)) Send(reply);
        });
    }

    internal void Emit<T>(T payload) where T : IEvent
    {
        var contract = GeneratedBindings.Get(typeof(T));
        if (Allowed(contract.Name) && subscriptions.Contains(contract.Name))
            Send(new("event", contract.Name, Data: JsonSerializer.SerializeToElement(payload, contract.Payload)));
    }

    internal async Task<TResult> RequestAsync<TResult>(IRequest<TResult> request, TimeSpan timeout, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var binding = GeneratedBindings.Get(request.GetType());
        if (!Allowed(binding.Name)) throw new UnauthorizedAccessException("Request denied.");
        if (requests.Count >= 256) throw new InvalidOperationException("Too many pending requests.");
        var key = ++nextRequest;
        var result = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        requests[key] = (binding.Name, result);
        try
        {
            Send(new("request", binding.Name, key, JsonSerializer.SerializeToElement(request, binding.Payload)));
            var value = await result.Task.WaitAsync(timeout, cancellation).ConfigureAwait(false);
            return value.Deserialize((JsonTypeInfo<TResult>)binding.Result!)!;
        }
        finally { requests.TryRemove(key, out _); }
    }

    internal async Task EndAsync()
    {
        if (ended) return;
        ended = true;
        subscriptions.Clear();
        foreach (var (Name, Reply) in requests.Values) Reply.TrySetCanceled();
        var active = calls.Values.ToArray();
        calls.Clear();
        foreach (var (Source, Completion) in active) _ = Source.CancelAsync();
        await Task.WhenAll(active.Select(c => c.Completion)).ConfigureAwait(false);
        foreach (var (Source, Completion) in active) Source.Dispose();
        await scope.DisposeAsync().ConfigureAwait(false);
    }
}
