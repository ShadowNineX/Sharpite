using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.HiDpi;
using Windows.Win32.UI.Input.KeyboardAndMouse;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Sharpite;

// Only Wake crosses threads. The UI STA owns all HWNDs, COM objects and registrations.
[SupportedOSPlatform("windows10.0.14393")]
internal static unsafe partial class WindowsHost // sonda-ignore: cs/unsafe-code -- Win32 WNDPROC and CREATESTRUCTW require native pointers.
{
    private static readonly Dictionary<int, WindowsFrame> frames = [];
    private static readonly Dictionary<HWND, WindowsFrame> handles = [];
    private static readonly HashSet<int> drops = [];
    private static DPI_AWARENESS_CONTEXT previousDpi;
    private static volatile nint dispatcher;
    private static bool initialized, quitting, pumping;
    private static bool compositionUsed;
    private static string? fixedWebView2Runtime;
    private static bool webView2SingleSignOn;
    private static int theme;
    private static uint taskbarCreated, taskbarButtonCreated;
    internal const uint RefreshTaskbarTab = PInvoke.WM_APP + 4;

    internal static bool Chromium { get; private set; }
    internal static nint Dispatcher => dispatcher;
    internal static WindowsFrame? Find(int id) => frames.GetValueOrDefault(id);
    internal static WindowsFrame? Find(HWND hwnd) => handles.GetValueOrDefault(hwnd);
    internal static int Emit(int id, int kind, string value = "") => SharpiteApp.WindowsEvent(id, kind, value);

    internal static int Initialize(bool chromium, string? runtime = null, bool singleSignOn = false)
    {
        if (initialized || PInvoke.OleInitialize().Failed) return 0;
        initialized = true;
        Chromium = chromium;
        fixedWebView2Runtime = runtime;
        webView2SingleSignOn = singleSignOn;
        quitting = false;
        try
        {
            previousDpi = PInvoke.SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
            theme = WindowsFrame.ReadTheme();
            taskbarCreated = PInvoke.RegisterWindowMessage("TaskbarCreated");
            taskbarButtonCreated = PInvoke.RegisterWindowMessage("TaskbarButtonCreated");
            fixed (char* name = "SharpiteWindow", title = "")
            {
                WNDCLASSW cls = new()
                {
                    // Composition controllers receive Win32 double-click messages from the host.
                    style = WNDCLASS_STYLES.CS_DBLCLKS,
                    lpfnWndProc = &WindowProc,
                    hInstance = (HINSTANCE)PInvoke.GetModuleHandle(default(PCWSTR)),
                    hCursor = PInvoke.LoadCursor(default(HINSTANCE), new PCWSTR((char*)32512)),
                    lpszClassName = name
                };
                if (!WindowsFrame.RegisterSnapClass() ||
                    (PInvoke.RegisterClass(&cls) == 0 && Marshal.GetLastPInvokeError() != (int)WIN32_ERROR.ERROR_CLASS_ALREADY_EXISTS)) return 0;
                // A hidden top-level window receives Explorer and theme broadcasts.
                dispatcher = (nint)PInvoke.CreateWindowEx(0, name, title, 0, 0, 0, 0, 0, default, default, cls.hInstance, null);
                if (dispatcher != 0) WindowsShortcuts.Attach(dispatcher);
                return dispatcher == 0 ? 0 : 1;
            }
        }
        finally { if (dispatcher == 0) Shutdown(); }
    }

