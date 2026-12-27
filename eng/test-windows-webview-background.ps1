#Requires -Version 7.3
param(
    [switch] $BuildOnly,
    [ValidateSet('win-x64', 'win-x86', 'win-arm64')] [string] $RuntimeIdentifier,
    [string] $NativeAdapterDirectory
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows) { throw 'Run this probe on Windows with WebView2.' }
if (!$BuildOnly -and $env:WEBVIEW2_USER_DATA_FOLDER) { throw 'Clear WEBVIEW2_USER_DATA_FOLDER to isolate the probe profile.' }
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$id = [Guid]::NewGuid().ToString('N')
$probe = Join-Path $root "artifacts/webview-background-$id"
$rid = if ($RuntimeIdentifier) { $RuntimeIdentifier } else {
    [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
}
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = Join-Path $probe 'BackgroundProbe.csproj'
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
Set-Content "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>WebView2 background probe</title>'
Set-Content "$probe/Program.cs" ((@'
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

if (args.Length != 1 || args[0] != RuntimeInformation.RuntimeIdentifier)
    throw new PlatformNotSupportedException($"Expected matching Windows RID, got {RuntimeInformation.RuntimeIdentifier}.");

using var app = SharpiteApp.CreateBuilder()
    .Identity("org.sharpite.probe.background.PROBE_ID", "WebView2 background probe")
    .MainWindow(w => w.Title("Opaque background PROBE_ID").Profile("shared"))
    .Window("transparent", w => w.Title("Transparent background PROBE_ID").Profile("shared").TransparentBackground())
    .Build();
Environment.ExitCode = 1;
int ready = 0;
using var smoke = new SmokeTest(TimeProvider.System, 45, error =>
{
    if (error is null)
    {
        Console.WriteLine("PASS: WebView2 verified opaque, normalized-alpha and transparent colors; Win32 drew independent client backgrounds");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.WindowReady += window => { if (++ready == 2) _ = Verify(); };
smoke.Begin("changing the native properties of two windows");
app.Run();

async Task Verify()
{
    try
    {
        var opaque = app.MainWindow;
        var transparent = app.GetWindow("transparent");
        await opaque.SetWebViewBackgroundColorAsync(31, 77, 149, 128);
        try
        {
            await opaque.SetWebViewBackgroundColorAsync(0, 0, 0, 0);
            throw new InvalidOperationException("The opaque window accepted a fully transparent webview background.");
        }
        catch (InvalidOperationException exception) when (exception.Message.Contains("requires a transparent window", StringComparison.Ordinal))
        {
        }
        await transparent.SetWebViewBackgroundColorAsync(203, 61, 25);
        await transparent.SetWebViewBackgroundColorAsync(0, 0, 0, 0);
        await opaque.SetWindowBackgroundColorAsync(10, 20, 30, 0);
        await transparent.SetWindowBackgroundColorAsync(155, 60, 109);
        app.Dispatch(() =>
        {
            try
            {
                BackgroundProbe.VerifyPixel("Opaque background PROBE_ID", 0x001e140a);
                BackgroundProbe.VerifyPixel("Transparent background PROBE_ID", 0x006d3c9b);
                smoke.Pass();
            }
            catch (Exception exception) { smoke.Fail(exception.Message); }
        });
    }
    catch (Exception exception) { smoke.Fail(exception.Message); }
}

internal static partial class BackgroundProbe
{
    internal static void VerifyPixel(string title, uint color)
    {
        var window = FindWindow("SharpiteWindow", title);
        if (window == 0) throw new InvalidOperationException($"Missing fixture window '{title}'.");
        var screen = GetDC(0);
        if (screen == 0) throw new InvalidOperationException("Could not obtain a compatible display context.");
        nint dc = 0, bitmap = 0, previous = 0;
        try
        {
            dc = CreateCompatibleDC(screen);
            bitmap = CreateCompatibleBitmap(screen, 1, 1);
            if (dc == 0 || bitmap == 0 || (previous = SelectObject(dc, bitmap)) == 0)
                throw new InvalidOperationException("Could not create an offscreen GDI surface.");
            if (SendMessage(window, 0x0014, dc, 0) != 1 || GetPixel(dc, 0, 0) != color)
                throw new InvalidOperationException($"Win32 erased '{title}' with an unexpected color.");
        }
        finally
        {
            if (previous != 0) SelectObject(dc, previous);
            if (bitmap != 0) DeleteObject(bitmap);
            if (dc != 0) DeleteDC(dc);
            ReleaseDC(0, screen);
        }
    }

    [LibraryImport("user32.dll", EntryPoint = "FindWindowW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindow(string windowClass, string title);
    [LibraryImport("user32.dll", EntryPoint = "SendMessageW")]
    private static partial nint SendMessage(nint window, uint message, nint wParam, nint lParam);
    [LibraryImport("user32.dll")]
    private static partial nint GetDC(nint window);
    [LibraryImport("user32.dll")]
    private static partial int ReleaseDC(nint window, nint dc);
    [LibraryImport("gdi32.dll")]
    private static partial nint CreateCompatibleDC(nint dc);
    [LibraryImport("gdi32.dll")]
    private static partial nint CreateCompatibleBitmap(nint dc, int width, int height);
    [LibraryImport("gdi32.dll")]
    private static partial nint SelectObject(nint dc, nint obj);
    [LibraryImport("gdi32.dll")]
    private static partial uint GetPixel(nint dc, int x, int y);
    [LibraryImport("gdi32.dll")]
    private static partial int DeleteObject(nint obj);
    [LibraryImport("gdi32.dll")]
    private static partial int DeleteDC(nint dc);
}
'@).Replace('PROBE_ID', $id))

$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$properties = @('-m:1', '-p:AllowUnsafeBlocks=true', '-p:UseSharedCompilation=false', '-v:q')
if ($NativeAdapterDirectory) {
    $properties += "-p:_SpNative=$((Resolve-Path -LiteralPath $NativeAdapterDirectory).Path)"
}
if ($RuntimeIdentifier) {
    $output = "$probe/published"
    dotnet publish $project -c Release -r $rid --self-contained true -o $output @properties
} else {
    $output = "$probe/bin/Release/net11.0"
    dotnet build $project -c Release @properties
}
$exe = "$output/BackgroundProbe.exe"
if ($BuildOnly) { $exe; return }
Invoke-SharpiteSmoke $exe @($rid) -TimeoutSeconds 75
