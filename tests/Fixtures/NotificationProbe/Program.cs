using Sharpite;
using Sharpite.Samples;
using static Sharpite.DesktopNotificationStatus;

string? bus = Environment.GetEnvironmentVariable("SHARPITE_NOTIFICATION_TEST_BUS");
if (!OperatingSystem.IsLinux() || string.IsNullOrEmpty(bus) || bus != Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS"))
    throw new InvalidOperationException("Run the notification probe only under the test script's private bus.");
using var app = SharpiteApp.CreateBuilder(args).Identity("org.sharpite.probe.notifications", "Notification probe").Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 30, error =>
{
    if (error is null)
    {
        Environment.ExitCode = 0;
        Console.WriteLine("PASS: private notification service, categories, replacement, actions, errors and scheduling");
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
smoke.Begin("notification host");
app.Error += error => smoke.Fail(error.Message);
app.WindowReady += window => { _ = RunProbe(app.Notifications, smoke); };
app.Run();

static async Task RunProbe(DesktopNotifications center, SmokeTest smoke)
{
    static void Check(DesktopNotificationStatus actual, DesktopNotificationStatus expected)
    {
        if (actual != expected) throw new InvalidOperationException($"Expected {expected}, received {actual}.");
    }

    try
    {
        Check(await center.GetPermissionAsync(), Allowed);
        Check(await center.RegisterCategoryAsync("mail", new NotificationAction("read", "Mark as read")), Accepted);
        Check(await center.RegisterCategoryAsync("reply", new NotificationAction("reply", "Reply", AcceptsReply: true)), Unsupported);
        var response = new TaskCompletionSource<NotificationResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivered = new TaskCompletionSource<NotificationResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        center.Responded += value => (value.Id == "timer" ? delivered : response).TrySetResult(value);
        var message = new DesktopNotification("one", "Initial", "Hello") { Category = "mail", Silent = true };
        Check(await center.SendAsync(message), Accepted);
        Check(await center.SendAsync(message with { Title = "Replacement", Body = "<test> & 消息", Data = "private" }), Accepted);
        var action = await response.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (action != new NotificationResponse("one", "read", null, "private")) throw new InvalidOperationException("Unexpected notification action.");
        Check(await center.RemoveAsync("one"), Accepted);
        Check(await center.SendAsync(new("fail", "Rejected", "Body")), Failed);
        Check(await center.SendAsync(new("cancel", "Cancelled", "Body") { DeliverAt = DateTimeOffset.UtcNow.AddMinutes(1) }), Scheduled);
        Check(await center.RemoveAsync("cancel"), Accepted);
        Check(await center.SendAsync(new("timer", "Scheduled", "Body") { DeliverAt = DateTimeOffset.UtcNow.AddMilliseconds(120) }), Scheduled);
        var timed = await delivered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (timed.ActionId != "default") throw new InvalidOperationException("Unexpected scheduled action.");
        Check(await center.ClearAsync(), Accepted);
        Check(await center.UnregisterCategoryAsync("mail"), Accepted);
        smoke.Pass();
    }
    catch (Exception ex) { smoke.Fail(ex.ToString()); }
}
