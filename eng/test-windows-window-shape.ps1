#Requires -Version 7.3
param([switch] $WithLocalProfile)

$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'The Windows window shape proof requires Windows.' }
if (!$WithLocalProfile -and ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted')) {
    throw 'Pass -WithLocalProfile to test only the fixture windows on this desktop.'
}

# Owned popup windows use a tool-window style and are shown without activation.
# The probe never moves the pointer, sends input or writes desktop settings.
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class SharpiteWindowShapeProof
{
    const uint Popup = 0x80000000, NoActivateTool = 0x08000080, NoActivate = 0x0010;

    public static void Run()
    {
        nint previousDpi = SetThreadDpiAwarenessContext(-4);
        if (previousDpi == 0) throw new InvalidOperationException("Could not use physical window coordinates.");
        nint peer = 0, target = 0, region = 0, arm = 0, actual = 0;
        try
        {
            peer = CreateFrame("shape peer");
            target = CreateFrame("shape target");
            if (!SetWindowPos(peer, -1, 0, 0, 0, 0, NoActivate | 0x0043) ||
                !GetWindowRect(peer, out Rect bounds))
                throw new InvalidOperationException("Could not establish the owned-window overlap.");

            var upper = new Point(bounds.Left + 125, bounds.Top + 35);
            var lower = new Point(bounds.Left + 125, bounds.Top + 105);
            var stem = new Point(bounds.Left + 25, bounds.Top + 105);
            string Hit(nint window) => window == target ? "target" : window == peer ? "peer" : window == 0 ? "none" : "other";
            bool peerAvailable = WindowFromPhysicalPoint(lower) == peer;
            if (!SetWindowPos(target, -1, bounds.Left, bounds.Top, 180, 150, NoActivate | 0x0040))
                throw new InvalidOperationException("Could not show the owned target over the peer.");
            nint upperHit = WindowFromPhysicalPoint(upper), lowerHit = WindowFromPhysicalPoint(lower), stemHit = WindowFromPhysicalPoint(stem);
            bool hitTestAvailable = upperHit == target && lowerHit == target && stemHit == target;
            if (!hitTestAvailable)
                Console.WriteLine($"SKIP: the owned target was unavailable for baseline hit testing ({Hit(upperHit)}/{Hit(lowerHit)}/{Hit(stemHit)}).");

            region = CreateRectRgn(0, 0, 180, 70);
            arm = CreateRectRgn(0, 70, 70, 150);
            actual = CreateRectRgn(0, 0, 0, 0);
            if (region == 0 || arm == 0 || actual == 0 || CombineRgn(region, region, arm, 2) != 3)
                throw new InvalidOperationException("Could not build the L-shaped native region.");
            if (SetWindowRgn(target, region, true) == 0) throw new InvalidOperationException("Could not apply the native region.");
            region = 0; // Windows owns the HRGN after a successful SetWindowRgn.

            CheckRegion(target, actual);
            upperHit = WindowFromPhysicalPoint(upper);
            lowerHit = WindowFromPhysicalPoint(lower);
            stemHit = WindowFromPhysicalPoint(stem);
            if (hitTestAvailable && (upperHit != target || stemHit != target || lowerHit == target || peerAvailable && lowerHit != peer))
                throw new InvalidOperationException($"Hit tests differed from the drawing region ({Hit(upperHit)}/{Hit(lowerHit)}/{Hit(stemHit)}).");

            if (!SetWindowPos(target, 0, 0, 0, 145, 130, NoActivate | 0x0006))
                throw new InvalidOperationException("Could not resize the owned target.");
            CheckRegion(target, actual);
            if (hitTestAvailable && (WindowFromPhysicalPoint(upper) != target || WindowFromPhysicalPoint(lower) == target))
                throw new InvalidOperationException("Resizing changed the fixed native region's hit testing.");

            if (SetWindowRgn(target, 0, true) == 0 || GetWindowRgn(target, actual) != 0 ||
                hitTestAvailable && WindowFromPhysicalPoint(lower) != target)
                throw new InvalidOperationException("Clearing the region did not restore the rectangular target.");
            Console.WriteLine("PASS: native drawing region matched the requested shape, survived resize and cleared");
            if (hitTestAvailable)
                Console.WriteLine(peerAvailable ? "PASS: excluded points routed to the owned peer" :
                    "PASS: excluded points stopped hitting the owned target; the peer baseline was unavailable");
        }
        finally
        {
            if (target != 0) DestroyWindow(target);
            if (peer != 0) DestroyWindow(peer);
            if (region != 0) DeleteObject(region);
            if (arm != 0) DeleteObject(arm);
            if (actual != 0) DeleteObject(actual);
            SetThreadDpiAwarenessContext(previousDpi);
        }
    }

    static void CheckRegion(nint window, nint actual)
    {
        if (GetWindowRgn(window, actual) != 3 || !PtInRegion(actual, 125, 35) ||
            !PtInRegion(actual, 25, 105) || PtInRegion(actual, 125, 105))
            throw new InvalidOperationException("The window's drawing region differs from the requested shape.");
    }

    static nint CreateFrame(string title)
    {
        nint window = CreateWindowEx(NoActivateTool, "BUTTON", title, Popup, 80, 100, 180, 150, 0, 0, 0, 0);
        if (window == 0) throw new InvalidOperationException("Could not create an owned popup.");
        if (GetWindowThreadProcessId(window, out uint pid) == GetCurrentThreadId() && pid == (uint)Environment.ProcessId)
            return window;
        DestroyWindow(window);
        throw new InvalidOperationException("The popup does not belong to this process and thread.");
    }

    [StructLayout(LayoutKind.Sequential)] readonly record struct Point(int X, int Y);
    [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode)]
    static extern nint CreateWindowEx(uint exStyle, string type, string title, uint style, int x, int y, int width, int height,
        nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll")] static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll")] static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] static extern bool GetWindowRect(nint window, out Rect bounds);
    [DllImport("user32.dll")] static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32.dll")] static extern nint WindowFromPhysicalPoint(Point point);
    [DllImport("user32.dll")] static extern int SetWindowRgn(nint window, nint region, bool redraw);
    [DllImport("user32.dll")] static extern int GetWindowRgn(nint window, nint region);
    [DllImport("gdi32.dll")] static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] static extern int CombineRgn(nint destination, nint first, nint second, int mode);
    [DllImport("gdi32.dll")] static extern bool PtInRegion(nint region, int x, int y);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint handle);
}
'@
[SharpiteWindowShapeProof]::Run()
