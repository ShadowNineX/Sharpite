#Requires -Version 7.3
param(
    [switch] $BuildOnly,
    [ValidateSet('osx-x64', 'osx-arm64')] [string] $RuntimeIdentifier
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
if (!$BuildOnly -and (!$IsMacOS -or $env:GITHUB_ACTIONS -cne 'true' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted')) {
    throw 'Run this browser probe only on a disposable GitHub-hosted macOS desktop, or use -BuildOnly.'
}
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$id = [Guid]::NewGuid().ToString('N')
$probe = Join-Path $root "artifacts/macos-webview-downloads-$id"
New-Item -ItemType Directory -Path "$probe/frontend", "$probe/home" | Out-Null
$project = Join-Path $probe 'MacDownloadProbe.csproj'
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
Set-Content "$probe/Program.cs" ((@'
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Sharpite;
using Sharpite.Samples;

if (!OperatingSystem.IsMacOS() || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
    Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" || args.Length != 2)
    throw new PlatformNotSupportedException("Run this probe on a disposable hosted macOS desktop.");
if (args[1] != RuntimeInformation.RuntimeIdentifier)
    throw new PlatformNotSupportedException($"Expected {args[1]}, got {RuntimeInformation.RuntimeIdentifier}.");
var isolatedHome = Path.GetFullPath(Path.Combine(args[0], "home"));
if (Environment.GetEnvironmentVariable("HOME") != isolatedHome ||
    Environment.GetEnvironmentVariable("CFFIXED_USER_HOME") != isolatedHome)
    throw new InvalidOperationException("The disposable home directory was not configured.");
using var reserve = new TcpListener(IPAddress.Loopback, 0);
reserve.Start();
int port = ((IPEndPoint)reserve.LocalEndpoint).Port;
reserve.Stop();
using var server = new HttpListener();
server.Prefixes.Add($"http://127.0.0.1:{port}/");
server.Start();
Environment.SetEnvironmentVariable("SHARPITE_DEV_ROOT", Path.Combine(args[0], "frontend"));
Environment.SetEnvironmentVariable("SHARPITE_DEV_URL", $"http://127.0.0.1:{port}/");
using var stop = new CancellationTokenSource();
var serving = Serve(server, stop.Token);
using var app = SharpiteApp.CreateBuilder()
    .Identity("org.sharpite.probe.macdownloads.PROBE_ID", "macOS download policy probe")
    .CaptureFrontendErrors()
    .MainWindow(w => w.Profile("shared").Navigate("/?peer"))
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 55, error =>
{
    if (error is null)
    {
        Console.WriteLine("PASS: ordinary peer loaded, opted-out page survived, and the host routed and declined independent downloads");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.App = app;
Probe.Smoke = smoke;
Probe.Destination = Path.Combine(isolatedHome, "routed payload.txt");
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
smoke.Begin("ordinary loopback page");
try { app.Run(); }
finally { stop.Cancel(); server.Stop(); serving.GetAwaiter().GetResult(); }

static async Task Serve(HttpListener server, CancellationToken token)
{
    while (!token.IsCancellationRequested)
    {
        HttpListenerContext context;
        try { context = await server.GetContextAsync().WaitAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
        catch (HttpListenerException) when (token.IsCancellationRequested) { break; }
        catch (ObjectDisposedException) when (token.IsCancellationRequested) { break; }
        var path = context.Request.Url?.AbsolutePath;
        if (path is "/anchor.txt" or "/attachment.txt" or "/routed.txt" or "/declined.txt")
        {
            if (path == "/anchor.txt") Interlocked.Increment(ref Probe.AnchorRequests);
            if (path == "/attachment.txt") Interlocked.Increment(ref Probe.AttachmentRequests);
            context.Response.ContentType = "text/plain";
            context.Response.Headers["Content-Disposition"] = path switch
            {
                "/routed.txt" => "attachment; filename=server-proposal.txt",
                "/declined.txt" => "attachment; filename=declined.txt",
                _ => "attachment; filename=blocked.txt"
            };
            context.Response.Headers["Cache-Control"] = "no-store";
            await Reply(context, "attachment sentinel");
        }
        else if (path is "/" or "/index.html")
        {
            context.Response.ContentType = "text/html; charset=utf-8";
            await Reply(context, """
                <!doctype html><meta charset="utf-8"><title>macOS download policy probe</title>
                <script type="module">
                const phase = location.search.slice(1);
                await globalThis.__sharpite.invoke('seen', [phase]);
                if (phase === 'blocked') {
                  const link = document.createElement('a');
                  link.href = '/anchor.txt'; link.download = 'blocked.txt';
                  document.body.append(link); link.click();
                  await globalThis.__sharpite.invoke('seen', ['anchor-attempted']);
                  setTimeout(() => { location.href = '/attachment.txt'; }, 300);
                  setTimeout(() => { void globalThis.__sharpite.invoke('seen', ['attachment-survived']); }, 2000);
                }
                if (phase === 'routed') {
                  const link = document.createElement('a');
                  link.href = '/declined.txt';
                  link.download = 'declined.txt';
                  document.body.append(link); link.click();
                  setTimeout(() => { location.href = '/routed.txt'; }, 1200);
                }
                </script>
                """);
        }
        else { context.Response.StatusCode = 404; context.Response.Close(); }
    }
}

static async Task Reply(HttpListenerContext context, string body)
{
    byte[] bytes = Encoding.UTF8.GetBytes(body);
    context.Response.ContentLength64 = bytes.Length;
    try { await context.Response.OutputStream.WriteAsync(bytes); }
    catch (HttpListenerException) { }
    catch (IOException) { }
    finally { context.Response.Close(); }
}

/// <summary>Checks page readiness, server observations and per-window download routing.</summary>
public static class Probe
{
    internal static SharpiteApp App = null!;
    internal static SmokeTest Smoke = null!;
    internal static int AnchorRequests;
    internal static int AttachmentRequests;
    internal static string Destination = null!;
    private static string expected = "peer";
    private static bool declined;

    /// <summary>Advances the test after each frontend checkpoint.</summary>
    [JsFunction]
    public static void Seen(string phase) => App.Dispatch(() =>
    {
        if (phase != expected) { Smoke.Fail($"Expected {expected}, got {phase}"); return; }
        switch (phase)
        {
            case "peer":
                expected = "blocked";
                Smoke.WaitingFor("download-blocked peer");
                App.OpenWindow("blocked", w => w.Profile("shared").Navigate("/?blocked").DisableBrowserDownloads());
                break;
            case "blocked": expected = "anchor-attempted"; break;
            case "anchor-attempted":
                expected = "attachment-survived";
                Smoke.WaitingFor("attachment cancellation and original page");
                break;
            case "attachment-survived":
                if (Volatile.Read(ref AnchorRequests) != 0 || Volatile.Read(ref AttachmentRequests) != 1)
                {
                    Smoke.Fail($"Unexpected requests: anchor {AnchorRequests}, attachment {AttachmentRequests}.");
                    return;
                }
                expected = "routed";
                Smoke.WaitingFor("host-directed destination and completion");
                App.OpenWindow("routed", w => w.Profile("shared").Navigate("/?routed")
                    .HandleBrowserDownloads(ChooseDestination, Complete));
                break;
            case "routed":
                expected = "settled";
                break;
        }
    });

    private static string? ChooseDestination(BrowserDownloadRequest request)
    {
        string path = new Uri(request.Url).AbsolutePath;
        if (path == "/declined.txt" && request.SuggestedName == "declined.txt")
        {
            declined = true;
            return null;
        }
        if (path == "/routed.txt" && request.SuggestedName == "server-proposal.txt") return Destination;
        Smoke.Fail($"Unexpected download decision for {path} with name {request.SuggestedName}.");
        return null;
    }

    private static void Complete(BrowserDownloadResult result)
    {
        if (!declined || !result.Succeeded || new Uri(result.Url).AbsolutePath != "/routed.txt" ||
            result.Destination != Destination || !File.Exists(Destination) ||
            File.ReadAllText(Destination) != "attachment sentinel")
        {
            Smoke.Fail("Host did not receive the accepted download's completion and expected bytes.");
            return;
        }
        Smoke.Pass();
    }
}
'@).Replace('PROBE_ID', $id))
Set-Content "$probe/frontend/index.html" '<!doctype html><title>macOS download probe</title>'
$properties = @('--artifacts-path', "$probe/build", '-m:1', '-p:UseSharedCompilation=false', '-v:q')
if ($RuntimeIdentifier) { $properties += @('-r', $RuntimeIdentifier, '--self-contained', 'false') }
dotnet build $project -c Debug @properties
$apphostName = "MacDownloadProbe$(if ($IsWindows) { '.exe' })"
if ($RuntimeIdentifier) { $apphostName = 'MacDownloadProbe' }
$executables = @(Get-ChildItem -LiteralPath "$probe/build/bin/MacDownloadProbe" -Filter $apphostName -File -Recurse)
if ($executables.Count -ne 1) { throw 'Expected one isolated MacDownloadProbe apphost.' }
$exe = $executables[0].FullName
if ($BuildOnly) { $exe; return }
$rid = if ($RuntimeIdentifier) { $RuntimeIdentifier } else { [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier }
Invoke-SharpiteSmoke $exe @($probe, $rid) -TimeoutSeconds 80 -Environment @{
    HOME = "$probe/home"
    CFFIXED_USER_HOME = "$probe/home"
}
