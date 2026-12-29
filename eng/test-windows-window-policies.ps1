#Requires -Version 7.3
param(
    [switch] $BuildOnly,
    [switch] $Chromium,
    [switch] $CaptureAffinityOnly,
    [ValidateSet('win-x64', 'win-x86', 'win-arm64')] [string] $RuntimeIdentifier,
    [string] $ArtifactsPath,
    [string] $NativeDirectory
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows -or (!$BuildOnly -and !$CaptureAffinityOnly -and
    ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted'))) {
    throw 'Run the full probe on a disposable GitHub-hosted Windows desktop. On other Windows desktops use -BuildOnly or -CaptureAffinityOnly.'
}

. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$name = if ($CaptureAffinityOnly) { 'window-capture-affinity' } else { 'window-policies' }
$probe = Join-Path $root "artifacts/$name-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = "$probe/WindowPoliciesProbe.csproj"
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
Set-Content "$probe/Program.cs" @'
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

const string architectureOption = "--architecture=";
string? architecture = args.FirstOrDefault(value => value.StartsWith(architectureOption, StringComparison.Ordinal));
bool captureOnly = args.Contains("--capture-affinity-only");
if (architecture is not null &&
    !architecture[architectureOption.Length..].Equals(RuntimeInformation.ProcessArchitecture.ToString(), StringComparison.OrdinalIgnoreCase))
    throw new PlatformNotSupportedException($"Expected {architecture}, got {RuntimeInformation.ProcessArchitecture}.");

using var app = SharpiteApp.CreateBuilder(args)
    .Identity("org.sharpite.probe.window-policies." + Guid.NewGuid().ToString("N"), "Windows window policies probe")
    .UseBackend(args.Contains("--chromium") ? WebViewBackend.Chromium : WebViewBackend.System)
    .MainWindow(window => window.Title(Probe.MainTitle).Size(440, 290).AllowDesktop(DesktopAccess.Window | DesktopAccess.Displays)
        .Navigate(captureOnly ? "/?capture-affinity" : "/")
        .AllowWindowCaptionButtonChanges().AllowWindowEnabledChanges().AllowWindowBottomPlacementChanges()
        .AllowWindowContentProtectionChanges().AllowWindowFullscreenPlacement()
        .AllowTaskbarOverlayIcon("busy", "policy-overlay.ico"))
    .Window("peer", window => window.Title(Probe.PeerTitle).Size(440, 290).Navigate(captureOnly ? "/?capture-peer" : "/?peer")
        .AllowDesktop(DesktopAccess.Window))
    .CaptureFrontendErrors().Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 35, error =>
{
    if (error is null)
    {
        Console.WriteLine(captureOnly
            ? "PASS: fixture-owned windows and scoped capture-affinity grant"
            : "PASS: native caption buttons, input gate, bottom placement, scoped denials and host close");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.App = app;
Probe.Smoke = smoke;
smoke.Begin("Windows window policies");
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.Run();

/// <summary>Reads or sends commands to the two HWNDs owned by this disposable fixture.</summary>
public static partial class Probe
{
    internal static readonly string MainTitle = "Window policies " + Guid.NewGuid().ToString("N");
    internal static readonly string PeerTitle = "Window policies peer " + Guid.NewGuid().ToString("N");
    internal static SharpiteApp App = null!;
    internal static SmokeTest Smoke = null!;
    private static readonly TaskCompletionSource peerPassed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Reads min, max, close, input, topmost and resize state directly from Windows.</summary>
    [JsFunction]
    public static Task<bool[]> ReadNative(bool peer) => OnUi(() =>
    {
        nint window = WindowHandle(peer);
        nint menu = GetSystemMenu(window, 0);
        uint close = menu == 0 ? uint.MaxValue : GetMenuState(menu, 0xf060, 0);
        if (close == uint.MaxValue) throw new InvalidOperationException("The native Close system-menu entry was unavailable.");
        int style = GetWindowLongW(window, -16);
        return new bool[] {
            (style & 0x20000) != 0, (style & 0x10000) != 0, (close & 3) == 0,
            IsWindowEnabled(window) != 0, (GetWindowLongW(window, -20) & 8) != 0, (style & 0x40000) != 0
        };
    });

    /// <summary>Checks that an ordinary Close system command is blocked on the fixture window.</summary>
    [JsFunction]
    public static Task<bool> SystemCloseBlocked() => OnUi(() =>
    {
        nint window = WindowHandle(false);
        SendMessageW(window, 0x0112, 0xf060, 0);
        return IsWindow(window) != 0 && App.TryGetWindow("main", out _);
    });

    /// <summary>Requests a local raise and checks the relative ordering of two test-owned windows.</summary>
    [JsFunction]
    public static Task<bool> IsBelowPeerAfterRaise() => OnUi(() =>
    {
        nint main = WindowHandle(false), peer = WindowHandle(true);
        // HWND_TOP with NOMOVE | NOSIZE | NOACTIVATE. Only reorder the fixture's main window.
        if (SetWindowPos(main, 0, 0, 0, 0, 0, 0x0013) == 0) return false;
        nint window = GetWindow(peer, 2);
        for (int step = 0; step < 4096 && window != 0 && window != peer; step++)
        {
            if (window == main) return true;
            window = GetWindow(window, 2);
        }
        return false;
    });

    /// <summary>Records the no-grant peer's positive and negative checks.</summary>
    [JsFunction] public static void PeerVerified() => peerPassed.TrySetResult();

    /// <summary>Waits for the peer assertions before changing the main window.</summary>
    [JsFunction] public static Task WaitForPeer() => peerPassed.Task.WaitAsync(TimeSpan.FromSeconds(15));

    /// <summary>Returns the reason to skip capture affinity, or null when DWM reports composition.</summary>
    [JsFunction] public static string? CaptureCompositionUnavailable()
    {
        int status = DwmIsCompositionEnabled(out int enabled);
        if (status != 0) return $"DwmIsCompositionEnabled returned HRESULT 0x{status:x8}.";
        return enabled == 0 ? "DWM reported that desktop composition is disabled." : null;
    }

    /// <summary>Reads the fixture HWND's raw display affinity and checks the public readback.</summary>
    [JsFunction] public static Task<string?> CheckCaptureAffinity(bool enabled, bool? reported, bool peer) => OnUi<string?>(() =>
    {
        if (GetWindowDisplayAffinity(WindowHandle(peer), out uint affinity) == 0)
        {
            int error = Marshal.GetLastPInvokeError();
            if (reported is not null)
                throw new InvalidOperationException("Sharpite returned a capture state when the native readback failed.");
            return $"GetWindowDisplayAffinity failed with Win32 error {error} (capture protection {enabled}).";
        }

        const uint noAffinity = 0, monitorOnly = 1, excludeFromCapture = 0x11;
        // Windows releases before version 2004 interpret the newer value as monitor-only.
        bool expected = enabled
            ? affinity == excludeFromCapture || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) && affinity == monitorOnly
            : affinity == noAffinity;
        if (!expected || (!peer && reported != enabled))
            throw new InvalidOperationException($"Unexpected display affinity 0x{affinity:x}, public state {reported}, enabled {enabled}.");
        Console.WriteLine($"Native capture affinity {(peer ? "peer" : "main")}: 0x{affinity:x2}");
        return null;
    });

    /// <summary>Distinguishes display affinity readback from a skipped check in CI logs.</summary>
    [JsFunction] public static void ReportCaptureAffinity(string? skipped) => Console.WriteLine(skipped is null
        ? $"PASS: Windows capture affinity and exact native HWND readback ({RuntimeInformation.ProcessArchitecture})"
        : $"SKIP: Windows capture affinity readback ({RuntimeInformation.ProcessArchitecture}). {skipped}");

    /// <summary>Verifies that host close works even while the native Close command is disabled.</summary>
    [JsFunction]
    public static void Finish() => App.Dispatch(() =>
    {
        var window = App.MainWindow;
        window.Closed += () =>
        {
            if (App.TryGetWindow("main", out _) || !App.TryGetWindow("peer", out _))
                Smoke.Fail("Host Close did not retire only the main window.");
            else Smoke.Pass();
        };
        window.Close();
    });

    /// <summary>Fails the fixture with the frontend's diagnostic.</summary>
    [JsFunction] public static void Failed(string message) => Smoke.Fail(message);

    private static nint WindowHandle(bool peer)
    {
        nint result = FindWindowW("SharpiteWindow", peer ? PeerTitle : MainTitle);
        if (result == 0 || GetWindowThreadProcessId(result, out uint process) == 0 || process != (uint)Environment.ProcessId)
            throw new InvalidOperationException("The expected fixture-owned HWND was not found.");
        return result;
    }

    private static Task<T> OnUi<T>(Func<T> read)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        App.Dispatch(() =>
        {
            try { result.SetResult(read()); }
            catch (Exception error) { result.SetException(error); }
        });
        return result.Task;
    }

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindowW(string className, string title);
    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint window, out uint process);
    [LibraryImport("user32.dll")]
    private static partial int GetWindowLongW(nint window, int index);
    [LibraryImport("user32.dll")]
    private static partial nint GetSystemMenu(nint window, int revert);
    [LibraryImport("user32.dll")]
    private static partial uint GetMenuState(nint menu, uint id, uint flags);
    [LibraryImport("user32.dll")]
    private static partial int IsWindowEnabled(nint window);
    [LibraryImport("user32.dll")]
    private static partial int IsWindow(nint window);
    [LibraryImport("user32.dll")]
    private static partial nint SendMessageW(nint window, uint message, nuint wParam, nint lParam);
    [LibraryImport("user32.dll")]
    private static partial nint GetWindow(nint window, uint command);
    [LibraryImport("user32.dll")]
    private static partial int SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial int GetWindowDisplayAffinity(nint window, out uint affinity);
    [LibraryImport("dwmapi.dll")]
    private static partial int DwmIsCompositionEnabled(out int enabled);
}
'@
Set-Content "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>Windows window policies probe</title><script type="module" src="./check.js"></script>'
Set-Content "$probe/frontend/check.js" @'
import {captureCompositionUnavailable, checkCaptureAffinity, desktop, failed, finish, isBelowPeerAfterRaise,
  peerVerified, readNative, reportCaptureAffinity, systemCloseBlocked, waitForPeer}
  from './sharpite/bindings.js';
