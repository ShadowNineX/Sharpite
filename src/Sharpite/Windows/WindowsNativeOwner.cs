using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Sharpite;

[SupportedOSPlatform("windows10.0.14393")]
internal static partial class WindowsNativeOwner
{
    internal static bool IsValid(nint owner)
    {
        if (owner == 0 || !IsWindow(owner)) return false;
        var thread = GetWindowThreadProcessId(owner, out var process);
        if (thread == 0 || thread != GetCurrentThreadId() || process != (uint)Environment.ProcessId) return false;
        var hwnd = (HWND)owner;
        if (WindowsHost.Find(hwnd) is not null || PInvoke.GetAncestor(hwnd, GET_ANCESTOR_FLAGS.GA_ROOT) != hwnd ||
            !WindowsNativeChild.HasDesktopParent(hwnd))
            return false;
        return (PInvoke.GetWindowLong(hwnd, WINDOW_LONG_PTR_INDEX.GWL_STYLE) & (int)WINDOW_STYLE.WS_CHILD) == 0;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindow(nint window);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint window, out uint process);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();
}
