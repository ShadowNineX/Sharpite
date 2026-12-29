using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Input.KeyboardAndMouse;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Sharpite;

[SupportedOSPlatform("windows10.0.14393")]
internal sealed unsafe partial class WindowsFrame // sonda-ignore: cs/unsafe-code -- The Snap child window uses a static WNDPROC pointer.
{
    private HWND snap;
    private RECT maximizeRegion;
    private bool snapHover, toggleMaximize;

    internal static bool RegisterSnapClass()
    {
        fixed (char* name = "SharpiteMaximizeRegion")
        {
            WNDCLASSW cls = new() { lpfnWndProc = &SnapProc, hInstance = (HINSTANCE)PInvoke.GetModuleHandle((PCWSTR)default), lpszClassName = name };
            return PInvoke.RegisterClass(&cls) != 0 || Marshal.GetLastPInvokeError() == (int)WIN32_ERROR.ERROR_CLASS_ALREADY_EXISTS;
        }
    }

    internal void MaximizeRegion(int left, int top, int right, int bottom, int toggle)
    {
        maximizeRegion = new() { left = left, top = top, right = right, bottom = bottom };
        toggleMaximize = toggle != 0;
        RefreshMaximizeRegion();
    }

    private void RefreshMaximizeRegion()
    {
        if (Decorated || Fullscreen || !IsMaximizable || !PInvoke.GetClientRect(Handle, out var client) ||
            !PInvoke.IntersectRect(out var clipped, in client, in maximizeRegion))
        {
            ClearMaximizeRegion();
            return;
        }
        if ((nint)snap == 0)
        {
            fixed (char* cls = "SharpiteMaximizeRegion", caption = "")
                snap = PInvoke.CreateWindowEx(WINDOW_EX_STYLE.WS_EX_NOACTIVATE | WINDOW_EX_STYLE.WS_EX_LAYERED, cls, caption, WINDOW_STYLE.WS_CHILD | WINDOW_STYLE.WS_CLIPSIBLINGS, 0, 0, 0, 0, Handle, default, (HINSTANCE)PInvoke.GetModuleHandle((PCWSTR)default), null);
            if ((nint)snap != 0 && !PInvoke.SetLayeredWindowAttributes(snap, default, 1, LAYERED_WINDOW_ATTRIBUTES_FLAGS.LWA_ALPHA))
            {
                PInvoke.DestroyWindow(snap);
                snap = default;
            }
        }
        if ((nint)snap != 0) PInvoke.SetWindowPos(snap, default, clipped.left, clipped.top, clipped.right - clipped.left, clipped.bottom - clipped.top, SET_WINDOW_POS_FLAGS.SWP_SHOWWINDOW | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE);
    }

    private void ClearMaximizeRegion()
    {
        var target = snap;
        snap = default;
        if (!target.IsNull)
        {
            if (PInvoke.GetCapture() == target) PInvoke.ReleaseCapture();
            PInvoke.DestroyWindow(target);
        }
        if (snapHover)
        {
            snapHover = false;
            WindowsHost.Emit(Id, 14, "leave");
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static LRESULT SnapProc(HWND hwnd, uint msg, WPARAM wp, LPARAM lp)
    {
        try
        {
            HWND parent = PInvoke.GetParent(hwnd);
            var frame = WindowsHost.Find(parent);
            if (frame is null || frame.Decorated || frame.Fullscreen || !frame.IsMaximizable || frame.snap != hwnd)
                return PInvoke.DefWindowProc(hwnd, msg, wp, lp);
            switch (msg)
            {
                case PInvoke.WM_NCHITTEST: return (LRESULT)(nint)PInvoke.HTMAXBUTTON;
                case PInvoke.WM_ERASEBKGND: return (LRESULT)1;
                case PInvoke.WM_NCMOUSEMOVE:
                    if (!frame.snapHover)
                    {
                        frame.snapHover = true;
                        TRACKMOUSEEVENT tracking = new() { cbSize = (uint)sizeof(TRACKMOUSEEVENT), dwFlags = TRACKMOUSEEVENT_FLAGS.TME_NONCLIENT | TRACKMOUSEEVENT_FLAGS.TME_LEAVE, hwndTrack = hwnd };
                        PInvoke.TrackMouseEvent(&tracking);
                        WindowsHost.Emit(frame.Id, 14, "enter");
                    }
                    break;
                case PInvoke.WM_NCMOUSELEAVE: frame.snapHover = false; WindowsHost.Emit(frame.Id, 14, "leave"); break;
                case PInvoke.WM_NCLBUTTONDOWN: PInvoke.SetCapture(hwnd); return (LRESULT)0;
                case PInvoke.WM_LBUTTONUP:
                    if (PInvoke.GetCapture() == hwnd)
                    {
                        PInvoke.ReleaseCapture();
                        if (PInvoke.GetClientRect(hwnd, out var rect))
                        {
                            int x = unchecked((short)(long)(nint)lp), y = unchecked((short)((long)(nint)lp >> 16));
                            if (x >= rect.left && x < rect.right && y >= rect.top && y < rect.bottom)
                                PInvoke.PostMessage(parent, PInvoke.WM_SYSCOMMAND, (WPARAM)(nuint)(frame.toggleMaximize && PInvoke.IsZoomed(parent) ? PInvoke.SC_RESTORE : PInvoke.SC_MAXIMIZE), default);
                        }
                    }
                    return (LRESULT)0;
            }
        }
        catch { }
        return PInvoke.DefWindowProc(hwnd, msg, wp, lp);
    }
}