const w = desktop.window;
function verify(condition, message) { if (!condition) throw new Error(message); }
async function checkNative(expected, peer = false) {
  const values = await readNative(peer);
  verify(values.length === expected.length && values.every((actual, index) => actual === expected[index]),
    'unexpected native window state ' + values.join(',') + ', wanted ' + expected.join(','));
}
async function deny(command) {
  try { await command(); } catch (error) {
    if (error.message === 'forbidden') return;
    throw error;
  }
  throw new Error('an ungranted window policy call succeeded');
}
async function checkCapture(required) {
  let skip = await captureCompositionUnavailable();
  if (skip === null && required) {
    skip = await checkCaptureAffinity(false, await w.getContentProtected(), false);
    verify(skip === null, skip);
  }
  if (skip === null) {
    verify(await w.setContentProtected(true), 'capture protection was rejected');
    try {
      skip = await checkCaptureAffinity(true, await w.getContentProtected(), false);
      if (required) {
        verify(skip === null, skip);
        const peer = await checkCaptureAffinity(false, null, true);
        verify(peer === null, peer);
      }
    } finally {
      verify(await w.setContentProtected(false), 'capture protection was not cleared');
    }
    const restored = await checkCaptureAffinity(false, await w.getContentProtected(), false);
    skip ??= restored;
  }
  if (required) verify(skip === null, skip);
  await reportCaptureAffinity(skip);
}
try {
  if (location.search === '?capture-peer') {
    await deny(() => w.getContentProtected());
    await deny(() => w.setContentProtected(true));
    await peerVerified();
  } else if (location.search === '?capture-affinity') {
    await waitForPeer();
    await checkCapture(true);
    await finish();
  } else if (location.search === '?peer') {
    for (const get of [w.getMinimizable, w.getMaximizable, w.getClosable, w.getInputEnabled, w.getAlwaysOnBottom, w.getContentProtected]) {
      await deny(() => get());
    }
    for (const set of [w.setMinimizable, w.setMaximizable, w.setClosable, w.setInputEnabled, w.setAlwaysOnBottom, w.setContentProtected]) {
      await deny(() => set(false));
    }
    await deny(() => w.setFullscreenOnMonitor(0, 0));
    await deny(() => desktop.taskbar.setOverlayIcon(null));
    await checkNative([true, true, true, true, false, true], true);
    await peerVerified();
  } else {
    await waitForPeer();
    await checkNative([true, true, true, true, false, true]);
    for (const [get, set] of [[w.getMinimizable, w.setMinimizable], [w.getMaximizable, w.setMaximizable],
                              [w.getClosable, w.setClosable], [w.getInputEnabled, w.setInputEnabled]]) {
      verify(await get() === true, 'unexpected default policy');
      verify(await set(false) === true && await get() === false, 'native policy did not accept disable');
    }
    await checkNative([false, false, false, false, false, true]);
    verify(await systemCloseBlocked(), 'native system close did not respect the disabled menu item');

    verify(await w.setInputEnabled(true) && await w.getInputEnabled() === true, 'input was not restored');
    const normal = await w.getState();
    const display = (await desktop.screen.getDisplays()).find(item => item.isCurrent);
    verify(display, 'current display was unavailable');
    const {x, y, width, height} = display.bounds;
    verify(await w.setFullscreenOnMonitor(-2147483648, -2147483648) === false, 'off-screen fullscreen point was accepted');
    verify(await w.setFullscreenOnMonitor(x + Math.floor(width / 2), y + Math.floor(height / 2)), 'monitor fullscreen was rejected');
    const full = await w.getState();
    verify(full.isFullscreen && full.x === x && full.y === y, 'fullscreen window did not move to the requested display');
    await w.setResizable(false);
    await w.setResizable(true);
    await w.setFullscreen(false);
    const restored = await w.getState();
    verify(!restored.isFullscreen && restored.x === normal.x && restored.y === normal.y &&
      restored.width === normal.width && restored.height === normal.height, 'fullscreen exit did not restore the window bounds');
    await checkNative([false, false, false, true, false, true]);

    for (const [get, set] of [[w.getMinimizable, w.setMinimizable], [w.getMaximizable, w.setMaximizable],
                              [w.getClosable, w.setClosable]]) {
      verify(await set(true) === true && await get() === true, 'caption policy did not restore');
    }
    await checkNative([true, true, true, true, false, true]);

    verify(await w.getAlwaysOnBottom() === false && await w.setAlwaysOnBottom(true) &&
      await w.getAlwaysOnBottom() === true, 'bottom policy was not applied');
    verify(await isBelowPeerAfterRaise(), 'the bottom window escaped its native z-order');
    await w.setAlwaysOnTop(true);
    verify(await w.getAlwaysOnBottom() === false && await w.setAlwaysOnBottom(false), 'topmost did not supersede bottom');
    await checkNative([true, true, true, true, true, true]);
    await w.setAlwaysOnTop(false);

    await checkCapture(false);

    verify(!await desktop.taskbar.setOverlayIcon('unregistered.ico'), 'an unregistered overlay was accepted');
    verify(await desktop.taskbar.setOverlayIcon('busy'), 'the Windows shell rejected the overlay icon');
    verify(await desktop.taskbar.setOverlayIcon(null), 'the Windows shell rejected clearing the overlay');

    verify(await w.setClosable(false), 'could not disable native close again');
    await finish();
  }
} catch (error) { await failed(String(error)); }
'@

