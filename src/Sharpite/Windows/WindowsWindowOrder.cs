using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Sharpite;

[SupportedOSPlatform("windows10.0.14393")]
internal sealed partial class WindowsFrame
{
    private static readonly HWND BottomWindow = (HWND)(nint)1; // HWND_BOTTOM
    private bool alwaysOnBottom;
    private bool? pendingBottomOrder;

    internal bool IsAlwaysOnBottom => alwaysOnBottom;

    internal bool SetAlwaysOnBottom(bool enabled)
    {
        if (Handle.IsNull || pendingBottomOrder.HasValue) return false;
        if (alwaysOnBottom == enabled) return true;
        return ChangeBottomOrder(enabled, () => ApplyWindowOrder(enabled ? BottomWindow : HWND.HWND_NOTOPMOST));
    }

    internal bool SetTopmost(bool enabled)
    {
        if (Handle.IsNull || pendingBottomOrder.HasValue) return false;
        if (alwaysOnBottom)
        {
            if (!enabled) return true;
            return ChangeBottomOrder(false, () => ApplyWindowOrder(HWND.HWND_TOPMOST));
        }
        return Reorder(Handle, enabled ? HWND.HWND_TOPMOST : HWND.HWND_NOTOPMOST);
    }

    private static bool Reorder(HWND window, HWND after) =>
        PInvoke.SetWindowPos(window, after, 0, 0, 0, 0,
            SET_WINDOW_POS_FLAGS.SWP_NOMOVE | SET_WINDOW_POS_FLAGS.SWP_NOSIZE | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE);

    private bool ApplyWindowOrder(HWND after)
    {
        HWND target = Handle;
        return Reorder(target, after) && WindowsHost.Find(target) == this;
    }

    private bool ChangeBottomOrder(bool bottom, Func<bool> apply)
    {
        // SetWindowPos calls the window procedure synchronously. The hook
        // first sees the pending policy, while query callers see the last success.
        pendingBottomOrder = bottom;
        try
        {
            if (!apply()) return false;
            alwaysOnBottom = bottom;
            return true;
        }
        finally { pendingBottomOrder = null; }
    }

    internal void KeepWindowAtBottom(ref WINDOWPOS position)
    {
        if ((pendingBottomOrder ?? alwaysOnBottom) && (position.flags & SET_WINDOW_POS_FLAGS.SWP_NOZORDER) == 0)
            position.hwndInsertAfter = BottomWindow;
    }
}
