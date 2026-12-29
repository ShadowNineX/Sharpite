#Requires -Version 7.3
param([switch] $BuildOnly)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$BuildOnly -and !$IsMacOS) { throw 'The title-bar fixture requires macOS.' }
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root "artifacts/macos-title-bar-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = Join-Path $probe 'MacTitleBarProbe.csproj'
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
Set-Content "$probe/Program.cs" @'
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

using var app = SharpiteApp.CreateBuilder(args)
    .Identity("org.sharpite.probe.titlebar." + Guid.NewGuid().ToString("N"), "Native title-bar probe")
    .CaptureFrontendErrors()
    .MainWindow(window => window.Title(Probe.Caption("main")).Size(470, 300).Navigate("/?fixture=main")
        .UseMacTitleBarStyle(MacTitleBarStyle.Hidden).AllowMacTitleBarStyleChanges().AllowWindowDecorations()
        .TitleBarTheme(TitleBarTheme.Dark).AllowDesktop(DesktopAccess.Window | DesktopAccess.Theme)
        .AllowMacWindowThemeRead())
    .Window("peer", window => window.Title(Probe.Caption("peer")).Size(400, 250).Navigate("/?fixture=peer")
        .AllowDesktop(DesktopAccess.Window))
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 55, error =>
{
    if (error is null)
    {
        Console.WriteLine("PASS: AppKit title-bar styles, native buttons, decoration restoration and peer grant isolation");
        Console.WriteLine("PASS: macOS generated and managed window theme readback, inheritance and peer grant isolation");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.App = app;
Probe.Smoke = smoke;
app.Error += error => smoke.Fail($"{error.WindowName ?? "host"} {error.Source}: {error.Message}");
app.WindowReady += window => Probe.ObserveStartup(window.Name, "native ready");
Probe.CheckStartup();
app.Run();

/// <summary>Reads title-bar properties for the fixture's own AppKit windows.</summary>
public static partial class Probe
{
    private static readonly string Suffix = Guid.NewGuid().ToString("N");
    private static readonly (string Window, string Stage)[] RequiredStartup =
        [("main", "native ready"), ("main", "frontend started"), ("peer", "native ready"), ("peer", "frontend started")];
    private static readonly ConcurrentDictionary<(string Window, string Stage), byte> ObservedStartup = new();
    private static readonly TaskCompletionSource Startup = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TaskCompletionSource Peer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal static SharpiteApp App = null!;
    internal static SmokeTest Smoke = null!;
    internal static string Caption(string window) => $"{window} · {Suffix}";

    internal static void ObserveStartup(string window, string stage)
    {
        if (!ObservedStartup.TryAdd((window, stage), 0)) return;
        Console.WriteLine($"Title-bar fixture {window}: {stage}");
        CheckStartup();
    }

    internal static void CheckStartup()
    {
        var pending = RequiredStartup.Where(milestone => !ObservedStartup.ContainsKey(milestone))
            .Select(milestone => $"{milestone.Window}: {milestone.Stage}").ToArray();
        if (pending.Length != 0)
        {
            Smoke.PageLoaded($"title-bar startup ({string.Join(", ", pending)})");
            return;
        }
        if (Smoke.Begin("peer title-bar and appearance permission checks")) Startup.TrySetResult();
    }

    /// <summary>Reports that the named page started its generated bridge calls.</summary>
    [JsFunction]
    public static void FrontendStarted(string name) => ObserveStartup(name, "frontend started");

    /// <summary>Waits for both native windows and their pages before checking AppKit properties.</summary>
    [JsFunction]
    public static Task WaitForStartup(CancellationToken cancellationToken) => Startup.Task.WaitAsync(cancellationToken);

    /// <summary>Reports which feature the main page is exercising.</summary>
    [JsFunction]
    public static void Stage(string name) => Smoke.WaitingFor(name);

    /// <summary>Records the peer's denied style change.</summary>
    [JsFunction]
    public static void PeerDenied() => Peer.TrySetResult();

    /// <summary>Waits for the separate peer document to check its permissions.</summary>
    [JsFunction]
    public static Task WaitForPeer() => Peer.Task.WaitAsync(TimeSpan.FromSeconds(15));

    /// <summary>Reads the main window's appearance through the trusted C# API.</summary>
    [JsFunction]
    public static async Task<string?> ReadManagedTheme() =>
        (await App.MainWindow.GetMacEffectiveThemeAsync())?.ToString().ToLowerInvariant();

    /// <summary>Checks native title visibility, decoration, toolbar, and button properties on the UI thread.</summary>
    [JsFunction]
    public static Task Verify(string name, bool titled, bool fullSize, bool transparent, bool hidden, int toolbarStyle) =>
        CheckWindow(name, window =>
        {
            var style = Send(window, "styleMask");
            var toolbar = Send(window, "toolbar");
            if (((style & 1) != 0) != titled || ((style & (1 << 15)) != 0) != fullSize ||
                Flag(window, "titlebarAppearsTransparent") != transparent ||
                (Send(window, "titleVisibility") == 1) != hidden ||
                (toolbar != 0) != (toolbarStyle >= 0) ||
                (toolbar != 0 && (Send(window, "toolbarStyle") != toolbarStyle || Send(window, "titlebarSeparatorStyle") != 1)))
                throw new InvalidOperationException($"The {name} window's AppKit title-bar properties differ from the expected style.");
            if (titled)
                for (nint index = 0; index < 3; index++)
                {
                    var button = SendPointer(window, Selector("standardWindowButton:"), index);
                    if (button == 0 || Flag(button, "isHiddenOrHasHiddenAncestor") || !Flag(button, "isEnabled"))
                        throw new InvalidOperationException($"The {name} window's native title-bar button {index} is unavailable.");
                }
        });

    /// <summary>Sets independent AppKit toolbar properties to verify the title-bar policy restores them.</summary>
    [JsFunction]
    public static Task SetToolbarChrome(int style, int separator) => CheckWindow("main", window =>
    {
        SetInteger(window, Selector("setToolbarStyle:"), style);
        SetInteger(window, Selector("setTitlebarSeparatorStyle:"), separator);
        if (Send(window, "toolbarStyle") != style || Send(window, "titlebarSeparatorStyle") != separator)
            throw new InvalidOperationException("AppKit did not accept the fixture's toolbar properties.");
    });

    /// <summary>Checks independent toolbar properties after the inset toolbar is removed.</summary>
    [JsFunction]
    public static Task VerifyDetachedToolbarChrome(int style, int separator) => CheckWindow("main", window =>
    {
        if (Send(window, "toolbar") != 0 || Send(window, "toolbarStyle") != style ||
            Send(window, "titlebarSeparatorStyle") != separator)
            throw new InvalidOperationException("Removing the inset toolbar changed separately configured AppKit properties.");
    });

    private static Task CheckWindow(string name, Action<nint> check)
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        App.Dispatch(() =>
        {
            try
            {
                var window = FindWindow(Caption(name));
                if (window == 0) throw new InvalidOperationException($"AppKit could not find the {name} fixture window.");
                check(window);
                result.SetResult();
            }
            catch (Exception error) { result.SetException(error); }
        });
        return result.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>Restores the normal style through the trusted C# window API.</summary>
    [JsFunction]
    public static Task<bool> RestoreVisible() => App.MainWindow.SetMacTitleBarStyleAsync(MacTitleBarStyle.Visible);

    /// <summary>Reports the result of the browser and native checks.</summary>
    [JsFunction]
    public static void Finish(string? error)
    {
        if (error is null) Smoke.Pass();
        else Smoke.Fail(error);
    }

    private static nint FindWindow(string title)
    {
        var windows = Send(Send(Class("NSApplication"), "sharedApplication"), "windows");
        var count = Send(windows, "count");
        for (nint index = 0; index < count; index++)
        {
            var window = SendPointer(windows, Selector("objectAtIndex:"), index);
            if (Marshal.PtrToStringUTF8(Send(Send(window, "title"), "UTF8String")) == title) return window;
        }
        return 0;
    }

    private static nint Send(nint target, string selector) => Message(target, Selector(selector));
    private static bool Flag(nint target, string selector) => MessageByte(target, Selector(selector)) != 0;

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
    private static partial void SetInteger(nint target, nint selector, nint argument);
}
'@
Set-Content "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>Title-bar fixture</title><script type="module" src="/check.js"></script>'
Set-Content "$probe/frontend/check.js" @'
import { desktop, finish, frontendStarted, peerDenied, readManagedTheme, restoreVisible, setToolbarChrome,
    stage, verify, verifyDetachedToolbarChrome, waitForPeer, waitForStartup } from './sharpite/bindings.js';
const name = new URLSearchParams(location.search).get('fixture');
const peer = name === 'peer';
const requireApplied = async (...args) => {
    if (!await desktop.window.setMacTitleBarStyle(...args)) throw new Error('Rejected title-bar style ' + args[0]);
};
const requireTheme = async expected => {
    const nativeTheme = await desktop.window.getMacEffectiveTheme();
    const managedTheme = await readManagedTheme();
    if (nativeTheme !== expected || managedTheme !== expected)
        throw new Error(`Expected ${expected} effective theme, received ${nativeTheme} and ${managedTheme}.`);
};
try {
    if (name !== 'main' && name !== 'peer') throw new Error('Missing fixture window identity.');
    await frontendStarted(name);
    await waitForStartup();
    if (peer) {
        const denied = await desktop.window.setMacTitleBarStyle('hidden').then(() => false, error => String(error).includes('forbidden'));
        if (!denied) throw new Error('The peer unexpectedly changed its title-bar style.');
        const themeDenied = await desktop.window.getMacEffectiveTheme().then(() => false, error => error.message === 'forbidden');
        if (!themeDenied) throw new Error('The peer unexpectedly read its effective window theme.');
        await peerDenied();
    } else {
        await waitForPeer();
        await stage('AppKit title-bar styles and decoration restoration');
        const appTheme = await desktop.theme.get();
        await requireTheme('dark');
        await verify('main', true, true, true, true, -1);
        await requireApplied('transparent', true);
        await verify('main', true, false, true, true, -1);
        await requireApplied('overlay', { extendContent: false });
        await verify('main', true, false, true, false, -1);
        await requireApplied('overlay');
        await verify('main', true, true, true, false, -1);
        await setToolbarChrome(1, 2);
        await requireApplied('hiddenInset');
        await verify('main', true, true, true, true, 0);
        await requireApplied('hiddenInsetUnified');
        await verify('main', true, true, true, true, 3);
        await desktop.window.setDecorations(false);
        await verify('main', false, false, false, false, -1);
        await desktop.window.setDecorations(true);
        await verify('main', true, true, true, true, 3);
        await requireApplied('visible', { hideTitle: true, extendContent: true });
        await verify('main', true, true, false, true, -1);
        await verifyDetachedToolbarChrome(1, 2);
        await requireApplied('hiddenInsetUnified');
        await setToolbarChrome(4, 3);
        if (!await restoreVisible()) throw new Error('The trusted host could not restore the normal title bar.');
        await verify('main', true, false, false, false, -1);
        await verifyDetachedToolbarChrome(4, 3);
        await verify('peer', true, false, false, false, -1);
        await stage('AppKit effective theme overrides and inheritance');
        await desktop.window.setTitleBarTheme('light');
        await requireTheme('light');
        await desktop.window.setTitleBarTheme('dark');
        await requireTheme('dark');
        await desktop.window.setTitleBarTheme('system');
        await requireTheme(appTheme);
        if (await desktop.theme.get() !== appTheme) throw new Error('Window changes unexpectedly affected the app theme.');
        await finish(null);
    }
} catch (error) {
    await finish(String(error?.message ?? error));
}
'@
dotnet build $project -c Release -m:1 -p:UseSharedCompilation=false -p:AllowUnsafeBlocks=true -v:q
$exe = "$probe/bin/Release/net11.0/MacTitleBarProbe$(if ($IsWindows) { '.exe' })"
if ($BuildOnly) { $exe; return }
Invoke-SharpiteSmoke $exe @() -TimeoutSeconds 90
