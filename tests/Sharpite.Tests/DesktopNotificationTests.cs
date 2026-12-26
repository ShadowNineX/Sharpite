using System.Text;
using Xunit;
using static Sharpite.DesktopNotificationStatus;

namespace Sharpite.Tests;

/// <summary>Validates notification handoff, scheduling and response ownership without contacting the user's desktop.</summary>
public sealed class DesktopNotificationTests
{
    private sealed class Host
    {
        internal readonly List<(NotificationOperation Op, long Ticket, string[] Fields)> Calls = [];
        internal readonly List<AppError> Errors = [];
        internal readonly List<NotificationResponse> Responses = [];
        internal readonly DesktopNotifications Center;
        internal DesktopNotificationStatus? Result = Accepted;

        internal Host(CancellationToken stopped = default, TimeProvider? time = null)
        {
            Center = new(new("Fixture", "1", "test", "x64", "11") { Id = "org.sharpite.fixture" },
                action => { action(); return Task.CompletedTask; }, Submit, Errors.Add, stopped, time);
            Center.Responded += Responses.Add;
        }

        private bool Submit(NotificationOperation op, long ticket, byte[] payload)
        {
            Calls.Add((op, ticket, Encoding.UTF8.GetString(payload).Split('\0')));
            if (Result is { } result) Center.Complete(ticket, result);
            return true;
        }
    }

    /// <summary>Service expiry releases capacity without emitting a gesture or expiring a newer delivery.</summary>
    [Fact]
    public async Task SilentExpiryReleasesOnlyTheMatchingTicket()
    {
        var host = new Host();
        var center = host.Center;
        var message = new DesktopNotification("one", "Notice", "Body");
        await center.SendAsync(message);
        var previous = host.Calls[^1].Ticket;
        await center.SendAsync(message);
        var current = host.Calls[^1].Ticket;
        center.Receive(previous, "one", "", "");
        center.Receive(current, "one", "default", "");
        Assert.Equal("default", Assert.Single(host.Responses).ActionId);
        for (var index = 0; index < 513; index++)
        {
            var id = $"expired-{index}";
            Assert.Equal(Accepted, await center.SendAsync(message with { Id = id }));
            var ticket = host.Calls[^1].Ticket;
            center.Receive(ticket, id, "", "");
            center.Receive(ticket, id, "dismiss", "");
        }
        Assert.Single(host.Responses);
        Assert.Empty(host.Errors);
    }

    /// <summary>Rejects unsafe IDs, embedded terminators, duplicated and reserved buttons and conflicting options.</summary>
    [Fact]
    public async Task RejectsInvalidRequestsBeforeDispatch()
    {
        var host = new Host();
        var center = host.Center;
        await Assert.ThrowsAsync<ArgumentException>(() => center.SendAsync(new("../item", "title", "body")));
        await Assert.ThrowsAsync<ArgumentException>(() => center.SendAsync(new("item", "title", "a\0b")));
        await Assert.ThrowsAsync<ArgumentException>(() => center.SendAsync(new("item", "title", "b") { Silent = true, Sound = "Bell" }));
        await Assert.ThrowsAsync<ArgumentException>(() => center.SendAsync(new("item", "title", "b") { Attachments = ["file.png"] }));
        await Assert.ThrowsAsync<ArgumentException>(() => center.SendAsync(new("item", "title", "b") { Category = "unknown" }));
        await Assert.ThrowsAsync<ArgumentException>(() => center.RegisterCategoryAsync("inbox", new NotificationAction("default", "Body")));
        await Assert.ThrowsAsync<ArgumentException>(() => center.RegisterCategoryAsync("inbox", new("done", "Done"), new("done", "Other")));
        await Assert.ThrowsAsync<ArgumentException>(() => center.RegisterCategoryAsync("inbox",
            new("one", "One", AcceptsReply: true), new("two", "Two", AcceptsReply: true)));
        Assert.Empty(host.Calls);
    }

