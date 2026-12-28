#Requires -Version 7.3
param([switch] $BuildOnly, [switch] $ExpectUnavailable, [switch] $WindowsMovement, [string] $RuntimeIdentifier)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
if ($WindowsMovement -and (!$IsWindows -or $ExpectUnavailable -or
    $env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted')) {
    throw '-WindowsMovement requires a disposable GitHub-hosted Windows runner.'
}
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root "artifacts/cursor-position-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = "$probe/CursorPositionProbe.csproj"
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
Set-Content "$probe/Program.cs" @'
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

const string ridArgument = "--expect-rid=";
var expectedRid = args.FirstOrDefault(value => value.StartsWith(ridArgument, StringComparison.Ordinal))?[ridArgument.Length..];
if (expectedRid is not null && RuntimeInformation.RuntimeIdentifier != expectedRid)
    throw new PlatformNotSupportedException($"Expected {expectedRid}, got {RuntimeInformation.RuntimeIdentifier}.");

CursorProbe.ExpectUnavailable = args.Contains("--expect-unavailable");
CursorProbe.WindowsMovement = args.Contains("--windows-movement");
if (CursorProbe.WindowsMovement && (!OperatingSystem.IsWindows() || CursorProbe.ExpectUnavailable ||
    Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
    Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted"))
    throw new PlatformNotSupportedException("Native cursor movement requires a disposable GitHub-hosted Windows runner.");

using var app = SharpiteApp.CreateBuilder(args)
    .Identity("org.sharpite.probe.cursor." + Guid.NewGuid().ToString("N"), "Cursor position probe")
    .UseBackend(WebViewBackend.System)
    .CaptureFrontendErrors()
    .MainWindow(w => w.Title(CursorProbe.Caption).Size(420, 300).Center()
        .AllowWindowCursorPositionChanges())
    .Window("reader", w => w.Navigate("/?reader").AllowDesktop(DesktopAccess.Window).AllowCursorPositionRead())
    .Window("default", w => w.Navigate("/?default").AllowDesktop(DesktopAccess.Window))
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 45, error =>
{
    if (error is null)
    {
        Console.WriteLine(CursorProbe.ExpectUnavailable
            ? "PASS: cursor grants and native Wayland unavailable results"
            : "PASS: cursor reads, separate grants, and rejection outside bounds and while hidden");
        if (CursorProbe.WindowsMovementVerified)
            Console.WriteLine("PASS: native Windows cursor movement and exact pointer restoration");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
CursorProbe.App = app;
CursorProbe.Smoke = smoke;
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
smoke.Begin("cursor grants and native state");
app.Run();

/// <summary>Qualifies cursor policy against fixture-owned windows.</summary>
public static class CursorProbe
{
    internal static readonly string Caption = "Sharpite cursor fixture " + Guid.NewGuid().ToString("N");
    internal static SharpiteApp App = null!;
    internal static SmokeTest Smoke = null!;
    internal static bool ExpectUnavailable, WindowsMovement, WindowsMovementVerified;
    private static readonly TaskCompletionSource reader = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TaskCompletionSource denied = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Specifies the selected native display expectation.</summary>
    [JsFunction]
    public static bool Unavailable() => ExpectUnavailable;

    /// <summary>Records the current peer's permission checks.</summary>
    [JsFunction]
    public static void PeerPassed(string name) => (name == "reader" ? reader : denied).TrySetResult();

    /// <summary>Reports a failed browser-side assertion.</summary>
    [JsFunction]
    public static void Failed(string message) => Smoke.Fail(message);

    /// <summary>Runs managed checks after all frontend permission assertions pass.</summary>
    [JsFunction]
    public static async Task Finish()
    {
        try
        {
            await Task.WhenAll(reader.Task, denied.Task).WaitAsync(TimeSpan.FromSeconds(15));
            var main = App.MainWindow;
            var peer = App.GetWindow("reader");
            var position = await main.GetCursorPositionAsync();
            if (ExpectUnavailable ? position is not null
                : position is not { } point || !double.IsFinite(point.X) || !double.IsFinite(point.Y))
                throw new InvalidOperationException("Unexpected managed cursor read result.");
            if (await main.SetCursorPositionAsync(double.NaN, 0) || await main.SetCursorPositionAsync(0, double.PositiveInfinity))
                throw new InvalidOperationException("Non-finite cursor coordinates were accepted.");
            peer.Hide();
            if ((await peer.GetStateAsync()).IsVisible || await peer.SetCursorPositionAsync(1, 1))
                throw new InvalidOperationException("The hidden window accepted a cursor move.");
            if (WindowsMovement) await VerifyWindowsMovement(main);
            Smoke.Pass();
        }
        catch (Exception error) { Smoke.Fail(error.Message); }
    }

    private static async Task VerifyWindowsMovement(Window main)
    {
        Smoke.WaitingFor("the foreground fixture HWND and native cursor readback");
        App.FocusWindow("main");
        for (int attempt = 0; attempt < 30; attempt++)
        {
            var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            App.Dispatch(() =>
            {
                try { completed.TrySetResult(TryVerifyWindowsMovement(main)); }
                catch (Exception error) { completed.TrySetException(error); }
            });
            if (await completed.Task.WaitAsync(TimeSpan.FromSeconds(5)))
            {
                WindowsMovementVerified = true;
                return;
            }
            await Task.Delay(100);
        }
        Console.WriteLine("SKIP: native Windows cursor movement requires an unobscured foreground fixture on the input desktop");
    }

    private static bool TryVerifyWindowsMovement(Window main)
    {
        // Sharpite configures per-monitor DPI awareness on its UI thread.
        // Keep native coordinates and managed readback in that same context.
        nint hwnd = FindWindowW("SharpiteWindow", Caption);
        if (!TryPrepare(hwnd, out var start, out var target) || !GetCursorPos(out var original))
            return false;

        try
        {
            if (!SetCursorPos(start.X, start.Y) || !GetCursorPos(out var seeded) || seeded != start)
                throw new InvalidOperationException("Could not establish the starting cursor point inside the fixture.");
            // Both managed calls execute inline when invoked on the UI thread.
            if (!main.SetCursorPositionAsync(132, 112).GetAwaiter().GetResult() ||
                !GetCursorPos(out var actual) || actual != target ||
                main.GetCursorPositionAsync().GetAwaiter().GetResult() != new DesktopCursorPosition(target.X, target.Y))
                throw new InvalidOperationException("The managed move did not reach the expected DPI-scaled native point.");
            return true;
        }
        finally
        {
            if (!SetCursorPos(original.X, original.Y) || !GetCursorPos(out var restored) || restored != original)
                throw new InvalidOperationException("Failed to restore the runner's exact original cursor position.");
        }
    }

    private static bool TryPrepare(nint hwnd, out Point start, out Point target)
    {
        start = target = default;
        if (hwnd == 0 || GetForegroundWindow() != hwnd || !IsWindowVisible(hwnd) ||
            GetWindowThreadProcessId(hwnd, out uint pid) == 0 || pid != (uint)Environment.ProcessId)
            return false;
        uint dpi = GetDpiForWindow(hwnd);
        if (dpi == 0) return false;
        double scale = dpi / 96d;
        start = new((int)(76 * scale), (int)(62 * scale));
        target = new((int)(132 * scale), (int)(112 * scale));
        return ClientToScreen(hwnd, ref start) && ClientToScreen(hwnd, ref target) &&
            GetAncestor(WindowFromPoint(start), 2) == hwnd && GetAncestor(WindowFromPoint(target), 2) == hwnd;
    }

    [StructLayout(LayoutKind.Sequential)]
    private record struct Point(int X, int Y);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint FindWindowW(string className, string title);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint window, ref Point point);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
}
'@
Set-Content "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>Cursor position probe</title><script type="module" src="./check.js"></script>'
Set-Content "$probe/frontend/check.js" @'
import { desktop, failed, finish, peerPassed, unavailable } from './sharpite/bindings.js';
const api = desktop.window;
const role = location.search.slice(1);
let stage = 'read';
async function mustDeny(request, label) {
    try { await request(); }
    catch (error) {
        if (error.message === 'forbidden') return;
        throw error;
    }
    throw new Error(label + ' was unexpectedly granted');
}
async function checkRead() {
    stage = 'cursor query';
    const position = await api.getCursorPosition();
    stage = 'fixture expectation';
    if (await unavailable() ? position !== null
        : position === null || !Number.isFinite(position.x) || !Number.isFinite(position.y))
        throw new Error('Unexpected cursor position for ' + (role || 'main'));
}
try {
    if (role === 'reader') await checkRead();
    else await mustDeny(() => api.getCursorPosition(), (role || 'write-only main') + ' read');
    stage = 'move';
    if (role) {
        await mustDeny(() => api.setCursorPosition(1, 1), role + ' move');
        await peerPassed(role);
    } else {
        if (await api.setCursorPosition(-1, 0) || await api.setCursorPosition(1000000, 1000000))
            throw new Error('Out-of-bounds cursor move was accepted');
        if (await unavailable() && await api.setCursorPosition(1, 1))
            throw new Error('Native Wayland unexpectedly accepted a cursor move');
        await finish();
    }
} catch (error) { await failed((role || 'main') + ' ' + stage + ': ' + (error?.message ?? error)); }
'@
if ($RuntimeIdentifier) {
    $output = "$probe/published"
    dotnet publish $project -c Release -r $RuntimeIdentifier --self-contained true -o $output -m:1 -p:UseSharedCompilation=false -v:q
} else {
    $output = "$probe/bin/Release/net11.0"
    dotnet build $project -c Release -m:1 -p:UseSharedCompilation=false -v:q
}
$suffix = if ($RuntimeIdentifier) { if ($RuntimeIdentifier.StartsWith('win-')) { '.exe' } } elseif ($IsWindows) { '.exe' }
$exe = "$output/CursorPositionProbe$suffix"
if ($BuildOnly) { $exe; return }
$arguments = @(
    if ($RuntimeIdentifier) { "--expect-rid=$RuntimeIdentifier" }
    if ($ExpectUnavailable) { '--expect-unavailable' }
    if ($WindowsMovement) { '--windows-movement' }
)
Invoke-SharpiteSmoke $exe $arguments -TimeoutSeconds 75