    internal static int Create(int id, string title, int width, int height, string url, string initJs,
        int transparent, int borderless, string profile, TitleBarTheme titleBarTheme, int ownerId = 0,
        WebView2StartOptions webView2Options = WebView2StartOptions.None, string? userAgent = null, nint nativeOwner = 0,
        NativeChildBounds? nativeChild = null, bool? initialShadow = null, int cooperativeOwnerProcessId = 0,
        WindowsFramePalette? palette = null, bool captionIconVisible = true, bool maskDraggable = false)
    {
        if (id <= 0 || !initialized || quitting) return 0;
        if (ownerId < 0 || ownerId == id || (ownerId != 0 && nativeOwner != 0)) return 0;
        WindowsCooperativeOwner? cooperativeOwner = null;
        if (cooperativeOwnerProcessId != 0)
        {
            if (Chromium || !WindowsCooperativeOwner.TryCapture(nativeOwner, cooperativeOwnerProcessId, out var captured)) return 0;
            cooperativeOwner = captured;
        }
        else if (nativeOwner != 0 && (Chromium || !WindowsNativeOwner.IsValid(nativeOwner))) return 0;
        if (nativeChild is { } child && (Chromium || nativeOwner != 0 || ownerId != 0 || initialShadow is not null ||
            !WindowsNativeChild.IsValid(child.Parent))) return 0;
        var owner = nativeOwner != 0 ? (HWND)nativeOwner : ownerId == 0 ? default : Find(ownerId)?.Handle ?? default;
        if (ownerId != 0 && owner.IsNull) return 0;
        bool compositionMask = (webView2Options & WebView2StartOptions.CompositionMask) != 0;
        if (compositionMask && (Chromium || nativeChild is not null || borderless == 0)) return 0;
        var frame = new WindowsFrame(id, transparent != 0, borderless != 0, titleBarTheme, palette, compositionMask, maskDraggable)
        {
            Dismissal = pendingDismissals.GetValueOrDefault(id)
        };
        if (!frames.TryAdd(id, frame)) return 0;
        bool created = false;
        try
        {
            bool frameCreated = nativeChild is { } bounds ? frame.CreateNativeChild(title, bounds)
                : frame.Create(title, width, height, Chromium, owner, initialShadow, captionIconVisible);
            if (!frameCreated || !frames.ContainsKey(id)) return 0;
            if (nativeOwner != 0)
            {
                bool matchesOwner = cooperativeOwner is { } observed ? observed.Matches(frame.Handle)
                    : WindowsNativeOwner.IsValid(nativeOwner) && frame.HasOwner(owner);
                if (!ReferenceEquals(Find(id), frame) || !matchesOwner) return 0;
            }
            if (!Chromium)
            {
                if (Parent(id, out int w, out int h) == 0 || WindowsWebView.Attach(id, (nint)frame.Handle,
                    url, initJs, transparent, borderless, profile, w, h, fixedWebView2Runtime, webView2SingleSignOn,
                    webView2Options, userAgent) == 0) return 0;
                compositionUsed |= compositionMask;
            }
            if (cooperativeOwner is { } capturedOwner &&
                (!capturedOwner.Matches(frame.Handle) || !ReferenceEquals(Find(id), frame))) return 0;
            ObserveWindowPosition(frame);
            created = true;
            pendingDismissals.Remove(id);
            return 1;
        }
        finally
        {
            if (!created && frames.Remove(id) && !frame.Handle.IsNull) PInvoke.DestroyWindow(frame.Handle);
        }
    }

    internal static bool SetOwner(int id, int ownerId)
    {
        if (ownerId < 0 || ownerId == id || Find(id) is not { } frame) return false;
        if (ownerId == 0) return frame.DetachOwner();
        return Find(ownerId) is { } owner && !owner.Handle.IsNull && frame.HasOwner(owner.Handle);
    }

    private static void ObserveWindowPosition(WindowsFrame frame)
    {
        if (!frame.IsNativeChild && PInvoke.GetWindowRect(frame.Handle, out var bounds))
            SharpiteApp.WindowsPositionChanged(frame.Id, new(bounds.left, bounds.top));
    }

    internal static void RetireOwnedFrame(int id)
    {
        if (Find(id) is { } frame && !frame.Handle.IsNull) PInvoke.DestroyWindow(frame.Handle);
    }

