using System.Runtime.Versioning;

namespace Sharpite;

[SupportedOSPlatform("windows10.0.14393")]
internal static partial class WindowsHost
{
    internal static bool SetApplicationIcon(string? path)
    {
        var snapshot = frames.Values.ToArray();
        return WindowsIcons.SetRuntime(path, () =>
        {
            foreach (var frame in snapshot) frame.RefreshApplicationIcon();
        });
    }
}
