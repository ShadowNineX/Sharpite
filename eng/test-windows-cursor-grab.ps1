#Requires -Version 7.3
param([switch] $BuildOnly, [ValidateSet('win-x64', 'win-x86', 'win-arm64')] [string] $RuntimeIdentifier)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows -or (!$BuildOnly -and ($env:GITHUB_ACTIONS -cne 'true' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted'))) {
    throw 'The live cursor grab probe requires a disposable GitHub-hosted Windows runner.'
}
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root "artifacts/cursor-grab-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = Join-Path $probe 'CursorGrabProbe.csproj'
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
Set-Content "$probe/Program.cs" @'
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
    Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
    throw new PlatformNotSupportedException("The confined pointer fixture requires a disposable hosted Windows machine.");
if (args.Length != 1 || args[0] != RuntimeInformation.RuntimeIdentifier)
    throw new InvalidOperationException($"Unexpected probe architecture {RuntimeInformation.RuntimeIdentifier}.");

using var app = SharpiteApp.CreateBuilder()
    .Identity($"org.sharpite.probe.cursorgrab.{Guid.NewGuid():N}", "Cursor grab probe")
    .UseBackend(WebViewBackend.System)
    .CaptureFrontendErrors()
    .MainWindow(w => w.Title(Probe.Caption).Size(400, 280).Center())
    .Window("peer", w => w.Navigate("/?peer").AllowDesktop(DesktopAccess.Window))
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 40, error =>
{
    if (error is null)
    {
        Console.WriteLine("PASS: native Windows cursor grab confined the pointer to the client rectangle, denied peer requests and released on command and focus loss");
        Environment.ExitCode = 0;
    }
    else if (error.StartsWith("SKIP: ", StringComparison.Ordinal))
    {
        Console.WriteLine(error);
        Environment.ExitCode = 77;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
using var quit = new CancellationTokenSource();
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
smoke.Begin("frontend peer grant check");
var verification = Probe.Run(app, smoke, quit.Token);
try { app.Run(); }
finally
{
    quit.Cancel();
    verification.GetAwaiter().GetResult();
}

/// <summary>Qualifies Windows cursor confinement on fixture-owned windows.</summary>
public static class Probe
{
    internal static readonly string Caption = $"Sharpite cursor grab {Guid.NewGuid():N}";
    private static readonly TaskCompletionSource<string> peerCheck = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Records the frontend request result from the ungranted peer.</summary>
    [JsFunction]
    public static void PeerResult(string result) => peerCheck.TrySetResult(result);

    internal static async Task Run(SharpiteApp app, SmokeTest smoke, CancellationToken token)
    {
        try
        {
            string peer = await peerCheck.Task.WaitAsync(token);
            Check(peer == "forbidden", $"The peer cursor-grab binding returned '{peer}' instead of forbidden.");
            smoke.WaitingFor("the foreground fixture and unrestricted input desktop");
            for (int attempt = 0; attempt < 30; attempt++)
            {
                var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                app.Dispatch(() =>
                {
                    if (token.IsCancellationRequested)
                    {
                        result.TrySetCanceled(token);
                        return;
                    }
                    try { result.TrySetResult(TryVerify(app.MainWindow, app.GetWindow("peer"))); }
                    catch (Exception error) { result.TrySetException(error); }
                });
                if (await result.Task.WaitAsync(TimeSpan.FromSeconds(5), token))
                {
                    smoke.Pass();
                    return;
                }
                await Task.Delay(100, token);
            }
            smoke.Fail("SKIP: no unobscured foreground fixture on an unrestricted Windows input desktop.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { smoke.Fail(error.Message); }
    }

    private static bool TryVerify(Window main, Window peer)
    {
        // Sharpite sets per-monitor DPI awareness on the UI thread. Native
        // coordinate conversion and the managed operations use that same context.
        nint target = FindWindowW("SharpiteWindow", Caption);
        if (target == 0 || !OnInputDesktop() || !IsWindowVisible(target) ||
            GetWindowThreadProcessId(target, out uint pid) != GetCurrentThreadId() || pid != Environment.ProcessId)
            return false;
        if (GetForegroundWindow() != target) SetForegroundWindow(target);
        if (GetForegroundWindow() != target || GetDpiForWindow(target) == 0 ||
            !GetClientRect(target, out var client) || !GetClipCursor(out var baseline) ||
            baseline != VirtualDesktop() || !GetCursorPos(out var original))
            return false;
        Point first = new(client.Left, client.Top), last = new(client.Right, client.Bottom);
        if (!ClientToScreen(target, ref first) || !ClientToScreen(target, ref last)) return false;
        Rect desired = new(Math.Max(baseline.Left, first.X), Math.Max(baseline.Top, first.Y),
            Math.Min(baseline.Right, last.X), Math.Min(baseline.Bottom, last.Y));
        if (desired.Right <= desired.Left || desired.Bottom <= desired.Top || desired == baseline) return false;
        Point inside = new(desired.Left + (desired.Right - desired.Left) / 2,
            desired.Top + (desired.Bottom - desired.Top) / 2);
        var thread = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        if (!GetGUIThreadInfo(0, ref thread) || thread.Active != target ||
            (thread.Focus != target && !IsChild(target, thread.Focus)) || (thread.Flags & 0x1e) != 0 ||
            GetAncestor(WindowFromPoint(inside), 2) != target || GetForegroundWindow() != target ||
            !GetClipCursor(out var current) || current != baseline || (GetAsyncKeyState(0x1b) & 0x8000) != 0)
            return false;

        try
        {
            Check(SetCursorPos(inside.X, inside.Y) && GetCursorPos(out var seeded) && seeded == inside,
                "Could not move the runner pointer to the fixture client area.");
            Check(Grab(main, true) && GetClipCursor(out var acquired) && acquired == desired,
                $"The managed request did not apply the expected native client rectangle {desired}.");
            Check(!Grab(peer, true) && !Grab(peer, false) && GetClipCursor(out var stillHeld) && stillHeld == desired,
                "A peer acquired or released the owner's clip.");
            Check(Grab(main, false) && GetClipCursor(out var released) && released == baseline,
                "The explicit release did not restore the native baseline.");
            Check(Grab(main, true) && GetClipCursor(out var reacquired) && reacquired == desired,
                "The window did not reacquire its cursor clip.");
            main.Hide();
            Check(GetForegroundWindow() != target && GetClipCursor(out var inactive) && inactive == baseline,
                "The clip survived the owner's loss of foreground.");
            return true;
        }
        finally
        {
            bool released = Grab(main, false) && GetClipCursor(out var restoredClip) && restoredClip == baseline;
            bool restored = SetCursorPos(original.X, original.Y) && GetCursorPos(out var position) && position == original;
            Check(released && restored, "Could not restore the original cursor clip and position.");
        }
    }

    private static bool Grab(Window window, bool enabled) => window.SetCursorGrabAsync(enabled).GetAwaiter().GetResult();
    private static bool OnInputDesktop()
    {
        nint current = GetThreadDesktop(GetCurrentThreadId());
        nint input = OpenInputDesktop(0, false, 1); // DESKTOP_READOBJECTS
        if (input == 0) return false;
        try
        {
            var inputName = new System.Text.StringBuilder(256);
            var currentName = new System.Text.StringBuilder(256);
            const int name = 2; // UOI_NAME
            return current != 0 && (current == input ||
                (GetUserObjectInformationW(current, name, currentName, currentName.Capacity * sizeof(char), out _) &&
                 GetUserObjectInformationW(input, name, inputName, inputName.Capacity * sizeof(char), out _) &&
                 string.Equals(currentName.ToString(), inputName.ToString(), StringComparison.OrdinalIgnoreCase)));
        }
        finally { CloseDesktop(input); }
    }

    private static Rect VirtualDesktop()
    {
        int x = GetSystemMetrics(76), y = GetSystemMetrics(77);
        return new(x, y, x + GetSystemMetrics(78), y + GetSystemMetrics(79));
    }

    private static void Check(bool success, string failure)
    {
        if (!success) throw new InvalidOperationException(failure);
    }

    [StructLayout(LayoutKind.Sequential)] private record struct Point(int X, int Y);
    [StructLayout(LayoutKind.Sequential)] private record struct Rect(int Left, int Top, int Right, int Bottom);
    [StructLayout(LayoutKind.Sequential)] private struct GuiThreadInfo
    {
        public int Size, Flags;
        public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public Rect CaretRect;
    }
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern nint GetThreadDesktop(uint thread);
    [DllImport("user32.dll")] private static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetUserObjectInformationW(nint handle, int index, System.Text.StringBuilder name, int bytes, out int needed);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint FindWindowW(string className, string title);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsChild(nint parent, nint child);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint threadId, ref GuiThreadInfo info);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint window, out Rect rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint window, ref Point point);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int metric);
    [DllImport("user32.dll")] private static extern bool GetClipCursor(out Rect clip);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
}
'@
Set-Content "$probe/frontend/index.html" @'
<!doctype html><meta charset="utf-8"><title>Cursor grab probe</title>
<script type="module">
import { desktop, peerResult } from '/sharpite/bindings.js';
if (location.search === '?peer') {
    let result = 'accepted';
    try { await desktop.window.setCursorGrab(true); }
    catch (error) { result = error.message; }
    await peerResult(result);
}
</script>
'@
$rid = if ($RuntimeIdentifier) { $RuntimeIdentifier } else {
    [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
}
if ($RuntimeIdentifier) {
    $output = "$probe/published"
    dotnet publish $project -c Release -r $rid --self-contained true -o $output -m:1 -p:UseSharedCompilation=false -v:q
} else {
    $output = "$probe/bin/Release/net11.0"
    dotnet build $project -c Release -m:1 -p:UseSharedCompilation=false -v:q
}
$exe = "$output/CursorGrabProbe.exe"
if ($BuildOnly) { $exe; return }
try {
    Invoke-SharpiteSmoke $exe @($rid) -TimeoutSeconds 65
} catch {
    if ($_.Exception.Message.EndsWith(' exited with code 77.')) { exit 77 }
    throw
}
