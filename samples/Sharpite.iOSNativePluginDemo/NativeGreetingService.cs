using Sharpite;
using Sharpite.iOSNativePluginDemo.Binding;

[assembly: JsEvent<Sharpite.iOSNativePluginDemo.NativeGreetingReceived>]

namespace Sharpite.iOSNativePluginDemo;

/// <summary>Exposes the scene's native Swift greeting command.</summary>
public interface INativeGreeting
{
    /// <summary>Requests a greeting from the Swift framework.</summary>
    Task<string> GreetAsync(string name, CancellationToken cancellationToken = default);
}

/// <summary>Reports the message delivered by the Swift plugin's delegate.</summary>
/// <param name="Message">The native delegate message.</param>
public sealed record NativeGreetingReceived(string Message) : IEvent;

internal sealed class NativeGreetingService : INativeGreeting, IDisposable
{
    private readonly Action<Action> dispatch;
    private readonly Callback callback;
    private SPGreetingPlugin? plugin;

    internal NativeGreetingService(Action<Action> dispatch, Func<NativeGreetingReceived, Task> emit)
    {
        this.dispatch = dispatch;
        // The native delegate property is weak. Keep the Objective-C peer alive
        // for the scene, then detach it before disposing the plugin.
        callback = new(emit);
        plugin = new SPGreetingPlugin { WeakDelegate = callback };
    }

    public Task<string> GreetAsync(string name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        dispatch(() =>
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var native = plugin ?? throw new ObjectDisposedException(nameof(NativeGreetingService));
                result.TrySetResult(native.Greet(name.Trim()));
            }
            catch (OperationCanceledException error) { result.TrySetCanceled(error.CancellationToken); }
            catch (Exception error) { result.TrySetException(error); }
        });
        return result.Task;
    }

    public void Dispose()
    {
        if (plugin is not { } native) return;
        plugin = null;
        native.WeakDelegate = null;
        native.Dispose();
        callback.Dispose();
    }

    private sealed class Callback(Func<NativeGreetingReceived, Task> emit) : SPGreetingPluginDelegate
    {
        public override async void DidProduceMessage(SPGreetingPlugin plugin, string message)
        {
            try { await emit(new(message)).ConfigureAwait(false); }
            catch (Exception error) { Console.Error.WriteLine(error); }
        }
    }
}
