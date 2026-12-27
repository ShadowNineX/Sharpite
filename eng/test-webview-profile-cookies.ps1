#Requires -Version 7.3
param([switch] $BuildOnly, [string] $RuntimeIdentifier, [string] $NativeAdapterDirectory)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$BuildOnly -and $env:WEBVIEW2_USER_DATA_FOLDER) { throw 'Clear WEBVIEW2_USER_DATA_FOLDER to isolate the probe profile.' }
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$id = [Guid]::NewGuid().ToString('N')
$probe = Join-Path $root "artifacts/profile-cookies-$id"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = Join-Path $probe 'ProfileCookiesProbe.csproj'
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
Set-Content "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>Webview profile cookie probe</title>'
Set-Content "$probe/Program.cs" ((@'
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

if (args.Length != 1 || args[0] != RuntimeInformation.RuntimeIdentifier)
    throw new PlatformNotSupportedException($"Expected a matching apphost, got {RuntimeInformation.RuntimeIdentifier}.");
using var app = SharpiteApp.CreateBuilder()
    .Identity("org.sharpite.probe.cookies.PROBE_ID", "Webview profile cookie probe")
    .MainWindow(w => w.Profile("shared"))
    .Window("peer", w => w.Profile("shared"))
    .Window("isolated", w => w.Profile("isolated"))
    .Build();
Environment.ExitCode = 1;
int ready = 0;
using var smoke = new SmokeTest(TimeProvider.System, 55, error =>
{
    if (error is null)
    {
        Console.WriteLine("PASS: native cookies enumerated, filtered and deleted by path, with shared and isolated profiles");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.WindowReady += window => { if (++ready == 3) _ = Verify(); };
smoke.Begin("awaiting three disposable profile windows");
app.Run();

async Task Verify()
{
    try
    {
        var source = app.MainWindow;
        var peer = app.GetWindow("peer");
        var isolated = app.GetWindow("isolated");
        const string name = "sharpite_profile_probe";
        const string domain = ".profile.example.test";
        var expiry = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddDays(2).ToUnixTimeSeconds());
        await source.SetWebViewCookieAsync(new(name, "fixture-session", domain, "/one",
            Secure: true, HttpOnly: true, SameSite: WebViewCookieSameSite.Strict));
        await source.SetWebViewCookieAsync(new(name, "fixture-persistent", domain, "/two", expiry,
            Secure: true, SameSite: WebViewCookieSameSite.Lax));

        var all = await peer.GetWebViewCookiesAsync();
        Require(all.Count(c => c.Name == name) == 2, "Same-profile enumeration did not return both paths.");
        Require(!(await isolated.GetWebViewCookiesAsync()).Any(c => c.Name == name), "A separate profile returned the fixture cookie.");
        var firstUrl = new Uri("https://profile.example.test/one/inside");
        var secondUrl = new Uri("https://profile.example.test/two/inside");
        var first = (await peer.GetWebViewCookiesAsync(firstUrl)).Single(c => c.Name == name);
        var second = (await peer.GetWebViewCookiesAsync(secondUrl)).Single(c => c.Name == name);
        Require(first is { Value: "fixture-session", Path: "/one", Expires: null, Secure: true, HttpOnly: true, SameSite: WebViewCookieSameSite.Strict },
            "The session cookie's native attributes did not round-trip.");
        Require(second is { Value: "fixture-persistent", Path: "/two", Secure: true, HttpOnly: false, SameSite: WebViewCookieSameSite.Lax }
            && second.Expires == expiry, "The persistent cookie's native attributes did not round-trip.");
        Require(!(await peer.GetWebViewCookiesAsync(new Uri("https://example.test/one/inside"))).Any(c => c.Name == name),
            "A different domain matched the fixture cookie.");
        await source.SetWebViewCookieAsync(first with { Value = "fixture-updated" });
        Require((await peer.GetWebViewCookiesAsync(firstUrl)).Single(c => c.Name == name).Value == "fixture-updated",
            "An update did not replace the matching cookie.");
        await source.DeleteWebViewCookieAsync(first.Name, first.Domain, first.Path);
        Require(!(await peer.GetWebViewCookiesAsync(firstUrl)).Any(c => c.Name == name), "The requested path survived deletion.");
        Require((await peer.GetWebViewCookiesAsync(secondUrl)).Any(c => c.Name == name && c.Path == "/two"),
            "Deleting one path removed a different cookie.");
        await source.DeleteWebViewCookieAsync(second.Name, second.Domain, second.Path);
        smoke.Pass();
    }
    catch (Exception exception) { smoke.Fail(exception.GetType().Name + ": " + exception.Message); }
}

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
'@).Replace('PROBE_ID', $id))
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$rid = if ($RuntimeIdentifier) { $RuntimeIdentifier } else { [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier }
$properties = @('-m:1', '-p:UseSharedCompilation=false', '-v:q')
if ($NativeAdapterDirectory) { $properties += "-p:_SpNative=$((Resolve-Path -LiteralPath $NativeAdapterDirectory).Path)" }
if ($RuntimeIdentifier) {
    $output = "$probe/published"
    dotnet publish $project -c Release -r $rid --self-contained true -o $output @properties
} else {
    $output = "$probe/bin/Release/net11.0"
    dotnet build $project -c Release @properties
}
$exe = "$output/ProfileCookiesProbe$(if ($IsWindows) { '.exe' })"
if ($BuildOnly) { $exe; return }
$environment = @{}
if ($IsLinux) {
    foreach ($component in 'DATA', 'CACHE', 'CONFIG', 'STATE') {
        $directory = New-Item -ItemType Directory -Path "$probe/xdg-$component"
        $environment["XDG_${component}_HOME"] = $directory.FullName
    }
}
Invoke-SharpiteSmoke $exe @($rid) -Environment $environment -TimeoutSeconds 80
