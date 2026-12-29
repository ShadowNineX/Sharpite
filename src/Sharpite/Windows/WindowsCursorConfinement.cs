using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.StationsAndDesktops;
using Windows.Win32.UI.Input.KeyboardAndMouse;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Sharpite;

[SupportedOSPlatform("windows10.0.14393")]
internal static class WindowsCursorConfinement
{
    internal const nuint TimerId = 44;
    private static readonly WindowsCursorLease lease = new(
        IsInputDesktop, TargetClip, ReadClip, DesktopBounds, WriteClip,
        () => IsInputDesktop() && PInvoke.GetAsyncKeyState((int)VIRTUAL_KEY.VK_ESCAPE) < 0, StartTimer,
        () => PInvoke.KillTimer((HWND)WindowsHost.Dispatcher, TimerId));

    internal static bool Set(int id, int mode) => WindowsHost.Find(id) is { } frame && mode switch
    {
        0 => lease.Release(frame),
        1 => lease.Acquire(frame),
        _ => false
    };

    internal static bool IsHeld(int id) => WindowsHost.Find(id) is { } frame && lease.IsHeld(frame);
    internal static void Refresh(WindowsFrame frame) => lease.Refresh(frame);
    internal static void Release(WindowsFrame frame) => lease.Release(frame);
    internal static void ReleaseAll() => lease.Release();
    internal static void Poll() => lease.Poll();

    private static RECT? ReadClip() => PInvoke.GetClipCursor(out var clip) ? clip : null;

    private static bool WriteClip(RECT? desired) => IsInputDesktop() && PInvoke.ClipCursor(desired);

    private static unsafe bool StartTimer() // sonda-ignore: cs/unsafe-code -- A null TIMERPROC makes Win32 post WM_TIMER to the dispatcher window.
    {
        var dispatcher = (HWND)WindowsHost.Dispatcher;
        return !dispatcher.IsNull && PInvoke.SetTimer(dispatcher, TimerId, 50, null) != 0;
    }

    private static RECT? DesktopBounds()
    {
        int left = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_XVIRTUALSCREEN);
        int top = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_YVIRTUALSCREEN);
        int width = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CXVIRTUALSCREEN);
        int height = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CYVIRTUALSCREEN);
        return width > 0 && height > 0 && (long)left + width <= int.MaxValue && (long)top + height <= int.MaxValue
            ? new RECT { left = left, top = top, right = left + width, bottom = top + height }
            : null;
    }

    private static RECT? TargetClip(WindowsFrame frame)
    {
        HWND target = frame.Handle;
        if (target.IsNull || frame.IsNativeChild || PInvoke.GetForegroundWindow() != target ||
            !PInvoke.IsWindowVisible(target) || !PInvoke.IsWindowEnabled(target) || PInvoke.IsIconic(target))
            return null;

        const int excluded = (int)(WINDOW_EX_STYLE.WS_EX_NOACTIVATE | WINDOW_EX_STYLE.WS_EX_TRANSPARENT);
        if ((PInvoke.GetWindowLong(target, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE) & excluded) != 0) return null;

        var thread = new GUITHREADINFO { cbSize = (uint)Unsafe.SizeOf<GUITHREADINFO>() };
        const GUITHREADINFO_FLAGS modal = GUITHREADINFO_FLAGS.GUI_INMOVESIZE | GUITHREADINFO_FLAGS.GUI_INMENUMODE |
            GUITHREADINFO_FLAGS.GUI_POPUPMENUMODE | GUITHREADINFO_FLAGS.GUI_SYSTEMMENUMODE;
        if (!PInvoke.GetGUIThreadInfo(0, ref thread) || thread.hwndActive != target ||
            !BelongsTo(target, thread.hwndFocus) || (thread.flags & modal) != 0 ||
            (!thread.hwndCapture.IsNull && !BelongsTo(target, thread.hwndCapture)) ||
            !PInvoke.GetClientRect(target, out var client) || DesktopBounds() is not { } desktop)
            return null;

        Point first = new(client.left, client.top), last = new(client.right, client.bottom);
        if (!PInvoke.ClientToScreen(target, ref first) || !PInvoke.ClientToScreen(target, ref last)) return null;
        RECT screen = new() { left = first.X, top = first.Y, right = last.X, bottom = last.Y };
        if (!PInvoke.IntersectRect(out var desired, in screen, in desktop) ||
            !PInvoke.GetCursorPos(out var pointer) || pointer.X < desired.left || pointer.X >= desired.right ||
            pointer.Y < desired.top || pointer.Y >= desired.bottom || !BelongsTo(target, PInvoke.WindowFromPoint(pointer)))
            return null;

        return ReferenceEquals(WindowsHost.Find(target), frame) && frame.Handle == target &&
            PInvoke.GetForegroundWindow() == target ? desired : null;
    }

    private static bool BelongsTo(HWND frame, HWND window) =>
        window == frame || (!window.IsNull && PInvoke.IsChild(frame, window));

    private static bool IsInputDesktop()
    {
        HDESK thread = PInvoke.GetThreadDesktop(PInvoke.GetCurrentThreadId());
        if (thread.IsNull) return false;
        HDESK input = PInvoke.OpenInputDesktop(0, false, DESKTOP_ACCESS_FLAGS.DESKTOP_READOBJECTS);
        if (input.IsNull) return false;
        try
        {
            if (input == thread) return true;
            // Separate handles can refer to the same desktop. Both come from the process window station.
            Span<char> threadName = stackalloc char[256];
            Span<char> inputName = stackalloc char[256];
            int threadLength = DesktopName(thread, threadName), inputLength = DesktopName(input, inputName);
            return threadLength > 0 && threadLength == inputLength &&
                MemoryExtensions.Equals(threadName[..threadLength], inputName[..inputLength], StringComparison.OrdinalIgnoreCase);
        }
        finally { PInvoke.CloseDesktop(input); }
    }

    private static unsafe int DesktopName(HDESK desktop, Span<char> buffer) // sonda-ignore: cs/unsafe-code -- Win32 writes into this bounded UTF-16 buffer while it is pinned.
    {
        fixed (char* name = buffer)
        {
            return PInvoke.GetUserObjectInformation((HANDLE)desktop.Value, USER_OBJECT_INFORMATION_INDEX.UOI_NAME,
                name, (uint)(buffer.Length * sizeof(char)), null) ? buffer.IndexOf('\0') : -1;
        }
    }
}

