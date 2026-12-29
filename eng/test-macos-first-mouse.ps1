#Requires -Version 7.3
param([switch] $BuildOnly)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$BuildOnly -and !$IsMacOS) { throw 'The first-mouse fixture requires macOS.' }

. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root "artifacts/macos-first-mouse-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = Join-Path $probe 'MacFirstMouseProbe.csproj'
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
Set-Content "$probe/Program.cs" @'
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

var key = Guid.NewGuid().ToString("N");
string Caption(string name) => $"First mouse {name} {key}";
using var app = SharpiteApp.CreateBuilder(args)
    .Identity("org.sharpite.probe.firstmouse." + key, "First mouse probe")
    .MainWindow(window => window.Title(Caption("main")).AcceptMacFirstMouse())
    .Window("default", window => window.Title(Caption("default")))
    .Window("disabled", window => window.Title(Caption("disabled")).AcceptMacFirstMouse().AcceptMacFirstMouse(false))
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 40, error =>
{
    if (error is null)
    {
        Console.WriteLine("PASS: macOS managed first-mouse startup and AppKit selector isolation");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
var ready = new HashSet<string>();
app.Error += error => smoke.Fail($"{error.WindowName ?? "host"} {error.Source}: {error.Message}");
app.WindowReady += window =>
{
    ready.Add(window.Name);
    if (ready.Count != 3 || !smoke.Begin("first-mouse selectors for three ready WKWebViews")) return;
    try
    {
        if (!Probe.IsMainThread()) throw new InvalidOperationException("The startup check requires the AppKit UI thread.");
        var (configured, baseline) = Probe.Check(Caption("main"));
        if (!configured) throw new InvalidOperationException("The configured WKWebView declined the first click.");
        foreach (var name in new[] { "default", "disabled" })
        {
            var (actual, native) = Probe.Check(Caption(name));
            if (actual != native) throw new InvalidOperationException($"The {name} WKWebView changed native first-click behavior.");
        }
        Console.WriteLine($"First mouse fixture architecture: {RuntimeInformation.RuntimeIdentifier}; " +
            $"opted-in WKWebView superclass accepted this event: {baseline}.");
        smoke.Pass();
    }
    catch (Exception error) { smoke.Fail(error.ToString()); }
};
app.Run();

internal static partial class Probe
{
    private const string ObjectiveC = "/usr/lib/libobjc.A.dylib";

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Point(double X, double Y);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Super(nint Receiver, nint LookupClass);

    internal static bool IsMainThread() => SendBool(Class("NSThread"), Selector("isMainThread")) != 0;

    internal static (bool Actual, bool Baseline) Check(string caption)
    {
        nint window = FindWindow(caption);
        nint webkit = Class("WKWebView");
        nint view = Send(window, "contentView");
        if (webkit == 0 || view == 0 || SendBoolArgument(view, Selector("isKindOfClass:"), webkit) == 0)
            throw new InvalidOperationException($"Fixture window {caption} has no WKWebView content.");
        nint windowNumber = Send(window, "windowNumber");
        if (windowNumber <= 0) throw new InvalidOperationException($"Fixture window {caption} has no native window number.");
        // Build an NSEvent only for this direct selector query. Never post the event.
        nint mouse = CreateMouseEvent(Class("NSEvent"),
            Selector("mouseEventWithType:location:modifierFlags:timestamp:windowNumber:context:eventNumber:clickCount:pressure:"),
            1, new Point(15, 20), 0, 0, windowNumber, 0, 1, 1, 1);
        if (mouse == 0) throw new InvalidOperationException("AppKit could not construct the fixture mouse event.");
        nint firstMouse = Selector("acceptsFirstMouse:");
        var native = new Super(view, webkit);
        return (SendBoolArgument(view, firstMouse, mouse) != 0, SendSuper(ref native, firstMouse, mouse) != 0);
    }

    private static nint FindWindow(string title)
    {
        nint windows = Send(Send(Class("NSApplication"), "sharedApplication"), "windows");
        nint count = Send(windows, "count");
        for (nint index = 0; index < count; index++)
        {
            nint window = SendArgument(windows, Selector("objectAtIndex:"), index);
            if (Marshal.PtrToStringUTF8(Send(Send(window, "title"), "UTF8String")) == title) return window;
        }
        throw new InvalidOperationException($"The AppKit window {title} was not found.");
    }

    private static nint Send(nint target, string selector) => SendPointer(target, Selector(selector));

    [LibraryImport(ObjectiveC, EntryPoint = "objc_getClass", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint Class(string name);
    [LibraryImport(ObjectiveC, EntryPoint = "sel_registerName", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint Selector(string name);
    [LibraryImport(ObjectiveC, EntryPoint = "objc_msgSend")]
    private static partial nint SendPointer(nint target, nint selector);
    [LibraryImport(ObjectiveC, EntryPoint = "objc_msgSend")]
    private static partial nint SendArgument(nint target, nint selector, nint argument);
    [LibraryImport(ObjectiveC, EntryPoint = "objc_msgSend")]
    private static partial byte SendBool(nint target, nint selector);
    [LibraryImport(ObjectiveC, EntryPoint = "objc_msgSend")]
    private static partial byte SendBoolArgument(nint target, nint selector, nint argument);
    [LibraryImport(ObjectiveC, EntryPoint = "objc_msgSendSuper")]
    private static partial byte SendSuper(ref Super target, nint selector, nint argument);
    [LibraryImport(ObjectiveC, EntryPoint = "objc_msgSend")]
    private static partial nint CreateMouseEvent(nint target, nint selector, nuint kind, Point location, nuint flags,
        double timestamp, nint windowNumber, nint context, nint eventNumber, nint clickCount, float pressure);
}
'@
Set-Content "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>First mouse fixture</title>'

dotnet build $project -c Release -m:1 -p:AllowUnsafeBlocks=true -p:UseSharedCompilation=false -p:NuGetAudit=false -v:q
$program = "$probe/bin/Release/net11.0/MacFirstMouseProbe$(if ($IsWindows) { '.exe' })"
if ($BuildOnly) { $program; return }
Invoke-SharpiteSmoke $program @() -TimeoutSeconds 60
