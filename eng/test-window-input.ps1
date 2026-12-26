#Requires -Version 7.3
param([switch] $Chromium)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root "artifacts/overlay-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" "$probe/OverlayProbe.csproj"
Set-Content "$probe/Program.cs" @'
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

using var app = SharpiteApp.CreateBuilder(args)
    .Identity("org.sharpite.probe.overlay." + Guid.NewGuid().ToString("N"), "Input probe")
    .UseBackend(args.Contains("--chromium") ? WebViewBackend.Chromium : WebViewBackend.System)
    .MainWindow(w => w.Title(InputProbe.Base).Position(60, 60).Size(530, 420)
        .AlwaysOnTop(OperatingSystem.IsWindows()).AllowDesktop(DesktopAccess.Window))
    .Window("overlay", w => w.OwnedBy("main").Title(InputProbe.Overlay).Position(185, 185).AlwaysOnTop(OperatingSystem.IsWindows())
        .Size(240, 150).Borderless().Navigate("/?overlay").AllowWindowInputChanges())
    .CaptureFrontendErrors().Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 30, error =>
{
    if (error is null) { Console.WriteLine("PASS: focus eligibility, pointer settings, restoration and scoped denial"); Environment.ExitCode = 0; }
    else Console.Error.WriteLine(error);
    app.Quit();
});
InputProbe.Smoke = smoke;
smoke.Begin("input options");
app.Error += error => smoke.Fail(error.Source + " " + error.Message);
app.Run();

/// <summary>Observes the test windows without synthesizing input.</summary>
public static class InputProbe
{
    internal static readonly string Base = "Base " + Guid.NewGuid().ToString("N");
    internal static readonly string Overlay = "Overlay " + Guid.NewGuid().ToString("N");
    internal static SmokeTest Smoke = null!;
    private static int reports;
    private static int relocations;
    private static string? lastDiagnostic;

