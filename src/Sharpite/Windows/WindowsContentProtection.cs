using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Sharpite;

internal static partial class WindowsContentProtection
{
    private const uint DisplayAffinityNone = 0;
    private const uint DisplayAffinityMonitor = 1;
    private const uint DisplayAffinityExcludeFromCapture = 0x11;

    [SupportedOSPlatform("windows10.0.14393")]
    internal static bool Set(int id, bool enabled)
    {
        if (WindowsHost.Find(id) is not { } frame || frame.Handle.IsNull) return false;
        var target = frame.Handle;
        uint affinity = enabled ? DisplayAffinityExcludeFromCapture : DisplayAffinityNone;
        return SetWindowDisplayAffinity((nint)target, affinity) != 0 &&
            ReferenceEquals(WindowsHost.Find(id), frame) && frame.Handle == target;
    }

    [SupportedOSPlatform("windows10.0.14393")]
    internal static bool? Get(int id)
    {
        if (WindowsHost.Find(id) is not { } frame || frame.Handle.IsNull) return null;
        return GetWindowDisplayAffinity((nint)frame.Handle, out uint affinity) != 0 ? DecodeAffinity(affinity) : null;
    }

    internal static bool? DecodeAffinity(uint affinity) => affinity switch
    {
        DisplayAffinityNone => false,
        DisplayAffinityMonitor or DisplayAffinityExcludeFromCapture => true,
        _ => null
    };

    [LibraryImport("user32.dll")]
    private static partial int SetWindowDisplayAffinity(nint window, uint affinity);

    [LibraryImport("user32.dll")]
    private static partial int GetWindowDisplayAffinity(nint window, out uint affinity);
}