    internal static nuint Parent(int id, out int width, out int height)
    {
        width = height = 0;
        if (Find(id) is not { } frame || !PInvoke.GetClientRect(frame.Handle, out var r)) return 0;
        width = r.right - r.left;
        height = r.bottom - r.top;
        return (nuint)(nint)frame.Handle;
    }

    internal static bool SetDrops(int id, bool enable, Action<int, WindowsDropTarget.DragEvent>? drag = null)
    {
        if (Find(id) is not { } frame) return false;
        if (drops.Contains(id) == enable) return true;
        if (!Chromium && Native.sp_extra_native(id, Feature.Drops, enable ? 1 : 0, "") == 0) return false;
        if (!WindowsDropTarget.Set(id, frame.Handle, enable, drag: drag))
        {
            if (!Chromium) Native.sp_extra_native(id, Feature.Drops, enable ? 0 : 1, "");
            return false;
        }
        if (enable) drops.Add(id);
        else drops.Remove(id);
        return true;
    }

    internal static void Wake()
    {
        nint target = dispatcher;
        if (target != 0) PInvoke.PostMessage((HWND)target, PInvoke.WM_APP + 1, default, default);
    }

    internal static void Run()
    {
        pumping = true;
        try
        {
            if (quitting) return;
            while (true)
            {
                int result = (int)PInvoke.GetMessage(out var msg, default, 0, 0);
                if (result < 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
                if (result == 0) break;
                HWND root = PInvoke.GetAncestor(msg.hwnd, GET_ANCESTOR_FLAGS.GA_ROOT);
                if (Find(root) is { } frame)
                {
                    if (msg.hwnd == root && msg.message == PInvoke.WM_KEYDOWN &&
                        (nuint)msg.wParam == (nuint)VIRTUAL_KEY.VK_ESCAPE &&
                        ((nuint)(nint)msg.lParam & (1u << 30)) == 0 && QueueEscape(frame)) continue;
                    if ((nint)frame.Accelerators != 0 &&
                        PInvoke.TranslateAccelerator(root, frame.Accelerators, &msg) != 0) continue;
                }
                PInvoke.TranslateMessage(in msg);
                PInvoke.DispatchMessage(in msg);
            }
        }
        finally { pumping = false; Shutdown(); }
    }

    internal static void Quit()
    {
        if (quitting || !initialized) return;
        quitting = true;
        ClearTransientDismissals();
        WindowsCursorConfinement.ReleaseAll();
        WindowsShortcuts.Detach();
        foreach (var frame in frames.Values.ToArray()) PInvoke.DestroyWindow(frame.Handle);
        CloseTray();
        if (pumping) PInvoke.PostQuitMessage(0);
    }

    internal static void Shutdown()
    {
        if (!initialized) return;
        Quit();
        if (compositionUsed)
        {
            compositionUsed = false;
            Native.sp_webview_composition_shutdown();
        }
        var target = (HWND)Interlocked.Exchange(ref dispatcher, 0);
        if (!target.IsNull) PInvoke.DestroyWindow(target);
        WindowsIcons.Release();
        if ((nint)previousDpi != 0) PInvoke.SetThreadDpiAwarenessContext(previousDpi);
        PInvoke.OleUninitialize();
        fixedWebView2Runtime = null;
        webView2SingleSignOn = false;
        initialized = false;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static LRESULT WindowProc(HWND hwnd, uint msg, WPARAM wp, LPARAM lp)
    {
        try
        {
            if (msg == PInvoke.WM_NCCREATE)
            {
                var id = (int)(nint)((CREATESTRUCTW*)(nint)lp)->lpCreateParams;
                if (id != 0 && Find(id) is { } created)
                {
                    created.Handle = hwnd;
                    handles.Add(hwnd, created);
                }
            }
            if ((nint)hwnd == dispatcher && Dispatch(msg, wp, lp)) return default;
            if (Find(hwnd) is { } frame && (frame.HandleMessage(msg, wp, lp) ?? Process(frame, msg, wp)) is { } result)
                return result;
        }
        catch (Exception ex)
        {
            // An exception crossing a native window procedure would terminate the process.
            Console.Error.WriteLine($"Sharpite window message {msg} failed: {ex.Message}");
            if (msg == PInvoke.WM_NCCREATE) return default;
        }
        return PInvoke.DefWindowProc(hwnd, msg, wp, lp);
    }

    private static LRESULT? Process(WindowsFrame frame, uint msg, WPARAM wp)
    {
        int id = frame.Id;
        if (taskbarButtonCreated != 0 && msg == taskbarButtonCreated)
        {
            frame.QueueTaskbarRefresh(suppressOnly: true);
            Emit(id, 23);
        }
        switch (msg)
        {
            // Preserve explicit ICON_SMALL queries. The native caption uses its alternate lookup.
            case PInvoke.WM_GETICON when (nuint)wp == 0:
                nint small = frame.CaptionSmallIconOverride;
                if (small != 0) return (LRESULT)small;
                break;
            case RefreshTaskbarTab:
                frame.RefreshTaskbarVisibility();
                return (LRESULT)0;
            case DismissOnEscape:
                CompleteEscape(frame, (uint)(nuint)wp);
                return (LRESULT)0;
            case PInvoke.WM_TIMER when (nuint)wp == FocusDismissalTimer:
                DismissIfFocusLeft(frame);
                return (LRESULT)0;
            case PInvoke.WM_MOVING:
                if (!frame.IsNativeChild) SharpiteApp.WindowsPositionChanged(id, null);
                break;
            case PInvoke.WM_MOVE:
            case PInvoke.WM_SIZE:
                WindowsCursorConfinement.Refresh(frame);
                Emit(id, 15);
                if (!Chromium && Parent(id, out int width, out int height) != 0)
                    Native.sp_webview_bounds(id, msg == PInvoke.WM_MOVE ? 1 : 0, width, height);
                if (msg == PInvoke.WM_SIZE) return (LRESULT)0;
                ObserveWindowPosition(frame);
                break;
            case PInvoke.WM_SHOWWINDOW:
                if ((nuint)wp == 0)
                {
                    DisarmTransientDismissal(frame);
                    WindowsCursorConfinement.Release(frame);
                }
                else if (frame.Dismissal != TransientDismissal.None && PInvoke.GetForegroundWindow() == frame.Handle)
                    ArmFocusDismissal(frame);
                frame.QueueTaskbarRefresh();
                Emit(id, 15);
                break;
            case PInvoke.WM_ACTIVATE:
                if (((nuint)wp & 0xffff) == 0)
                {
                    frame.PendingEscape = 0;
                    WindowsCursorConfinement.Release(frame);
                }
                else if (((nuint)wp >> 16) == 0) ArmFocusDismissal(frame);
                Emit(id, 15);
                break;
            case PInvoke.WM_ACTIVATEAPP:
            case PInvoke.WM_ENABLE:
                if ((nuint)wp == 0) WindowsCursorConfinement.Release(frame);
                break;
            case PInvoke.WM_COMMAND:
                Select(id, (int)((nuint)wp & 0xffff));
                return (LRESULT)0;
            case PInvoke.WM_CLOSE:
                if (quitting || Emit(id, 5) == 0) PInvoke.DestroyWindow(frame.Handle);
                return (LRESULT)0;
            case PInvoke.WM_DESTROY:
                DisarmTransientDismissal(frame);
                WindowsCursorConfinement.Release(frame);
                frame.ReleaseWindowIcons();
                handles.Remove(frame.Handle);
                frames.Remove(id);
                frame.ReleaseTaskbarTab();
                if (drops.Remove(id)) WindowsDropTarget.Set(id, frame.Handle, false);
                frame.ReleaseMenu();
                if (!Chromium) Native.sp_webview_detach(id);
                Emit(id, 6);
                return (LRESULT)0;
        }
        return null;
    }
}