    /// <summary>Checks the version-independent native payload, reply binding and stale-action rejection.</summary>
    [Fact]
    public async Task ReplacementCannotReceiveOldOrUnregisteredActions()
    {
        var host = new Host();
        var center = host.Center;
        var actions = new[] { new NotificationAction("answer", "Reply", AcceptsReply: true, ReplyPlaceholder: "Message") };
        Assert.Equal(Accepted, await center.RegisterCategoryAsync("mail", actions));
        actions[0] = new("bad", "Overwritten");
        var first = new DesktopNotification("one", "Message", "Line 1\n📩") { Category = "mail", Group = "topic", Data = "private" };
        Assert.Equal(Accepted, await center.SendAsync(first));
        var old = host.Calls[^1];
        Assert.Equal(NotificationOperation.Show, old.Op);
        Assert.Equal(["org.sharpite.fixture", "Fixture", "one", "Message", "Line 1\n📩", "", "mail", "topic",
            "", "0", "1", "0", "1", "answer", "Reply", "0", "1", "Message", "0", ""], old.Fields);
        Assert.Equal(Accepted, await center.SendAsync(first with { Data = "next" }));
        long current = host.Calls[^1].Ticket;
        center.Receive(old.Ticket, "one", "answer", "stale");
        center.Receive(current, "one", "bad", "unknown");
        center.Receive(current, "wrong", "answer", "wrong key");
        Assert.Empty(host.Responses);
        center.Receive(current, "one", "answer", "Message text");
        center.Receive(current, "one", "answer", "replay");
        Assert.Equal(new("one", "answer", "Message text", "next"), Assert.Single(host.Responses));
        Assert.Empty(host.Errors);
    }

    /// <summary>Failed replacement preserves the previous action. Successful removal prevents future actions.</summary>
    [Fact]
    public async Task DeliveryFailuresDoNotAdoptTheWrongContext()
    {
        var host = new Host();
        var center = host.Center;
        var message = new DesktopNotification("key", "Notice", "Body") { Data = "old", Group = "chat" };
        await center.SendAsync(message);
        var original = host.Calls[^1].Ticket;
        host.Result = Failed;
        Assert.Equal(Failed, await center.SendAsync(message with { Data = "new" }));
        center.Receive(original, "key", "default", "ignored");
        Assert.Equal(new("key", "default", null, "old"), Assert.Single(host.Responses));
        host.Result = Accepted;
        await center.SendAsync(message);
        var second = host.Calls[^1].Ticket;
        Assert.Equal(Accepted, await center.RemoveAsync("key"));
        Assert.Equal("chat", host.Calls[^1].Fields[7]);
        center.Receive(second, "key", "dismiss", "");
        Assert.Single(host.Responses);
    }

    /// <summary>Authorization stays explicit and shutdown releases an unanswered request and queued calls.</summary>
    [Fact]
    public async Task PendingPermissionDoesNotSurviveShutdown()
    {
        using var lifetime = new CancellationTokenSource();
        var host = new Host(lifetime.Token) { Result = Undetermined };
        Assert.Equal(Undetermined, await host.Center.GetPermissionAsync());
        Assert.Equal(NotificationOperation.Status, Assert.Single(host.Calls).Op);
        host.Result = null;
        var prompt = host.Center.RequestPermissionAsync();
        var queued = Enumerable.Range(0, 32).Select(_ => host.Center.ClearAsync()).ToArray();
        Assert.Equal(NotificationOperation.Authorize, host.Calls[^1].Op);
        await lifetime.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => prompt);
        foreach (var request in queued)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        host.Center.Shutdown();
        Assert.Equal([NotificationOperation.Status, NotificationOperation.Authorize, NotificationOperation.Shutdown],
            host.Calls.Select(call => call.Op));
    }

    /// <summary>A pending timer can be cancelled without delivering. macOS sends the delay to the OS.</summary>
    [Fact]
    public async Task ScheduledRequestsCanBeRemovedAndReplaced()
    {
        using var lifetime = new CancellationTokenSource();
        var clock = new FixedTime();
        var host = new Host(lifetime.Token, clock);
        var message = new DesktopNotification("one", "Hello", "Test") { DeliverAt = clock.GetUtcNow().AddMinutes(1) };
        var scheduled = await host.Center.SendAsync(message);
        if (OperatingSystem.IsMacOS())
        {
            Assert.Equal(Accepted, scheduled);
            Assert.Equal("60000", Assert.Single(host.Calls).Fields[11]);
        }
        else
        {
            Assert.Equal(Scheduled, scheduled);
            Assert.Empty(host.Calls);
        }
        Assert.Equal(Accepted, await host.Center.RemoveAsync("one"));
        await host.Center.SendAsync(message);
        await host.Center.SendAsync(message with { DeliverAt = null });
        Assert.Equal("0", host.Calls[^1].Fields[11]);
        Assert.Equal(Accepted, await host.Center.ClearAsync());
        await lifetime.CancelAsync();
        Assert.Empty(host.Errors);
    }

    private sealed class FixedTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;
    }
}
