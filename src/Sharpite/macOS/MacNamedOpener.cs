using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Sharpite;

internal static class MacNamedOpener
{
    internal static async Task<bool> OpenAsync(string bundlePath, string target, bool isFile, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsMacOSVersionAtLeast(10, 15) || bundlePath.Contains('\0') || target.Contains('\0'))
            return false;

        MacNamedOpenHandle request;
        try
        {
            token.ThrowIfCancellationRequested();
            request = Native.sp_mac_named_open_start(bundlePath, target, isFile ? 0 : 1);
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }

        using (request)
        {
            if (request.IsInvalid) return false;
            var waitStarted = TimeProvider.System.GetTimestamp();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var result = Native.sp_mac_named_open_result(request);
                if (result != 0) return result == 1;
                // Disposing abandons observation. LaunchServices can still complete the submitted request.
                if (TimeProvider.System.GetElapsedTime(waitStarted) >= TimeSpan.FromSeconds(30)) return false;
                await Task.Delay(50, token).ConfigureAwait(false);
            }
        }
    }
}

internal sealed class MacNamedOpenHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public MacNamedOpenHandle() : base(true) { }

    protected override bool ReleaseHandle()
    {
        Native.sp_mac_named_open_release(handle);
        return true;
    }
}

internal static partial class Native
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial MacNamedOpenHandle sp_mac_named_open_start(string bundlePath, string target, int targetKind);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_mac_named_open_result(MacNamedOpenHandle request);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial void sp_mac_named_open_release(nint request);
}
