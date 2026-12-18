using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace Sharpite;

internal sealed record Envelope(string Kind, string Name = "", long Id = 0, JsonElement? Data = null,
    string? Error = null, string? DocumentId = null, string? Secret = null)
{
    // Page-to-host only. JSON arrays otherwise collapse undefined and null into the same value.
    public string? Omitted { get; init; }
}

internal readonly record struct MaximizeRegion(int Left, int Top, int Right, int Bottom, bool Toggle);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(Envelope))]
[JsonSerializable(typeof(BindingError))]
[JsonSerializable(typeof(MaximizeRegion))]
[JsonSerializable(typeof(WindowState))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(string))]
internal partial class BridgeJson : JsonSerializerContext;

/// <summary>One document owns one permission set, DI scope and correlation namespace.</summary>
internal sealed class Document(IServiceProvider services, IReadOnlySet<Type> exposed,
    IReadOnlySet<string>? grants, string id, Action<Action> post, Action<string> send, TimeProvider? clock = null,
    Window? owner = null)
{
    private readonly AsyncServiceScope scope = services.CreateAsyncScope();
    private readonly Dictionary<long, Invocation> calls = [];
    private readonly List<Task> finishing = [];
    private readonly ConcurrentDictionary<long, (string Name, TaskCompletionSource<JsonElement> Reply)> requests = [];
    private readonly HashSet<string> subscriptions = new(StringComparer.Ordinal);
    private long nextRequest;
    private bool ended;
    internal string Id => id;
    private bool Allowed(string name) => !ended && (grants is null || grants.Contains(name));

    private sealed class Invocation
    {
        private readonly ITimer deadline;
        private readonly CancellationTokenSource source = new();
        private readonly Task completion;
        private Task? cancellation;
        internal string Name { get; }

        internal Invocation(string name, Func<CancellationToken, Task> invoke, TimeProvider clock)
        {
            Name = name;
            // A human may leave a file picker open longer than the ordinary call timeout.
            var timeout = name.StartsWith("desktop:dialogs.", StringComparison.Ordinal) || name is "desktop:webView.print" or "desktop:menus.popup"
                ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(30);
            deadline = clock.CreateTimer(static state => ((Invocation)state!).Cancel(), this, timeout, Timeout.InfiniteTimeSpan);
            completion = Task.Run(() => invoke(source.Token));
        }

        internal void Cancel()
        {
            // The deadline and an explicit cancellation can arrive concurrently.
            lock (source) cancellation ??= source.CancelAsync();
        }

        internal async Task FinishAsync()
        {
            using (source)
            {
                await deadline.DisposeAsync().ConfigureAwait(false);
                await Task.WhenAll(completion, cancellation ?? Task.CompletedTask).ConfigureAwait(false);
            }
        }
    }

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
            case "subscribe" when name.StartsWith(DesktopMethod.Prefix, StringComparison.Ordinal)
                && grants is null && owner?.PermitsEvent(name) == true:
                subscriptions.Add(name);
                owner.Subscribed(this, name);
                break;
            case "subscribe" when GeneratedBindings.IsEvent(name): subscriptions.Add(name); break;
            case "unsubscribe": subscriptions.Remove(name); break;
            case "cancel":
                if (calls.TryGetValue(key, out var call) && call.Name == name) call.Cancel();
                break;
            case "invoke":
                if (key <= 0 || calls.ContainsKey(key)) break;
                var desktop = name.StartsWith(DesktopMethod.Prefix, StringComparison.Ordinal);
                var target = desktop ? (grants is null ? owner?.ResolveDesktop(name, this) : null)
                    : GeneratedBindings.Find(name, exposed);
                if (desktop && target is null)
                {
                    Send(new("reply", name, key, Error: "forbidden"));
                    return;
                }
                if (target is null ||
                    data is not { ValueKind: JsonValueKind.Array } args || calls.Count >= 256 ||
                    message.Omitted is { } mask && (mask.Length != args.GetArrayLength() || mask.AsSpan().ContainsAnyExcept('0', '1')))
                {
                    Send(new("reply", name, key, Error: "invalid_call"));
                    return;
                }
                calls.Add(key, new(name, token => InvokeAsync(target, args, message.Omitted, key, name, token), clock ?? TimeProvider.System));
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

    private async Task InvokeAsync(Export target, JsonElement args, string? omitted, long key, string name, CancellationToken token)
    {
        Envelope reply;
        try
        {
            token.ThrowIfCancellationRequested();
            var value = await (omitted is not null && target.InvokeOptional is { } optional
                ? optional(scope.ServiceProvider, args, omitted, token)
                : target.Invoke(scope.ServiceProvider, args, token)).ConfigureAwait(false);
            reply = new("reply", name, key, value);
        }
        catch (OperationCanceledException) { reply = new("reply", name, key, Error: "cancelled"); }
        catch (PlatformNotSupportedException) when (name.StartsWith(DesktopMethod.Prefix, StringComparison.Ordinal))
        {
            reply = new("reply", name, key, Error: "desktop_unavailable");
        }
        catch (Exception ex)
        {
            if (GeneratedBindings.DeclaredError(name, ex) is { } error)
                reply = new("reply", name, key, error, "binding_error");
            else
            {
                Console.Error.WriteLine($"Sharpite binding '{name}' failed ({ex.GetType().Name}).");
                reply = new("reply", name, key, Error: "call_failed");
            }
        }
        post(() =>
        {
            if (!calls.Remove(key, out var call)) return;
            var cleanup = call.FinishAsync();
            finishing.RemoveAll(task => task.IsCompletedSuccessfully);
            if (!cleanup.IsCompletedSuccessfully) finishing.Add(cleanup);
            if (Allowed(name)) Send(reply);
        });
    }

    internal bool Observes(string name) => !ended && subscriptions.Contains(name);
    internal bool ObservesWindow => Observes(DesktopMethod.Changed);

    internal void WindowChanged(WindowState state)
    {
        if (ObservesWindow && grants is null && owner?.Permits(DesktopAccess.Window) == true)
            Send(new("event", DesktopMethod.Changed, Data: JsonSerializer.SerializeToElement(state, BridgeJson.Default.WindowState)));
    }

    internal void DesktopEvent(string name, object value)
    {
        if (ended || grants is not null || !subscriptions.Contains(name) || owner?.PermitsEvent(name) != true) return;
        var data = value switch
        {
            string s => JsonSerializer.SerializeToElement(s, BridgeJson.Default.String),
            string[] items => JsonSerializer.SerializeToElement(items, BridgeJson.Default.StringArray),
            _ => throw new ArgumentException("Unsupported desktop event payload.", nameof(value))
        };
        Send(new("event", name, Data: data));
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
        if (timeout != Timeout.InfiniteTimeSpan && (timeout < TimeSpan.Zero || timeout.TotalMilliseconds > uint.MaxValue - 1))
            throw new ArgumentOutOfRangeException(nameof(timeout));
        if (timeout == TimeSpan.Zero) throw new TimeoutException();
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
        await using var lifetime = scope.ConfigureAwait(false);
        foreach (var call in active) call.Cancel();
        await Task.WhenAll(finishing.Concat(active.Select(call => call.FinishAsync()))).ConfigureAwait(false);
    }
}
