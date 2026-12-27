using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

/// <summary>Scheduling behavior for an idle WKWebView detached from the view hierarchy.</summary>
public enum MacInactiveSchedulingPolicy
{
    /// <summary>Suspend page tasks while the webview is idle and detached.</summary>
    Suspend = 0,
    /// <summary>Limit page processing without fully suspending it.</summary>
    Throttle = 1,
    /// <summary>Request normal task scheduling without this additional policy.</summary>
    None = 2
}

public sealed partial class WindowOptions
{
    internal MacInactiveSchedulingPolicy? MacInactiveScheduling;

    /// <summary>Sets the scheduling policy for an idle, detached macOS system webview.</summary>
    /// <param name="policy">The requested policy, or null to leave the WebKit default unchanged.</param>
    /// <returns>This configuration.</returns>
    /// <remarks>Requires macOS 14 or later. A hidden or minimized window is not necessarily detached or idle.</remarks>
    public WindowOptions UseMacInactiveSchedulingPolicy(MacInactiveSchedulingPolicy? policy)
    {
        if (policy is { } value && !Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(policy));
        MacInactiveScheduling = policy;
        return this;
    }
}

internal static partial class Native
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial int sp_mac_inactive_scheduling_prepare(int id, int policy);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial void sp_mac_inactive_scheduling_cancel(int id);
}

public sealed partial class Window
{
    private readonly MacInactiveSchedulingPolicy? macInactiveSchedulingPolicy;
    private bool macInactiveSchedulingPrepared;

    private void PrepareMacInactiveScheduling()
    {
        if (macInactiveSchedulingPolicy is not { } policy) return;
        if (!OperatingSystem.IsMacOSVersionAtLeast(14) || app.Backend != WebViewBackend.System)
            throw new PlatformNotSupportedException("The inactive scheduling policy requires macOS 14 or later and the system webview.");
        try
        {
            if (Native.sp_mac_inactive_scheduling_prepare(Id, (int)policy) == 0)
                throw new InvalidOperationException("Could not prepare the macOS inactive scheduling policy.");
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new PlatformNotSupportedException("The native adapter does not support the macOS inactive scheduling policy.", ex);
        }
        macInactiveSchedulingPrepared = true;
    }

    private void CancelMacInactiveScheduling()
    {
        if (!macInactiveSchedulingPrepared) return;
        macInactiveSchedulingPrepared = false;
        Native.sp_mac_inactive_scheduling_cancel(Id);
    }
}
