using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Sharpite;

[SupportedOSPlatform("windows10.0.14393")]
internal readonly partial record struct WindowsCooperativeOwner(nint Handle, uint ProcessId, uint ThreadId)
{
    internal static bool TryCapture(nint hwnd, int expectedProcessId, out WindowsCooperativeOwner owner)
    {
        owner = default;
        if (hwnd == 0 || expectedProcessId <= 0) return false;
        uint thread = GetWindowThreadProcessId(hwnd, out uint process);
        if (thread == 0 || process != (uint)expectedProcessId) return false;
        var candidate = new WindowsCooperativeOwner(hwnd, process, thread);
        if (!candidate.IsCurrent()) return false;
        owner = candidate;
        return true;
    }

    // Must run on the Sharpite UI thread. Preflight can detect a changed process or
    // thread, but the caller's lifetime signal supplies individual HWND ownership.
    internal bool IsCurrent()
    {
        if (Handle == 0 || !HasExpectedThread()) return false;
        var hwnd = (HWND)Handle;
        if (WindowsHost.Find(hwnd) is not null || PInvoke.GetAncestor(hwnd, GET_ANCESTOR_FLAGS.GA_ROOT) != hwnd ||
            !WindowsNativeChild.HasDesktopParent(hwnd) ||
            (PInvoke.GetWindowLong(hwnd, WINDOW_LONG_PTR_INDEX.GWL_STYLE) & (int)WINDOW_STYLE.WS_CHILD) != 0)
            return false;
        return HasExpectedThread();
    }

    internal bool Matches(HWND frame) => !frame.IsNull && IsCurrent() && GetWindow((nint)frame, 4) == Handle;

    private bool HasExpectedThread() => GetWindowThreadProcessId(Handle, out uint process) == ThreadId &&
        ThreadId != 0 && process == ProcessId;

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint window, out uint process);

    [LibraryImport("user32.dll")]
    private static partial nint GetWindow(nint window, uint command);
}
