using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

/// <summary>Reports what happened when the desktop host submitted a notification request.</summary>
public enum NotificationResult
{
    /// <summary>The host could not submit the request, for example when no desktop is available.</summary>
    Unavailable = 0,
    /// <summary>The host submitted the request. The desktop decides whether to display a banner.</summary>
    Submitted = 1,
    /// <summary>Windows accepted the request while reporting that banners may be hidden.</summary>
    BannerMayBeHidden = 2
}

/// <summary>A display rectangle in desktop coordinates.</summary>
/// <param name="X">Left edge relative to the desktop origin.</param>
/// <param name="Y">Top edge relative to the desktop origin.</param>
/// <param name="Width">Extent along the horizontal axis.</param>
/// <param name="Height">Extent along the vertical axis.</param>
public sealed record DesktopRect(int X, int Y, int Width, int Height);

/// <summary>One desktop display. Coordinates use physical pixels on Windows and desktop points on Linux and macOS.</summary>
/// <param name="Name">System-provided label. May be empty or shared by multiple displays.</param>
/// <param name="Bounds">Full display area.</param>
/// <param name="WorkArea">Area available to applications after desktop panels and taskbars.</param>
/// <param name="ScalePercent">Display scaling percentage.</param>
/// <param name="IsPrimary">Whether this is the primary display, when the platform identifies one.</param>
/// <param name="IsCurrent">Whether the platform associates this window with the display.</param>
public sealed record DisplayInfo(string Name, DesktopRect Bounds, DesktopRect WorkArea, int ScalePercent,
    bool IsPrimary, bool IsCurrent);

/// <summary>Application identity and process platform.</summary>
/// <param name="Name">Application display name.</param>
/// <param name="Version">Application version.</param>
/// <param name="Platform">The desktop operating system.</param>
/// <param name="Architecture">Process architecture, such as x64 or arm64.</param>
/// <param name="RuntimeVersion">The version of .NET running the host.</param>
public sealed record AppInfo(string Name, string Version, string Platform, string Architecture, string RuntimeVersion)
{
    /// <summary>Stable identity used for activation, profiles and saved settings.</summary>
    public string Id { get; init; } = Name;

    /// <summary>The browser engine selected by the application.</summary>
    public WebViewBackend Backend { get; init; }
}

/// <summary>Operating system details for the device running the app.</summary>
/// <param name="Platform">The operating system, such as windows, android or ios.</param>
/// <param name="Family">The operating system family, either windows or unix.</param>
/// <param name="Architecture">The operating system architecture, such as x64 or arm64.</param>
/// <param name="Version">The operating system version. On Linux this is the kernel version, and on Android it is the system release.</param>
/// <param name="Locale">The current .NET culture's language tag, or null for the invariant culture.</param>
/// <param name="NewLine">The operating system's newline sequence.</param>
/// <param name="ExecutableExtension">The executable extension without a dot, or an empty string on Unix.</param>
public sealed record OsInfo(string Platform, string Family, string Architecture, string Version,
    string? Locale, string NewLine, string ExecutableExtension)
{
    /// <summary>Returns the local machine's host name, or null when the operating system cannot provide it.</summary>
    public static string? GetHostName()
    {
        try { return Environment.MachineName is { Length: > 0 } name ? name : null; }
        catch (InvalidOperationException) { return null; }
    }
}

