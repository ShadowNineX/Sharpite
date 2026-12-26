using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace Sharpite;

// Only the UI thread touches pending and the budget. The worker handles one
// message at a time and waits for UI delivery before reading another frame.
internal sealed class IsolationSession(IsolationWorker worker, string window, string origin, Func<Action, Task> dispatch,
    Action<Uri, Envelope> deliver, Action<Envelope> reject, Action failed)
{
    private sealed class Entry(Uri source, Envelope message, int length)
    {
        internal readonly Uri Source = source;
        internal readonly Envelope Message = message;
        internal readonly int Length = length;
        internal readonly long Received = Stopwatch.GetTimestamp();
        internal volatile bool Cancelled;
    }

    private readonly List<Entry> pending = [];
    private readonly Channel<Entry> queue = Channel.CreateBounded<Entry>(new BoundedChannelOptions(256)
    {
        SingleReader = true, SingleWriter = true
    });
    private readonly CancellationTokenSource stopping = new();
    private Task? pump;
    private bool closed;
    private int characters;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    internal void Receive(Uri source, Envelope message, int length)
    {
        // Cleanup cannot require worker admission. Mark any still-queued work
        // before forwarding cancellation to an already-running invocation.
        if (message.Kind is "cancel" or "unsubscribe" or "stream-next")
        {
            foreach (var item in pending)
            {
                var old = item.Message;
                if (old.Name == message.Name &&
                    (message.Kind == "cancel" && old.Kind is ("invoke" or "stream") && old.Id == message.Id ||
                     message.Kind == "unsubscribe" && old.Kind == "subscribe"))
                    item.Cancelled = true;
            }
            deliver(source, message);
            return;
        }
        if (message.Kind is not ("invoke" or "stream" or "subscribe" or "result" or "failure" or "window" or "razor" or "clientError"))
            return;
        if (closed || pending.Count >= 256 || length > 4_000_000 - characters)
        {
            reject(message);
            return;
        }
        var entry = new Entry(source, message, length);
        pending.Add(entry);
        characters += length;
        if (!queue.Writer.TryWrite(entry)) throw new InvalidOperationException("Inconsistent isolation queue.");
        pump ??= Task.Run(PumpAsync);
    }

    private async Task PumpAsync()
    {
        var token = stopping.Token;
        try
        {
            using var error = File.OpenNullHandle();
            SafeFileHandle.CreateAnonymousPipe(out var childInput, out var hostInput, asyncWrite: true);
            using var childReader = childInput;
            using var hostWriter = hostInput;
            SafeFileHandle.CreateAnonymousPipe(out var hostOutput, out var childOutput, asyncRead: true);
            using var childWriter = childOutput;
            using var hostReader = hostOutput;
            var start = new ProcessStartInfo(worker.Executable, worker.Arguments)
            {
                UseShellExecute = false, CreateNoWindow = true, InheritedHandles = [],
                WorkingDirectory = Path.GetDirectoryName(worker.Executable)!,
                StandardInputHandle = childReader, StandardOutputHandle = childWriter, StandardErrorHandle = error
            };
            if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) start.KillOnParentExit = true;
            token.ThrowIfCancellationRequested();
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start isolation worker.");
            try
            {
                childReader.Dispose();
                childWriter.Dispose();
                using var input = new FileStream(hostWriter, FileAccess.Write, 1, isAsync: true);
                using var output = new FileStream(hostReader, FileAccess.Read, 1, isAsync: true);
                long sequence = 0;
                await foreach (var item in queue.Reader.ReadAllAsync(token).ConfigureAwait(false))
                {
                    token.ThrowIfCancellationRequested();
                    IsolationResponse? response = null;
                    var remaining = Limit - Stopwatch.GetElapsedTime(item.Received);
                    if (!item.Cancelled && remaining > TimeSpan.Zero)
                    {
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                        timeout.CancelAfter(remaining);
                        var m = item.Message;
                        var request = new IsolationRequest(++sequence, new(window, origin, BindingPolicyEvaluator.Platform,
                            m.Kind, m.Name, m.Data, m.Omitted, m.Binary, m.BinaryLength));
                        response = await IpcIsolation.ExchangeAsync(input, output, request, timeout.Token)
                            .WaitAsync(timeout.Token).ConfigureAwait(false);
                        if (response.Sequence != sequence || timeout.IsCancellationRequested)
                            throw new InvalidDataException("Invalid isolation reply.");
                    }
                    await dispatch(() => Complete(item, response)).WaitAsync(token).ConfigureAwait(false);
                }
            }
            finally
            {
                if (!process.TryWaitForExitStatus(TimeSpan.FromMilliseconds(500), out _))
                {
                    Stop(process);
                    if (!process.TryWaitForExitStatus(TimeSpan.FromSeconds(2), out _))
                        throw new TimeoutException("IPC worker did not terminate.");
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (token.IsCancellationRequested) return;
            try { await dispatch(Fail).WaitAsync(token).ConfigureAwait(false); }
            catch (Exception) when (token.IsCancellationRequested) { }
        }
    }

    private static void Stop(Process child)
    {
        try { child.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException or NotSupportedException)
        {
            try { child.Kill(); }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
    }

    private void Complete(Entry entry, IsolationResponse? response)
    {
        if (closed || !pending.Remove(entry)) return;
        characters -= entry.Length;
        if (entry.Cancelled) return;
        var message = entry.Message;
        if (response is not { Allowed: true } || Stopwatch.GetElapsedTime(entry.Received) > Limit ||
            response.Replacement is { } data && !ValidReplacement(message, data))
        {
            reject(message);
            return;
        }
        deliver(entry.Source, response.Replacement is { } replacement ? message with { Data = replacement } : message);
    }

    private static bool ValidReplacement(Envelope message, JsonElement data)
    {
        if (data.GetRawText().Length > 2_000_000 || message.Binary is not null) return false;
        return message.Kind switch
        {
            "invoke" or "stream" => data.ValueKind == JsonValueKind.Array &&
                message.Data is { ValueKind: JsonValueKind.Array } args && args.GetArrayLength() == data.GetArrayLength(),
            "result" => true,
            "razor" => data.ValueKind == JsonValueKind.String,
            _ => false
        };
    }

    private void Fail()
    {
        if (closed) return;
        closed = true;
        queue.Writer.TryComplete();
        while (queue.Reader.TryRead(out _)) { }
        var entries = pending.ToArray();
        pending.Clear();
        foreach (var item in entries)
            if (!item.Cancelled) reject(item.Message);
        failed();
    }

    internal async Task EndAsync()
    {
        closed = true;
        pending.Clear();
        queue.Writer.TryComplete();
        await stopping.CancelAsync().ConfigureAwait(false);
        try { if (pump is not null) await pump.ConfigureAwait(false); }
        finally { stopping.Dispose(); }
    }
}
