#Requires -Version 7.3
param([switch] $Chromium, [switch] $Development, [switch] $BuildOnly, [string] $RuntimeIdentifier)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root ('artifacts/resource-schemes-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" "$probe/ResourceProbe.csproj"
Set-Content "$probe/Program.cs" @'
using System.Net;
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

Probe.Chromium = args.Contains("--chromium");
Probe.Development = args.Contains("--development");
const string ridArgument = "--expect-rid=";
var expectedRid = args.FirstOrDefault(arg => arg.StartsWith(ridArgument, StringComparison.Ordinal))?[ridArgument.Length..];
if (expectedRid is not null && RuntimeInformation.RuntimeIdentifier != expectedRid)
    throw new PlatformNotSupportedException($"Expected {expectedRid}, got {RuntimeInformation.RuntimeIdentifier}.");
var builder = SharpiteApp.CreateBuilder(args)
    .Identity("org.sharpite.probe.schemes." + Guid.NewGuid().ToString("N"), "Resource schemes probe")
    .Window("resource", window => window.NavigateResource("widgets", "/shell").Profile("resources"))
    .RegisterResourceScheme("labels", (window, request, token) => ValueTask.FromResult(Probe.Text("second origin")))
    .RegisterResourceScheme("widgets", async (window, request, token) =>
    {
        switch (request.RequestUri!.AbsolutePath)
        {
            case "/shell":
                return Probe.Text("""
                    <!DOCTYPE html><html><body>Named resource window<script type="module">
                    import { markShellReady } from '/sharpite/bindings.js';
                    const response = await fetch('/label');
                    await markShellReady(location.origin, response.status, await response.text());
                    fetch('/hold?window').catch(() => {});
                    </script></body></html>
                    """, "text/html");
            case "/label":
                var label = Probe.Text("first origin");
                label.Headers.Add("X-Resource", "widgets");
                return label;
            case "/echo":
                var input = await request.Content!.ReadAsByteArrayAsync(token);
                var response = new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StreamContent(new MemoryStream(input, writable: false))
                };
                response.Content.Headers.ContentType = new("application/octet-stream");
                response.Headers.Add("X-Resource-Input",
                    request.Method.Method + " " + request.RequestUri.Query + " " + request.Headers.GetValues("X-Probe").Single());
                return response;
            case "/hold":
                int index = window.Name == "resource" ? 0 : 1;
                Probe.Started[index].TrySetResult();
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { Probe.Cancelled[index].TrySetResult(); }
                throw new InvalidOperationException("The resource request was not canceled.");
            default:
                return new(HttpStatusCode.NotFound);
        }
    });
if (Probe.Chromium) builder.UseBackend(WebViewBackend.Chromium);
using var app = builder.Build();
Probe.App = app;
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 30, error =>
{
    if (error is null)
    {
        Environment.ExitCode = 0;
        Console.WriteLine("PASS: named resource origins, browser requests, scheme page and cancellation");
        if (expectedRid is not null)
            Console.WriteLine($"Resource scheme process architecture: {RuntimeInformation.ProcessArchitecture} ({RuntimeInformation.RuntimeIdentifier}).");
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.Smoke = smoke;
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.WindowReady += window => { if (window.Name == "main") smoke.Begin("named resource schemes"); };
app.Run();

/// <summary>Observes the resource requests and windows in the fixture.</summary>
public static class Probe
{
    internal static SharpiteApp App = null!;
    internal static SmokeTest Smoke = null!;
    internal static bool Chromium, Development;
    internal static TaskCompletionSource[] Started = [new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously)];
    internal static TaskCompletionSource[] Cancelled = [new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously)];
    private static readonly TaskCompletionSource<string[]> shellReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal static HttpResponseMessage Text(string text, string type = "text/plain") =>
        new(HttpStatusCode.OK) { Content = new StringContent(text, System.Text.Encoding.UTF8, type) };
    /// <summary>Gets the backend-specific origin for the supplied resource scheme.</summary>
    [JsFunction] public static string Origin(string scheme) => App.GetResourceOrigin(scheme).AbsoluteUri;
    /// <summary>Returns the active runtime test modes.</summary>
    [JsFunction] public static bool[] Modes() => [Chromium, Development];
    /// <summary>Records the location and response from the resource-backed page.</summary>
    [JsFunction] public static void MarkShellReady(string origin, int status, string body) =>
        shellReady.TrySetResult([origin, status.ToString(System.Globalization.CultureInfo.InvariantCulture), body]);
    /// <summary>Waits for the resource-backed page to use the generated bridge.</summary>
    [JsFunction] public static Task<string[]> WaitShellReady() => shellReady.Task.WaitAsync(TimeSpan.FromSeconds(10));
    /// <summary>Waits until the backend receives the indicated request.</summary>
    [JsFunction] public static Task WaitStarted(int index) => Started[index].Task.WaitAsync(TimeSpan.FromSeconds(10));
    /// <summary>Waits for the indicated request to be canceled.</summary>
    [JsFunction] public static Task WaitCancelled(int index) => Cancelled[index].Task.WaitAsync(TimeSpan.FromSeconds(10));
    /// <summary>Closes the resource window.</summary>
    [JsFunction] public static void CloseResourceWindow() => App.GetWindow("resource").Close();
    /// <summary>Records the check result.</summary>
    [JsFunction] public static void Finish(string? error) { if (error is null) Smoke.Pass(); else Smoke.Fail(error); }
}
'@
Set-Content "$probe/frontend/index.html" @'
<!DOCTYPE html><html><body>Named resource schemes probe<script type="module">
import {closeResourceWindow, finish, modes, origin, waitCancelled, waitShellReady, waitStarted} from './sharpite/bindings.js';
function verify(ok, message) { if (!ok) throw new Error(message); }
try {
  const [chromium, development] = await modes();
  verify((location.hostname === '127.0.0.1') === development, 'The main page loaded from the wrong origin.');
  const [widgets, labels] = await Promise.all([origin('widgets'), origin('labels')]);
  verify(widgets !== labels, 'The schemes shared an origin.');
  const label = await fetch(widgets + 'label');
  verify(label.ok && label.headers.get('x-resource') === 'widgets' && await label.text() === 'first origin',
    'Cross-origin content or response headers were unavailable.');
  verify(await (await fetch(labels)).text() === 'second origin', 'The second scheme used the wrong handler.');
  const head = await fetch(widgets + 'label', {method: 'HEAD'});
  verify(head.ok && head.headers.get('content-length') === '12' && await head.text() === '', 'HEAD returned the wrong representation.');
  const payload = Uint8Array.from({length: 350003}, (_, i) => i % 251);
  const echoed = await fetch(widgets + 'echo?arg=A%2Fb', {
    method: 'POST', headers: {'Content-Type': 'application/octet-stream', 'X-Probe': 'schemes'}, body: payload
  });
  verify(echoed.status === 201 && echoed.headers.get('x-resource-input') === 'POST ?arg=A%2Fb schemes',
    `Cross-origin POST metadata failed: ${echoed.status}.`);
  const bytes = new Uint8Array(await echoed.arrayBuffer());
  verify(bytes.length === payload.length && bytes.every((value, i) => value === payload[i]), 'Binary POST data changed.');
  const [shellOrigin, status, content] = await waitShellReady();
  verify((shellOrigin === widgets.slice(0, -1) || (widgets.startsWith('sharpite-res-') && shellOrigin === 'null')) &&
    status === '200' && content === 'first origin', `The resource-backed page failed at ${shellOrigin}.`);
  await waitStarted(0);
  await closeResourceWindow();
  await waitCancelled(0);
  if (chromium) {
    const controller = new AbortController();
    const pending = fetch(widgets + 'hold?browser', {signal: controller.signal}).catch(error => error.name);
    await waitStarted(1);
    controller.abort();
    verify(await pending === 'AbortError', 'The browser did not abort the request.');
    await waitCancelled(1);
  }
  await finish(null);
} catch (error) { await finish(String(error)); }
</script></body></html>
'@

