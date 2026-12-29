using System.Drawing;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Sharpite;

[SupportedOSPlatform("windows10.0.14393")]
internal static class WindowsCursorAppearance
{
    internal static bool SetIcon(int id, string? name)
    {
        if (WindowsHost.Find(id) is not { IsNativeChild: false } frame || frame.Handle.IsNull ||
            !frame.CursorAppearance.SetIcon(name)) return false;
        RefreshHoveredClient(frame);
        return true;
    }

    internal static bool SetVisible(int id, bool visible)
    {
        if (WindowsHost.Find(id) is not { IsNativeChild: false } frame || frame.Handle.IsNull) return false;
        frame.CursorAppearance.SetVisible(visible);
        RefreshHoveredClient(frame);
        return true;
    }

    internal static LRESULT? HandleSetCursor(WindowsFrame frame, WPARAM wParam, LPARAM lParam)
    {
        uint hit = unchecked((ushort)(nint)lParam);
        if (!frame.CursorAppearance.TryGetOverride(hit, out _)) return null;
        HWND source = (HWND)(nint)(nuint)wParam;
        if (!FindHoveredClient(frame, out var target, out _) || source != target ||
            !frame.CursorAppearance.TryGetOverride(hit, out var cursor)) return null;

        // A null shape hides the pointer at this hit. The next window can select its own
        // cursor normally without a ShowCursor counter or class-wide cursor change.
        PInvoke.SetCursor(cursor);
        return (LRESULT)1;
    }

    private static void RefreshHoveredClient(WindowsFrame frame)
    {
        if (!FindHoveredClient(frame, out var target, out var screen) ||
            !WindowsResizeDrag.TryPackScreenPoint(screen.X, screen.Y, out var point) ||
            !SendClientMessage(target, PInvoke.WM_NCHITTEST, default, point, out var hit) ||
            hit != PInvoke.HTCLIENT ||
            !FindHoveredClient(frame, out var latestTarget, out var latestPoint) ||
            latestTarget != target || latestPoint != screen) return;

        // Ask the original client to choose its cursor. When no override is set this
        // also lets a WebView restore its CSS cursor while the pointer is stationary.
        nint message = (nint)((PInvoke.WM_MOUSEMOVE << 16) | PInvoke.HTCLIENT);
        SendClientMessage(target, PInvoke.WM_SETCURSOR, (WPARAM)(nuint)(nint)target, (LPARAM)message, out _);
    }

    private static bool FindHoveredClient(WindowsFrame frame, out HWND target, out Point screen)
    {
        target = default;
        screen = default;
        HWND parent = frame.Handle;
        if (parent.IsNull || frame.IsNativeChild || !PInvoke.IsWindowVisible(parent) ||
            !PInvoke.IsWindowEnabled(parent) || PInvoke.IsIconic(parent) ||
            (PInvoke.GetWindowLong(parent, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE) & (int)WINDOW_EX_STYLE.WS_EX_TRANSPARENT) != 0 ||
            !PInvoke.GetClientRect(parent, out var client) || !PInvoke.GetCursorPos(out screen))
            return false;

        var local = screen;
        if (!PInvoke.ScreenToClient(parent, ref local) || local.X < client.left || local.X >= client.right ||
            local.Y < client.top || local.Y >= client.bottom) return false;

        var underPointer = PInvoke.WindowFromPoint(screen);
        if (underPointer != parent && (underPointer.IsNull || !PInvoke.IsChild(parent, underPointer))) return false;
        if (!ReferenceEquals(WindowsHost.Find(parent), frame) || frame.Handle != parent ||
            !PInvoke.GetCursorPos(out var latestPoint) || latestPoint != screen) return false;
        target = underPointer;
        return true;
    }

    private static unsafe bool SendClientMessage(HWND target, uint message, WPARAM wParam, LPARAM lParam, out nuint result) // sonda-ignore: cs/unsafe-code -- SendMessageTimeout writes a pointer-sized result during the call.
    {
        nuint value = 0;
        var sent = PInvoke.SendMessageTimeout(target, message, wParam, lParam,
            SEND_MESSAGE_TIMEOUT_FLAGS.SMTO_ABORTIFHUNG | SEND_MESSAGE_TIMEOUT_FLAGS.SMTO_ERRORONEXIT, 50, &value);
        result = value;
        return (nint)sent != 0;
    }

    internal static unsafe HCURSOR LoadSystemCursor(string name) // sonda-ignore: cs/unsafe-code -- Only predefined Win32 resource ordinals are passed to LoadCursor.
    {
        int id = SystemCursorId(name);
        return id != 0 ? PInvoke.LoadCursor(default(HINSTANCE), new PCWSTR((char*)id)) : default;
    }

    // Shared Win32 IDC_* resource identifiers, with Tao's documented resize and move aliases.
    internal static int SystemCursorId(string name) => name switch
    {
        "default" or "arrow" => 32512,
        "text" or "vertical-text" => 32513,
        "wait" => 32514,
        "crosshair" => 32515,
        "nw-resize" or "se-resize" or "nwse-resize" => 32642,
        "ne-resize" or "sw-resize" or "nesw-resize" => 32643,
        "e-resize" or "w-resize" or "ew-resize" or "col-resize" => 32644,
        "n-resize" or "s-resize" or "ns-resize" or "row-resize" => 32645,
        "move" or "grab" or "grabbing" or "all-scroll" => 32646,
        "not-allowed" or "no-drop" => 32648,
        "pointer" => 32649,
        "progress" => 32650,
        "help" => 32651,
        _ => 0
    };
}

[SupportedOSPlatform("windows10.0.14393")]
internal sealed class WindowsCursorAppearanceState(Func<string, HCURSOR> load)
{
    private HCURSOR icon;
    private bool visible = true;

    internal bool SetIcon(string? name)
    {
        if (name is null)
        {
            icon = default;
            return true;
        }

        var requested = load(name);
        if (requested.IsNull) return false;
        icon = requested;
        return true;
    }

    internal void SetVisible(bool value) => visible = value;

    internal bool TryGetOverride(uint hit, out HCURSOR cursor)
    {
        cursor = visible ? icon : default;
        return hit == PInvoke.HTCLIENT && (!visible || !cursor.IsNull);
    }
}
