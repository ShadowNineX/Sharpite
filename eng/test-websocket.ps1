#Requires -Version 7.3
param([switch] $Chromium, [switch] $CheckIdle)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root ('artifacts/websocket-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" "$probe/WebSocketProbe.csproj"
Set-Content "$probe/Program.cs" @'
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using Sharpite;
using Sharpite.Samples;

using var stop = new CancellationTokenSource();
using var port = new TcpListener(IPAddress.Loopback, 0);
port.Start();
var authority = $"127.0.0.1:{((IPEndPoint)port.LocalEndpoint).Port}";
port.Stop();
using var listener = new HttpListener();
listener.Prefixes.Add($"http://{authority}/");
listener.Start();
Probe.Origin = "ws://" + authority;
Probe.CheckIdle = args.Contains("--check-idle");

var builder = SharpiteApp.CreateBuilder(args).Identity("org.sharpite.probe.websocket." + Guid.NewGuid().ToString("N"), "WebSocket probe")
    .CaptureFrontendErrors().MainWindow(w => w.Profile("websocket")
        .WebSocketMessageLimit(400000).AllowWebSocket(Probe.Origin + "/api/").DenyWebSocket(Probe.Origin + "/api/private/"));
if (args.Contains("--chromium")) builder.UseBackend(WebViewBackend.Chromium);
using var app = builder.Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, Probe.CheckIdle ? 65 : 25, error =>
{
    if (error is null)
    {
        Environment.ExitCode = 0;
        Console.WriteLine("PASS: scoped WebSocket messages, close, cancellation and document retirement");
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.Smoke = smoke;
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.WindowReady += _ => smoke.Begin("the scoped WebSocket checks");
var server = Serve();
try { app.Run(); }
finally { stop.Cancel(); listener.Close(); server.GetAwaiter().GetResult(); }

async Task Serve()
{
    try
    {
        while (!stop.IsCancellationRequested)
        {
            var request = await listener.GetContextAsync().WaitAsync(stop.Token);
            switch (request.Request.Url?.AbsolutePath)
            {
                case "/api/redirect":
                    request.Response.Redirect($"http://{authority}/api/private/target");
                    request.Response.Close();
                    continue;
                case "/api/private/target":
                    Interlocked.Increment(ref Probe.Blocked);
                    request.Response.StatusCode = 400;
                    request.Response.Close();
                    continue;
                case "/api/echo":
                case "/api/idle":
                    await Echo(request);
                    break;
                default:
                    request.Response.StatusCode = 404;
                    request.Response.Close();
                    break;
            }
        }
    }
    catch (Exception ex) when (stop.IsCancellationRequested && ex is OperationCanceledException or HttpListenerException or ObjectDisposedException) { }
    catch (Exception ex) { smoke.Fail($"Loopback WebSocket failed: {ex.GetType().Name} {ex.Message}"); }
}

async Task Echo(HttpListenerContext request)
{
    var protocol = request.Request.Headers["Sec-WebSocket-Protocol"] == "example.echo" ? "example.echo" : null;
    using var socket = (await request.AcceptWebSocketAsync(protocol)).WebSocket;
    var token = stop.Token;
    var buffer = new byte[8192];
    Task<ValueWebSocketReceiveResult>? pending = null;
    try
    {
        if (request.Request.Url!.AbsolutePath == "/api/idle")
        {
            // A pending receive lets the peer respond to keepalive PINGs during the idle period.
            pending = socket.ReceiveAsync(buffer.AsMemory(), token).AsTask();
            await Task.Delay(TimeSpan.FromSeconds(31), token);
            await socket.SendAsync("after idle"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, token);
        }
        else if (protocol is not null)
        {
            var header = System.Text.Encoding.UTF8.GetBytes(request.Request.Headers["X-Probe"] ?? "missing header");
            await socket.SendAsync(header.AsMemory(), WebSocketMessageType.Text, true, token);
        }

        while (true)
        {
            var frame = pending is null ? await socket.ReceiveAsync(buffer.AsMemory(), token) : await pending;
            pending = null;
            if (frame.MessageType == WebSocketMessageType.Close)
            {
                await socket.CloseOutputAsync(socket.CloseStatus ?? WebSocketCloseStatus.Empty, socket.CloseStatusDescription, token);
                Interlocked.Increment(ref Probe.Graceful);
                return;
            }
            await socket.SendAsync(buffer.AsMemory(0, frame.Count), frame.MessageType, frame.EndOfMessage, token);
        }
    }
    catch (WebSocketException) { Interlocked.Increment(ref Probe.Aborted); }
}

/// <summary>Exposes the ephemeral address and reports the smoke outcome.</summary>
public static class Probe
{
    internal static string Origin = "";
    internal static bool CheckIdle;
    internal static int Graceful, Aborted, Blocked;
    internal static SmokeTest Smoke = null!;
    /// <summary>Returns the in-process loopback address.</summary>
    [JsFunction] public static string Address() => Origin;
    /// <summary>Reports whether the long idle test is enabled.</summary>
    [JsFunction] public static bool IdleEnabled() => CheckIdle;
    /// <summary>Returns the observed graceful close, aborted connection and denied path counters.</summary>
    [JsFunction] public static int[] Counts() => [Volatile.Read(ref Graceful), Volatile.Read(ref Aborted), Volatile.Read(ref Blocked)];
    /// <summary>Reports the checks performed by the page.</summary>
    [JsFunction] public static void Checkpoint(string message) => Console.WriteLine(message);
    /// <summary>Completes the smoke test.</summary>
    [JsFunction] public static void Finish(string? error) { if (error is null) Smoke.Pass(); else Smoke.Fail(error); }
}
'@
Set-Content "$probe/frontend/index.html" @'
<!DOCTYPE html><html><body>Sharpite WebSocket probe<script type="module">
import {desktop, address, idleEnabled, counts, checkpoint, finish} from './sharpite/bindings.js';
const sockets = desktop.webSocket;
const wait = ms => new Promise(resolve => setTimeout(resolve, ms));
const origin = await address();
function verify(ok, reason) { if (!ok) throw new Error(reason); }
async function rejects(promise, match) {
  try { await promise; }
  catch (error) { if (match) verify(String(error).includes(match), String(error)); return; }
  throw new Error('Expected the WebSocket operation to reject.');
}
async function observe(count) {
  for (let attempt = 0; attempt < 80; attempt++) {
    const [closed, aborted, blocked] = await counts();
    verify(blocked === 0, 'A denied destination was contacted.');
    if (closed >= 1 && aborted >= count) return;
    await wait(25);
  }
  throw new Error('The peer did not observe socket closure.');
}
try {
  if (sessionStorage.getItem('check-retired')) {
    await observe(3);
    await checkpoint('OK: the retired document released its WebSocket');
    await finish(null);
  } else {
    await rejects(sockets.connect(origin + '/api/private/target'), 'forbidden');
    await rejects(sockets.connect(origin + '/other'), 'forbidden');
    await rejects(sockets.connect(origin + '/api/redirect'));
    const socket = await sockets.connect(origin + '/api/echo', {protocols: ['example.echo'], headers: {'X-Probe': 'header sent'},
      readBufferSize: 1024, sendFragmentSize: 4096, maxMessageSize: 500000});
    verify(socket.protocol === 'example.echo', 'Subprotocol was not negotiated.');
    verify((await socket.messages.next()).value?.data === 'header sent', 'Handshake header was not received.');
    await rejects(socket.send(new Uint8Array(400001)), 'binary_limit');
    await Promise.all([socket.send('first Å'), socket.send('second')]);
    verify((await socket.messages.next()).value?.data === 'first Å', 'First text message differed.');
    verify((await socket.messages.next()).value?.data === 'second', 'Second text message differed.');
    const bytes = new Uint8Array(390013);
    for (let i = 0; i < bytes.length; i++) bytes[i] = i % 251;
    const view = bytes.subarray(5, -7);
    const reading = socket.messages.next();
    await socket.send(view);
    const binary = (await reading).value;
    verify(binary?.type === 'binary', 'The echoed frame was not binary.');
    const echoed = new Uint8Array(binary.data);
    verify(echoed.length === view.length && echoed.every((byte, i) => byte === view[i]), 'Binary echo bytes or length differed.');
    const closing = socket.messages.next();
    await socket.close(4001, 'finished');
    const frame = (await closing).value;
    verify(frame?.type === 'close' && frame.code === 4001 && frame.reason === 'finished', 'Close handshake did not round-trip.');
    await checkpoint('OK: scope denials, redirect rejection, headers, subprotocol, ordered text, fragmented binary and graceful close');
    const small = await sockets.connect(origin + '/api/echo', {
      protocols: ['example.echo'], headers: {'X-Probe': 'too long'}, maxMessageSize: 4,
    });
    await rejects(small.messages.next(), 'binary_limit');
    await checkpoint('OK: window and connection message limits enforced in both directions');
    if (await idleEnabled()) {
      const idle = await sockets.connect(origin + '/api/idle', {keepAliveIntervalMs: 5000, keepAliveTimeoutMs: 5000});
      verify((await idle.messages.next()).value?.data === 'after idle', 'Idle socket stopped receiving.');
      await idle.close();
      verify((await idle.messages.next()).value?.type === 'close', 'Idle socket did not close gracefully.');
      await checkpoint('OK: a read remained pending beyond the ordinary bridge deadline');
    }
    const controller = new AbortController();
    const abortable = await sockets.connect(origin + '/api/echo', {signal: controller.signal});
    const aborting = abortable.messages.next();
    controller.abort();
    verify((await aborting).done, 'Abort did not stop message delivery.');
    await observe(2);
    await checkpoint('OK: abort released the peer connection');
    await sockets.connect(origin + '/api/echo');
    sessionStorage.setItem('check-retired', '1');
    location.reload();
  }
} catch (error) { await finish(String(error)); }
</script></body></html>
'@

$buildOptions = @(if ($Chromium) { '-p:SharpiteBundleChromium=true' })
dotnet build "$probe/WebSocketProbe.csproj" -c Release -m:1 -p:UseSharedCompilation=false -v:q @buildOptions
$suffix = if ($IsWindows) { '.exe' } else { '' }
$options = @(
    if ($Chromium) { '--chromium' }
    if ($CheckIdle) { '--check-idle' }
)
Invoke-SharpiteSmoke "$probe/bin/Release/net11.0/WebSocketProbe$suffix" $options
