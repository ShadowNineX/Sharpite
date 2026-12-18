# Check the actual Windows apphost. Running the DLL via dotnet.exe would
# inherit the SDK host's manifest and mask missing compatibility declarations.
param([Parameter(Mandatory)][string] $Executable, [switch] $Chromium)
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Snap Layouts requires Windows.' }
if (!('SharpiteSnapProbe' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class SharpiteSnapProbe
{
    [StructLayout(LayoutKind.Sequential)]
    struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string cls, string name);
    [DllImport("user32.dll")]
    static extern bool GetWindowRect(IntPtr window, out Rect bounds);
    [DllImport("user32.dll")]
    static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")]
    static extern IntPtr SendMessageTimeoutW(IntPtr window, uint message, IntPtr wParam,
        IntPtr lParam, uint flags, uint timeout, out IntPtr result);

    public static bool HasWindowIcons(IntPtr window)
    {
        const uint WM_GETICON = 0x7f;
        return SendMessageTimeoutW(window, WM_GETICON, IntPtr.Zero, IntPtr.Zero, 2, 500, out var small)
            != IntPtr.Zero && small != IntPtr.Zero &&
            SendMessageTimeoutW(window, WM_GETICON, (IntPtr)1, IntPtr.Zero, 2, 500, out var large)
            != IntPtr.Zero && large != IntPtr.Zero;
    }

    public static bool HasMaximizeTarget(IntPtr window)
    {
        if (window == IntPtr.Zero) return false;
        var target = FindWindowExW(window, IntPtr.Zero, "SharpiteMaximizeRegion", null);
        if (!IsWindowVisible(target) || !GetWindowRect(target, out var r) ||
            r.Right <= r.Left || r.Bottom <= r.Top) return false;
        int x = (r.Left + r.Right) / 2, y = (r.Top + r.Bottom) / 2;
        const uint WM_NCHITTEST = 0x84;
        const int HTMAXBUTTON = 9;
        var point = (IntPtr)((x & 0xffff) | (y << 16));
        return SendMessageTimeoutW(target, WM_NCHITTEST, IntPtr.Zero, point, 2, 500, out var hit)
            != IntPtr.Zero && hit.ToInt32() == HTMAXBUTTON;
    }
}
'@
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
