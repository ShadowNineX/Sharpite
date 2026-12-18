using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.HiDpi;

namespace Sharpite;

[SupportedOSPlatform("windows10.0.14393")]
// EnumDisplayMonitors borrows the callback and its GCHandle only for this synchronous call.
internal static unsafe class WindowsDisplays // sonda-ignore: cs/unsafe-code
{
    private sealed class Query
    {
        internal readonly List<DisplayInfo> Results = [];
        internal HMONITOR Current;
        internal uint WindowDpi;
        internal Exception? Error;
    }

    internal static DisplayInfo[] Get(int id)
    {
        var window = (HWND)Native.sp_win32_window(id);
        if (window.IsNull) throw new InvalidOperationException("Could not enumerate displays.");
        var query = new Query
        {
            Current = PInvoke.MonitorFromWindow(window, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST),
            WindowDpi = PInvoke.GetDpiForWindow(window)
        };
        var handle = GCHandle.Alloc(query);
        try
        {
            if (!PInvoke.EnumDisplayMonitors(default, (RECT*)null, &OnMonitor, (LPARAM)GCHandle.ToIntPtr(handle)))
                throw new InvalidOperationException("Could not enumerate displays.", query.Error);
            return query.Results.ToArray();
        }
        finally { handle.Free(); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static BOOL OnMonitor(HMONITOR monitor, HDC dc, RECT* bounds, LPARAM data)
    {
        var query = (Query)GCHandle.FromIntPtr((nint)data).Target!;
        try
        {
            MONITORINFOEXW info = default;
            info.monitorInfo.cbSize = (uint)sizeof(MONITORINFOEXW);
            if (!PInvoke.GetMonitorInfo(monitor, (MONITORINFO*)&info)) return false;
            var current = monitor == query.Current;
            var dpi = current ? query.WindowDpi : 96u;
            if (!current && PInvoke.GetDpiForMonitor(monitor, MONITOR_DPI_TYPE.MDT_EFFECTIVE_DPI, out var x, out _).Succeeded) dpi = x;
            var name = info.szDevice.AsSpan();
            var end = name.IndexOf('\0');
            var r = info.monitorInfo.rcMonitor;
            var w = info.monitorInfo.rcWork;
            query.Results.Add(new(new string(end < 0 ? name : name[..end]),
                new(r.left, r.top, r.right - r.left, r.bottom - r.top),
                new(w.left, w.top, w.right - w.left, w.bottom - w.top),
                (int)((dpi * 100 + 48) / 96), (info.monitorInfo.dwFlags & 1) != 0, current));
            return true;
        }
        catch (Exception ex) { query.Error = ex; return false; }
    }
}
