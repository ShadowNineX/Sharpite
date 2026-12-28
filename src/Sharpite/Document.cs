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
    public long? Sequence { get; init; }
    public string? Binary { get; init; }
    public int? BinaryLength { get; init; }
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
    Window? owner = null, bool useBinaryAssets = false, bool useBinaryUploads = false, bool allowAppBindings = true)
{
    internal const string UploadPrefix = "/_sharpite/upload/";
    private const int MaxInputBytes = 64 * 1024 * 1024;
    private readonly AsyncServiceScope scope = services.CreateAsyncScope();
    private readonly Dictionary<long, Invocation> calls = [];
    // Both asset request adapters and the bridge dispatcher use the window's UI thread.
    private readonly Dictionary<string, Upload> uploads = new(StringComparer.Ordinal);
    private int reservedInputBytes;
    private readonly List<Task> finishing = [];
    private readonly BinaryAssets? binaryAssets = useBinaryAssets && grants is null ? new(clock ?? TimeProvider.System) : null;
    private readonly ConcurrentDictionary<long, (string Name, TaskCompletionSource<JsonElement> Reply)> requests = [];
    private readonly HashSet<string> subscriptions = new(StringComparer.Ordinal);
    private IDisposable? logSubscription;
    private long nextRequest;
    private int fileWatches;
    private int shellProcessCount;
    private bool ended;
    internal string Id => id;
    internal IServiceProvider Services => scope.ServiceProvider;
    internal int BinaryResultLimit => binaryAssets is null ? BinaryAssets.MaxInline : BinaryAssets.MaxValue;
    internal TimeProvider Time => clock ?? TimeProvider.System;
    internal ClipboardImageUpload? ClipboardUpload { get; set; }
    internal int ClipboardImageReading;
    internal ConcurrentDictionary<string, DesktopWebSocket> WebSockets { get; } = new();
    internal ConcurrentDictionary<string, ScopedFileHandle> FileHandles { get; } = new();
    internal ConcurrentDictionary<string, ShellProcess> ShellProcesses { get; } = new();
    internal PickedFileScopes PickedFiles { get; } = new();
    internal FileAssets FileAssets { get; } = new();
    internal DesktopUpdateSession? UpdateSession { get; set; }
    internal Asset ReadBinaryAsset(string token) => binaryAssets?.Claim(token) ?? Asset.Missing;
    private bool Allowed(string name) => !ended &&
        (allowAppBindings || name.StartsWith(DesktopMethod.Prefix, StringComparison.Ordinal)) &&
        (grants is null || grants.Contains(name));
    private bool PolicyAllows(string name, string operation, JsonElement? data = null, string? omitted = null) =>
        BindingPolicyEvaluator.Allows(owner?.Options.BindingPolicy, owner?.Name ?? "", owner?.BindingOrigin ?? "", name, operation, data, omitted);

    private sealed record Upload(string Ticket, int Length)
    {
        internal TaskCompletionSource<BinaryInput> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal bool AcceptBinaryUpload(string ticket, Func<int, byte[]?> read)
    {
        if (ended || ticket.Length != 32 || !uploads.Remove(ticket, out var upload)) return false;
        if (read(upload.Length) is not { } bytes || bytes.Length != upload.Length) return false;
        return upload.Ready.TrySetResult(new(bytes));
    }

    private sealed class Invocation
    {
        private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(30);
        private readonly ITimer deadline;
        private readonly CancellationTokenSource source;
        private readonly Task completion;
        private Task? cancellation;
        private TaskCompletionSource? pull;
        private long nextSequence;
        private bool LongLived => Name is DesktopMethod.Prefix + DesktopMethod.WebSocketConnect
            or DesktopMethod.Prefix + DesktopMethod.FileWatch or DesktopMethod.Prefix + DesktopMethod.FileOpen
            or DesktopMethod.Prefix + DesktopMethod.ShellExecute or DesktopMethod.Prefix + DesktopMethod.ShellSpawn;
        internal string Name { get; }
        internal Upload? InputUpload { get; }
        internal int InputLength { get; }

        internal Invocation(string name, Func<CancellationToken, Task> invoke, TimeProvider clock,
            Upload? upload, int inputLength, CancellationToken fileLifetime)
        {
            Name = name;
            InputUpload = upload;
            InputLength = inputLength;
            source = fileLifetime.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(fileLifetime) : new();
            // Modal UI and user-approved portal requests may take longer than the ordinary bridge deadline.
            var timeout = name.StartsWith("desktop:dialogs.", StringComparison.Ordinal) ||
                name is "desktop:webView.print" or "desktop:menus.popup" or DesktopMethod.Prefix + DesktopMethod.UpdateDownload
                    or "desktop:storage.clearAll"
                    or DesktopMethod.Prefix + DesktopMethod.ShortcutRegister or DesktopMethod.Prefix + DesktopMethod.ShortcutRegisterMany
                ? Timeout.InfiniteTimeSpan : CallTimeout;
            deadline = clock.CreateTimer(static state => ((Invocation)state!).Cancel(), this, timeout, Timeout.InfiniteTimeSpan);
            completion = Task.Run(() => invoke(source.Token));
        }

        // Only the document dispatcher can offer or accept another pull.
        internal void ExpectPull(long sequence, TaskCompletionSource continuation)
        {
            nextSequence = sequence;
            pull = continuation;
            deadline.Change(LongLived ? Timeout.InfiniteTimeSpan : CallTimeout, Timeout.InfiniteTimeSpan);
        }

        internal void Pull(long? sequence)
        {
            if (sequence != nextSequence || pull is not { } continuation) return;
            pull = null;
            if (!LongLived) deadline.Change(CallTimeout, Timeout.InfiniteTimeSpan);
            continuation.TrySetResult();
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

    internal void RejectIsolated(Envelope message)
    {
        if (ended) return;
        if (message.Kind is "invoke" or "stream")
            Send(new("reply", message.Name, message.Id, Error: "forbidden"));
        else if (message.Kind is "result" or "failure" && requests.TryGetValue(message.Id, out var pending) && pending.Name == message.Name)
            pending.Reply.TrySetException(new UnauthorizedAccessException("Frontend response denied."));
    }

    internal void Receive(Envelope message)
    {
        if (ended || message.Name is null) return;
        var (kind, name, key, data, _, _, _) = message;
        if (!Allowed(name))
        {
            if (kind is "invoke" or "stream") Send(new("reply", name, key, Error: "forbidden"));
            return;
        }
        switch (kind)
        {
            case "subscribe" when name.StartsWith(DesktopMethod.Prefix, StringComparison.Ordinal)
                && grants is null && owner?.PermitsEvent(name) == true:
                subscriptions.Add(name);
                if (name == DesktopMethod.LogEntry)
                    logSubscription ??= scope.ServiceProvider.GetService<WebViewLogProvider>()?.Subscribe(post,
                        entry => DesktopEvent(DesktopMethod.LogEntry, entry));
                else owner.Subscribed(this, name);
                break;
            case "subscribe" when GeneratedBindings.IsEvent(name):
                if (PolicyAllows(name, kind)) subscriptions.Add(name);
                break;
            case "unsubscribe":
                subscriptions.Remove(name);
                if (name == DesktopMethod.LogEntry) UnsubscribeLogs();
                break;
            case "cancel":
                if (calls.TryGetValue(key, out var call) && call.Name == name)
                {
                    if (call.InputUpload is { } upload) uploads.Remove(upload.Ticket);
                    call.Cancel();
                }
                binaryAssets?.Discard(key, name);
                break;
            case "stream-next":
                if (calls.TryGetValue(key, out var stream) && stream.Name == name) stream.Pull(message.Sequence);
                break;
            case "invoke" or "stream":
                if (key <= 0 || calls.ContainsKey(key)) break;
                var desktop = name.StartsWith(DesktopMethod.Prefix, StringComparison.Ordinal);
                var target = desktop ? (grants is null ? owner?.ResolveDesktop(name, this) : null)
                    : GeneratedBindings.Find(name, exposed);
                if (desktop && target is null)
                {
                    Send(new("reply", name, key, Error: "forbidden"));
                    return;
                }
                if (target is null || (kind == "stream") != (target.InvokeStream is not null) ||
                    data is not { ValueKind: JsonValueKind.Array } args || calls.Count >= 256 ||
                    message.Omitted is { } mask && (mask.Length != args.GetArrayLength() || mask.AsSpan().ContainsAnyExcept('0', '1')))
                {
                    Send(new("reply", name, key, Error: "invalid_call"));
                    return;
                }
                if (!desktop && !PolicyAllows(name, kind, args, message.Omitted))
                {
                    Send(new("reply", name, key, Error: "forbidden"));
                    return;
                }
                StartInvocation(message, target, args);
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

    private void StartInvocation(Envelope message, Export target, JsonElement args)
    {
        var (_, name, key, _, _, _, _) = message;
        var length = message.BinaryLength ?? 0;
        var raw = message.Binary == "upload";
        var index = target.BinaryIndex;
        BinaryInput input = default;
        Upload? upload = null;
        if (!ValidBinaryInput(message, args, index, raw))
        {
            Send(new("reply", name, key, Error: "invalid_call"));
            return;
        }
        if (length > (raw ? BinaryAssets.MaxValue : BinaryAssets.MaxInline) || length > MaxInputBytes - reservedInputBytes)
        {
            Send(new("reply", name, key, Error: "binary_limit"));
            return;
        }
        if (raw)
        {
            upload = new(Guid.NewGuid().ToString("N"), length);
            uploads.Add(upload.Ticket, upload);
        }
        else if (index >= 0)
        {
            var data = args[index].GetString()!;
            var bytes = new byte[length];
            if (data.Length != 4 * ((length + 2) / 3) ||
                !Convert.TryFromBase64String(data, bytes, out var written) || written != length)
            {
                Send(new("reply", name, key, Error: "invalid_call"));
                return;
            }
            input = new(bytes);
        }
        reservedInputBytes += length;
        calls.Add(key, new(name, token => InvokeAsync(target, args, message.Omitted, key, name, input, upload, token),
            clock ?? TimeProvider.System, upload, length, FileScopeLifetime(name, args)));
        if (upload is not null)
            Send(new("upload", name, key, JsonSerializer.SerializeToElement(upload.Ticket, BridgeJson.Default.String)));
    }

    private CancellationToken FileScopeLifetime(string name, JsonElement args)
    {
        if (args.GetArrayLength() == 0 || args[0].ValueKind != JsonValueKind.String) return default;
        var id = args[0].GetString()!;
        if (name.StartsWith(DesktopMethod.Prefix + "fs.handle", StringComparison.Ordinal))
            return FileHandles.TryGetValue(id, out var handle) ? handle.Root.Lifetime : default;
        return name.StartsWith(DesktopMethod.Prefix + "fs.", StringComparison.Ordinal) ||
            name is DesktopMethod.Prefix + DesktopMethod.FileUpload or DesktopMethod.Prefix + DesktopMethod.FileDownload
            ? PickedFiles.Lifetime(id) : default;
    }

    private bool ValidBinaryInput(Envelope message, JsonElement args, int index, bool raw)
    {
        if (index < 0) return message.Binary is null && message.BinaryLength is null;
        if (index >= args.GetArrayLength() || message.Omitted?[index] == '1' || message.BinaryLength is null or < 0)
            return false;
        return raw
            ? useBinaryUploads && grants is null && args[index].ValueKind == JsonValueKind.Null
            : message.Binary == "base64" && args[index].ValueKind == JsonValueKind.String;
    }

    private async Task InvokeAsync(Export target, JsonElement args, string? omitted, long key, string name,
        BinaryInput input, Upload? upload, CancellationToken token)
    {
        Envelope reply;
        try
        {
            if (upload is not null) input = await upload.Ready.Task.WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            BindingValue value;
            if (target.InvokeStream is { } stream)
            {
                await StreamAsync(stream(scope.ServiceProvider, args, omitted, input, token), key, name, token).ConfigureAwait(false);
                value = new(JsonSerializer.SerializeToElement((string?)null, BridgeJson.Default.String));
            }
            else if (target.InvokeBinary is { } binary)
            {
                value = new(default, await binary(scope.ServiceProvider, args, omitted, input, token).ConfigureAwait(false));
                token.ThrowIfCancellationRequested();
            }
            else if (target.InvokeInput is { } invoke)
                value = new(await invoke(scope.ServiceProvider, args, omitted, input, token).ConfigureAwait(false));
            else value = new(await (omitted is not null && target.InvokeOptional is { } optional
                ? optional(scope.ServiceProvider, args, omitted, token)
                : target.Invoke(scope.ServiceProvider, args, token)).ConfigureAwait(false));
            reply = MakeResult("reply", name, key, value);
            if (value.Binary is not null) token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) { reply = new("reply", name, key, Error: "cancelled"); }
        catch (Exception ex) when (ex is StoreAccessException or HttpScopeDeniedException or OpenerAccessException
            or FileRootAccessException or ShellAccessException or DatabaseAccessException)
        {
            reply = new("reply", name, key, Error: "forbidden");
        }
        catch (BinaryLimitException) { reply = new("reply", name, key, Error: "binary_limit"); }
        catch (DatabaseLimitException) { reply = new("reply", name, key, Error: "database_limit"); }
        catch (HttpRequestException ex) when (ex.StatusCode is not null &&
            (name is DesktopMethod.Prefix + DesktopMethod.FileUpload or DesktopMethod.Prefix + DesktopMethod.FileDownload))
        {
            reply = new("reply", name, key, Error: $"transfer_http_{(int)ex.StatusCode.Value}");
        }
        catch (FileRootLimitException) { reply = new("reply", name, key, Error: "fs_limit"); }
        catch (InvalidDesktopImageException) { reply = new("reply", name, key, Error: "invalid_image"); }
        catch (IOException ex) when (name.StartsWith("desktop:fs.", StringComparison.Ordinal) ||
            name == DesktopMethod.Prefix + DesktopMethod.ImageFromFile)
        {
            if (Diagnostics.Enabled)
                Console.Error.WriteLine($"Sharpite {name} failed ({ex.GetType().Name}, 0x{ex.HResult:X8}).");
            reply = new("reply", name, key, Error: ex is FileNotFoundException or DirectoryNotFoundException ? "fs_not_found" : "fs_io");
        }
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
        if (reply.Error is not null) binaryAssets?.Discard(key, name);
        post(() =>
        {
            if (!calls.Remove(key, out var call)) return;
            if (call.InputUpload is { } pending) uploads.Remove(pending.Ticket);
            reservedInputBytes -= call.InputLength;
            var cleanup = call.FinishAsync();
            finishing.RemoveAll(task => task.IsCompletedSuccessfully);
            if (!cleanup.IsCompletedSuccessfully) finishing.Add(cleanup);
            if (Allowed(name)) Send(reply);
        });
    }

    private Envelope MakeResult(string kind, string name, long key, BindingValue value)
    {
        if (value.Binary is not { } binary) return new(kind, name, key, value.Json);
        if (binaryAssets is not null)
        {
            var ticket = binaryAssets.Stage(key, name, binary.Bytes);
            return new(kind, name, key, JsonSerializer.SerializeToElement(ticket, BridgeJson.Default.String)) { Binary = "asset" };
        }
        if (binary.Bytes.Length > BinaryAssets.MaxInline) throw new BinaryLimitException();
        var inline = Convert.ToBase64String(binary.Bytes.Span);
        return new(kind, name, key, JsonSerializer.SerializeToElement(inline, BridgeJson.Default.String)) { Binary = "base64" };
    }

    private async Task StreamAsync(IAsyncEnumerable<BindingValue> source, long key, string name, CancellationToken token)
    {
        long sequence = 0;
        await foreach (var value in source.WithCancellation(token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            var pull = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var itemSequence = ++sequence;
            var item = MakeResult("stream-item", name, key, value) with { Sequence = itemSequence };
            post(() =>
            {
                if (token.IsCancellationRequested || !Allowed(name) || !calls.TryGetValue(key, out var call)) return;
                call.ExpectPull(itemSequence + 1, pull);
                Send(item);
            });
            await pull.Task.WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
        token.ThrowIfCancellationRequested();
    }

    internal bool Observes(string name) => !ended && subscriptions.Contains(name);
    internal bool ObservesWindow => Observes(DesktopMethod.Changed);

    internal void UpdateBorderlessControls(bool enabled) =>
        Send(new("window-controls", Data: JsonSerializer.SerializeToElement(enabled, BridgeJson.Default.Boolean)));

    internal void WindowChanged(WindowState state)
    {
        if (ObservesWindow && grants is null && owner?.Permits(DesktopAccess.Window) == true)
            Send(new("event", DesktopMethod.Changed, Data: JsonSerializer.SerializeToElement(state, BridgeJson.Default.WindowState)));
    }

    internal void DesktopEvent(string name, object value)
    {
        if (ended || grants is not null || !subscriptions.Contains(name) || owner?.PermitsEvent(name) != true) return;
        if (value is JsonStoreChange change && !owner.AllowsStore(change.Store, JsonStoreAccess.Read)) return;
        var data = value switch
        {
            string s => JsonSerializer.SerializeToElement(s, BridgeJson.Default.String),
            string[] items => JsonSerializer.SerializeToElement(items, BridgeJson.Default.StringArray),
            JsonStoreChange store => JsonSerializer.SerializeToElement(store, DesktopJson.Default.JsonStoreChange),
            DesktopLogEntry log => JsonSerializer.SerializeToElement(log, DesktopJson.Default.DesktopLogEntry),
            DesktopUpdateProgress progress => JsonSerializer.SerializeToElement(progress, DesktopJson.Default.DesktopUpdateProgress),
            FileDragEvent drag => JsonSerializer.SerializeToElement(drag, DesktopJson.Default.FileDragEvent),
            _ => throw new ArgumentException("Unsupported desktop event payload.", nameof(value))
        };
        Send(new("event", name, Data: data));
    }

    internal void Emit<T>(T payload) where T : IEvent
    {
        var contract = GeneratedBindings.Get(typeof(T));
        if (Allowed(contract.Name) && subscriptions.Contains(contract.Name))
        {
            var data = JsonSerializer.SerializeToElement(payload, contract.Payload);
            if (PolicyAllows(contract.Name, "event", data)) Send(new("event", contract.Name, Data: data));
        }
    }

    internal async Task<TResult> RequestAsync<TResult>(IRequest<TResult> request, TimeSpan timeout, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (timeout != Timeout.InfiniteTimeSpan && (timeout < TimeSpan.Zero || timeout.TotalMilliseconds > uint.MaxValue - 1))
            throw new ArgumentOutOfRangeException(nameof(timeout));
        if (timeout == TimeSpan.Zero) throw new TimeoutException();
        var binding = GeneratedBindings.Get(request.GetType());
        if (!Allowed(binding.Name)) throw new UnauthorizedAccessException("Request denied.");
        var data = JsonSerializer.SerializeToElement(request, binding.Payload);
        if (!PolicyAllows(binding.Name, "request", data)) throw new UnauthorizedAccessException("Request denied.");
        if (requests.Count >= 256) throw new InvalidOperationException("Too many pending requests.");
        var key = ++nextRequest;
        var result = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        requests[key] = (binding.Name, result);
        try
        {
            Send(new("request", binding.Name, key, data));
            var value = await result.Task.WaitAsync(timeout, cancellation).ConfigureAwait(false);
            return value.Deserialize((JsonTypeInfo<TResult>)binding.Result!)!;
        }
        finally { requests.TryRemove(key, out _); }
    }

    internal async Task EndAsync()
    {
        if (ended) return;
        ended = true;
        ClipboardUpload?.Dispose();
        ClipboardUpload = null;
        binaryAssets?.Dispose();
        uploads.Clear();
        PickedFiles.Clear();
        FileAssets.Clear();
        subscriptions.Clear();
        UnsubscribeLogs();
        foreach (var (Name, Reply) in requests.Values) Reply.TrySetCanceled();
        var active = calls.Values.ToArray();
        calls.Clear();
        await using var lifetime = scope.ConfigureAwait(false);
        foreach (var call in active) call.Cancel();
        try { await Task.WhenAll(finishing.Concat(active.Select(call => call.FinishAsync()))).ConfigureAwait(false); }
        finally { UpdateSession?.Dispose(); }
    }

    private void UnsubscribeLogs()
    {
        logSubscription?.Dispose();
        logSubscription = null;
    }

    internal void ReserveFileWatches(int count)
    {
        var current = Volatile.Read(ref fileWatches);
        while (count <= FileRootWatcher.MaxTargets - current)
        {
            var observed = Interlocked.CompareExchange(ref fileWatches, current + count, current);
            if (observed == current) return;
            current = observed;
        }
        throw new FileRootLimitException();
    }

    internal void ReleaseFileWatches(int count) => Interlocked.Add(ref fileWatches, -count);

    internal void ReserveShellProcess()
    {
        if (Interlocked.Increment(ref shellProcessCount) <= 8) return;
        ReleaseShellProcess();
        throw new ShellAccessException();
    }

    internal void ReleaseShellProcess() => Interlocked.Decrement(ref shellProcessCount);
}
