using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

[Flags]
internal enum TransientDismissal
{
    None = 0,
    FocusLost = 1,
    Escape = 2,
}

public sealed partial class WindowOptions
{
    internal TransientDismissal Dismissal;

    /// <summary>Hides the window when focus moves outside its owned windows.</summary>
    /// <param name="enabled">Whether focus loss hides the window.</param>
    /// <returns>This configuration.</returns>
    /// <remarks>The window stays open and can be shown again with its current page.</remarks>
    public WindowOptions HideOnFocusLost(bool enabled = true)
    {
        if (enabled) Dismissal |= TransientDismissal.FocusLost;
        else Dismissal &= ~TransientDismissal.FocusLost;
        return this;
    }

    /// <summary>Hides the focused window when the user presses Escape.</summary>
    /// <param name="enabled">Whether an unmodified Escape press hides the window.</param>
    /// <returns>This configuration.</returns>
    /// <remarks>The window stays open and can be shown again with its current page.</remarks>
    public WindowOptions HideOnEscape(bool enabled = true)
    {
        if (enabled) Dismissal |= TransientDismissal.Escape;
        else Dismissal &= ~TransientDismissal.Escape;
        return this;
    }
}

internal static partial class Native
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial int sp_mac_transient_hide_prepare(int id, int flags);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial void sp_mac_transient_hide_cancel(int id);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial int sp_linux_transient_hide_prepare(int id, int flags);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial void sp_linux_transient_hide_cancel(int id);
}

public sealed partial class Window
{
    private readonly TransientDismissal dismissal;

    private bool PrepareTransientDismissal()
    {
        if (dismissal == TransientDismissal.None) return false;
        if (nativeChild is not null)
            throw new InvalidOperationException("Transient dismissal requires a top-level window.");
        if (app.Backend != WebViewBackend.System && (!Native.Windows || (dismissal & TransientDismissal.Escape) != 0))
            throw new PlatformNotSupportedException("The selected webview does not support the requested transient dismissal policy.");

        int status;
        try
        {
            if (Native.Windows) status = WindowsHost.PrepareTransientDismissal(Id, (int)dismissal);
            else if (OperatingSystem.IsMacOS()) status = Native.sp_mac_transient_hide_prepare(Id, (int)dismissal);
            else if (OperatingSystem.IsLinux()) status = Native.sp_linux_transient_hide_prepare(Id, (int)dismissal);
            else status = -1;
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new PlatformNotSupportedException("The native adapter does not support transient window dismissal.", ex);
        }

        if (status < 0) throw new PlatformNotSupportedException("Transient window dismissal is unavailable for this desktop backend.");
        if (status == 0) throw new InvalidOperationException($"Could not configure transient dismissal for '{Name}'.");
        return true;
    }

    private void CancelTransientDismissal()
    {
        if (Native.Windows) WindowsHost.CancelTransientDismissal(Id);
        else if (OperatingSystem.IsMacOS()) Native.sp_mac_transient_hide_cancel(Id);
        else if (OperatingSystem.IsLinux()) Native.sp_linux_transient_hide_cancel(Id);
    }
}
