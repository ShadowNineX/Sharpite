using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Input.KeyboardAndMouse;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Sharpite;

[SupportedOSPlatform("windows10.0.14393")]
internal static class WindowsTransientDismissal
{
    internal static bool InFamily(HWND frame, HWND candidate)
    {
        if (candidate == frame || PInvoke.IsChild(frame, candidate)) return true;
        var root = PInvoke.GetAncestor(candidate, GET_ANCESTOR_FLAGS.GA_ROOT);
        // Bound inspection of the observed owner chain even if a foreign HWND changes mid-walk.
        for (int depth = 0; !root.IsNull && depth < 64; depth++)
        {
            if (root == frame) return true;
            root = PInvoke.GetWindow(root, GET_WINDOW_CMD.GW_OWNER);
        }
        return false;
    }

    internal static bool HasFamilyFocus(HWND frame)
    {
        var info = ThreadInfo();
        return PInvoke.GetGUIThreadInfo(0, ref info) && info.hwndActive == frame &&
            (info.hwndFocus == frame || PInvoke.IsChild(frame, info.hwndFocus));
    }

    internal static bool InMenuOrMove()
    {
        const GUITHREADINFO_FLAGS modal = GUITHREADINFO_FLAGS.GUI_INMOVESIZE | GUITHREADINFO_FLAGS.GUI_INMENUMODE |
            GUITHREADINFO_FLAGS.GUI_POPUPMENUMODE | GUITHREADINFO_FLAGS.GUI_SYSTEMMENUMODE;
        var info = ThreadInfo();
        return !PInvoke.GetGUIThreadInfo(PInvoke.GetCurrentThreadId(), ref info) || (info.flags & modal) != 0;
    }

    internal static bool HasEscapeModifier() =>
        Down(VIRTUAL_KEY.VK_SHIFT) || Down(VIRTUAL_KEY.VK_CONTROL) || Down(VIRTUAL_KEY.VK_MENU) ||
        Down(VIRTUAL_KEY.VK_LWIN) || Down(VIRTUAL_KEY.VK_RWIN);

    private static bool Down(VIRTUAL_KEY virtualKey) => PInvoke.GetKeyState((int)virtualKey) < 0;
    private static GUITHREADINFO ThreadInfo() => new() { cbSize = (uint)Unsafe.SizeOf<GUITHREADINFO>() };
}
