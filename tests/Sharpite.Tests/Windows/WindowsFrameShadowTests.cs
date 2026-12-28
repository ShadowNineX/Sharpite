using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises the native non-client geometry of a private hidden window.</summary>
public sealed class WindowsFrameShadowTests
{
    [ThreadStatic]
    private static WindowsFrame? fixture;
    [ThreadStatic]
    private static Exception? fixtureError;

    /// <summary>Keeps legacy dimensions unless requested and preserves the preference through decoration changes.</summary>
    [Fact]
    public void UndecoratedShadowChangesOnlyTheNonClientFrame()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
        VerifyFrame();
    }

    [SupportedOSPlatform("windows10.0.14393")]
    private static unsafe void VerifyFrame()
    {
        var frame = new WindowsFrame(0, transparent: false, borderless: true, TitleBarTheme.System);
        const string className = "SharpiteFrameShadowFixture";
        var module = (HINSTANCE)PInvoke.GetModuleHandle(default(PCWSTR));
        const WINDOW_STYLE style = WINDOW_STYLE.WS_POPUP | WINDOW_STYLE.WS_THICKFRAME | WINDOW_STYLE.WS_SYSMENU;
        const WINDOW_EX_STYLE exStyle = WINDOW_EX_STYLE.WS_EX_TOOLWINDOW;
        HWND hwnd;
        fixed (char* name = className, caption = "")
        {
            var registration = new WNDCLASSW { hInstance = module, lpfnWndProc = &WindowProc, lpszClassName = name };
            Assert.NotEqual((ushort)0, PInvoke.RegisterClass(&registration));
            hwnd = PInvoke.CreateWindowEx(exStyle, name, caption, style, 100, 200, 320, 240, default, default, module, null);
        }

        Assert.False(hwnd.IsNull);
        frame.Handle = hwnd;
        fixture = frame;
        try
        {
            HWND expected = hwnd;
            bool Owns(HWND target) => target == expected;
            Assert.True(PInvoke.SetWindowPos(hwnd, default, 0, 0, 0, 0,
                SET_WINDOW_POS_FLAGS.SWP_FRAMECHANGED | SET_WINDOW_POS_FLAGS.SWP_NOSIZE |
                SET_WINDOW_POS_FLAGS.SWP_NOMOVE | SET_WINDOW_POS_FLAGS.SWP_NOZORDER | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE));
            Assert.True(PInvoke.GetWindowRect(hwnd, out var outer));
            Assert.True(PInvoke.GetClientRect(hwnd, out var initial));
            int initialStyle = PInvoke.GetWindowLong(hwnd, WINDOW_LONG_PTR_INDEX.GWL_STYLE);
            int initialExtended = PInvoke.GetWindowLong(hwnd, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE);
            Assert.Equal(outer.right - outer.left, initial.right);
            Assert.Equal(outer.bottom - outer.top, initial.bottom);
            Assert.False(frame.Shadow);

            Assert.True(frame.SetShadow(true, Owns));
            Assert.True(frame.Shadow);
            Assert.False(frame.Decorated);
            Assert.True(PInvoke.GetWindowRect(hwnd, out var shadowedOuter));
            Assert.Equal(outer, shadowedOuter);
            Assert.True(PInvoke.GetClientRect(hwnd, out var shadowed));
            Assert.InRange(shadowed.right, 1, initial.right - 1);
            Assert.InRange(shadowed.bottom, 1, initial.bottom - 1);
            var clientOrigin = Point.Empty;
            Assert.True(PInvoke.ClientToScreen(hwnd, ref clientOrigin));
            Assert.True(clientOrigin.X > outer.left);
            int topInset = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
                ? PInvoke.MulDiv(1, (int)PInvoke.GetDpiForWindow(hwnd), 96) : 0;
            Assert.Equal(topInset, clientOrigin.Y - outer.top);
            Assert.Equal(initialExtended, PInvoke.GetWindowLong(hwnd, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE));

            // A plain RECT is also supported by WM_NCCALCSIZE when wParam is zero.
            RECT requested = outer;
            Assert.Equal(default(LRESULT), frame.HandleMessage(PInvoke.WM_NCCALCSIZE, default, (LPARAM)(nint)(&requested)));
            Assert.Equal(clientOrigin.X, requested.left);
            Assert.Equal(clientOrigin.Y, requested.top);

            Assert.True(WindowsResizeDrag.TryPackScreenPoint(clientOrigin.X - 1, outer.top + initial.bottom / 2, out var hitPoint));
            Assert.Equal((LRESULT)(nint)PInvoke.HTLEFT, frame.HandleMessage(PInvoke.WM_NCHITTEST, default, hitPoint));

            int dpi = (int)PInvoke.GetDpiForWindow(hwnd);
            Assert.True(frame.SetSizeConstraints(new(MinWidth: 200, MinHeight: 180)));
            Assert.True(frame.Resize(120, 110));
            Assert.True(PInvoke.GetClientRect(hwnd, out var constrained));
            Assert.Equal(PInvoke.MulDiv(200, dpi, 96), constrained.right);
            Assert.Equal(PInvoke.MulDiv(180, dpi, 96), constrained.bottom);
            Assert.True(frame.SetSizeConstraints(default));
            Assert.True(PInvoke.SetWindowPos(hwnd, default, outer.left, outer.top, initial.right, initial.bottom,
                SET_WINDOW_POS_FLAGS.SWP_NOZORDER | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE));

            Assert.True(frame.Control(WindowControl.Decorations, 1, 0));
            Assert.True(frame.SetShadow(false, Owns));
            Assert.True(frame.Shadow);
            Assert.True(frame.Control(WindowControl.Decorations, 0, 0));
            Assert.False(frame.Shadow);
            Assert.True(PInvoke.GetClientRect(hwnd, out var restored));
            Assert.Equal(initial, restored);
            Assert.Equal(initialStyle, PInvoke.GetWindowLong(hwnd, WINDOW_LONG_PTR_INDEX.GWL_STYLE));
            Assert.False(PInvoke.IsWindowVisible(hwnd));

            Assert.False(frame.SetShadow(true, _ => false));
            Assert.False(frame.Shadow);
            int checks = 0;
            Assert.False(frame.SetShadow(true, candidate => Owns(candidate) && ++checks != 2));
            Assert.False(frame.Shadow);
            Assert.Equal(initialStyle, PInvoke.GetWindowLong(hwnd, WINDOW_LONG_PTR_INDEX.GWL_STYLE));

            var snapshot = new WindowsFrame.FullscreenSnapshot(initialStyle, default, outer);
            Assert.True(frame.ChangeFullscreen(outer, () => snapshot, (_, _) => true, (_, _) => false));
            Assert.Null(frame.Shadow);
            Assert.True(frame.SetShadow(true, Owns));
            Assert.Null(frame.Shadow);
            Assert.Equal(initialStyle, PInvoke.GetWindowLong(hwnd, WINDOW_LONG_PTR_INDEX.GWL_STYLE));
            int restoreStyle = 0;
            Assert.True(frame.ChangeFullscreen(null, () => snapshot, (_, _) => false, (next, _) =>
            {
                restoreStyle = next;
                return true;
            }));
            Assert.True(frame.Shadow);
            Assert.NotEqual(0, restoreStyle & (int)WINDOW_STYLE.WS_CAPTION);
            Assert.Equal(0, restoreStyle & unchecked((int)WINDOW_STYLE.WS_POPUP));
            Assert.Null(fixtureError);
        }
        finally
        {
            fixture = null;
            fixtureError = null;
            PInvoke.DestroyWindow(hwnd);
        }
    }

    [SupportedOSPlatform("windows10.0.14393")]
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static LRESULT WindowProc(HWND hwnd, uint message, WPARAM wParam, LPARAM lParam)
    {
        try
        {
            if (fixture is { } frame && frame.Handle == hwnd && frame.HandleMessage(message, wParam, lParam) is { } handled)
                return handled;
        }
        catch (Exception ex) { fixtureError = ex; }
        return PInvoke.DefWindowProc(hwnd, message, wParam, lParam);
    }
}
