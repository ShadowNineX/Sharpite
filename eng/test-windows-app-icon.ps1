#Requires -Version 7.3
param(
    [switch] $BuildOnly, [switch] $WithLocalProfile,
    [ValidateSet('win-x86', 'win-x64', 'win-arm64')] [string] $RuntimeIdentifier
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows -or (!$BuildOnly -and !$WithLocalProfile -and
    ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted'))) {
    throw 'This Windows probe requires -BuildOnly, -WithLocalProfile or a disposable hosted desktop.'
}

. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root "artifacts/windows-app-icon-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = "$probe/AppIconProbe.csproj"
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
$replacement = "$probe/replacement.ico"
[IO.File]::WriteAllBytes($replacement, [byte[]] @(
    # ICONDIR and one 1×1, 32-bit DIB entry.
    0, 0, 1, 0, 1, 0,
    1, 1, 0, 0, 1, 0, 32, 0, 48, 0, 0, 0, 22, 0, 0, 0,
    # BITMAPINFOHEADER, one opaque BGRA pixel and its four-byte transparency mask.
    40, 0, 0, 0, 1, 0, 0, 0, 2, 0, 0, 0, 1, 0, 32, 0,
    0, 0, 0, 0, 4, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
    32, 96, 224, 255, 0, 0, 0, 0
))
Set-Content "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>Windows app icon probe</title>'
Set-Content "$probe/Program.cs" @'
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

if (RuntimeInformation.RuntimeIdentifier != args[0])
    throw new InvalidOperationException($"Expected {args[0]}, got {RuntimeInformation.RuntimeIdentifier}.");

var startup = args[1];
var replacement = args[2];
var id = Guid.NewGuid().ToString("N");
var mainTitle = $"Sharpite app icon probe {id} main";
var peerTitle = $"Sharpite app icon probe {id} peer";
var futureTitle = $"Sharpite app icon probe {id} future";
using var app = SharpiteApp.CreateBuilder()
    .Identity($"org.sharpite.probe.app-icon.{id}", "Windows app icon probe")
    .Icon(startup)
    .MainWindow(w => w.Title(mainTitle))
    .Window("peer", w => w.Title(peerTitle))
    .Build();
Environment.ExitCode = 1;
int ready = 0;
using var smoke = new SmokeTest(TimeProvider.System, 45, error =>
{
    if (error is null)
    {
        Console.WriteLine($"PASS: Windows app icon startup, replacement, peer override, inheritance, failure retention and restoration ({RuntimeInformation.RuntimeIdentifier})");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.WindowReady += window => { if (++ready == 2) _ = Task.Run(Verify); };
smoke.Begin("app icon lifecycle");
app.Run();

async Task Verify()
{
    try
    {
        var peer = app.GetWindow("peer");
        var baseline = Probe.Icon(mainTitle);
        Require(Probe.Icon(peerTitle) == baseline, "Startup icons differ between windows.");

        Require(await peer.SetIconAsync(replacement), "Could not set a per-window icon.");
        var custom = Probe.Icon(peerTitle);
        Require(custom != baseline, "Peer did not get its own icon.");

        Require(await app.SetIconAsync(replacement), "Could not change the application icon.");
        var changed = Probe.Icon(mainTitle);
        Require(changed != baseline && changed != custom, "Main window did not get the replacement application icon.");
        Require(Probe.Icon(peerTitle) == custom, "Application icon replacement changed the peer override.");

        Require(!await app.SetIconAsync(Path.Combine(Path.GetDirectoryName(replacement)!, "missing.ico")),
            "A missing replacement icon was accepted.");
        Require(Probe.Icon(mainTitle) == changed, "A failed replacement changed the application icon.");

        await app.OpenWindowAsync("future", w => w.Title(futureTitle));
        Require(Probe.Icon(futureTitle) == changed, "New window did not inherit the replacement.");

        Require(await app.SetIconAsync(), "Could not restore the startup icon.");
        Require(Probe.Icon(mainTitle) == baseline && Probe.Icon(futureTitle) == baseline,
            "Restoring the startup icon did not update windows using it.");
        Require(Probe.Icon(peerTitle) == custom, "Restoring the startup icon changed the peer override.");
        Require(await peer.SetIconAsync(), "Could not restore the peer's default icon.");
        Require(Probe.Icon(peerTitle) == baseline, "Peer did not restore the current application icon.");
        smoke.Pass();
    }
    catch (Exception error) { smoke.Fail(error.ToString()); }
}

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

internal static partial class Probe
{
    private const uint GetIcon = 0x007f, AbortIfHung = 0x0002;

    internal static (nint Small, nint Large) Icon(string title)
    {
        nint window = FindWindowW("SharpiteWindow", title);
        if (window == 0 || GetWindowThreadProcessId(window, out uint pid) == 0 || pid != (uint)Environment.ProcessId)
            throw new InvalidOperationException("The fixture window does not belong to this process.");
        return (Read(window, 0), Read(window, 1));
    }

    private static nint Read(nint window, nuint size)
    {
        if (SendMessageTimeoutW(window, GetIcon, size, 0, AbortIfHung, 500, out nint icon) == 0 || icon == 0)
            throw new InvalidOperationException("The fixture window did not return an icon.");
        return icon;
    }

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindowW(string className, string title);
    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint window, out uint process);
    [LibraryImport("user32.dll")]
    private static partial nint SendMessageTimeoutW(nint window, uint message, nuint wParam, nint lParam,
        uint flags, uint timeout, out nint result);
}
'@

$options = @('-m:1', '-p:AllowUnsafeBlocks=true', '-p:UseSharedCompilation=false', '-v:q')
if ($RuntimeIdentifier) {
    $output = "$probe/publish"
    dotnet publish $project -c Release -r $RuntimeIdentifier --self-contained true -o $output @options
    $program = "$output/AppIconProbe.exe"
} else {
    dotnet build $project -c Release @options
    $program = "$probe/bin/Release/net11.0/AppIconProbe.exe"
}
if ($BuildOnly) { $program; return }
$rid = if ($RuntimeIdentifier) { $RuntimeIdentifier } else {
    [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
}
$flags = @($rid, "$root/src/Sharpite.Build/sharpite.ico", $replacement)
Invoke-SharpiteSmoke $program $flags -TimeoutSeconds 75 -Environment @{ WEBVIEW2_USER_DATA_FOLDER = "$probe/webview2-profile" }
