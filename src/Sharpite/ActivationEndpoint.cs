using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;

namespace Sharpite;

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