/// <summary>Locations for the current user. This API never creates directories.</summary>
/// <param name="Home">User profile directory.</param>
/// <param name="Desktop">Desktop directory, if configured.</param>
/// <param name="Documents">Documents directory, if configured.</param>
/// <param name="Pictures">Pictures directory, if configured.</param>
/// <param name="AppData">Per-user application data root.</param>
/// <param name="LocalAppData">Per-user local application data root.</param>
/// <param name="Temp">Temporary files directory.</param>
public sealed record DesktopPaths(string? Home, string? Desktop, string? Documents, string? Pictures,
    string? AppData, string? LocalAppData, string Temp)
{
    /// <summary>The user's configured Downloads directory, if available.</summary>
    public string? Downloads { get; init; }

    /// <summary>The user's music library, if configured.</summary>
    public string? Music { get; init; }

    /// <summary>The user's video library, if configured.</summary>
    public string? Videos { get; init; }

    /// <summary>User cache root, if available.</summary>
    public string? Cache { get; init; }

    /// <summary>User configuration root, if available.</summary>
    public string? Config { get; init; }

    /// <summary>User data root, if available.</summary>
    public string? Data { get; init; }

    /// <summary>User local data root, if available.</summary>
    public string? LocalData { get; init; }

    /// <summary>Public sharing directory, if available.</summary>
    public string? Public { get; init; }

    /// <summary>User templates directory, if available.</summary>
    public string? Templates { get; init; }

    /// <summary>User runtime directory, if available.</summary>
    public string? Runtime { get; init; }

    /// <summary>User executable directory, if available.</summary>
    public string? Executable { get; init; }

    /// <summary>User font directory, if available.</summary>
    public string? Fonts { get; init; }

    /// <summary>Application configuration directory, if available.</summary>
    public string? AppConfig { get; init; }

    /// <summary>Application data directory, if available.</summary>
    public string? AppSpecificData { get; init; }

    /// <summary>Application local data directory, if available.</summary>
    public string? AppLocalData { get; init; }

    /// <summary>Application cache directory, if available.</summary>
    public string? AppCache { get; init; }

    /// <summary>Application log directory, if available.</summary>
    public string? AppLog { get; init; }

    /// <summary>Trusted packaged application resources directory.</summary>
    /// <remarks>This is the macOS bundle Resources directory and the application base directory elsewhere.</remarks>
    public string Resource { get; init; } = "";
}

public sealed partial class SharpiteApp
{
    /// <summary>Gets the version of the Sharpite framework assembly, including any prerelease suffix.</summary>
    /// <remarks>The version omits build metadata such as the source revision.</remarks>
    public static string FrameworkVersion { get; } = GetFrameworkVersion();

    /// <summary>Gets the application identity and runtime information.</summary>
    public AppInfo Info { get; }

    /// <summary>Gets local operating system details. The locale is read from the current thread.</summary>
    public OsInfo OsInfo => new(Info.Platform, OperatingSystem.IsWindows() ? "windows" : "unix",
        RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant(), Environment.OSVersion.Version.ToString(),
        CultureInfo.CurrentCulture.Name is { Length: > 0 } locale ? locale : null, Environment.NewLine,
        OperatingSystem.IsWindows() ? "exe" : "");

    /// <summary>Gets the current user's standard directories without creating them.</summary>
    public DesktopPaths Paths => GetPaths();

    /// <summary>Resolves a relative path from the packaged application resource directory.</summary>
    /// <param name="relativePath">A path within the application resource directory.</param>
    /// <returns>The absolute resource path.</returns>
    /// <remarks>Resolution is lexical. This method does not open files or follow links.</remarks>
    public string ResolveResource(string relativePath) => ResourcePaths.Resolve(relativePath);

    /// <summary>Resolves an executable name in the app's packaged sidecars directory.</summary>
    /// <param name="name">The sidecar file name, optionally ending in .exe.</param>
    /// <returns>The absolute path using the platform's executable suffix.</returns>
    /// <remarks>Resolution is lexical. It does not check for a file or grant permission to execute it.</remarks>
    public string ResolveSidecar(string name) => ResourcePaths.ResolveSidecar(name);

    private DesktopPaths GetPaths()
    {
        var roots = UserDirectories.Roots(Info.Id);
        return new(Folder(Environment.SpecialFolder.UserProfile),
            Folder(Environment.SpecialFolder.DesktopDirectory), Folder(Environment.SpecialFolder.MyDocuments),
            Folder(Environment.SpecialFolder.MyPictures), Folder(Environment.SpecialFolder.ApplicationData),
            Folder(Environment.SpecialFolder.LocalApplicationData), Path.GetTempPath())
        {
            Downloads = UserDirectories.Downloads(),
            Music = OperatingSystem.IsLinux() ? UserDirectories.Xdg(UserDirectories.DirectoryId.Music) : Folder(Environment.SpecialFolder.MyMusic),
            Videos = OperatingSystem.IsLinux() ? UserDirectories.Xdg(UserDirectories.DirectoryId.Videos) : Folder(Environment.SpecialFolder.MyVideos),
            Cache = roots.Cache,
            Config = roots.Config,
            Data = roots.Data,
            LocalData = roots.LocalData,
            Public = roots.Public,
            Templates = roots.Templates,
            Runtime = roots.Runtime,
            Executable = roots.Executable,
            Fonts = roots.Fonts,
            AppConfig = roots.AppConfig,
            AppSpecificData = roots.AppSpecificData,
            AppLocalData = roots.AppLocalData,
            AppCache = roots.AppCache,
            AppLog = roots.AppLog,
            Resource = ResourcePaths.Directory,
        };
    }

