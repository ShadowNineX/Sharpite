#Requires -Version 7.3
param([switch] $BuildOnly, [string] $RuntimeIdentifier, [string] $NativeAdapterDirectory)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$BuildOnly -and $env:WEBVIEW2_USER_DATA_FOLDER) { throw 'Clear WEBVIEW2_USER_DATA_FOLDER to isolate the fixture profile.' }
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$id = [Guid]::NewGuid().ToString('N')
$probe = Join-Path $root "artifacts/host-download-$id"
New-Item -ItemType Directory -Path "$probe/frontend", "$probe/downloads" | Out-Null
$project = Join-Path $probe 'HostDownloadProbe.csproj'
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
Set-Content "$probe/frontend/index.html" '<!doctype html><title>Host download probe</title>'
Set-Content "$probe/Program.cs" ((@'
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Sharpite;
using Sharpite.Samples;

if (args.Length != 2 || args[1] != RuntimeInformation.RuntimeIdentifier)
    throw new ArgumentException("Supply the isolated fixture directory and matching runtime identifier.");
string folder = Path.GetFullPath(args[0]);
string destination = Path.Combine(folder, "saved.txt");
using var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
int port = ((IPEndPoint)listener.LocalEndpoint).Port;
Environment.SetEnvironmentVariable("SHARPITE_DEV_ROOT", Path.Combine(AppContext.BaseDirectory, "fixture"));
Environment.SetEnvironmentVariable("SHARPITE_DEV_URL", $"http://127.0.0.1:{port}/");
using var stop = new CancellationTokenSource();
var server = Probe.Serve(listener, stop.Token);
using var app = SharpiteApp.CreateBuilder()
    .Identity("org.sharpite.probe.hostdownload.PROBE_ID", "Host download fixture")
    .MainWindow(w => w.Navigate("/?save").HandleBrowserDownloads(Choose, Complete))
    .Window("cancel", w => w.Navigate("/?cancel").HandleBrowserDownloads(Choose, Complete))
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 45, error =>
{
    if (error is null) { Console.WriteLine("PASS: host destination, canceled peer and completion callback"); Environment.ExitCode = 0; }
    else Console.Error.WriteLine($"{error} Requests={Probe.Requests}, chosen={Probe.Chosen}, canceled={Probe.Canceled}, completed={Probe.Completed}.");
    app.Quit();
});
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
smoke.Begin("host-routed and canceled attachment downloads");
var check = Verify();
try { app.Run(); }
finally { stop.Cancel(); listener.Stop(); Task.WhenAll(server, check).GetAwaiter().GetResult(); }

string? Choose(BrowserDownloadRequest request)
{
    if (request.Url.EndsWith("/cancel.txt", StringComparison.Ordinal)) { Interlocked.Increment(ref Probe.Canceled); return null; }
    if (!request.Url.EndsWith("/save.txt", StringComparison.Ordinal)) throw new InvalidOperationException("Unexpected source.");
    Interlocked.Increment(ref Probe.Chosen);
    return destination;
}
void Complete(BrowserDownloadResult result)
{
    if (!result.Succeeded || result.Destination != destination || !result.Url.EndsWith("/save.txt", StringComparison.Ordinal))
        throw new InvalidOperationException($"Unexpected download result: success={result.Succeeded}, destination-match={result.Destination == destination}, source-match={result.Url.EndsWith("/save.txt", StringComparison.Ordinal)}.");
    Interlocked.Increment(ref Probe.Completed);
}
async Task Verify()
{
    try
    {
        while (!stop.IsCancellationRequested)
        {
            if (Volatile.Read(ref Probe.Chosen) == 1 && Volatile.Read(ref Probe.Canceled) == 1 &&
                Volatile.Read(ref Probe.Completed) == 1 && File.Exists(destination) && File.ReadAllText(destination) == Probe.Marker)
            {
                await Task.Delay(1500, stop.Token);
                if (Probe.Completed != 1 || Directory.GetFiles(folder).Length != 1) smoke.Fail("Duplicate completion or unexpected fixture file.");
                else smoke.Pass();
                return;
            }
            await Task.Delay(100, stop.Token);
        }
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
}

internal static class Probe
{
    internal const string Marker = "sharpite-host-download-fixture";
    internal static int Chosen, Canceled, Completed, Requests;
    internal static async Task Serve(TcpListener listener, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(token);
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                string? request = await reader.ReadLineAsync(token);
                if (request is null) continue;
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync(token))) { }
                string path = request.Split(' ')[1];
                Interlocked.Increment(ref Requests);
                string body, extra = "", type;
                if (path is "/?save" or "/?cancel")
                {
                    string name = path.EndsWith("save", StringComparison.Ordinal) ? "save.txt" : "cancel.txt";
                    body = $"<!doctype html><title>Fixture</title><script>setTimeout(() => {{ let a=document.createElement('a'); a.href='/{name}'; a.download='{name}'; document.body.append(a); a.click(); }}, 300)</script>";
                    type = "text/html; charset=utf-8";
                }
                else if (path is "/save.txt" or "/cancel.txt") { body = Marker; type = "application/octet-stream"; extra = "Content-Disposition: attachment; filename=fixture.txt\r\nCache-Control: no-store\r\n"; }
                else { body = "not found"; type = "text/plain"; }
                byte[] bytes = Encoding.UTF8.GetBytes(body);
                byte[] header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: {type}\r\nContent-Length: {bytes.Length}\r\n{extra}Connection: close\r\n\r\n");
                try { await stream.WriteAsync(header, token); await stream.WriteAsync(bytes, token); }
                catch (IOException) { }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (token.IsCancellationRequested) { }
        catch (SocketException) when (token.IsCancellationRequested) { }
    }
}
'@).Replace('PROBE_ID', $id))
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
$properties = @('-m:1', '-p:UseSharedCompilation=false', '-v:q')
if ($NativeAdapterDirectory) { $properties += "-p:_SpNative=$((Resolve-Path -LiteralPath $NativeAdapterDirectory).Path)" }
if ($RuntimeIdentifier) {
    $output = "$probe/published"
    dotnet build $project -c Debug -r $RuntimeIdentifier --self-contained true -o $output @properties
} else {
    $output = "$probe/bin/Debug/net11.0"
    dotnet build $project -c Debug @properties
}
$exe = "$output/HostDownloadProbe$(if ($IsWindows) { '.exe' })"
if ($BuildOnly) { $exe; return }
$rid = if ($RuntimeIdentifier) { $RuntimeIdentifier } else { [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier }
$environment = @{}
if ($IsLinux) {
    foreach ($component in 'DATA', 'CACHE', 'CONFIG', 'STATE') {
        $directory = New-Item -ItemType Directory -Path "$probe/xdg-$component"
        $environment["XDG_${component}_HOME"] = $directory.FullName
    }
    Set-Content -LiteralPath "$probe/xdg-CONFIG/user-dirs.dirs" -Value ('XDG_DOWNLOAD_DIR="' + "$probe/downloads" + '"')
}
Invoke-SharpiteSmoke $exe @("$probe/downloads", $rid) -Environment $environment -TimeoutSeconds 75
