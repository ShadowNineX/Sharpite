using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Sharpite;

[SupportedOSPlatform("windows10.0.14393")]
internal static partial class WindowsNativeChild
{
    internal static bool IsValid(nint parent)
    {
        if (parent == 0 || !IsWindow(parent)) return false;
        uint thread = GetWindowThreadProcessId(parent, out uint process);
        if (thread == 0 || thread != GetCurrentThreadId() || process != (uint)Environment.ProcessId) return false;
        var hwnd = (HWND)parent;
        var root = PInvoke.GetAncestor(hwnd, GET_ANCESTOR_FLAGS.GA_ROOT);
        // Message-only windows have a message-only root whose parent is not the desktop.
        // Checking the root also excludes descendants of a message-only window.
        return HasDesktopParent(root) &&
            WindowsHost.Find(hwnd) is null && WindowsHost.Find(root) is null;
    }

    internal static bool HasDesktopParent(HWND root) => !root.IsNull &&
        PInvoke.GetAncestor(root, GET_ANCESTOR_FLAGS.GA_PARENT) == (HWND)GetDesktopWindow();

    [LibraryImport("user32.dll")]
    private static partial nint GetDesktopWindow();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindow(nint window);
    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint window, out uint process);
    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();
}