    private static string? Folder(Environment.SpecialFolder folder) =>
        Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify) is { Length: > 0 } path ? path : null;

    private static string GetFrameworkVersion()
    {
        var assembly = typeof(SharpiteApp).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return version is { Length: > 0 } ? version.Split('+', 2)[0] : assembly.GetName().Version?.ToString() ?? "";
    }

    private static AppInfo GetInfo(SharpiteBuilder builder)
    {
        var entry = Assembly.GetEntryAssembly()?.GetName();
        return new(builder.DisplayName ?? entry?.Name ?? AppDomain.CurrentDomain.FriendlyName,
            builder.AppVersion ?? entry?.Version?.ToString() ?? "",
            OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux",
            RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(), Environment.Version.ToString())
        {
            Id = builder.AppId,
            Backend = builder.Backend
        };
    }
}

public sealed partial class Window
{
    /// <summary>Lists connected displays and their work areas relative to this window.</summary>
    public Task<DisplayInfo[]> GetDisplaysAsync() => app.OnUiAsync(() => Native.Displays(Id));

    /// <summary>Gets the display containing a desktop point, or null when the point is off all displays.</summary>
    /// <param name="x">Horizontal position in the coordinate system returned by <see cref="GetDisplaysAsync"/>.</param>
    /// <param name="y">Vertical position in the coordinate system returned by <see cref="GetDisplaysAsync"/>.</param>
    /// <returns>The display containing the point.</returns>
    public Task<DisplayInfo?> GetDisplayAtAsync(int x, int y) => app.OnUiAsync(() => DisplayAt(x, y));

    private DisplayInfo? DisplayAt(int x, int y) => SelectDisplayAt(Native.Displays(Id), x, y);

    internal static DisplayInfo? SelectDisplayAt(IReadOnlyList<DisplayInfo> displays, int x, int y) =>
        displays.Where(display => Contains(display.Bounds, x, y))
            .OrderByDescending(display => display.IsPrimary)
            .ThenByDescending(display => display.IsCurrent)
            .ThenBy(display => display.Name, StringComparer.Ordinal)
            .ThenBy(display => (display.Bounds.X, display.Bounds.Y, display.Bounds.Width, display.Bounds.Height))
            .ThenBy(display => (display.WorkArea.X, display.WorkArea.Y, display.WorkArea.Width, display.WorkArea.Height))
            .ThenBy(display => display.ScalePercent)
            .FirstOrDefault();

    private static bool Contains(DesktopRect bounds, int x, int y) =>
        x >= bounds.X && x < (long)bounds.X + bounds.Width &&
        y >= bounds.Y && y < (long)bounds.Y + bounds.Height;
}

// Native display enumeration supplies a monitor struct valid only during the callback.
internal static unsafe partial class Native // sonda-ignore: cs/unsafe-code
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        internal int X, Y, Width, Height, WorkX, WorkY, WorkWidth, WorkHeight, Scale, Primary, Current;
    }

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    private static partial int sp_displays(int id, nint context, delegate* unmanaged[Cdecl]<nint, byte*, MonitorInfo*, void> callback);

    internal static DisplayInfo[] Displays(int id)
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return WindowsDisplays.Get(id);
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows 10 version 1607 or later is required.");
        List<DisplayInfo> result = [];
        var handle = GCHandle.Alloc(result);
        try
        {
            if (sp_displays(id, GCHandle.ToIntPtr(handle), &OnDisplay) == 0)
                throw new InvalidOperationException("Could not enumerate displays.");
            return result.ToArray();
        }
        finally { handle.Free(); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDisplay(nint context, byte* name, MonitorInfo* info)
    {
        var result = (List<DisplayInfo>)GCHandle.FromIntPtr(context).Target!;
        result.Add(new(Marshal.PtrToStringUTF8((nint)name) ?? "",
            new(info->X, info->Y, info->Width, info->Height),
            new(info->WorkX, info->WorkY, info->WorkWidth, info->WorkHeight),
            info->Scale, info->Primary != 0, info->Current != 0));
    }
}
