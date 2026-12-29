using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace Sharpite;

internal static unsafe partial class WindowsHost // sonda-ignore: cs/unsafe-code -- The WebView2 callback and Win32 timer use native function pointers.
{
    private const uint DismissOnEscape = PInvoke.WM_APP + 5;
    private const nuint FocusDismissalTimer = 45;
    private const uint FocusDismissalInterval = 100;
    private static readonly Dictionary<int, TransientDismissal> pendingDismissals = [];
    private static uint escapeGeneration;

    internal static int PrepareTransientDismissal(int id, int flags)
    {
        var policy = (TransientDismissal)flags;
        if (!initialized || quitting || id <= 0 || flags is < 1 or > 3 ||
            Find(id) is not null || pendingDismissals.ContainsKey(id)) return 0;
        if ((policy & TransientDismissal.Escape) != 0)
        {
            // CEF's child runs its keyboard message loop in a separate process.
            if (Chromium) return -1;
            try
            {
                if (Native.sp_webview_escape_prepare(id, &WebViewEscape) == 0) return 0;
            }
            catch (EntryPointNotFoundException) { return -1; }
        }
        pendingDismissals.Add(id, policy);
        return 1;
    }

    internal static void CancelTransientDismissal(int id)
    {
        if (pendingDismissals.Remove(id, out var policy) && (policy & TransientDismissal.Escape) != 0)
            Native.sp_webview_escape_cancel(id);
    }

    private static void ClearTransientDismissals()
    {
        foreach (int id in pendingDismissals.Keys.ToArray()) CancelTransientDismissal(id);
    }

    private static bool CanDismiss(WindowsFrame frame) =>
        !quitting && PInvoke.IsWindowVisible(frame.Handle) && !PInvoke.IsIconic(frame.Handle);

    private static bool InFrameInteraction() => opening || WindowsTransientDismissal.InMenuOrMove();

    private static void ArmFocusDismissal(WindowsFrame frame)
    {
        if ((frame.Dismissal & TransientDismissal.FocusLost) != 0 && !frame.FocusDismissalArmed && CanDismiss(frame))
        {
            // An owned popup can become active before focus leaves the family. The original
            // frame will receive no second WM_ACTIVATE when that popup loses activation.
            frame.FocusDismissalArmed = PInvoke.SetTimer(frame.Handle, FocusDismissalTimer,
                FocusDismissalInterval, null) != 0;
        }
    }

    private static void DisarmTransientDismissal(WindowsFrame frame)
    {
        frame.PendingEscape = 0;
        if (!frame.FocusDismissalArmed) return;
        frame.FocusDismissalArmed = false;
        PInvoke.KillTimer(frame.Handle, FocusDismissalTimer);
    }

    private static void DismissIfFocusLeft(WindowsFrame frame)
    {
        if (!frame.FocusDismissalArmed) return;
        if (!CanDismiss(frame))
        {
            DisarmTransientDismissal(frame);
            return;
        }
        if (!PInvoke.IsWindowEnabled(frame.Handle) || InFrameInteraction()) return;
        var foreground = PInvoke.GetForegroundWindow();
        if (foreground.IsNull || WindowsTransientDismissal.InFamily(frame.Handle, foreground) ||
            PInvoke.GetForegroundWindow() != foreground) return;
        DisarmTransientDismissal(frame);
        WindowsWindow.Hide(frame.Id);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int WebViewEscape(int id)
    {
        // The windowed controller is waiting synchronously. Do not hide, invoke app
        // callbacks, or call browser COM until the accelerator notification returns.
        try { return Find(id) is { } frame && QueueEscape(frame) ? 1 : 0; }
        catch (Exception) { return 0; }
    }

    private static bool QueueEscape(WindowsFrame frame)
    {
        if ((frame.Dismissal & TransientDismissal.Escape) == 0 || !EscapeTargetIsCurrent(frame) ||
            WindowsTransientDismissal.HasEscapeModifier() || WindowsCursorConfinement.IsHeld(frame.Id)) return false;
        if (frame.PendingEscape != 0) return true;
        do { escapeGeneration++; } while (escapeGeneration == 0);
        if (!PInvoke.PostMessage(frame.Handle, DismissOnEscape, (WPARAM)escapeGeneration, default)) return false;
        frame.PendingEscape = escapeGeneration;
        return true;
    }

    private static bool EscapeTargetIsCurrent(WindowsFrame frame)
    {
        if (!CanDismiss(frame) || !PInvoke.IsWindowEnabled(frame.Handle) || InFrameInteraction() ||
            PInvoke.GetForegroundWindow() != frame.Handle) return false;
        return WindowsTransientDismissal.HasFamilyFocus(frame.Handle);
    }

    private static void CompleteEscape(WindowsFrame frame, uint generation)
    {
        if (generation == 0 || frame.PendingEscape != generation) return;
        frame.PendingEscape = 0;
        if (!EscapeTargetIsCurrent(frame)) return;
        DisarmTransientDismissal(frame);
        WindowsWindow.Hide(frame.Id);
    }
}

internal static partial class Native
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static unsafe partial int sp_webview_escape_prepare(int id, delegate* unmanaged[Cdecl]<int, int> callback); // sonda-ignore: cs/unsafe-code -- Synchronous WebView2 callback uses a static native function pointer.

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial void sp_webview_escape_cancel(int id);
}
