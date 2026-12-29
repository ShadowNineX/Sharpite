namespace Sharpite;

public sealed partial class SharpiteBuilder
{
    internal readonly Dictionary<string, DesktopOpenerHandler> OpenerHandlers = new(StringComparer.Ordinal);

    /// <summary>Registers a trusted installed desktop application under a name used in per-window opener grants.</summary>
    /// <param name="name">A case-sensitive name of 1 to 80 ASCII letters, digits, periods, underscores or hyphens.</param>
    /// <param name="applicationPath">The absolute local path to a Windows executable, Linux desktop entry or macOS app bundle.</param>
    /// <returns>This builder.</returns>
    public SharpiteBuilder RegisterOpener(string name, string applicationPath)
    {
        DesktopOpenerHandler.ValidateName(name);
        if (!OpenerHandlers.TryAdd(name, DesktopOpenerHandler.Create(applicationPath)))
            throw new ArgumentException("An opener with this name is already registered.", nameof(name));
        return this;
    }
}

internal sealed record DesktopOpenerHandler(string ApplicationPath)
{
    internal static void ValidateName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.Length is < 1 or > 80 || name.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('.' or '_' or '-')))
            throw new ArgumentException("Supply an opener name using 1 to 80 ASCII letters, digits, periods, underscores or hyphens.", nameof(name));
    }

    internal static DesktopOpenerHandler Create(string applicationPath)
    {
        var path = DesktopOpener.Normalize(applicationPath);
        var extension = OperatingSystem.IsWindows() ? ".exe" : OperatingSystem.IsLinux() ? ".desktop"
            : OperatingSystem.IsMacOS() ? ".app" : throw new PlatformNotSupportedException();
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (!string.Equals(Path.GetExtension(path), extension, comparison))
            throw new ArgumentException($"Supply a local {extension} application path.", nameof(applicationPath));

        var physical = DesktopOpener.ConfiguredPath(path);
        if (!string.Equals(Path.GetExtension(physical), extension, comparison))
            throw new ArgumentException($"The application path must resolve to a local {extension} application.", nameof(applicationPath));
        return new(physical);
    }

    internal bool IsAvailable()
    {
        try
        {
            return DesktopOpener.CheckPath(ApplicationPath, null) &&
                (OperatingSystem.IsMacOS() ? Directory.Exists(ApplicationPath) : File.Exists(ApplicationPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OpenerAccessException)
        {
            return false;
        }
    }

    internal static void RecheckPath(string requested, string authorized, OpenerRule[] rules)
    {
        if (!string.Equals(authorized, DesktopOpener.Authorize(requested, OpenerAccess.Open, rules), StringComparison.Ordinal))
            throw new OpenerAccessException();
    }
}
