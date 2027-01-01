#Requires -Version 7.3
param([switch] $Chromium, [switch] $BuildOnly, [switch] $DiskDevelopment, [switch] $ViteDevelopment,
    [string] $NativeAdapterDirectory)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if ($ViteDevelopment -and $DiskDevelopment) { throw 'Choose one development mode.' }
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root ('artifacts/asset-middleware-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" "$probe/AssetProbe.csproj"
Set-Content "$probe/Program.cs" @'
using System.Net;
using Sharpite;
using Sharpite.Samples;

Probe.Chromium = args.Contains("--chromium");
Probe.Vite = args.Contains("--vite-development");
var builder = SharpiteApp.CreateBuilder(args)
    .Identity("org.sharpite.probe.middleware." + Guid.NewGuid().ToString("N"), "Asset middleware probe")
    .CaptureFrontendErrors()
    .Window("retire", window => window.Navigate("/retire.html"))
    .Window("csp", window => window.Navigate("/csp.html"))
    .UseAssetMiddleware(next => async (window, request, token) =>
    {
        string path = request.RequestUri!.AbsolutePath;
        bool startup = request.Method == HttpMethod.Get &&
            path is "/" or "/index.html" or "/retire.html" or "/csp.html";
        if (startup) Console.WriteLine($"Asset probe document request ({window.Name}): {path}");
        var result = await next(window, request, token);
        if (startup) Console.WriteLine($"Asset probe document response ({window.Name}): {(int)result.StatusCode} {path}");
        result.Headers.Add("X-Outer", result.Headers.Contains("X-Inner") ? "outer after inner" : "inner missing");
        return result;
    })
    .UseAssetMiddleware(next => async (window, request, token) =>
    {
        HttpResponseMessage response;
        switch (request.RequestUri!.AbsolutePath)
        {
            case "/api/reverse":
                await Task.Delay(20, token);
                var input = await request.Content!.ReadAsByteArrayAsync(token);
                Array.Reverse(input);
                response = new(HttpStatusCode.Created)
                {
                    Content = new ByteArrayContent(input)
                };
                response.Content.Headers.ContentType = new("application/octet-stream");
                response.Headers.Add("X-Request", request.Method.Method + " " + request.RequestUri.Query +
                    " " + request.Headers.GetValues("X-Probe").Single());
                break;
            case "/api/empty":
                response = new(HttpStatusCode.NoContent);
                break;
            case "/api/stream":
                int stream = int.Parse(request.RequestUri.Query[1..], System.Globalization.CultureInfo.InvariantCulture);
                response = new(HttpStatusCode.OK) { Content = new GeneratedContent(stream, request.Method != HttpMethod.Head, token) };
                response.Content.Headers.ContentType = new("application/octet-stream");
                break;
            case "/api/hold":
                int index = window.Name == "retire" ? 0 : 1;
                Probe.Started[index].TrySetResult();
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { Probe.Cancelled[index].TrySetResult(); }
                throw new InvalidOperationException("The pending asset was not canceled.");
            case "/rewritten.txt":
                request.RequestUri = new(request.RequestUri, "/message.txt");
                response = await next(window, request, token);
                break;
            case "/foreign.txt":
                request.RequestUri = new("https://example.invalid/message.txt");
                response = await next(window, request, token);
                break;
            case "/csp.html":
                response = await next(window, request, token);
                response.Headers.TryAddWithoutValidation("Content-Security-Policy", "script-src 'self'");
                break;
            default:
                response = await next(window, request, token);
                break;
        }
        response.Headers.Add("X-Inner", "inside");
        response.Headers.Add("X-Probe-Values", new[] { "one", "two" });
        return response;
    });
if (Probe.Chromium) builder.UseBackend(WebViewBackend.Chromium);
using var app = builder.Build();
Probe.App = app;
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 55, error =>
{
    if (error is null)
    {
        Environment.ExitCode = 0;
        Console.WriteLine("PASS: async asset middleware, requests, responses, and cancellation");
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.Smoke = smoke;
app.Error += error => smoke.Fail($"{error.Source} ({error.WindowName ?? "app"}): {error.Message}");
app.WindowReady += window =>
{
    Console.WriteLine($"Asset probe navigation ready: {window.Name}");
    if (window.Name == "main") smoke.Begin("asset middleware");
};
Console.WriteLine("Asset probe entering the app run loop.");
app.Run();
Console.WriteLine("Asset probe app run loop returned.");

/// <summary>Observes the native asset request lifetime from the test page.</summary>
public static class Probe
{
    internal static SharpiteApp App = null!;
    internal static SmokeTest Smoke = null!;
    internal static bool Chromium;
    internal static bool Vite;
    internal static TaskCompletionSource[] Started = [new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously)];
    internal static TaskCompletionSource[] Cancelled = [new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously)];
    internal static readonly TaskCompletionSource[] StreamWaiting = MakeGates();
    internal static readonly TaskCompletionSource[] StreamContinue = MakeGates();
    internal static readonly TaskCompletionSource[] StreamDisposed = MakeGates();
    private static readonly TaskCompletionSource<string?> cspResult = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TaskCompletionSource startPeerStream = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static TaskCompletionSource[] MakeGates() =>
        Enumerable.Range(0, 4).Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
    /// <summary>Returns whether the Chromium cancellation callback is available.</summary>
    [JsFunction] public static bool BrowserCanCancel() => Chromium;
    /// <summary>Returns whether the webview delivers data while a producer is still running.</summary>
    [JsFunction] public static bool StreamsIncrementally() => Chromium || !OperatingSystem.IsWindows();
    /// <summary>Returns whether the fixture is using Vite as the upstream asset server.</summary>
    [JsFunction] public static bool IsViteDevelopment() => Vite;
    /// <summary>Edits the disposable module which is accepted by the page's HMR callback.</summary>
    [JsFunction] public static void EditViteModule()
    {
        if (!Vite) throw new InvalidOperationException("The Vite probe is disabled.");
        var root = Environment.GetEnvironmentVariable("SHARPITE_DEV_ROOT") ??
            throw new InvalidOperationException("The Vite fixture is missing its development directory.");
        File.WriteAllText(Path.Combine(root, "vite-probe.js"), "export const probeLabel = 'updated';\n");
    }
    /// <summary>Waits until middleware receives the indicated request.</summary>
    [JsFunction] public static Task WaitStarted(int index) => Started[index].Task.WaitAsync(TimeSpan.FromSeconds(8));
    /// <summary>Waits for the middleware token to cancel.</summary>
    [JsFunction] public static Task WaitCancelled(int index) => Cancelled[index].Task.WaitAsync(TimeSpan.FromSeconds(8));
    /// <summary>Lets a producer continue once the browser has received its first bytes.</summary>
    [JsFunction] public static void ResumeStream(int index) => StreamContinue[index].TrySetResult();
    /// <summary>Waits for the response producer to pause after initial bytes.</summary>
    [JsFunction] public static Task WaitStreamWaiting(int index) => StreamWaiting[index].Task.WaitAsync(TimeSpan.FromSeconds(10));
    /// <summary>Waits for the producer content to be disposed after cancellation.</summary>
    [JsFunction] public static Task WaitStreamDisposed(int index) => StreamDisposed[index].Task.WaitAsync(TimeSpan.FromSeconds(10));
    /// <summary>Starts the secondary window's response body test.</summary>
    [JsFunction] public static void StartPeerStream() => startPeerStream.TrySetResult();
    /// <summary>Waits until the primary window requests the secondary response body test.</summary>
    [JsFunction] public static Task WaitPeerStream() => startPeerStream.Task;
    /// <summary>Records a completed browser check.</summary>
    [JsFunction] public static void Checkpoint(string message) => Console.WriteLine(message);
    /// <summary>Records the CSP test result from the separately rendered document.</summary>
    [JsFunction] public static void CspDone(string? error) => cspResult.TrySetResult(error);
    /// <summary>Waits for the CSP document to verify its script policy.</summary>
    [JsFunction] public static Task<string?> WaitCsp() => cspResult.Task.WaitAsync(TimeSpan.FromSeconds(15));
    /// <summary>Closes the secondary window.</summary>
    [JsFunction] public static void ClosePeer() => App.GetWindow("retire").Close();
    /// <summary>Records the check result.</summary>
    [JsFunction] public static void Finish(string? error) { if (error is null) Smoke.Pass(); else Smoke.Fail(error); }
}

internal sealed class GeneratedContent(int index, bool trackDisposal, CancellationToken requestToken) : HttpContent
{
    private const int Chunk = 64 * 1024;
    private const int Size = 64 * 1024 * 1024 + 9;
    protected override bool TryComputeLength(out long length)
    {
        length = index == 0 ? Size : 0;
        return index == 0;
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token)
    {
        // Generate the representation. After four MiB, wait for the browser to
        // confirm that it has read bytes before producing the rest.
        var buffer = new byte[Chunk];
        for (int position = 0; position < Size; position += Chunk)
        {
            if (position == 4 * 1024 * 1024)
            {
                Probe.StreamWaiting[index].TrySetResult();
                Console.WriteLine($"Asset producer {index} reached its pause after {position} bytes.");
                await Probe.StreamContinue[index].Task.WaitAsync(index == 3 ? requestToken : token);
            }
            int count = Math.Min(Chunk, Size - position);
            Array.Fill(buffer, (byte)(position / Chunk % 251));
            await stream.WriteAsync(buffer.AsMemory(0, count), token);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && trackDisposal) Probe.StreamDisposed[index].TrySetResult();
        base.Dispose(disposing);
    }
}
'@
Set-Content -LiteralPath "$probe/frontend/message.txt" -Value 'Sharpite assets' -NoNewline
# This separate top-level document gets a real middleware response header. The
# framework's default policy forbids frames, so an iframe would never test CSP.
# Its external local scripts must run; its inline script must be denied.
Set-Content "$probe/frontend/csp.html" @'
<!DOCTYPE html><html><body>CSP response header probe
<script src="/csp-setup.js"></script>
<script>globalThis.cspInlineExecuted = true;</script>
<script type="module" src="/csp-check.js"></script>
</body></html>
'@
Set-Content "$probe/frontend/csp-setup.js" @'
globalThis.cspViolation = new Promise(resolve => addEventListener('securitypolicyviolation', event => {
  if (event.blockedURI === 'inline' && event.disposition === 'enforce' && event.effectiveDirective.startsWith('script-src'))
    resolve();
}));
'@
Set-Content "$probe/frontend/csp-check.js" @'
import {checkpoint, cspDone} from './sharpite/bindings.js';
try {
  await checkpoint('Asset probe bridge ready: csp');
  await Promise.race([globalThis.cspViolation, new Promise((_, reject) =>
    setTimeout(() => reject(new Error('No enforced inline script CSP violation was observed.')), 8000))]);
  if (globalThis.cspInlineExecuted) throw new Error('The CSP-blocked inline script executed.');
  await cspDone(null);
} catch (error) { await cspDone(String(error)); }
'@
Set-Content "$probe/frontend/retire.html" @'
<!DOCTYPE html><html><body>Asset window<script type="module">
import {checkpoint, waitPeerStream} from './sharpite/bindings.js';
fetch('/api/hold').catch(() => {});
(async () => {
  await checkpoint('Asset probe bridge ready: retire');
  await waitPeerStream();
  const reader = (await fetch('/api/stream?2')).body.getReader();
  while (!(await reader.read()).done) {}
})().catch(() => {});
</script></body></html>
'@
Set-Content "$probe/frontend/index.html" @'
<!DOCTYPE html><html><body>Asset middleware probe<script type="module">
import {browserCanCancel, checkpoint, closePeer, finish, isViteDevelopment, resumeStream, startPeerStream, streamsIncrementally,
  waitCancelled, waitCsp, waitStarted, waitStreamDisposed, waitStreamWaiting} from './sharpite/bindings.js';
function verify(ok, message) { if (!ok) throw new Error(message); }
async function checkStream(index, incremental) {
  const size = 64 * 1024 * 1024 + 9;
  const chunkSize = 64 * 1024;
  const pending = fetch('/api/stream?' + index);
  if (!incremental) {
    await waitStreamWaiting(index);
    await resumeStream(index);
  }
  const response = await pending;
  verify(response.ok, 'The streaming handler returned an error.');
  verify(response.headers.get('content-length') === (index === 0 || !incremental ? String(size) : null),
    `Wrong length for generated response ${index}: ${response.headers.get('content-length')}.`);
  const reader = response.body.getReader();
  let received = 0;
  while (true) {
    const {value, done} = await reader.read();
    if (done) break;
    verify(value[0] === Math.floor(received / chunkSize) % 251, 'Incorrect streamed chunk at ' + received);
    for (let mark = chunkSize - (received % chunkSize); mark < value.length; mark += chunkSize)
      verify(value[mark] === Math.floor((received + mark) / chunkSize) % 251, 'Incorrect byte at ' + (received + mark));
    if (received === 0) {
      await checkpoint('Browser received the first bytes from generated response ' + index + '.');
      if (incremental) await resumeStream(index);
    }
    received += value.length;
  }
  verify(received === size, `The generated response stopped after ${received} bytes.`);
  await waitStreamDisposed(index);
}
try {
  await checkpoint('Asset probe bridge ready: main');
  const cspPage = await fetch('/csp.html');
  verify(cspPage.headers.get('content-security-policy')?.includes("script-src 'self'"), 'The CSP response header was lost.');
  const cspError = await waitCsp();
  verify(cspError === null, 'The rendered CSP document failed: ' + cspError);
  await checkpoint('CSP header blocked inline script and allowed local external scripts.');
  const file = await fetch('/message.txt');
  verify(file.ok && (await file.text()) === 'Sharpite assets', 'Packaged file fallback failed.');
  verify(file.headers.get('x-outer') === 'outer after inner', 'Middleware ran out of order.');
  verify(file.headers.get('x-probe-values')?.split(',').map(value => value.trim()).join(' ') === 'one two',
    'Repeated response headers were lost.');
  const rewritten = await fetch('/rewritten.txt');
  verify(rewritten.ok && (await rewritten.text()) === 'Sharpite assets', 'The fallback ignored the rewritten URI.');
  verify((await fetch('/foreign.txt')).status === 404, 'The fallback accepted a URI outside the app origin.');
  const head = await fetch('/message.txt', {method: 'HEAD'});
  verify(head.ok && head.headers.get('content-length') === '15' && (await head.text()) === '',
    `Wrong HEAD metadata: ${head.status} ${head.headers.get('content-length')}.`);
  const missing = await fetch('/missing.txt', {headers: {'Accept': 'application/octet-stream'}});
  const vite = await isViteDevelopment();
  verify(missing.status === 404 && (vite || await missing.text() === 'Resource not found'), 'Missing asset status or body changed.');
  const empty = await fetch('/api/empty');
  verify(empty.status === 204 && (await empty.text()) === '', 'A 204 response included a body.');
  const bytes = Uint8Array.from({length: 710005}, (_, i) => i % 251);
  const posted = await fetch('/api/reverse?case=one', {
    method: 'POST', headers: {'Content-Type': 'application/octet-stream', 'X-Probe': 'asset'}, body: bytes
  });
  verify(posted.status === 201 && posted.headers.get('x-request') === 'POST ?case=one asset',
    `Request metadata failed: ${posted.status} ${posted.headers.get('x-request')}.`);
  const reversed = new Uint8Array(await posted.arrayBuffer());
  verify(reversed.length === bytes.length && reversed.every((value, i) => value === bytes[bytes.length - i - 1]),
    `Binary bodies did not survive middleware: got ${reversed.length} bytes.`);
  const streamHead = await fetch('/api/stream?0', {method: 'HEAD'});
  verify(streamHead.ok && streamHead.headers.get('content-length') === '67108873' && await streamHead.text() === '',
    'HEAD did not report the length of the generated response.');
  const incremental = await streamsIncrementally();
  await checkStream(0, incremental);
  await checkStream(1, incremental);
  await waitStarted(0);
  await startPeerStream();
  await waitStreamWaiting(2);
  await closePeer();
  await waitCancelled(0);
  await waitStreamDisposed(2);
  if (await browserCanCancel()) {
    const controller = new AbortController();
    const pending = fetch('/api/hold', {signal: controller.signal}).catch(error => error.name);
    await waitStarted(1);
    controller.abort();
    verify(await pending === 'AbortError', 'The browser did not abort the request.');
    await waitCancelled(1);
    const streaming = new AbortController();
    const reader = (await fetch('/api/stream?3', {signal: streaming.signal})).body.getReader();
    verify((await reader.read()).value?.length > 0, 'No bytes arrived before the stream abort.');
    const drain = (async () => { while (!(await reader.read()).done) {} })().catch(error => error.name);
    await waitStreamWaiting(3);
    streaming.abort();
    verify(await drain === 'AbortError', 'The browser did not abort the active body.');
    await waitStreamDisposed(3);
  }
  // VITE_ONLY_CHECKS
  await finish(null);
} catch (error) { await finish(String(error)); }
</script></body></html>
'@
if ($ViteDevelopment) {
    $link = if ($IsWindows) { 'Junction' } else { 'SymbolicLink' }
    New-Item -ItemType Directory -Path "$probe/frontend/node_modules/@sharpite" | Out-Null
    New-Item -ItemType $link -Path "$probe/frontend/node_modules/vite" -Target "$root/web/node_modules/vite" | Out-Null
    New-Item -ItemType $link -Path "$probe/frontend/node_modules/@sharpite/vite" -Target "$root/web/vite" | Out-Null
    Set-Content "$probe/frontend/package.json" '{"type":"module","scripts":{"dev":"vite","build":"vite build"}}'
    Set-Content "$probe/frontend/vite-probe.js" "export const probeLabel = 'initial';"
    Set-Content "$probe/frontend/vite.config.ts" @'
import { defineConfig } from 'vite';
import sharpite from '@sharpite/vite';
export default defineConfig({
  plugins: [sharpite(), {
    name: 'asset-middleware-probe',
    configureServer(server) {
      server.ws.on('sharpite:probe', (_data, client) => client.send('sharpite:ready', {}));
      server.middlewares.use((request, response, next) => {
        if (request.url === '/upstream-echo?probe=yes' && request.method === 'POST') {
          response.statusCode = 202;
          response.setHeader('X-Upstream-Probe', request.headers['x-probe']);
          request.pipe(response);
          return;
        }
        if (request.url === '/upstream-redirect') {
          response.writeHead(302, {Location: 'http://' + request.headers.host + '/message.txt?from=vite'});
          response.end();
          return;
        }
        next();
      });
    }
  }]
});
'@
    $page = (Get-Content "$probe/frontend/index.html" -Raw).Replace('./sharpite/bindings.js', '@sharpite/bindings')
    $page = $page.Replace('function verify(', @'
import {editViteModule} from '@sharpite/bindings';
import {probeLabel} from './vite-probe.js';
const viteConnected = new Promise(resolve => import.meta.hot.on('sharpite:ready', resolve));
const viteUpdate = new Promise(resolve => import.meta.hot.accept('./vite-probe.js', resolve));
import.meta.hot.send('sharpite:probe', {});
function verify(
'@.TrimEnd())
    $page = $page.Replace('// VITE_ONLY_CHECKS', @'
verify(vite && probeLabel === 'initial', 'The Vite module did not load from the development server.');
const fallbackPage = await fetch('/vite-probe-route', {headers: {'Accept': 'text/html'}});
verify(fallbackPage.ok && fallbackPage.headers.get('x-outer') === 'outer after inner' &&
  (await fallbackPage.text()).includes('Asset middleware probe'), 'Vite SPA fallback changed.');
const upstream = await fetch('/upstream-echo?probe=yes', {
  method: 'POST', headers: {'Content-Type': 'application/octet-stream', 'X-Probe': 'vite'}, body: bytes
});
verify(upstream.status === 202 && upstream.headers.get('x-upstream-probe') === 'vite' &&
  upstream.headers.get('x-outer') === 'outer after inner', 'The Vite fallback lost the request or response metadata.');
const echoed = new Uint8Array(await upstream.arrayBuffer());
verify(echoed.length === bytes.length && echoed.every((value, i) => value === bytes[i]), 'The Vite fallback changed the POST body.');
const redirect = await fetch('/upstream-redirect');
// WebKit returns the raw redirect response for custom schemes.
verify(redirect.redirected || (location.protocol === 'sharpite:' && redirect.status === 302),
  'The Vite redirect response was lost.');
const target = new URL(redirect.redirected ? redirect.url : redirect.headers.get('location') ?? '', location.href);
verify(target.protocol === location.protocol && target.host === location.host && target.search === '?from=vite',
  'The Vite redirect escaped the app origin.');
const redirected = redirect.redirected ? redirect : await fetch(target);
verify(redirected.ok && await redirected.text() === 'Sharpite assets', 'The Vite redirect target was unavailable.');
const deadline = (promise, message) => Promise.race([promise, new Promise((_, reject) =>
  setTimeout(() => reject(new Error(message)), 12000))]);
await deadline(viteConnected, 'Vite did not acknowledge the HMR connection.');
await editViteModule();
verify((await deadline(viteUpdate, 'Vite did not deliver a hot update.'))?.probeLabel === 'updated',
  'The edited Vite module did not reach the running page.');
await checkpoint('Vite HTTP fallback, redirect and hot update passed.');
'@)
    Set-Content "$probe/frontend/index.html" $page
    $secondary = (Get-Content "$probe/frontend/retire.html" -Raw).Replace('./sharpite/bindings.js', '@sharpite/bindings')
    Set-Content "$probe/frontend/retire.html" $secondary
    $csp = (Get-Content "$probe/frontend/csp-check.js" -Raw).Replace('./sharpite/bindings.js', '@sharpite/bindings')
    Set-Content "$probe/frontend/csp-check.js" $csp
}
$options = @(
    if ($Chromium) { '-p:SharpiteBundleChromium=true' }
    if ($ViteDevelopment) { '-p:SharpiteFrontend=Vite' }
    if ($NativeAdapterDirectory) { "-p:_SpNative=$((Resolve-Path -LiteralPath $NativeAdapterDirectory).Path)" }
)
$configuration = if ($DiskDevelopment -or $ViteDevelopment) { 'Debug' } else { 'Release' }
dotnet build "$probe/AssetProbe.csproj" -c $configuration -m:1 -p:UseSharedCompilation=false -v:q @options
$suffix = if ($IsWindows) { '.exe' } else { '' }
$program = "$probe/bin/$configuration/net11.0/AssetProbe$suffix"
if ($BuildOnly) { $program; return }
$args = @(
    if ($Chromium) { '--chromium' }
    if ($ViteDevelopment) { '--vite-development' }
)
if ($ViteDevelopment) {
    Invoke-SharpiteSmoke dotnet (@('run', '--project', "$probe/AssetProbe.csproj", '--no-build') + $options + @('--') + $args)
    return
}
$previousDevRoot = $env:SHARPITE_DEV_ROOT
try {
    if ($DiskDevelopment) { $env:SHARPITE_DEV_ROOT = "$probe/frontend" }
    Invoke-SharpiteSmoke $program $args
} finally {
    $env:SHARPITE_DEV_ROOT = $previousDevRoot
}
