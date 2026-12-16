using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;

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
    private void ActivationReady() { lock (activationGate) Volatile.Write(ref activationReady, 1); ScheduleActivations(); }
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

// A dedicated owner thread acquires and releases the cross-process mutex, since
// mutex ownership is thread-affine. Pipe ACLs restrict clients to the same user.
internal sealed class ActivationEndpoint : IDisposable
{
    private const int MaxPayload = 65536, MaxArguments = 128;
    private readonly CancellationTokenSource stop = new();
    private readonly ManualResetEventSlim ready = new();
    private readonly Thread thread;
    private readonly string name;
    private readonly Func<string[], bool> receive;
    private Action<Exception>? listenerFailed;
    private bool primary;
    private Exception? failure;
    private ActivationEndpoint(string appId, Func<string[], bool> receive)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appId);
        var identity = Encoding.UTF8.GetBytes(Environment.UserDomainName + "\0" + Environment.UserName + "\0" + appId);
        name = "sp-" + Convert.ToHexString(SHA256.HashData(identity).AsSpan(0, 16));
        this.receive = receive;
        thread = new Thread(Serve) { IsBackground = true, Name = "Sharpite activation" };
    }
    internal static ActivationEndpoint? Start(string appId, Func<string[], bool> receive, string[] arguments, out bool primary,
        Action<Exception>? listenerFailed = null)
    {
        var endpoint = new ActivationEndpoint(appId, receive) { listenerFailed = listenerFailed };
        endpoint.thread.Start(); endpoint.ready.Wait();
        if (endpoint.failure is not null) { endpoint.Dispose(); throw new IOException("Could not start activation endpoint.", endpoint.failure); }
        primary = endpoint.primary;
        if (primary) return endpoint;
        try { endpoint.Forward(arguments); }
        finally { endpoint.Dispose(); }
        return null;
    }
    private void Serve()
    {
        try
        {
            using var mutex = new Mutex(false, name, new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false });
            bool owns;
            try { owns = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { owns = true; }
            primary = owns;
            if (!owns) { ready.Set(); return; }
            try
            {
                // Keep the same server alive between clients. On Unix its socket
                // owns the pending connection queue and must not be recreated.
                using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                ready.Set();
                while (!stop.IsCancellationRequested)
                {
                    try { pipe.WaitForConnectionAsync(stop.Token).GetAwaiter().GetResult(); }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
                    try
                    {
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                        timeout.CancelAfter(TimeSpan.FromSeconds(3));
                        var token = timeout.Token;
                        var lengthBytes = new byte[4];
                        pipe.ReadExactlyAsync(lengthBytes, token).AsTask().GetAwaiter().GetResult();
                        int length = BitConverter.ToInt32(lengthBytes);
                        if (length < 4 || length > MaxPayload) continue;
                        var payload = new byte[length];
                        pipe.ReadExactlyAsync(payload, token).AsTask().GetAwaiter().GetResult();
                        bool accepted = receive(Decode(payload));
                        pipe.WriteAsync(new byte[] { accepted ? (byte)1 : (byte)0 }, token).AsTask().GetAwaiter().GetResult();
                    }
                    catch (Exception ex) when (ex is IOException or OperationCanceledException or ArgumentException or DecoderFallbackException) { }
                    finally { if (pipe.IsConnected) pipe.Disconnect(); }
                }
            }
            finally { mutex.ReleaseMutex(); }
        }
        catch (Exception ex)
        {
            if (!ready.IsSet) failure = ex;
            else if (!stop.IsCancellationRequested) listenerFailed?.Invoke(ex);
        }
        finally { ready.Set(); }
    }
    private void Forward(string[] arguments)
    {
        byte[] payload = Encode(arguments);
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        const int timeoutMilliseconds = 5000;
        using var timeout = new CancellationTokenSource(timeoutMilliseconds);
        var token = timeout.Token;
        // Each secondary launch owns a startup thread. A queued blocking connect
        // would compete with the pipe's read and acknowledgement continuations.
        pipe.Connect(timeoutMilliseconds);
        pipe.WriteAsync(BitConverter.GetBytes(payload.Length), token).AsTask().GetAwaiter().GetResult();
        pipe.WriteAsync(payload, token).AsTask().GetAwaiter().GetResult();
        var ack = new byte[1];
        pipe.ReadExactlyAsync(ack, token).AsTask().GetAwaiter().GetResult();
        if (ack[0] != 1) throw new IOException("Activation was not accepted.");
    }
    internal static byte[] Encode(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Length > MaxArguments) throw new ArgumentException("Too many activation arguments.", nameof(args));
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, new UTF8Encoding(false, true));
        writer.Write(args.Length);
        foreach (var arg in args)
        {
            if (arg is null || Encoding.UTF8.GetByteCount(arg) > MaxPayload)
                throw new ArgumentException("Invalid activation argument.", nameof(args));
            var bytes = Encoding.UTF8.GetBytes(arg);
            writer.Write(bytes.Length);
            writer.Write(bytes);
            if (stream.Length > MaxPayload) throw new ArgumentException("Activation arguments are too large.", nameof(args));
        }
        return stream.ToArray();
    }
    internal static string[] Decode(byte[] payload)
    {
        if (payload.Length > MaxPayload) throw new ArgumentException("Activation payload is too large.");
        using var stream = new MemoryStream(payload, false);
        using var reader = new BinaryReader(stream, new UTF8Encoding(false, true));
        int count = reader.ReadInt32();
        if (count < 0 || count > MaxArguments) throw new ArgumentException("Invalid activation argument count.");
        var args = new string[count];
        for (int i = 0; i < count; i++)
        {
            int length = reader.ReadInt32();
            if (length < 0 || length > stream.Length - stream.Position)
                throw new ArgumentException("Invalid activation argument length.");
            args[i] = new UTF8Encoding(false, true).GetString(reader.ReadBytes(length));
        }
        if (stream.Position != stream.Length) throw new ArgumentException("Trailing activation data.");
        return args;
    }
    public void Dispose() { stop.Cancel(); if (thread.IsAlive) thread.Join(); ready.Dispose(); stop.Dispose(); }
}

