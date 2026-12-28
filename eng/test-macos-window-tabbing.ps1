#Requires -Version 7.3
param([switch] $BuildOnly)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$BuildOnly -and !$IsMacOS) { throw 'The window tabbing fixture requires macOS.' }
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root "artifacts/macos-window-tabbing-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = Join-Path $probe 'MacWindowTabbingProbe.csproj'
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
Set-Content "$probe/Program.cs" @'
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

var groupName = "org.sharpite.probe.tabbing." + Guid.NewGuid().ToString("N");
string Caption(string window) => $"{window} · {groupName}";
WindowOptions Configure(WindowOptions window, string name) =>
    window.Title(Caption(name)).Size(420, 260);

using var app = SharpiteApp.CreateBuilder(args)
    .Identity(groupName, "Native tabbing probe")
    .MainWindow(window => Configure(window, "main").UseMacWindowTabbing(MacWindowTabbingMode.Preferred, groupName))
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 55, error =>
{
    if (error is null)
    {
        Console.WriteLine("PASS: AppKit window tabbing modes, group isolation, tab selection and close");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
var ready = new HashSet<string>();
int stage = 0;
int pollScheduled = 0;

async void CheckSimpleFullscreen()
{
    try
    {
        if (await app.MainWindow.SetSimpleFullscreenAsync(true))
            throw new InvalidOperationException("Simple fullscreen accepted a window in a multi-window tab group.");
        app.Dispatch(() =>
        {
            stage = 1;
            smoke.WaitingFor("the original group to select its main tab");
            app.MainWindow.Focus();
        });
    }
    catch (Exception error) { smoke.Fail(error.Message); }
}

void Inspect()
{
    var main = AppKit.FindWindow(Caption("main"));
    var peer = AppKit.FindWindow(Caption("peer"));
    var group = AppKit.Send(main, "tabGroup");
    switch (stage)
    {
        case 0:
            var excluded = AppKit.FindWindow(Caption("excluded"));
            var isolated = AppKit.FindWindow(Caption("isolated"));
            var standard = AppKit.FindWindow(Caption("standard"));
            if (main == 0 || peer == 0 || excluded == 0 || isolated == 0 || standard == 0) return;
            AppKit.VerifyPolicy(main, MacWindowTabbingMode.Preferred, groupName);
            AppKit.VerifyPolicy(peer, MacWindowTabbingMode.Preferred, groupName);
            AppKit.VerifyPolicy(excluded, MacWindowTabbingMode.Disallowed, groupName);
            AppKit.VerifyPolicy(isolated, MacWindowTabbingMode.Automatic, groupName + ".other");
            AppKit.VerifyPolicy(standard, MacWindowTabbingMode.Automatic, null);
            if (group == 0 || group != AppKit.Send(peer, "tabGroup") || !AppKit.Flag(group, "isTabBarVisible"))
                return;
            if (AppKit.Send(AppKit.Send(group, "windows"), "count") != 2 ||
                group == AppKit.Send(excluded, "tabGroup") || group == AppKit.Send(isolated, "tabGroup") ||
                group == AppKit.Send(standard, "tabGroup"))
                throw new InvalidOperationException("The tab group did not contain exactly the two preferred windows.");
            stage = -1;
            smoke.WaitingFor("simple fullscreen rejection for the native tab group");
            CheckSimpleFullscreen();
            break;
        case 1:
            if (AppKit.Send(group, "selectedWindow") != main) return;
            stage++;
            smoke.WaitingFor("AppKit to select the peer with its next-tab action");
            AppKit.SendAction(main, "selectNextTab:", 0);
            break;
        case 2:
            if (AppKit.Send(group, "selectedWindow") != peer) return;
            stage++;
            smoke.WaitingFor("the peer tab to close without closing the main window");
            app.GetWindow("peer").Close();
            break;
        case 3:
            if (main == 0 || app.TryGetWindow("peer", out _)) return;
            if (AppKit.Send(AppKit.Send(group, "windows"), "count") > 1)
                throw new InvalidOperationException("The closed peer is still in the AppKit tab group.");
            smoke.Pass();
            break;
    }
}

using var timer = new Timer(_ =>
{
    if (Interlocked.Exchange(ref pollScheduled, 1) != 0) return;
    app.Dispatch(() =>
    {
        try { Inspect(); }
        catch (Exception error) { smoke.Fail(error.Message); }
        finally { Volatile.Write(ref pollScheduled, 0); }
    });
});
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.WindowReady += window =>
{
    if (!ready.Add(window.Name)) return;
    switch (window.Name)
    {
        case "main":
            smoke.Begin("two preferred AppKit windows sharing a visible tab bar");
            app.OpenWindow("peer", w => Configure(w, "peer").UseMacWindowTabbing(MacWindowTabbingMode.Preferred, groupName));
            break;
        case "peer":
            app.OpenWindow("excluded", w => Configure(w, "excluded").UseMacWindowTabbing(MacWindowTabbingMode.Disallowed, groupName));
            break;
        case "excluded":
            app.OpenWindow("isolated", w => Configure(w, "isolated").UseMacWindowTabbing(MacWindowTabbingMode.Automatic, groupName + ".other"));
            break;
        case "isolated":
            app.OpenWindow("standard", w => Configure(w, "standard"));
            break;
        case "standard":
            app.MainWindow.Focus();
            timer.Change(TimeSpan.Zero, TimeSpan.FromMilliseconds(100));
            break;
    }
};
app.Run();

internal static partial class AppKit
{
    internal static nint FindWindow(string title)
    {
        var application = Send(Class("NSApplication"), "sharedApplication");
        var windows = Send(application, "windows");
        var count = Send(windows, "count");
        for (nint index = 0; index < count; index++)
        {
            var window = SendPointer(windows, Selector("objectAtIndex:"), index);
            if (Text(Send(window, "title")) == title) return window;
        }
        return 0;
    }

    internal static void VerifyPolicy(nint window, MacWindowTabbingMode mode, string? identifier)
    {
        if (Send(window, "tabbingMode") != (nint)mode ||
            (identifier is not null && Text(Send(window, "tabbingIdentifier")) != identifier))
            throw new InvalidOperationException($"Unexpected tabbing policy on {Text(Send(window, "title"))}.");
    }

    internal static nint Send(nint target, string selector) => Message(target, Selector(selector));
    internal static bool Flag(nint target, string selector) => MessageByte(target, Selector(selector)) != 0;
    internal static void SendAction(nint target, string selector, nint sender) => Action(target, Selector(selector), sender);
    private static string? Text(nint value) => Marshal.PtrToStringUTF8(Send(value, "UTF8String"));

    private const string ObjectiveC = "/usr/lib/libobjc.A.dylib";
    [LibraryImport(ObjectiveC, EntryPoint = "objc_getClass", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint Class(string name);
    [LibraryImport(ObjectiveC, EntryPoint = "sel_registerName", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint Selector(string name);
    [LibraryImport(ObjectiveC, EntryPoint = "objc_msgSend")]
    private static partial nint Message(nint target, nint selector);
    [LibraryImport(ObjectiveC, EntryPoint = "objc_msgSend")]
    private static partial byte MessageByte(nint target, nint selector);
    [LibraryImport(ObjectiveC, EntryPoint = "objc_msgSend")]
    private static partial nint SendPointer(nint target, nint selector, nint argument);
    [LibraryImport(ObjectiveC, EntryPoint = "objc_msgSend")]
    private static partial void Action(nint target, nint selector, nint argument);
}
'@
Set-Content "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>Native tabbing fixture</title>'
dotnet build $project -c Release -m:1 -p:UseSharedCompilation=false -p:AllowUnsafeBlocks=true -v:q
$exe = "$probe/bin/Release/net11.0/MacWindowTabbingProbe$(if ($IsWindows) { '.exe' })"
if ($BuildOnly) { $exe; return }
Invoke-SharpiteSmoke $exe @() -TimeoutSeconds 90