$configuration = if ($Development) { 'Debug' } else { 'Release' }
$options = @(if ($Chromium) { '-p:SharpiteBundleChromium=true' })
if ($RuntimeIdentifier) {
    $output = "$probe/published"
    dotnet publish "$probe/ResourceProbe.csproj" -c $configuration -r $RuntimeIdentifier --self-contained true -o $output `
        -m:1 -p:UseSharedCompilation=false -v:q @options
} else {
    $output = "$probe/bin/$configuration/net11.0"
    dotnet build "$probe/ResourceProbe.csproj" -c $configuration -m:1 -p:UseSharedCompilation=false -v:q @options
}
$suffix = if ($RuntimeIdentifier) { if ($RuntimeIdentifier.StartsWith('win-')) { '.exe' } } elseif ($IsWindows) { '.exe' }
$program = "$output/ResourceProbe$suffix"
if ($BuildOnly) { $program; return }
$flags = @(
    if ($Chromium) { '--chromium' }
    if ($Development) { '--development' }
    if ($RuntimeIdentifier) { "--expect-rid=$RuntimeIdentifier" }
)
if (!$Development) {
    Invoke-SharpiteSmoke $program $flags
    return
}

$viteModule = (Resolve-Path "$root/samples/Sharpite.ViteDemo/frontend/node_modules/vite/dist/node/index.js").Path
New-Item -ItemType Directory -Path "$probe/frontend/sharpite" | Out-Null
Copy-Item "$probe/obj/$configuration/net11.0/sharpite/bindings.js" "$probe/frontend/sharpite/bindings.js"
Set-Content "$probe/server.mjs" @'
import { pathToFileURL } from 'node:url';
const { createServer } = await import(pathToFileURL(process.argv[2]));
const server = await createServer({ root: process.argv[3], configFile: false, server: { host: '127.0.0.1', port: 0 } });
await server.listen();
console.log('READY http://127.0.0.1:' + server.httpServer.address().port);
'@
$start = [Diagnostics.ProcessStartInfo]::new((Get-Command node).Source)
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.RedirectStandardOutput = $true
foreach ($arg in @("$probe/server.mjs", $viteModule, "$probe/frontend")) { $start.ArgumentList.Add($arg) }
$previousRoot = $env:SHARPITE_DEV_ROOT
$previousUrl = $env:SHARPITE_DEV_URL
$server = [Diagnostics.Process]::Start($start)
try {
    $startup = [Diagnostics.Stopwatch]::StartNew()
    do {
        $timeLeft = [TimeSpan]::FromSeconds(15) - $startup.Elapsed
        $line = $server.StandardOutput.ReadLineAsync().WaitAsync($timeLeft).GetAwaiter().GetResult()
        if ($null -eq $line) { throw 'The Vite resource probe server stopped before sending its URL.' }
    } while ($line -notmatch '^READY (http://127\.0\.0\.1:[0-9]+)$')
    $env:SHARPITE_DEV_ROOT = "$probe/frontend"
    $env:SHARPITE_DEV_URL = $Matches[1]
    Invoke-SharpiteSmoke $program $flags
} finally {
    $env:SHARPITE_DEV_ROOT = $previousRoot
    $env:SHARPITE_DEV_URL = $previousUrl
    if (!$server.HasExited) { $server.Kill($true); $server.WaitForExit(5000) | Out-Null }
    $server.Dispose()
}
