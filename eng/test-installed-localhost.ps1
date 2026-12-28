param([Parameter(Mandatory)][string] $Project, [Parameter(Mandatory)][string] $Version, [switch] $WindowsX86)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if ($WindowsX86 -and !$IsWindows) { throw '-WindowsX86 requires Windows.' }
$root = (Resolve-Path "$PSScriptRoot/..").Path
$source = (Resolve-Path -LiteralPath $Project).Path
$definition = Get-ChildItem -LiteralPath $source -Filter '*.csproj' -File | Select-Object -First 1
if (!$definition) { throw 'Starter project not found.' }
$scratch = Join-Path (Split-Path $source -Parent) "localhost-$([Guid]::NewGuid().ToString('N'))"
if ($WindowsX86) { $env:NUGET_PACKAGES = "${scratch}-cache" }
New-Item -ItemType Directory -Path "$scratch/backend", "$scratch/frontend" -Force | Out-Null
[xml]$xml = Get-Content -LiteralPath $definition.FullName -Raw
$group = $xml.CreateElement('ItemGroup')
$reference = $xml.CreateElement('PackageReference')
$reference.SetAttribute('Include', 'Sharpite.WebHost')
$reference.SetAttribute('Version', $Version)
[void]$group.AppendChild($reference)
[void]$xml.Project.AppendChild($group)
$xml.Save("$scratch/Consumer.csproj")
Set-Content "$scratch/backend/Program.cs" @'
using System.Net;
using System.Runtime.InteropServices;
using Sharpite;
if (Environment.GetEnvironmentVariable("SHARPITE_EXPECT_X86") == "1" &&
    RuntimeInformation.ProcessArchitecture != Architecture.X86)
    throw new PlatformNotSupportedException("The localhost consumer must run in an x86 process.");

using var app = SharpiteApp.CreateBuilder(args).UseLocalhost()
    .Identity("org.sharpite.probe.localhost." + Guid.NewGuid().ToString("N"), "Localhost probe")
    .MainWindow(window => window.AllowDesktop(DesktopAccess.WebViewData))
    .Expose<Smoke, Smoke>().Build();
app.Run();
public sealed class Smoke(SharpiteApp app)
{
    public async Task<bool> Verify(string text)
    {
        if (!Uri.TryCreate(text, UriKind.Absolute, out var origin) || origin.Scheme != "http" ||
            origin.Host != "127.0.0.1" || origin.Port <= 0 || origin.AbsolutePath != "/") return false;
        Console.WriteLine($"LOCALHOST PORT {origin.Port}");
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false });
        client.Timeout = TimeSpan.FromSeconds(5);
        async Task<bool> Request(HttpMethod method, HttpStatusCode expected, string? header = null, string? value = null)
        {
            using var request = new HttpRequestMessage(method, origin);
            if (header == "Host") request.Headers.Host = value;
            else if (header is not null) request.Headers.TryAddWithoutValidation(header, value);
            using var response = await client.SendAsync(request);
            return response.StatusCode == expected && !response.Headers.Contains("Access-Control-Allow-Origin") &&
                response.Headers.TryGetValues("Cross-Origin-Resource-Policy", out var policy) && policy.Single() == "same-origin" &&
                (method != HttpMethod.Head || (await response.Content.ReadAsByteArrayAsync()).Length == 0);
        }
        return await Request(HttpMethod.Get, HttpStatusCode.OK) &&
            await Request(HttpMethod.Head, HttpStatusCode.OK) &&
            await Request(HttpMethod.Post, HttpStatusCode.MethodNotAllowed) &&
            await Request(HttpMethod.Get, HttpStatusCode.Forbidden, "Host", $"localhost:{origin.Port}") &&
            await Request(HttpMethod.Get, HttpStatusCode.Forbidden, "Origin", "https://attacker.example") &&
            await Request(HttpMethod.Get, HttpStatusCode.Forbidden, "Sec-Fetch-Site", "cross-site") &&
            await Request(HttpMethod.Get, HttpStatusCode.Forbidden, "Sec-Fetch-Dest", "serviceworker");
    }
    public void Finish(bool pass)
    {
        Environment.ExitCode = pass ? 0 : 1;
        Console.WriteLine(pass ? "PASS: installed localhost origin, bridge, request policy and profile cookie clearing" : "FAIL: localhost verification");
        app.Quit();
    }
}
'@
Set-Content "$scratch/frontend/index.html" '<!doctype html><meta charset="utf-8"><script type="module" src="./verify.js"></script>'
Set-Content "$scratch/frontend/verify.js" @'
import { desktop, smoke } from './sharpite/bindings.js';
async function verifyCookieClear() {
    const cookie = 'sharpite_cookie_probe=1';
    const storage = 'sharpite_storage_probe';
    const hasCookie = () => document.cookie.split('; ').includes(cookie);
    document.cookie = cookie + '; Path=/; SameSite=Strict';
    localStorage.setItem(storage, 'kept');
    if (!hasCookie()) throw new Error('The local profile did not store the test cookie.');

    await desktop.storage.clear('cookies');
    const deadline = performance.now() + 5000;
    while (hasCookie() && performance.now() < deadline)
        await new Promise(resolve => setTimeout(resolve, 50));
    if (hasCookie()) throw new Error('The local profile retained its test cookie.');
    if (localStorage.getItem(storage) !== 'kept') throw new Error('Cookie clearing removed local storage.');
    localStorage.removeItem(storage);
}
let ok = false;
try {
    if (location.protocol === 'http:' && location.hostname === '127.0.0.1' && await smoke.verify(location.origin)) {
        await verifyCookieClear();
        ok = true;
    }
}
finally { await smoke.finish(ok); }
'@
if ($WindowsX86) {
    dotnet publish "$scratch/Consumer.csproj" -r win-x86 -c Release --self-contained true -o "$scratch/published" -p:UseSharedCompilation=false
} else {
    dotnet build "$scratch/Consumer.csproj" -p:UseSharedCompilation=false
}
. "$root/eng/smoke.ps1"
$previousUrls = $env:ASPNETCORE_URLS
try {
    # An environment URL must not control the localhost listener.
    $env:ASPNETCORE_URLS = 'http://127.0.0.1:1'
    $lines = if ($WindowsX86) {
        @(Invoke-SharpiteSmoke "$scratch/published/Consumer.exe" @() -TraceChromium -Environment @{ SHARPITE_EXPECT_X86 = '1' })
    } else {
        @(Invoke-SharpiteSmoke dotnet @("$scratch/bin/Debug/net11.0/Consumer.dll") -TraceChromium)
    }
} finally { $env:ASPNETCORE_URLS = $previousUrls }
$ports = @($lines | Where-Object { $_ -match '^LOCALHOST PORT ([0-9]+)$' })
if ($ports.Count -ne 1 -or $ports[0] -notmatch '^LOCALHOST PORT ([0-9]+)$') { throw 'The webview did not report one loopback port.' }
$port = [int]$Matches[1]
if ($port -eq 1) { throw 'The listener used the environment URL.' }
$client = [Net.Sockets.TcpClient]::new()
try {
    try { $client.ConnectAsync([Net.IPAddress]::Loopback, $port).WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult(); $open = $true }
    catch [Net.Sockets.SocketException] { $open = $false }
    if ($open) { throw 'The localhost listener remained open after the app exited.' }
} finally { $client.Dispose() }
$lines | Write-Host
Write-Host "PASS: localhost listener released ($scratch)"
