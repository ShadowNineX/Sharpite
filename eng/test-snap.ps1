# Check the actual Windows apphost. Running the DLL via dotnet.exe would
# inherit the SDK host's manifest and mask missing compatibility declarations.
[CmdletBinding(DefaultParameterSetName = 'Demo')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Demo')][string] $Executable,
    [Parameter(ParameterSetName = 'Demo')][switch] $Chromium,
    [Parameter(Mandatory, ParameterSetName = 'Policy')][switch] $VerifyPolicy,
    [Parameter(ParameterSetName = 'Policy')][switch] $BuildOnly,
    [Parameter(ParameterSetName = 'Policy')][switch] $WithLocalProfile,
    [Parameter(ParameterSetName = 'Policy')][string] $ArtifactsPath,
    [Parameter(ParameterSetName = 'Policy')][string] $NativeDirectory,
    [Parameter(ParameterSetName = 'Policy')]
    [ValidateSet('win-x64', 'win-x86', 'win-arm64')][string] $RuntimeIdentifier
)
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Snap Layouts requires Windows.' }
$nativeProbe = @'
#nullable enable
using System;
using System.Runtime.InteropServices;

/// <summary>Reads native Snap state from the fixture's own window handles.</summary>
public static class SharpiteSnapProbe
{
    [StructLayout(LayoutKind.Sequential)]
    struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string cls, string? name);
    [DllImport("user32.dll")]
    static extern bool GetWindowRect(IntPtr window, out Rect bounds);
    [DllImport("user32.dll")]
    static extern bool GetClientRect(IntPtr window, out Rect bounds);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("kernel32.dll")]
    static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")]
    static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")]
    static extern IntPtr SendMessageTimeoutW(IntPtr window, uint message, IntPtr wParam,
        IntPtr lParam, uint flags, uint timeout, out IntPtr result);

    /// <summary>Checks both icon sizes on the given window.</summary>
    public static bool HasWindowIcons(IntPtr window)
    {
        const uint WM_GETICON = 0x7f;
        return SendMessageTimeoutW(window, WM_GETICON, IntPtr.Zero, IntPtr.Zero, 2, 500, out var small)
            != IntPtr.Zero && small != IntPtr.Zero &&
            SendMessageTimeoutW(window, WM_GETICON, (IntPtr)1, IntPtr.Zero, 2, 500, out var large)
            != IntPtr.Zero && large != IntPtr.Zero;
    }

    /// <summary>Checks that the registered native target reports the maximize hit code.</summary>
    public static bool HasMaximizeTarget(IntPtr window)
    {
        if (window == IntPtr.Zero) return false;
        var target = MaximizeTarget(window);
        if (!IsWindowVisible(target) || !GetWindowRect(target, out var r) ||
            r.Right <= r.Left || r.Bottom <= r.Top) return false;
        int x = (r.Left + r.Right) / 2, y = (r.Top + r.Bottom) / 2;
        const uint WM_NCHITTEST = 0x84;
        const int HTMAXBUTTON = 9;
        var point = (IntPtr)((x & 0xffff) | (y << 16));
        return SendMessageTimeoutW(target, WM_NCHITTEST, IntPtr.Zero, point, 2, 500, out var hit)
            != IntPtr.Zero && hit.ToInt32() == HTMAXBUTTON;
    }

    /// <summary>Finds the custom maximize child of the given frame.</summary>
    public static IntPtr MaximizeTarget(IntPtr frame) =>
        FindWindowExW(frame, IntPtr.Zero, "SharpiteMaximizeRegion", null);

    /// <summary>Finds a frame belonging to the current process and UI thread.</summary>
    public static IntPtr FindOwnedFrame(string title)
    {
        var frame = FindWindowExW(IntPtr.Zero, IntPtr.Zero, "SharpiteWindow", title);
        return frame != IntPtr.Zero && GetWindowThreadProcessId(frame, out uint process) == GetCurrentThreadId() &&
            process == (uint)Environment.ProcessId ? frame : IntPtr.Zero;
    }

    /// <summary>Checks whether the given frame has the native maximize style.</summary>
    public static bool HasMaximizeStyle(IntPtr frame) => (GetWindowLong(frame, -16) & 0x00010000) != 0;

    /// <summary>Reads the outer and client dimensions of the given frame.</summary>
    public static (int OuterWidth, int OuterHeight, int ClientWidth, int ClientHeight) FrameGeometry(IntPtr frame)
    {
        if (!GetWindowRect(frame, out var outer) || !GetClientRect(frame, out var client))
            throw new InvalidOperationException("The owned frame did not report its geometry.");
        return (outer.Right - outer.Left, outer.Bottom - outer.Top,
            client.Right - client.Left, client.Bottom - client.Top);
    }
}
'@
if ($VerifyPolicy) {
    if (!$BuildOnly -and !$WithLocalProfile -and
        ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted')) {
        throw 'Pass -WithLocalProfile to test only the fixture windows locally, or use a disposable GitHub-hosted desktop.'
    }
    $PSNativeCommandUseErrorActionPreference = $true
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
    . "$PSScriptRoot/smoke.ps1"
    $root = Split-Path $PSScriptRoot -Parent
    $id = [Guid]::NewGuid().ToString('N')
    $artifacts = if ($ArtifactsPath) { [IO.Path]::GetFullPath($ArtifactsPath) } else { Join-Path $root 'artifacts' }
    $probe = Join-Path $artifacts "snap-policy-$id"
    New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
    $project = "$probe/SnapPolicyProbe.csproj"
    $projectXml = Get-Content -LiteralPath "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" -Raw
    Set-Content -LiteralPath $project $projectXml.Replace('../..', [Security.SecurityElement]::Escape($root))
    Set-Content "$probe/SnapNative.cs" $nativeProbe
    Set-Content "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>Snap policy probe</title><button type="button" data-sharpite-window="toggle-maximize">Maximize</button>'
    Set-Content "$probe/Program.cs" ((@'
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

bool hosted = Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
    Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted";
if (!hosted && !args.Contains("--local-profile"))
    throw new PlatformNotSupportedException("The Snap policy fixture requires a hosted desktop or an isolated local profile.");
if (args.FirstOrDefault() != RuntimeInformation.RuntimeIdentifier)
    throw new PlatformNotSupportedException($"Expected {args.FirstOrDefault()} but got {RuntimeInformation.RuntimeIdentifier}.");

const string plainTitle = "Plain Snap PROBE_ID", shadowTitle = "Shadowed Snap PROBE_ID";
using var app = SharpiteApp.CreateBuilder()
    .Identity("org.sharpite.probe.snappolicy.PROBE_ID", "Snap policy probe")
    .UseBackend(WebViewBackend.System)
    .MainWindow(w => w.Title(plainTitle).Borderless().Size(390, 280).UseWindowsWindowShadow(false))
    .Window("shadow", w => w.Title(shadowTitle).Borderless().Size(390, 280).UseWindowsWindowShadow(true))
    .Build();
Environment.ExitCode = 1;
using var stop = new CancellationTokenSource();
using var smoke = new SmokeTest(TimeProvider.System, 35, error =>
{
    if (error is null)
    {
        Console.WriteLine("PASS: owned Windows Snap targets followed effective maximize policy with both borderless shadow settings");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
var plainReady = new TaskCompletionSource<Window>(TaskCreationOptions.RunContinuationsAsynchronously);
var shadowReady = new TaskCompletionSource<Window>(TaskCreationOptions.RunContinuationsAsynchronously);
app.WindowReady += window => (window.Name == "main" ? plainReady : shadowReady).TrySetResult(window);
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
smoke.Begin("two owned borderless windows");
var verify = Verify();
try { app.Run(); }
finally
{
    stop.Cancel();
    verify.GetAwaiter().GetResult();
}

async Task Verify()
{
    try
    {
        await Task.WhenAll(plainReady.Task, shadowReady.Task).WaitAsync(stop.Token);
        await VerifyFrame(await plainReady.Task, plainTitle, shadow: false);
        await VerifyFrame(await shadowReady.Task, shadowTitle, shadow: true);
        smoke.Pass();
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    catch (Exception exception) { smoke.Fail(exception.Message); }
}

async Task VerifyFrame(Window window, string title, bool shadow)
{
    smoke.WaitingFor(Describe("registered maximize rectangle"));
    var started = TimeProvider.System.GetTimestamp();
    IntPtr frame = IntPtr.Zero;
    (int OuterWidth, int OuterHeight, int ClientWidth, int ClientHeight) geometry = default;
    while (frame == IntPtr.Zero)
    {
        frame = await OnUi(() =>
        {
            IntPtr target = SharpiteSnapProbe.FindOwnedFrame(title);
            if (!SharpiteSnapProbe.HasMaximizeTarget(target)) return IntPtr.Zero;
            geometry = SharpiteSnapProbe.FrameGeometry(target);
            return target;
        });
        if (frame != IntPtr.Zero) break;
        if (TimeProvider.System.GetElapsedTime(started) > TimeSpan.FromSeconds(5))
            throw new InvalidOperationException(Describe("timed out waiting for an owned native Snap target"));
        await Task.Delay(50, stop.Token);
    }
    if (shadow != (geometry.ClientWidth < geometry.OuterWidth && geometry.ClientHeight < geometry.OuterHeight))
        throw new InvalidOperationException(Describe("unexpected initial shadow insets"));
    await VerifyPolicy(expected: true);
    await SetResizable(false);
    await VerifyPolicy(expected: false);
    await SetResizable(true);
    await VerifyPolicy(expected: true);
    await SetMaximizable(true);
    await SetResizable(false);
    await VerifyPolicy(expected: true);
    await SetMaximizable(false);
    await VerifyPolicy(expected: false);
    await SetResizable(true);
    await VerifyPolicy(expected: false);
    await SetMaximizable(true);
    await VerifyPolicy(expected: true);

    string Describe(string detail) => $"{title}: {detail}";

    async Task VerifyPolicy(bool expected)
    {
        smoke.WaitingFor(Describe($"effective maximize policy {expected}"));
        if (await window.GetMaximizableAsync() != expected)
            throw new InvalidOperationException(Describe($"maximize policy did not become {expected}"));
        await OnUi(() =>
        {
            if (SharpiteSnapProbe.FindOwnedFrame(title) != frame)
                throw new InvalidOperationException(Describe("the original frame was replaced"));
            if (SharpiteSnapProbe.HasMaximizeStyle(frame) != expected ||
                (SharpiteSnapProbe.MaximizeTarget(frame) != IntPtr.Zero) != expected ||
                SharpiteSnapProbe.HasMaximizeTarget(frame) != expected)
                throw new InvalidOperationException(Describe($"style, native child and hit test do not agree on maximize policy {expected}"));
            if (SharpiteSnapProbe.FrameGeometry(frame) != geometry)
                throw new InvalidOperationException(Describe("changing maximize policy changed the client or outer bounds"));
            return true;
        });
    }

    Task SetResizable(bool enabled) => OnUi(() => { window.SetResizable(enabled); return true; });

    async Task SetMaximizable(bool enabled)
    {
        if (!await window.SetMaximizableAsync(enabled))
            throw new InvalidOperationException(Describe($"could not set explicit maximize preference {enabled}"));
    }
}

Task<T> OnUi<T>(Func<T> callback)
{
    var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
    app.Dispatch(() =>
    {
        try { result.TrySetResult(callback()); }
        catch (Exception exception) { result.TrySetException(exception); }
    });
    return result.Task.WaitAsync(stop.Token);
}
'@).Replace('PROBE_ID', $id))
    $rid = if ($RuntimeIdentifier) { $RuntimeIdentifier } else {
        [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
    }
    $output = "$probe/output"
    if ($RuntimeIdentifier) {
        dotnet publish $project -c Release -r $rid --self-contained true -o $output `
            --artifacts-path "$probe/build" -m:1 -p:UseSharedCompilation=false -v:q
    } else {
        dotnet build $project -c Release -o $output --artifacts-path "$probe/build" -m:1 -p:UseSharedCompilation=false -v:q
    }
    $probeExecutable = "$output/SnapPolicyProbe.exe"
    if ($BuildOnly) { $probeExecutable; return }
    if ($NativeDirectory) {
        Copy-Item -LiteralPath (Join-Path $NativeDirectory 'sharpite_native.dll') -Destination $output
    }
    $profile = Join-Path $probe 'profile'
    New-Item -ItemType Directory -Path $profile | Out-Null
    $flags = @($rid; if ($WithLocalProfile) { '--local-profile' })
    Invoke-SharpiteSmoke $probeExecutable $flags -TimeoutSeconds 65 -Environment @{ WEBVIEW2_USER_DATA_FOLDER = $profile }
    return
}

if (!('SharpiteSnapProbe' -as [type])) {
    Add-Type -TypeDefinition $nativeProbe
}

$start = [Diagnostics.ProcessStartInfo]::new((Resolve-Path -LiteralPath $Executable).Path)
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.RedirectStandardInput = $true
$surface = if ($Chromium) { '--chromium' } else { '--transparent' }
$start.Arguments = "--smoke --no-tray --borderless --test-snap $surface"
$demo = [Diagnostics.Process]::Start($start)
try {
    $elapsed = [Diagnostics.Stopwatch]::StartNew()
    $found = $false
    $icons = $false
    while (!$demo.WaitForExit(20)) {
        if ($elapsed.Elapsed.TotalSeconds -gt 90) {
            throw "Windows demo timed out. Snap target=$found, icons=$icons."
        }
        if (!$found -or !$icons) {
            $demo.Refresh()
            $window = $demo.MainWindowHandle
            if ($window -ne [IntPtr]::Zero -and !$icons) { $icons = [SharpiteSnapProbe]::HasWindowIcons($window) }
            if (!$found) { $found = [SharpiteSnapProbe]::HasMaximizeTarget($window) }
            if ($found -and $icons) { $demo.StandardInput.WriteLine('verified') }
        }
    }
    if ($demo.ExitCode) { throw "Sharpite demo failed with exit code $($demo.ExitCode)." }
    if (!$found) { throw 'The packaged maximize button did not report HTMAXBUTTON. Check the Windows application manifest.' }
    Write-Output 'PASS: standalone Windows demo exposes a visible native Snap target'
    if (!$icons) { throw 'The packaged demo did not set both large and small native window icons.' }
    Write-Output 'PASS: standalone Windows demo exposes both window icon sizes'
} finally {
    if (!$demo.HasExited) { $demo.Kill($true) }
    $demo.Dispose()
}
