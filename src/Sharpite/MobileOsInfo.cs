using System.Globalization;
using System.Runtime.InteropServices;

namespace Sharpite;

/// <summary>Operating system information a mobile host can grant independently.</summary>
[Flags]
public enum MobileOsInfoAccess
{
    /// <summary>No access to operating system information.</summary>
    None = 0,
    /// <summary>Access to platform information and locale.</summary>
    Info = 1,
    /// <summary>Access to the operating system's host name.</summary>
    HostName = 2,
    /// <summary>Access to platform information, locale and host name.</summary>
    All = Info | HostName
}

/// <summary>The app has not granted the requested operating system information.</summary>
public sealed class MobileOsInfoDeniedException() : JsException("mobile_os_info_denied", "This operating system information is not enabled.");

/// <summary>Provides independently authorized operating system details on a mobile host.</summary>
public interface IMobileOsInfo
{
    /// <summary>Returns the platform, architecture, release, locale and other general operating system details.</summary>
    [JsThrows<MobileOsInfoDeniedException>]
    OsInfo GetInfo();

    /// <summary>Returns the host name supplied by the operating system, or null if unavailable.</summary>
    [JsThrows<MobileOsInfoDeniedException>]
    string? GetHostName();
}

internal sealed class MobileOsInfo : IMobileOsInfo
{
    private readonly MobileOsInfoAccess access;
    private readonly string platform;
    private readonly string version;

    internal MobileOsInfo(MobileOsInfoAccess access, string platform, string? version)
    {
        if ((access & ~MobileOsInfoAccess.All) != 0) throw new ArgumentOutOfRangeException(nameof(access));
        this.access = access;
        this.platform = platform;
        this.version = string.IsNullOrWhiteSpace(version) ? "unknown" : version;
    }

    public OsInfo GetInfo()
    {
        Require(MobileOsInfoAccess.Info);
        return new(platform, "unix", RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant(), version,
            CultureInfo.CurrentCulture.Name is { Length: > 0 } locale ? locale : null, "\n", "");
    }

    public string? GetHostName()
    {
        Require(MobileOsInfoAccess.HostName);
        return OsInfo.GetHostName();
    }

    private void Require(MobileOsInfoAccess operation)
    {
        if ((access & operation) == 0) throw new MobileOsInfoDeniedException();
    }
}