/// <summary>Produces protocol declaration snippets for opt-in application packaging. These methods do not install them.</summary>
public static class DeepLinkManifest
{
    private static string Scheme(string scheme)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scheme);
        if (!Uri.CheckSchemeName(scheme)) throw new ArgumentException("Invalid URI scheme.", nameof(scheme));
        return scheme.ToLowerInvariant();
    }
    /// <summary>Creates a Windows MSIX protocol extension XML element.</summary>
    /// <param name="scheme">URI scheme.</param><returns>XML fragment for the application extensions element.</returns>
    public static string Windows(string scheme) => $"<uap:Extension Category=\"windows.protocol\"><uap:Protocol Name=\"{Scheme(scheme)}\" /></uap:Extension>";
    /// <summary>Creates an Info.plist URL type XML fragment.</summary>
    /// <param name="scheme">URI scheme.</param><returns>XML fragment for CFBundleURLTypes.</returns>
    public static string MacOS(string scheme) => $"<dict><key>CFBundleURLSchemes</key><array><string>{Scheme(scheme)}</string></array></dict>";
    /// <summary>Creates desktop-entry keys for a protocol handler.</summary>
    /// <param name="scheme">URI scheme.</param><param name="executable">Absolute executable path.</param><returns>Desktop-entry lines.</returns>
    public static string Linux(string scheme, string executable)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        if (!executable.StartsWith('/') || executable.IndexOfAny(['\n', '\r', '\0', '"', '\\', '$', '`', '%']) >= 0)
            throw new ArgumentException("Use an absolute executable path without desktop-entry metacharacters.", nameof(executable));
        return $"Exec=\"{executable}\" %u\nMimeType=x-scheme-handler/{Scheme(scheme)};\n";
    }
}
