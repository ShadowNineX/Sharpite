using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using static Sharpite.DesktopNotificationStatus;

namespace Sharpite;

/// <summary>Controls native desktop notifications while the application is running.</summary>
/// <remarks>Only the host can supply actions, file paths or permission requests. Await each operation asynchronously.</remarks>
public sealed class DesktopNotifications
{
    private sealed record Active(long Ticket, DesktopNotification Message, NotificationAction[] Actions);
    private readonly AppInfo app;
    private readonly Func<Action, Task> dispatch;
    private readonly Func<NotificationOperation, long, byte[], bool> submit;
    private readonly Action<AppError> report;
    private readonly CancellationToken stopped;
    private readonly TimeProvider time;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<string, NotificationAction[]> categories = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Active> active = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CancellationTokenSource> timers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<DesktopNotificationStatus>> pending = new();
    private static long nextTicket;
    private bool initialized;

    internal DesktopNotifications(AppInfo app, Func<Action, Task> dispatch, Func<NotificationOperation, long, byte[], bool> submit,
        Action<AppError> report, CancellationToken stopped, TimeProvider? time = null)
    {
        this.app = app;
        this.dispatch = dispatch;
        this.submit = submit;
        this.report = report;
        this.stopped = stopped;
        this.time = time ?? TimeProvider.System;
    }

    /// <summary>Raised on the UI thread for actions on this process's notifications.</summary>
    public event Action<NotificationResponse>? Responded;

    /// <summary>Checks permission or service availability without opening a permission prompt.</summary>
    public Task<DesktopNotificationStatus> GetPermissionAsync() => Execute(NotificationOperation.Status);

    /// <summary>Requests authorization on macOS and checks service status on Windows and Linux.</summary>
    public Task<DesktopNotificationStatus> RequestPermissionAsync() => Execute(NotificationOperation.Authorize);

