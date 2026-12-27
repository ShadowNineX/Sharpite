#Requires -Version 7.3
param(
    [switch] $BuildOnly,
    [switch] $VerifyAllowBoth,
    [string] $NativeAdapterDirectory
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsLinux) { throw 'Run this probe on Linux with a graphical session.' }
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root "artifacts/linux-webview-downloads-$([Guid]::NewGuid().ToString('N'))"
$config = Join-Path $probe 'xdg-config'
$data = Join-Path $probe 'xdg-data'
$cache = Join-Path $probe 'xdg-cache'
$downloads = Join-Path $probe 'downloads'
foreach ($directory in @("$probe/frontend", $config, $data, $cache, $downloads)) {
    New-Item -ItemType Directory -Path $directory -Force | Out-Null
}
$downloads = [IO.Path]::GetFullPath($downloads)
if ($downloads -match '[\\"$`\r\n]') { throw 'The fixture download path cannot contain shell metacharacters.' }
Set-Content -LiteralPath "$config/user-dirs.dirs" -Value "XDG_DOWNLOAD_DIR=`"$downloads`"" -Encoding utf8NoBOM
$project = Join-Path $probe 'DownloadProbe.csproj'
Set-Content -LiteralPath $project @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net11.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup>
  <ItemGroup>
    <Compile Include="../../samples/SmokeTest.cs" Link="SmokeTest.cs" />
    <ProjectReference Include="../../src/Sharpite/Sharpite.csproj" />
  </ItemGroup>
  <Import Project="../../src/Sharpite.Build/Sharpite.targets" />
</Project>
'@
Set-Content -LiteralPath "$probe/Program.cs" @'
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Sharpite;
using Sharpite.Samples;

if (!OperatingSystem.IsLinux() || args.Length is < 1 or > 2 || (args.Length == 2 && args[1] != "allow-both"))
    throw new InvalidOperationException("The probe requires Linux and its isolated download directory.");
string downloads = Path.GetFullPath(args[0]);
bool allowBoth = args.Length == 2;
string? glibDirectory = Marshal.PtrToStringUTF8(Glib.GetUserSpecialDir(2));
if (glibDirectory is null || Path.GetFullPath(glibDirectory) != downloads ||
    Directory.EnumerateFileSystemEntries(downloads).Any())
    throw new InvalidOperationException("GLib did not select the empty fixture download directory.");

using var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
var port = ((IPEndPoint)listener.LocalEndpoint).Port;
var origin = $"http://127.0.0.1:{port}/";
Environment.SetEnvironmentVariable("SHARPITE_DEV_ROOT", Path.Combine(AppContext.BaseDirectory, "fixture"));
Environment.SetEnvironmentVariable("SHARPITE_DEV_URL", origin);
using var stop = new CancellationTokenSource();
var server = Probe.Serve(listener, stop.Token);
using var watcher = new FileSystemWatcher(downloads) { NotifyFilter = NotifyFilters.FileName, EnableRaisingEvents = true };
watcher.Created += (_, e) => { if (Path.GetFileName(e.FullPath).StartsWith("blocked", StringComparison.Ordinal)) Interlocked.Exchange(ref Probe.BlockedFileObserved, 1); };
watcher.Renamed += (_, e) => { if (Path.GetFileName(e.FullPath).StartsWith("blocked", StringComparison.Ordinal)) Interlocked.Exchange(ref Probe.BlockedFileObserved, 1); };
using var app = SharpiteApp.CreateBuilder()
    .Identity("org.sharpite.probe.downloads." + Guid.NewGuid().ToString("N"), "WebKitGTK download probe")
    .MainWindow(w => w.Profile("shared").Navigate("/?blocked").DisableBrowserDownloads(!allowBoth))
    .Window("ordinary", w => w.Profile("shared").Navigate("/?ordinary"))
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 45, error =>
{
    if (error is null)
    {
        Console.WriteLine(allowBoth
            ? "PASS: both download requests reached loopback and both windows saved the expected bytes"
            : "PASS: both download requests reached loopback; the blocked window saved nothing and its peer saved the expected bytes");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
smoke.Begin("both requests and the ordinary download");
var verify = Probe.Verify(downloads, allowBoth, smoke, stop.Token);
try { app.Run(); }
finally
{
    stop.Cancel();
    listener.Stop();
    Task.WhenAll(server, verify).GetAwaiter().GetResult();
}

internal static class Glib
{
    [DllImport("libglib-2.0.so.0", EntryPoint = "g_get_user_special_dir")]
    internal static extern nint GetUserSpecialDir(int directory);
}

internal static class Probe
{
    private const string Marker = "sharpite-webkit-download-probe";
    internal static int Requests, BlockedFileObserved;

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
                string body;
                string type;
                string extra = "";
                if (path == "/?blocked" || path == "/?ordinary")
                {
                    string name = path.EndsWith("blocked", StringComparison.Ordinal) ? "blocked.txt" : "ordinary.txt";
                    body = $"<!doctype html><meta charset=utf-8><title>Download probe</title><script>setTimeout(() => {{ const a = document.createElement('a'); a.href='/{name}'; document.body.append(a); a.click(); }}, 300);</script>";
                    type = "text/html; charset=utf-8";
                }
                else if (path is "/blocked.txt" or "/ordinary.txt")
                {
                    bool blocked = path == "/blocked.txt";
                    Interlocked.Or(ref Requests, blocked ? 1 : 2);
                    body = Marker;
                    type = "application/octet-stream";
                    extra = $"Content-Disposition: attachment; filename=\"{(blocked ? "blocked.txt" : "ordinary.txt")}\"\r\nCache-Control: no-store\r\n";
                }
                else { body = "not found"; type = "text/plain"; }
                byte[] bytes = Encoding.UTF8.GetBytes(body);
                byte[] header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: {type}\r\nContent-Length: {bytes.Length}\r\n{extra}Connection: close\r\n\r\n");
                try { await stream.WriteAsync(header, token); await stream.WriteAsync(bytes, token); }
                catch (IOException) { /* A blocked browser may close the response. */ }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (token.IsCancellationRequested) { }
        catch (SocketException) when (token.IsCancellationRequested) { }
    }

    internal static async Task Verify(string downloads, bool allowBoth, SmokeTest smoke, CancellationToken token)
    {
        try
        {
            long firstComplete = 0;
            while (true)
            {
                if (!allowBoth && (Volatile.Read(ref BlockedFileObserved) != 0 || Directory.EnumerateFiles(downloads, "blocked*").Any()))
                {
                    smoke.Fail("The blocked window created a download.");
                    return;
                }
                if (Volatile.Read(ref Requests) == 3 && Matches(Path.Combine(downloads, "ordinary.txt")) &&
                    (!allowBoth || Matches(Path.Combine(downloads, "blocked.txt"))))
                {
                    if (firstComplete == 0) firstComplete = Stopwatch.GetTimestamp();
                    if (Stopwatch.GetElapsedTime(firstComplete) >= TimeSpan.FromSeconds(2))
                    {
                        if (Directory.EnumerateFileSystemEntries(downloads).Count() != (allowBoth ? 2 : 1))
                            smoke.Fail("The isolated download directory contains unexpected files.");
                        else smoke.Pass();
                        return;
                    }
                }
                await Task.Delay(100, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception) { smoke.Fail(exception.Message); }
    }

    private static bool Matches(string path)
    {
        try { return File.ReadAllText(path) == Marker; }
        catch (IOException) { return false; }
    }
}
'@
Set-Content -LiteralPath "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>Download probe</title>'
$oldCertificateSetting = $env:DOTNET_GENERATE_ASPNET_CERTIFICATE
try {
    $env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
    $build = @('-c', 'Debug', '--artifacts-path', "$probe/build", '-p:UseSharedCompilation=false', '-m:1', '-v:q')
    if ($NativeAdapterDirectory) { $build += "-p:_SpNative=$((Resolve-Path -LiteralPath $NativeAdapterDirectory).Path)" }
    dotnet build $project @build
    $executables = @(Get-ChildItem -LiteralPath "$probe/build/bin/DownloadProbe" -Filter 'DownloadProbe' -File -Recurse)
    if ($executables.Count -ne 1) { throw 'Expected one isolated DownloadProbe apphost.' }
    $exe = $executables[0].FullName
    if ($BuildOnly) { Write-Output $exe; return }
    $start = [Diagnostics.ProcessStartInfo]::new($exe)
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.Environment['XDG_CONFIG_HOME'] = $config
    $start.Environment['XDG_DATA_HOME'] = $data
    $start.Environment['XDG_CACHE_HOME'] = $cache
    $start.ArgumentList.Add($downloads)
    if ($VerifyAllowBoth) { $start.ArgumentList.Add('allow-both') }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(70000)) { $process.Kill($true); $process.WaitForExit(); throw 'Download probe timed out.' }
        $out = $stdout.GetAwaiter().GetResult()
        $err = $stderr.GetAwaiter().GetResult()
        if ($out) { Write-Host $out }
        if ($err) { Write-Host $err }
        $marker = if ($VerifyAllowBoth) { 'both windows saved the expected bytes' } else { 'the blocked window saved nothing' }
        if ($process.ExitCode -ne 0 -or !$out.Contains($marker)) {
            throw "Download probe failed with exit code $($process.ExitCode)."
        }
    } finally { $process.Dispose() }
} finally { $env:DOTNET_GENERATE_ASPNET_CERTIFICATE = $oldCertificateSetting }
