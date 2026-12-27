using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Sharpite;

[SupportedOSPlatform("windows10.0.14393")]
internal sealed unsafe partial class WindowsFrame // sonda-ignore: cs/unsafe-code -- CreateWindowEx reads fixed class and caption strings during the call.
{
    private nint nativeParent;
    internal bool IsNativeChild => nativeParent != 0;

    private static bool ScaleChildBounds(NativeChildBounds bounds, out int x, out int y, out int width, out int height)
    {
        x = y = width = height = 0;
        int dpi = (int)PInvoke.GetDpiForWindow((HWND)bounds.Parent);
        if (dpi <= 0) return false;
        static bool Scale(int value, int dpi, out int result)
        {
            long scaled = (long)value * dpi;
            scaled = scaled >= 0 ? (scaled + 48) / 96 : (scaled - 48) / 96;
            result = (int)Math.Clamp(scaled, int.MinValue, int.MaxValue);
            return scaled is >= int.MinValue and <= int.MaxValue;
        }
        return Scale(bounds.X, dpi, out x) && Scale(bounds.Y, dpi, out y) &&
            Scale(bounds.Width, dpi, out width) && Scale(bounds.Height, dpi, out height) && width > 0 && height > 0;
    }

    internal bool CreateNativeChild(string title, NativeChildBounds bounds)
    {
        if (!WindowsNativeChild.IsValid(bounds.Parent) || !ScaleChildBounds(bounds, out int x, out int y, out int width, out int height)) return false;
        nativeParent = bounds.Parent;
        Decorated = false;
        Resizable = false;
        const WINDOW_STYLE style = WINDOW_STYLE.WS_CHILD | WINDOW_STYLE.WS_CLIPCHILDREN | WINDOW_STYLE.WS_CLIPSIBLINGS;
        fixed (char* cls = "SharpiteWindow", caption = title)
            Handle = PInvoke.CreateWindowEx(0, cls, caption, style, x, y, width, height, (HWND)nativeParent, default,
                (HINSTANCE)PInvoke.GetModuleHandle((PCWSTR)default), (void*)(nint)Id);
        if (Handle.IsNull || !HasNativeParent()) return false;
        PInvoke.ShowWindow(Handle, SHOW_WINDOW_CMD.SW_SHOW);
        return HasNativeParent();
    }

    private bool HasNativeParent() => !Handle.IsNull && WindowsNativeChild.IsValid(nativeParent) &&
        PInvoke.GetParent(Handle) == (HWND)nativeParent && ReferenceEquals(WindowsHost.Find(Id), this);

    internal bool SetNativeChildBounds(int x, int y, int width, int height)
    {
        if (!HasNativeParent() || !ScaleChildBounds(new(nativeParent, x, y, width, height), out x, out y, out width, out height)) return false;
        return PInvoke.SetWindowPos(Handle, default, x, y, width, height,
            SET_WINDOW_POS_FLAGS.SWP_NOZORDER | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE) && HasNativeParent();
    }
}