[SupportedOSPlatform("windows10.0.14393")]
internal sealed class WindowsCursorLease(
    Func<bool> isInputDesktop,
    Func<WindowsFrame, RECT?> targetClip,
    Func<RECT?> readClip,
    Func<RECT?> desktopBounds,
    Func<RECT?, bool> writeClip,
    Func<bool> escapeDown,
    Func<bool> startTimer,
    Action stopTimer)
{
    private WindowsFrame? owner;
    private HWND handle;
    private RECT applied;
    private bool releasing;

    internal bool Acquire(WindowsFrame frame)
    {
        // A previous host may have shut down while its desktop was unavailable.
        // An explicit request can finish that cleanup before considering a new lease.
        if (releasing && !Release()) return false;
        if (owner is not null)
            return ReferenceEquals(owner, frame) && handle == frame.Handle && Refresh(frame);

        HWND target = frame.Handle;
        if (target.IsNull || !isInputDesktop() || targetClip(frame) is not { } desired || escapeDown() ||
            desktopBounds() is not { } unrestricted || !Same(readClip(), unrestricted)) return false;

        // A window covering the entire virtual desktop already contains the pointer's full range.
        if (Same(desired, unrestricted)) return true;
        if (!startTimer()) return false;
        if (!isInputDesktop() || frame.Handle != target || !Same(targetClip(frame), desired) ||
            owner is not null || !Same(readClip(), unrestricted) || !writeClip(desired))
        {
            if (owner is null) stopTimer();
            return false;
        }

        owner = frame;
        handle = target;
        applied = desired;
        return ConfirmActive(frame);
    }

    internal bool Refresh(WindowsFrame frame)
    {
        if (!ReferenceEquals(owner, frame) || releasing) return false;
        if (!ObserveOwnedClip()) return ReleaseAfterFailedObservation();
        RECT previous = applied;
        HWND target = handle;
        RECT? candidate = targetClip(frame);
        // WindowFromPoint can send a window message while inspecting the foreground client.
        if (!IsCurrent(frame, target, previous)) return false;
        if (target != frame.Handle || candidate is not { } desired || escapeDown())
        {
            Release(frame);
            return false;
        }
        if (Same(applied, desired)) return true;
        if (Same(desktopBounds(), desired)) return Release(frame);
        if (!ObserveOwnedClip() || !writeClip(desired))
        {
            Release(frame);
            return false;
        }

        applied = desired;
        return ConfirmActive(frame);
    }

    internal void Poll()
    {
        if (owner is not { } current) return;
        if (releasing) Release(current);
        else Refresh(current);
    }

    internal bool IsHeld(WindowsFrame frame)
    {
        if (!ReferenceEquals(owner, frame) || handle != frame.Handle) return false;
        if (!ObserveOwnedClip()) ReleaseAfterFailedObservation();
        return ReferenceEquals(owner, frame);
    }

    internal bool Release(WindowsFrame? frame = null)
    {
        if (owner is null) return true;
        if (frame is not null && !ReferenceEquals(owner, frame)) return false;
        releasing = true;
        if (!ObserveOwnedClip()) return owner is null;
        if (!writeClip(null)) return false;
        Forget();
        return true;
    }

    private bool ConfirmActive(WindowsFrame frame)
    {
        if (!ObserveOwnedClip()) return ReleaseAfterFailedObservation();
        RECT previous = applied;
        HWND target = handle;
        RECT? candidate = targetClip(frame);
        if (!IsCurrent(frame, target, previous)) return false;
        if (target == frame.Handle && Same(candidate, previous) && !escapeDown()) return true;
        Release(frame);
        return false;
    }

    private bool ReleaseAfterFailedObservation()
    {
        // On an unavailable desktop or unreadable clip, only cleanup may resume later.
        if (owner is not null) releasing = true;
        return false;
    }

    private bool ObserveOwnedClip()
    {
        if (!isInputDesktop() || readClip() is not { } current) return false;
        if (Same(current, applied)) return true;
        // Windows identifies the shared clip rectangle, not who wrote it.
        Forget();
        return false;
    }

    private void Forget()
    {
        owner = null;
        handle = default;
        applied = default;
        releasing = false;
        stopTimer();
    }

    private bool IsCurrent(WindowsFrame frame, HWND target, RECT previous) =>
        ReferenceEquals(owner, frame) && handle == target && !releasing && Same(applied, previous);

    private static bool Same(RECT? first, RECT second) => first is { } rect &&
        rect.left == second.left && rect.top == second.top && rect.right == second.right && rect.bottom == second.bottom;
}