$options = @(if ($Chromium) { '-p:SharpiteBundleChromium=true' })
$flags = @(if ($Chromium) { '--chromium' })
if ($CaptureAffinityOnly) { $flags += '--capture-affinity-only' }
if ($ArtifactsPath) {
    $ArtifactsPath = [IO.Path]::GetFullPath($ArtifactsPath)
    $options += @('--artifacts-path', $ArtifactsPath,
        "-p:_SpGenerator=$ArtifactsPath/bin/Sharpite.Generator/release/Sharpite.Generator.dll",
        "-p:_SpRunner=$ArtifactsPath/bin/Sharpite.Cli/release/Sharpite.Cli.dll")
}
if ($NativeDirectory) { $options += "-p:_SpNative=$([IO.Path]::GetFullPath($NativeDirectory))" }
if ($RuntimeIdentifier) {
    $output = "$probe/published"
    dotnet publish $project -c Release -r $RuntimeIdentifier --self-contained true -o $output -m:1 -p:AllowUnsafeBlocks=true -p:UseSharedCompilation=false -v:q @options
    $flags += "--architecture=$($RuntimeIdentifier.Substring(4))"
} else {
    $output = if ($ArtifactsPath) { "$ArtifactsPath/bin/WindowPoliciesProbe/release" } else { "$probe/bin/Release/net11.0" }
    dotnet build $project -c Release -m:1 -p:AllowUnsafeBlocks=true -p:UseSharedCompilation=false -v:q @options
}
$program = "$output/WindowPoliciesProbe.exe"
Copy-Item -LiteralPath "$root/src/Sharpite.Build/sharpite.ico" -Destination "$output/policy-overlay.ico"
if ($BuildOnly) { $program; return }
$environment = @{}
if ($CaptureAffinityOnly -and !$Chromium) { $environment['WEBVIEW2_USER_DATA_FOLDER'] = "$probe/browser-profile" }
Invoke-SharpiteSmoke $program $flags -TimeoutSeconds 75 -Environment $environment
