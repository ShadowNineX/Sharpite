using System.Collections.Concurrent;

namespace Sharpite;

public sealed partial class SharpiteBuilder
{
    internal bool SingleInstance;
    internal readonly HashSet<string> DeepLinkSchemes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Forwards subsequent launches to the first instance for this user and app ID.</summary>
    /// <param name="enabled">Whether to enable single-instance activation.</param>
    /// <returns>This builder.</returns>
    public SharpiteBuilder UseSingleInstance(bool enabled = true) { SingleInstance = enabled; return this; }

    /// <summary>Recognizes absolute links with this URI scheme in launch arguments.</summary>
    /// <param name="scheme">An RFC 3986 URI scheme, without a colon.</param>
    /// <returns>This builder.</returns>
    public SharpiteBuilder DeepLink(string scheme)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scheme);
        if (!Uri.CheckSchemeName(scheme)) throw new ArgumentException("Invalid URI scheme.", nameof(scheme));
        DeepLinkSchemes.Add(scheme);
        return this;
    }
}

public sealed partial class SharpiteApp
{
    private ActivationEndpoint? activation;
    private readonly ConcurrentQueue<string[]> pendingActivations = new();
    private readonly ConcurrentQueue<string> pendingOpenUrls = new();
    private readonly object activationGate = new();
    private readonly List<string> initialOpenUrls = [];
    private int activationReady, activationStopped, pendingActivationCount;

    /// <summary>Occurs on the UI thread when a later launch forwards its arguments.</summary>
    public event Action<string[]>? Activated;
    /// <summary>Occurs on the UI thread for each recognized link in a later launch.</summary>
    public event Action<string>? DeepLinkOpened;
    /// <summary>Returns a copy of the arguments supplied to the initial launch.</summary>
    public string[] GetInitialArguments() => (string[])builder.Arguments.Clone();
    /// <summary>Returns recognized deep links from the initial launch.</summary>
    public string[] GetInitialDeepLinks() { lock (activationGate) return FindDeepLinks(builder.Arguments).Concat(initialOpenUrls).ToArray(); }
    private string[] FindDeepLinks(IEnumerable<string> args) => args.Where(value =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && builder.DeepLinkSchemes.Contains(uri.Scheme)).ToArray();

    private bool StartActivation()
    {
        if (!builder.SingleInstance) return true;
        activation = ActivationEndpoint.Start(builder.AppId, ReceiveActivation, builder.Arguments, out bool primary,
            ex => Post(() => Report(new("activation", ex.Message, Exception: ex))));
        return primary;
    }
    private bool ReceiveActivation(string[] args)
    {
        lock (activationGate)
        {
            if (Volatile.Read(ref activationStopped) != 0) return false;
            if (Interlocked.Increment(ref pendingActivationCount) > 128) { Interlocked.Decrement(ref pendingActivationCount); return false; }
            pendingActivations.Enqueue(args);
        }
        ScheduleActivations();
        return true;
    }
    // Native open-URL Apple events can arrive during NSApplication startup,
    // before the first window exists. Preserve those as initial deep links.
    private void ReceiveOpenUrl(string url)
    {
        if (url.Length > 65536 || FindDeepLinks([url]).Length == 0) return;
        lock (activationGate)
        {
            if (Volatile.Read(ref activationStopped) != 0) return;
            if (activationReady == 0) { if (initialOpenUrls.Count < 128) initialOpenUrls.Add(url); return; }
            if (Interlocked.Increment(ref pendingActivationCount) > 128) { Interlocked.Decrement(ref pendingActivationCount); return; }
            pendingOpenUrls.Enqueue(url);
        }
        ScheduleActivations();
    }
    private void ActivationReady()
    {
        lock (activationGate)
        {
            if (activationReady != 0) return;
            Volatile.Write(ref activationReady, 1);
        }
        InvokeAppAction(InitialAppAction, initial: true);
        ScheduleActivations();
    }
    private void ScheduleActivations()
    {
        if (Volatile.Read(ref activationReady) == 0 || Volatile.Read(ref activationStopped) != 0) return;
        Post(DrainActivations);
    }
    private void ActivationCallback(Action action)
    {
        try { action(); }
        catch (Exception ex) { Report(new("activation", ex.Message, Exception: ex)); }
    }
    private void NotifyDeepLink(string link)
    {
        if (DeepLinkOpened is { } handlers)
            foreach (Action<string> handler in handlers.GetInvocationList())
                ActivationCallback(() => handler(link));
        ActivationCallback(() => Broadcast("activation.deepLink", link));
    }
    private void DrainActivations()
    {
        while (Volatile.Read(ref activationStopped) == 0 && pendingActivations.TryDequeue(out var args))
        {
            Interlocked.Decrement(ref pendingActivationCount);
            ActivationCallback(RestoreMainWindow);
            if (Activated is { } handlers)
                foreach (Action<string[]> handler in handlers.GetInvocationList())
                    ActivationCallback(() => handler((string[])args.Clone()));
            ActivationCallback(() => Broadcast("activation.activated", args));
            InvokeAppAction(builder.AppActions?.FromArguments(args));
            foreach (var link in FindDeepLinks(args)) NotifyDeepLink(link);
        }
        while (Volatile.Read(ref activationStopped) == 0 && pendingOpenUrls.TryDequeue(out var url))
        {
            Interlocked.Decrement(ref pendingActivationCount);
            ActivationCallback(RestoreMainWindow);
            NotifyDeepLink(url);
        }
    }
    private void StopActivation()
    {
        lock (activationGate) Volatile.Write(ref activationStopped, 1);
        activation?.Dispose(); activation = null;
        while (pendingActivations.TryDequeue(out _)) Interlocked.Decrement(ref pendingActivationCount);
        while (pendingOpenUrls.TryDequeue(out _)) Interlocked.Decrement(ref pendingActivationCount);
    }
}
