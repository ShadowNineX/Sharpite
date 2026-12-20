using Microsoft.Extensions.Logging;

namespace Sharpite;

[ProviderAlias("SharpiteWebView")]
internal sealed class WebViewLogProvider(LogLevel minimum) : DesktopLogProvider(minimum)
{
    private readonly Lock gate = new();
    private readonly HashSet<Subscription> subscriptions = [];
    private bool disposed;

    protected override bool Available { get { lock (gate) return subscriptions.Count > 0; } }

    internal IDisposable? Subscribe(Action<Action> post, Action<DesktopLogEntry> receive)
    {
        lock (gate)
        {
            if (disposed) return null;
            var subscription = new Subscription(this, post, receive);
            subscriptions.Add(subscription);
            return subscription;
        }
    }

    protected override void Publish(DesktopLogEntry entry)
    {
        Subscription[] targets;
        lock (gate) targets = [.. subscriptions];
        foreach (var target in targets) target.Post(entry);
    }

    public override void Dispose()
    {
        Subscription[] targets;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            targets = [.. subscriptions];
            subscriptions.Clear();
        }
        foreach (var target in targets) target.Dispose();
    }

    private sealed class Subscription(WebViewLogProvider owner, Action<Action> post, Action<DesktopLogEntry> receive) : IDisposable
    {
        private readonly Lock gate = new();
        private readonly Queue<DesktopLogEntry> pending = new();
        private bool disposed, scheduled;

        internal void Post(DesktopLogEntry entry)
        {
            lock (gate)
            {
                if (disposed) return;
                if (pending.Count == 64) pending.Dequeue();
                pending.Enqueue(entry);
                if (scheduled) return;
                scheduled = true;
            }
            post(Drain);
        }

        private void Drain()
        {
            DesktopLogEntry[] batch;
            lock (gate)
            {
                scheduled = false;
                if (disposed) return;
                batch = [.. pending];
                pending.Clear();
            }
            foreach (var entry in batch) receive(entry);
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                pending.Clear();
            }
            lock (owner.gate) owner.subscriptions.Remove(this);
        }
    }
}
