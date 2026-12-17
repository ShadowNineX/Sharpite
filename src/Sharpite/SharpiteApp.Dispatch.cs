namespace Sharpite;

public sealed partial class SharpiteApp
{
    /// <summary>Runs an action on the UI thread, immediately when already on it or by posting it otherwise.</summary>
    /// <param name="action">Work to perform on the UI thread.</param>
    /// <remarks>Posted work is not run after the event loop has stopped.</remarks>
    public void Dispatch(Action action)
    {
        if (IsUiThread && running && !quitting) action();
        else Post(action);
    }

    internal void Post(Action action)
    {
        if (!running || quitting) return;
        queue.Enqueue(action);
        Native.sp_wake();
    }

    /// <summary>Emits an event to all open windows whose documents are subscribed and permitted to receive it.</summary>
    /// <typeparam name="T">Generated event payload type.</typeparam>
    /// <param name="payload">Event data.</param>
    /// <returns>A task that completes after dispatching the event to the windows.</returns>
    public Task BroadcastAsync<T>(T payload) where T : IEvent =>
        DispatchAsync(() => { foreach (var window in windows.Values) window.Emit(payload); });

    internal Task DispatchAsync(Action action)
    {
        if (!running || quitting) return Task.FromException(new InvalidOperationException("App is not running."));
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatch(() =>
        {
            try { action(); done.TrySetResult(); }
            catch (Exception e) { done.TrySetException(e); }
        });
        // A quit can win the race between queuing this work and pumping it.
        // Do not leave an exported service waiting on a stopped event loop.
        return done.Task.WaitAsync(stopped.Token);
    }

    internal async Task<T> OnUiAsync<T>(Func<T> read)
    {
        T value = default!;
        await DispatchAsync(() => value = read()).ConfigureAwait(false);
        return value;
    }

    /// <summary>Requests a desktop notification.</summary>
    /// <param name="title">Notification title.</param>
    /// <param name="message">Notification body.</param>
    /// <remarks>Use <see cref="NotifyAsync"/> to check the submission result.</remarks>
    public void Notify(string title, string message) => Dispatch(() => SubmitNotification(title, message));

    /// <summary>Submits a notification on the UI thread and reports the desktop host's response.</summary>
    /// <param name="title">Notification title.</param>
    /// <param name="message">Notification body.</param>
    /// <returns>The submission result. A successful submission does not guarantee a visible banner.</returns>
    public Task<NotificationResult> NotifyAsync(string title, string message) =>
        OnUiAsync(() => SubmitNotification(title, message));

    internal NotificationResult SubmitNotification(string title, string message) =>
        Native.sp_notify(DesktopInput.Text(title), DesktopInput.Text(message));
}