    /// <summary>Registers or replaces a category of one to four buttons, including at most one reply.</summary>
    public Task<DesktopNotificationStatus> RegisterCategoryAsync(string category, params NotificationAction[] actions)
    {
        Key(category);
        ArgumentNullException.ThrowIfNull(actions);
        if (actions.Length is < 1 or > 4) throw new ArgumentOutOfRangeException(nameof(actions));
        var copy = actions.ToArray();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var action in copy)
        {
            ArgumentNullException.ThrowIfNull(action);
            Key(action.Id);
            if (action.Id is "default" or "dismiss" || !ids.Add(action.Id))
                throw new ArgumentException("Use distinct, non-reserved action keys.", nameof(actions));
            ArgumentException.ThrowIfNullOrWhiteSpace(action.Title);
            CheckText(action.Title, 128);
            CheckText(action.ReplyPlaceholder, 256);
            if (!action.AcceptsReply && action.ReplyPlaceholder is not null)
                throw new ArgumentException("Only a reply action can have a placeholder.", nameof(actions));
        }
        if (copy.Count(a => a.AcceptsReply) > 1)
            throw new ArgumentException("Only one reply action is supported.", nameof(actions));
        return Execute(NotificationOperation.Register, category: category, actions: copy);
    }

    /// <summary>Removes a registered category. A later send cannot refer to this category.</summary>
    public Task<DesktopNotificationStatus> UnregisterCategoryAsync(string category) =>
        Execute(NotificationOperation.Unregister, category: Key(category));

    /// <summary>Delivers or schedules a notification using the host's configured desktop identity.</summary>
    /// <remarks>Reusing an ID replaces the pending timer or requests an update from the platform.</remarks>
    public Task<DesktopNotificationStatus> SendAsync(DesktopNotification message)
    {
        ArgumentNullException.ThrowIfNull(message);
        Key(message.Id);
        if (message.Category is not null) Key(message.Category);
        if (message.Group is not null) Key(message.Group);
        ArgumentException.ThrowIfNullOrWhiteSpace(message.Title);
        ArgumentNullException.ThrowIfNull(message.Body);
        CheckText(message.Title, 512);
        CheckText(message.Body, 8192);
        CheckText(message.Subtitle, 512);
        CheckText(message.Sound, 256);
        CheckText(message.Data, 8192);
        if (!Enum.IsDefined(message.Priority)) throw new ArgumentOutOfRangeException(nameof(message));
        if (message.Sound is not null && (string.IsNullOrWhiteSpace(message.Sound) || message.Silent))
            throw new ArgumentException("Choose a sound name or silence.", nameof(message));
        ArgumentNullException.ThrowIfNull(message.Attachments);
        if (message.Attachments.Count > 8) throw new ArgumentOutOfRangeException(nameof(message));
        var files = message.Attachments.ToArray();
        foreach (var path in files)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            CheckText(path, 4096);
            if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
                throw new ArgumentException("Use an existing, absolute attachment file path.", nameof(message));
        }
        return Execute(NotificationOperation.Show, message.Id, message.Category, message: message with { Attachments = files });
    }

    /// <summary>Cancels a future delivery and asks the service to remove the notification by ID.</summary>
    public Task<DesktopNotificationStatus> RemoveAsync(string id) =>
        Execute(NotificationOperation.Remove, Key(id));

    /// <summary>Cancels all local timers and clears the app's notifications as supported by the desktop.</summary>
    public Task<DesktopNotificationStatus> ClearAsync() => Execute(NotificationOperation.Clear);

    private async Task<DesktopNotificationStatus> Execute(NotificationOperation op, string? id = null, string? category = null,
        NotificationAction[]? actions = null, DesktopNotification? message = null, CancellationTokenSource? due = null)
    {
        await gate.WaitAsync(stopped).ConfigureAwait(false);
        try
        {
            // A preceding request can release the semaphore before the
            // cancellation callback for this waiter gets to run.
            stopped.ThrowIfCancellationRequested();
            if (due is not null)
            {
                if (timers.GetValueOrDefault(id!) != due) return Unavailable;
                timers.Remove(id!);
            }
            if (op == NotificationOperation.Show && category is not null && !categories.TryGetValue(category, out actions))
                throw new ArgumentException("Register the notification category before sending.", nameof(category));
            if (op == NotificationOperation.Register && categories.Count >= 128 && !categories.ContainsKey(category!))
                throw new InvalidOperationException("Remove a notification category before registering more.");
            if (op == NotificationOperation.Show && !active.ContainsKey(id!) && !timers.ContainsKey(id!) &&
                active.Count + timers.Count >= 512)
                throw new InvalidOperationException("Remove tracked notifications before sending more.");

            var delay = message?.DeliverAt - time.GetUtcNow();
            var delayMs = delay is { } interval ? (long)Math.Ceiling(Math.Max(0, interval.TotalMilliseconds)) : 0;
            var payload = Encode(id, category, actions, message, delayMs);
            if (op == NotificationOperation.Show && delayMs > 0 && !OperatingSystem.IsMacOS())
            {
                // Check the host lifecycle before starting the process-local timer.
                await dispatch(static () => { }).ConfigureAwait(false);
                CancelTimer(id!);
                var timer = CancellationTokenSource.CreateLinkedTokenSource(stopped);
                timers[id!] = timer;
                _ = DeliverLater(message!, timer);
                return Scheduled;
            }
            if (op == NotificationOperation.Remove && CancelTimer(id!) && !active.ContainsKey(id!)) return Accepted;
            if (op == NotificationOperation.Clear)
            {
                foreach (var timer in timers.Values) timer.Cancel();
                timers.Clear();
            }
            long ticket = Interlocked.Increment(ref nextTicket);
            var result = await Request(op, ticket, payload).ConfigureAwait(false);
            if (result != Accepted) return result;
            switch (op)
            {
                case NotificationOperation.Register: categories[category!] = actions!; break;
                case NotificationOperation.Unregister: categories.Remove(category!); break;
                case NotificationOperation.Show:
                    CancelTimer(id!);
                    active[id!] = new(ticket, message!, actions ?? []);
                    break;
                case NotificationOperation.Remove: active.Remove(id!); break;
                case NotificationOperation.Clear: active.Clear(); break;
            }
            return result;
        }
        finally { gate.Release(); }
    }

    private bool CancelTimer(string id)
    {
        if (!timers.Remove(id, out var timer)) return false;
        timer.Cancel();
        return true;
    }

    private async Task DeliverLater(DesktopNotification message, CancellationTokenSource timer)
    {
        try
        {
            var deadline = message.DeliverAt!.Value;
            while (true)
            {
                var delay = deadline - time.GetUtcNow();
                if (delay <= TimeSpan.Zero) break;
                await Task.Delay(delay.TotalDays > 1 ? TimeSpan.FromDays(1) : delay, time, timer.Token).ConfigureAwait(false);
            }
            var result = await Execute(NotificationOperation.Show, message.Id, message.Category,
                message: message with { DeliverAt = null }, due: timer).ConfigureAwait(false);
            if (!timer.IsCancellationRequested && result != Accepted)
                report(new("notification", $"Scheduled delivery returned {result}."));
        }
        catch (OperationCanceledException) when (timer.IsCancellationRequested || stopped.IsCancellationRequested) { }
        catch (Exception ex) { report(new("notification", "Scheduled delivery failed.", Exception: ex)); }
        finally { timer.Dispose(); }
    }

    private async Task<DesktopNotificationStatus> Request(NotificationOperation op, long ticket, byte[] payload)
    {
        var completion = new TaskCompletionSource<DesktopNotificationStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[ticket] = completion;
        try
        {
            await dispatch(() =>
            {
                stopped.ThrowIfCancellationRequested();
                if (submit(op, ticket, payload)) initialized = true;
                else completion.TrySetResult(Unavailable);
            }).ConfigureAwait(false);
            // Permission dialogs await the user's decision or application shutdown.
            if (op == NotificationOperation.Authorize) return await completion.Task.WaitAsync(stopped).ConfigureAwait(false);
            return await completion.Task.WaitAsync(TimeSpan.FromSeconds(30), stopped).ConfigureAwait(false);
        }
        catch (TimeoutException) { return Failed; }
        catch (EntryPointNotFoundException) { return Unsupported; }
        finally { pending.TryRemove(ticket, out _); }
    }

    internal void Complete(long ticket, DesktopNotificationStatus status)
    {
        if (pending.TryGetValue(ticket, out var completion))
            completion.TrySetResult(status is >= Unavailable and <= Failed ? status : Failed);
    }

    internal void Receive(long ticket, string id, string action, string reply) =>
        _ = DeliverResponse(ticket, id, action, reply);

    private async Task DeliverResponse(long ticket, string id, string action, string reply)
    {
        try
        {
            NotificationResponse response;
            await gate.WaitAsync(stopped).ConfigureAwait(false);
            try
            {
                stopped.ThrowIfCancellationRequested();
                if (!active.TryGetValue(id, out var sent) || sent.Ticket != ticket) return;
                if (action.Length == 0)
                {
                    // The native service retired this delivery without a user action.
                    active.Remove(id);
                    return;
                }
                var button = sent.Actions.FirstOrDefault(a => a.Id == action);
                if (button is null && action is not ("default" or "dismiss")) return;
                active.Remove(id);
                response = new(id, action, button?.AcceptsReply == true ? reply : null, sent.Message.Data);
            }
            finally { gate.Release(); }
            await dispatch(() => Responded?.Invoke(response)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stopped.IsCancellationRequested) { }
        catch (Exception ex) { report(new("notification", "Notification response handler failed.", Exception: ex)); }
    }

    internal void Shutdown()
    {
        if (!initialized) return;
        initialized = false;
        try { submit(NotificationOperation.Shutdown, Interlocked.Increment(ref nextTicket), Encode(null, null, null, null, 0)); }
        catch (Exception ex) { report(new("notification", "Notification cleanup failed.", Exception: ex)); }
    }

    private static string Key(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value.Length > 64 || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')))
            throw new ArgumentException("Use up to 64 ASCII letters, digits, dots, underscores or hyphens.", nameof(value));
        return value;
    }

    private static void CheckText(string? value, int maxLength)
    {
        if (value is not null && (value.Length > maxLength || value.Contains('\0')))
            throw new ArgumentException($"Text cannot contain NUL or exceed {maxLength} characters.", nameof(value));
    }

    private byte[] Encode(string? id, string? category, NotificationAction[]? actions, DesktopNotification? message, long delayMs)
    {
        // Field order and limits match rust/src/notifications/mod.rs. Host data never crosses the ABI.
        var text = new StringBuilder();
        void Field(string? value) => text.Append(value).Append('\0');
        CheckText(app.Name, 512);
        CheckText(app.Id, 128);
        Field(app.Id);
        Field(app.Name);
        Field(id);
        Field(message?.Title);
        Field(message?.Body);
        Field(message?.Subtitle);
        Field(category);
        Field(message?.Group ?? (id is not null && message is null ? active.GetValueOrDefault(id)?.Message.Group : null));
        Field(message?.Sound);
        Field(message?.Silent == true ? "1" : "0");
        Field(((int)(message?.Priority ?? NotificationPriority.Normal)).ToString(CultureInfo.InvariantCulture));
        Field(delayMs.ToString(CultureInfo.InvariantCulture));
        Field((actions?.Length ?? 0).ToString(CultureInfo.InvariantCulture));
        foreach (var action in actions ?? [])
        {
            Field(action.Id);
            Field(action.Title);
            Field(action.IsDestructive ? "1" : "0");
            Field(action.AcceptsReply ? "1" : "0");
            Field(action.ReplyPlaceholder);
        }
        Field((message?.Attachments.Count ?? 0).ToString(CultureInfo.InvariantCulture));
        foreach (var path in message?.Attachments ?? []) Field(path);
        var bytes = Encoding.UTF8.GetBytes(text.ToString());
        if (bytes.Length > 131072) throw new ArgumentException("Notification fields exceed the native message limit.");
        return bytes;
    }
}
