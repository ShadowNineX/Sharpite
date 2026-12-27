# Interactive desktop notifications

Use `app.Notifications` in a running desktop host for buttons, replies, delivery times and removal. For a title and body alone, the existing [notification methods](../desktop/desktop-api.md#notification-feedback) keep their original behavior. The frontend `Notifications` grant does not allow access to the richer API.

On Windows, grant `AllowNotificationPermissionChecks()` on a local window so its page can call `desktop.notifications.getPermission()` or `requestPermission()`. Both read the Windows setting without opening a prompt. The result distinguishes `allowed`, `denied` and an unavailable service or app identity. Grant `DesktopAccess.Notifications` separately to let the page send a notification.

## Send a notification with an action

Subscribe once before `app.Run()`. Invoke the asynchronous method after the window is ready, for example when a user chooses to enable reminders. Keep the event loop running while awaiting the result.

```csharp
using Sharpite;
using static Sharpite.DesktopNotificationStatus;

using var app = SharpiteApp.CreateBuilder(args)
    .Identity("org.example.inbox", "Inbox")
    .Build();

app.Notifications.Responded += response =>
{
    if (response.ActionId == "read" && response.Data == "order-19")
        Console.WriteLine("Marked order 19 as read.");
};

app.WindowReady += async window =>
{
    try
    {
        // Check the existing permission without prompting at startup.
        var status = await app.Notifications.GetPermissionAsync();
        if (status == Allowed)
            Console.WriteLine(await RemindAsync(app.Notifications));
    }
    catch (OperationCanceledException) { } // App shutdown
};
app.Run();

static async Task<DesktopNotificationStatus> RemindAsync(DesktopNotifications center)
{
    var status = await center.RegisterCategoryAsync("orders",
        new NotificationAction("read", "Mark as read"));
    if (status != Accepted) return status;

    return await center.SendAsync(new DesktopNotification(
        "order-19-ready", "Order ready", "Order 19 is ready for collection.")
    {
        Category = "orders",
        Group = "orders",
        Data = "order-19",
        Silent = true
    });
}
```

The example assumes one window. For multi-window apps, choose which window initiates delivery. If a page initiates the operation, expose a narrow [host binding](../desktop/binding-policy.md) for a known reminder. Keep the category, actions, attachment files and application data under host control.

## Permissions and delivery

`GetPermissionAsync()` checks availability without asking for permission. When the result is `Undetermined`, call `RequestPermissionAsync()` from a user action that explains the request. macOS can prompt. Windows and Linux check the existing settings or service. Respect `Denied` and provide an in-app alternative.

- `Accepted` means the desktop accepted the operation. Focus modes, lock screens and user settings can suppress banners.
- `Scheduled` means the host queued a timer. Set `DeliverAt` to a future `DateTimeOffset`. Windows and Linux require the process to stay open. macOS sends the request to the OS, which can deliver it after exit. macOS uses a minimum delay of one second and returns `Accepted`.
- `Unavailable` indicates a missing service or identity. `Unsupported` indicates an option the desktop cannot provide. `Failed` indicates a rejected or timed-out operation. A queued timer that later fails reports a notification error through `app.Error`.

Reuse an ID to request replacement. On Windows and Linux a new future delivery replaces a pending timer. An existing visible notification can remain until that timer fires. Call `await center.RemoveAsync("order-19-ready")` to cancel a timer and request removal, or `await center.ClearAsync()` to clear the app's notifications. On Linux this applies to entries tracked on the current service connection. Remove tracked entries periodically if the desktop does not send close events.

## Actions and data

Register one to four buttons per category. IDs use up to 64 ASCII letters, digits, dots, underscores or hyphens. The body click uses `default` and user dismissal can return `dismiss`. Both names are reserved. To allow one text reply, create a button with `AcceptsReply: true` and an optional `ReplyPlaceholder`. Treat `response.Reply` as untrusted text.

`Responded` runs on the UI thread for the first recognized response to the current delivery. `Data` stays in the host process. Neither the callback nor its data survives a restart. Avoid putting private content in the title, body, images or reply placeholder. Register categories before sending, keep them registered while timers need them and remove unused ones with `UnregisterCategoryAsync`. The host tracks up to 128 categories and 512 active notifications and timers.

## Platform requirements

| Desktop | Behavior |
| --- | --- |
| Windows | Provision a matching [AppUserModelID](https://learn.microsoft.com/en-us/windows/win32/shell/enable-desktop-toast-with-appusermodelid) during installation. Setting `Identity` alone does not install it. Toasts support one local image, a group, passive or normal priority, and sound names such as `Mail`, `IM`, `SMS` and `Reminder`. [Text reply](https://learn.microsoft.com/en-us/uwp/api/windows.ui.notifications.toastactivatedeventargs) requires Windows 10 version 1903 or later. Older Windows builds can restrict tag and group length to 16. Destructive styling and higher priorities return `Unsupported`. |
| macOS | Run a packaged app with a bundle identifier. Sharpite uses [UserNotifications](https://developer.apple.com/documentation/usernotifications/unusernotificationcenter) and needs the notification center delegate for responses. The host can register destructive or reply actions, group conversations and use supported sounds. Attachments are staged as copies. Passive and time-sensitive requests require OS support. Critical delivery returns `Unsupported`. |
| Linux | The [desktop notification service](https://specifications.freedesktop.org/notification/latest/) must be reachable over the session bus. The service advertises action support. Reply buttons return `Unsupported`. Sound, urgency and grouping are hints. Only the first attachment is used as an image. |

Use `Attachments` only with trusted absolute paths to existing local files, up to eight in the host API. The OS or notification daemon can read or copy them. Use `Silent` or `Sound` individually. Desktop policies and supported formats vary.
