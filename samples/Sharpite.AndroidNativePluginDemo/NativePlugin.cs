using Org.Sharpite.Nativeplugin;
using Sharpite;

namespace Sharpite.AndroidNativePluginDemo;

/// <summary>A notice delivered by the native Android plugin.</summary>
/// <param name="Message">The message supplied by the plugin.</param>
public sealed record NativePluginNotice(string Message) : IEvent;

/// <summary>The native plugin commands exposed to the local Sharpite page.</summary>
public interface INativePlugin
{
    /// <summary>Returns the result passed through an Android callback after doubling the value.</summary>
    Task<string> CalculateAsync(int value, CancellationToken cancellationToken);

    /// <summary>Asks the Android plugin to emit its independent notice.</summary>
    Task ScheduleNoticeAsync(CancellationToken cancellationToken);
}

internal sealed class NativePlugin(Func<NativePluginNotice, Task> emit) : INativePlugin, IDisposable
{
    private readonly object gate = new();
    private readonly PluginFixture fixture = new();
    private readonly HashSet<Completion> pending = [];
    private bool disposed;

    public Task<string> CalculateAsync(int value, CancellationToken cancellationToken) =>
        InvokeAsync(completion => fixture.Calculate(value, completion), cancellationToken);

    public async Task ScheduleNoticeAsync(CancellationToken cancellationToken)
    {
        var message = await InvokeAsync(fixture.ScheduleNotice, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        await emit(new NativePluginNotice(message)).ConfigureAwait(false);
    }

    private Task<string> InvokeAsync(Action<Completion> enqueue, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var completion = new Completion(this);
            pending.Add(completion);
            try { enqueue(completion); }
            catch
            {
                pending.Remove(completion);
                completion.Dispose();
                throw;
            }
            // Cancel only the managed wait. The Java peer stays rooted until the plugin calls
            // it on the main looper or the activity removes the plugin's queued callbacks.
            return completion.Result.Task.WaitAsync(cancellationToken);
        }
    }

    private void Complete(Completion completion, string? value)
    {
        lock (gate)
        {
            if (!pending.Remove(completion)) return;
            if (value is null) completion.Result.TrySetException(new InvalidOperationException("The native plugin returned null."));
            else completion.Result.TrySetResult(value);
        }
    }

    public void Dispose()
    {
        // The activity calls this on Android's main looper, where the callbacks also run.
        // Stop the Java/Kotlin producer before releasing the managed peers.
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            fixture.Stop();
            foreach (var completion in pending)
            {
                completion.Result.TrySetCanceled();
                completion.Dispose();
            }
            pending.Clear();
            fixture.Dispose();
        }
    }

    // .NET for Android generates the Java callable wrapper for this implementation.
    private sealed class Completion(NativePlugin owner) : Java.Lang.Object, ICompletion
    {
        internal TaskCompletionSource<string> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void OnCompleted(string? value) => owner.Complete(this, value);
    }
}
