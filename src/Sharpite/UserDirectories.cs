namespace Sharpite;

// Keep folder lookups available before the desktop host starts. SpecialFolder has no Downloads member.
internal static partial class UserDirectories
{
    internal sealed record DirectoryRoots(string? Cache, string? Config, string? Data, string? LocalData,
        string? Public, string? Templates, string? Runtime, string? Executable, string? Fonts,
        string? AppConfig, string? AppSpecificData, string? AppLocalData, string? AppCache, string? AppLog);

    internal static DirectoryRoots Roots(string appId)
    {
        var home = Folder(Environment.SpecialFolder.UserProfile);
        var linux = OperatingSystem.IsLinux();
        var mac = OperatingSystem.IsMacOS();
        var data = linux ? XdgRoot("XDG_DATA_HOME", home, ".local/share") : Folder(Environment.SpecialFolder.ApplicationData);
        var local = linux || mac ? data : Folder(Environment.SpecialFolder.LocalApplicationData);
        var config = linux ? XdgRoot("XDG_CONFIG_HOME", home, ".config") : data;
        var cache = linux ? XdgRoot("XDG_CACHE_HOME", home, ".cache") :
            mac ? Join(home, "Library", "Caches") : local;
        var publicDir = linux ? Xdg(DirectoryId.Public) : mac ? Join(home, "Public") :
            OperatingSystem.IsWindowsVersionAtLeast(10) ? WindowsShell.PublicFolder() : null;
        var templates = linux ? Xdg(DirectoryId.Templates) : mac ? null : Folder(Environment.SpecialFolder.Templates);
        var runtime = linux ? Absolute(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR")) : null;
        var executable = linux ? Absolute(Environment.GetEnvironmentVariable("XDG_BIN_HOME")) ??
            (data is null ? null : Path.GetFullPath(Path.Join(data, "..", "bin"))) : null;
        var fonts = linux ? Join(data, "fonts") : mac ? Join(home, "Library", "Fonts") : null;
        var key = SharpiteApp.StorageKey(appId);
        var appConfig = Join(config, "Sharpite", key);
        var appData = Join(data, "Sharpite", key);
        var appLocal = Join(local, "Sharpite", key);
        var appCache = Join(cache, "Sharpite", key);
        var appLog = mac ? Join(home, "Library", "Logs", "Sharpite", key) : Join(appLocal, "logs");
        return new(cache, config, data, local, publicDir, templates, runtime, executable, fonts,
            appConfig, appData, appLocal, appCache, appLog);
    }

    internal static string? XdgRoot(string variable, string? home, string fallback) =>
        ResolveXdgRoot(Environment.GetEnvironmentVariable(variable), home, fallback);

    internal static string? ResolveXdgRoot(string? value, string? home, string fallback) =>
        Absolute(value) ?? Join(home, fallback);

    internal static string? Absolute(string? path) =>
        !string.IsNullOrEmpty(path) && Path.IsPathFullyQualified(path) ? path : null;

    private static string? Folder(Environment.SpecialFolder folder) =>
        Absolute(Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify));

    private static string? Join(string? root, params string[] parts) =>
        root is null ? null : Path.Join([root, .. parts]);

    internal static string? Downloads()
    {
        if (OperatingSystem.IsLinux()) return Xdg(DirectoryId.Downloads);
        if (OperatingSystem.IsMacOS()) return MacDownloads();
        return OperatingSystem.IsWindowsVersionAtLeast(10) ? WindowsShell.Downloads() : null;
    }
}