    /// <summary>Checks the top-level hit target in the windows' shared area.</summary>
    /// <param name="through">Expect the underlying window.</param>
    /// <returns>Whether the expected window is under the point.</returns>
    [JsFunction] public static bool Matches(bool through)
    {
        if (!OperatingSystem.IsWindows()) return true;
        var overlay = FindWindowW("SharpiteWindow", Overlay);
        var owner = FindWindowW("SharpiteWindow", Base);
        if (overlay == 0 || owner == 0 || !GetWindowRect(overlay, out var r) || !GetWindowRect(owner, out var b))
            return Check(false, $"Window lookup failed, overlay={overlay}, owner={owner}");
        const int flags = 0x08000000 | 0x80000 | 0x20; // NOACTIVATE | LAYERED | TRANSPARENT
        int style = GetWindowLongW(overlay, -20);
        if ((style & flags) != (through ? flags : 0) || GetWindow(overlay, 4) != owner)
            return Check(false, $"Unexpected overlay style 0x{style:X8} or owner, through={through}");
        if (through && (!GetLayeredWindowAttributes(overlay, out _, out byte alpha, out uint attributes) ||
            alpha != 255 || attributes != 2)) return Check(false, "Expected opaque LWA_ALPHA on the pass-through window");
        if (!IsWindowVisible(owner) || !IsWindowVisible(overlay)) return Check(false, "Waiting for both native windows");
        // An interactive station may have a disconnected or locked desktop.
        // Never switch desktops. Verify HWND ownership and styles in every case.
        var desktop = GetThreadDesktop(GetCurrentThreadId());
        if (!Environment.UserInteractive || (GetUserObjectInformationW(desktop, 6, out int input, 4, out _) && input == 0))
            return Check(true, $"No input desktop, verified native overlay style 0x{style:X8} and ownership");
        // Use the actual intersection after DPI scaling and window-manager placement.
        int left = Math.Max(r.Left, b.Left), right = Math.Min(r.Right, b.Right);
        int top = Math.Max(r.Top, b.Top), bottom = Math.Min(r.Bottom, b.Bottom);
        if (left >= right || top >= bottom) return Check(false, $"Empty intersection {left},{top}..{right},{bottom}");
        // The taskbar or a runner's status window can cover the center.
        // A hit on the wrong test window always fails this sample.
        nint hit = 0, obstruction = 0;
        foreach (var (x, y) in new[] { (2, 2), (1, 1), (3, 1), (1, 3), (3, 3) })
        {
            var point = new Point(left + (right - left) * x / 4, top + (bottom - top) * y / 4);
            hit = GetAncestor(WindowFromPoint(point), 2);
            if (hit == overlay || hit == owner)
                return Check(hit == (through ? owner : overlay),
                    $"Hit={hit}, overlay={overlay}, owner={owner}, point={point}, style=0x{style:X8}, through={through}");
            obstruction = obstruction == 0 || obstruction == hit ? hit : -1;
        }
        var name = new System.Text.StringBuilder(128);
        GetClassNameW(hit, name, name.Capacity);
        // A system flyout can cover every sampled point. Move only our two
        // test windows to another corner without focusing or dismissing it.
        if (relocations < 4)
        {
            int step = relocations++;
            int x = (step & 1) == 0 ? Math.Max(0, GetSystemMetrics(0) - (b.Right - b.Left) - 16) : 16;
            int y = step < 2 ? 16 : Math.Max(0, GetSystemMetrics(1) - (b.Bottom - b.Top) - 48);
            int dx = (b.Right - b.Left - (r.Right - r.Left)) / 2;
            int dy = (b.Bottom - b.Top - (r.Bottom - r.Top)) / 2;
            const uint flagsNoResizeOrActivate = 0x0001 | 0x0010 | 0x0200;
            SetWindowPos(owner, -1, x, y, 0, 0, flagsNoResizeOrActivate);
            SetWindowPos(overlay, -1, x + dx, y + dy, 0, 0, flagsNoResizeOrActivate);
        }
        else if (obstruction == hit && name.ToString() == "Windows.UI.Core.CoreWindow" &&
            GetWindowRect(hit, out var cover) && cover.Left <= 0 && cover.Top <= 0 &&
            cover.Right >= GetSystemMetrics(0) && cover.Bottom >= GetSystemMetrics(1))
        {
            // A locked runner can still report an interactive input desktop.
            // Check the actual Z order below the full-screen OS surface. Never
            // send input, dismiss the surface or report a successful hit test.
            var current = hit;
            bool aboveOwner = false;
            for (int i = 0; i < 1024 && (current = GetWindow(current, 2)) != 0; i++)
            {
                if (current == overlay) aboveOwner = true;
                if (current == owner)
                    return Check(aboveOwner, $"Hit test unavailable under full-screen CoreWindow. Overlay above owner={aboveOwner}, style=0x{style:X8}");
            }
        }
        return Check(false, $"Occluded by {hit} ({name}), desktop={GetDesktopWindow()}, overlay={overlay}, owner={owner}, through={through}");
    }
    private static bool Check(bool result, string message)
    {
        if (Interlocked.Exchange(ref lastDiagnostic, message) != message) Console.WriteLine(message);
        return result;
    }
    /// <summary>Reports a test result.</summary>
    /// <param name="failure">Diagnostic on failure.</param>
    [JsFunction] public static void Finish(string? failure)
    {
        if (failure is not null) Smoke.Fail(failure);
        else if (Interlocked.Increment(ref reports) == 2) Smoke.Pass();
    }
    [StructLayout(LayoutKind.Sequential)] private readonly record struct Point(int X, int Y);
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint FindWindowW(string cls, string name);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool GetLayeredWindowAttributes(nint hwnd, out uint key, out byte alpha, out uint flags);
    [DllImport("user32.dll")] private static extern int GetWindowLongW(nint hwnd, int index);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd, int command);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point pt);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd, uint flag);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern nint GetThreadDesktop(uint thread);
    [DllImport("user32.dll")] private static extern nint GetDesktopWindow();
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool GetUserObjectInformationW(nint desktop, int index, out int input, int size, out int needed);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetClassNameW(nint hwnd, System.Text.StringBuilder name, int capacity);
}
'@
Set-Content "$probe/frontend/index.html" @'
<!doctype html><meta charset="utf-8"><style>body { background: #388B78 }</style>
<script type="module">
import { desktop, matches, finish } from './sharpite/bindings.js';
const win = desktop.window;
async function reach(through, phase) {
  for (let attempt = 0; attempt < 80; attempt++) {
    if (await matches(through)) return;
    await new Promise(resolve => setTimeout(resolve, 50));
  }
  throw Error('Wrong native pointer target during ' + phase + ', pass-through=' + through);
}
try {
  if (location.search === '?overlay') {
    await reach(false, 'initial display');
    await win.setFocusable(false);
    await win.setIgnoreCursorEvents(true);
    await reach(true, 'click through');
    await win.setIgnoreCursorEvents(false);
    await win.setFocusable(true);
    await reach(false, 'restoration');
  } else {
    for (const call of [win.setFocusable, win.setIgnoreCursorEvents]) {
      const result = await call(false).then(() => 'allowed', error => error.message);
      if (result !== 'forbidden') throw Error('Expected denied input control, got ' + result);
    }
  }
  await finish(null);
} catch (error) { await finish(String(error)); }
</script>
'@
$options = @(if ($Chromium) { '-p:SharpiteBundleChromium=true' })
dotnet build "$probe/OverlayProbe.csproj" -c Release -p:UseSharedCompilation=false -v:q @options
$exe = "$probe/bin/Release/net11.0/OverlayProbe$(if ($IsWindows) { '.exe' })"
$arguments = @(if ($Chromium) { '--chromium' })
Invoke-SharpiteSmoke $exe $arguments -TimeoutSeconds 75
