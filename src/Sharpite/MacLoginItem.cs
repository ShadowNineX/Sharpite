using System.Runtime.InteropServices;

namespace Sharpite;

/// <summary>State of the main application's macOS Service Management login item.</summary>
public enum MacLoginItemStatus
{
    /// <summary>The OS or installed application bundle does not support this operation.</summary>
    Unavailable = -1,
    /// <summary>The main app is not registered.</summary>
    NotRegistered = 0,
    /// <summary>The main app is registered and eligible to run.</summary>
    Enabled = 1,
    /// <summary>The user must allow the item in System Settings.</summary>
    RequiresApproval = 2,
    /// <summary>Service Management could not find the service.</summary>
    NotFound = 3
}

/// <summary>The result of a Service Management login-item operation.</summary>
/// <param name="Status">The current system status after the operation.</param>
/// <param name="Succeeded">Whether the requested operation succeeded.</param>
/// <param name="ErrorDomain">The native error domain, if one was supplied.</param>
/// <param name="ErrorCode">The native error code, if one was supplied.</param>
public sealed record MacLoginItemResult(MacLoginItemStatus Status, bool Succeeded, string? ErrorDomain = null, long? ErrorCode = null);

/// <summary>Opt-in access to the macOS 13 or later main-app login item.</summary>
/// <remarks>This API is separate from Sharpite's LaunchAgent startup API and does not migrate or remove its entries.</remarks>
public static partial class MacLoginItem
{
    /// <summary>Reads the current login-item status without registering it.</summary>
    /// <returns>The system status, or unavailable on unsupported launches.</returns>
    public static MacLoginItemStatus GetStatus() => Run(0).Status;
    /// <summary>Requests registration of the main application as a login item.</summary>
    /// <returns>The resulting status and any native error.</returns>
    public static MacLoginItemResult Register() => Run(1);
    /// <summary>Requests removal of the main application's login item.</summary>
    /// <returns>The resulting status and any native error.</returns>
    public static MacLoginItemResult Unregister() => Run(2);

    private static MacLoginItemResult Run(int operation)
    {
        if (!OperatingSystem.IsMacOSVersionAtLeast(13)) return new(MacLoginItemStatus.Unavailable, false);
        try { _ = MacStartup.LaunchTarget("org.sharpite.login", Environment.ProcessPath, installed: true); }
        catch (PlatformNotSupportedException) { return new(MacLoginItemStatus.Unavailable, false); }
        try
        {
            _ = Framework.Value;
            var pool = AutoreleasePoolPush();
            try
            {
                var bundleType = GetClass("NSBundle");
                var bundle = bundleType == 0 ? 0 : Send(bundleType, Selector("mainBundle"));
                var bundleId = bundle == 0 ? null : ReadString(Send(bundle, Selector("bundleIdentifier")));
                var executable = bundle == 0 ? null : ReadString(Send(bundle, Selector("executablePath")));
                if (string.IsNullOrWhiteSpace(bundleId) || string.IsNullOrEmpty(executable) ||
                    !string.Equals(executable, Environment.ProcessPath, StringComparison.Ordinal))
                    return new(MacLoginItemStatus.Unavailable, false);
                var type = GetClass("SMAppService");
                if (type == 0) return new(MacLoginItemStatus.Unavailable, false);
                var service = Send(type, Selector("mainAppService"));
                if (service == 0) return new(MacLoginItemStatus.Unavailable, false);
                nint error = 0;
                var ok = operation == 0 || SendError(service, Selector(operation == 1 ? "registerAndReturnError:" : "unregisterAndReturnError:"), out error) != 0;
                var status = MapStatus((long)Send(service, Selector("status")));
                if (error == 0) return new(status, ok);
                return new(status, ok, ReadString(Send(error, Selector("domain"))), (long)Send(error, Selector("code")));
            }
            finally { AutoreleasePoolPop(pool); }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return new(MacLoginItemStatus.Unavailable, false);
        }
    }

    internal static MacLoginItemStatus MapStatus(long status) => status is >= 0 and <= 3 ? (MacLoginItemStatus)status : MacLoginItemStatus.Unavailable;
    private static string? ReadString(nint value)
    {
        var utf8 = value == 0 ? 0 : Send(value, Selector("UTF8String"));
        return utf8 == 0 ? null : Marshal.PtrToStringUTF8(utf8);
    }
    private static readonly Lazy<nint> Framework = new(() => NativeLibrary.Load("/System/Library/Frameworks/ServiceManagement.framework/ServiceManagement"));
    private const string Objc = "/usr/lib/libobjc.A.dylib";
    [LibraryImport(Objc, EntryPoint = "objc_getClass", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint GetClass(string name);
    [LibraryImport(Objc, EntryPoint = "sel_registerName", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint Selector(string name);
    [LibraryImport(Objc, EntryPoint = "objc_msgSend")]
    private static partial nint Send(nint receiver, nint selector);
    [LibraryImport(Objc, EntryPoint = "objc_msgSend")]
    private static partial byte SendError(nint receiver, nint selector, out nint error);
    [LibraryImport(Objc, EntryPoint = "objc_autoreleasePoolPush")]
    private static partial nint AutoreleasePoolPush();
    [LibraryImport(Objc, EntryPoint = "objc_autoreleasePoolPop")]
    private static partial void AutoreleasePoolPop(nint pool);
}
