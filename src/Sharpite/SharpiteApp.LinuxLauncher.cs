using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

public sealed partial class SharpiteBuilder
{
    internal string? LinuxLauncherDesktopFile { get; private set; }

    /// <summary>Enables Linux launcher progress and numeric badges for the installed desktop entry.</summary>
    /// <param name="desktopFileName">The installed desktop entry basename, for example <c>org.example.notes.desktop</c>.</param>
    /// <returns>This builder.</returns>
    /// <remarks>Updates apply to the entire application on desktops that support the Unity LauncherEntry protocol.</remarks>
    public SharpiteBuilder UseLinuxLauncher(string desktopFileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(desktopFileName);
        if (desktopFileName.Length is <= 8 or > 255 ||
            !desktopFileName.EndsWith(".desktop", StringComparison.Ordinal) ||
            !char.IsAsciiLetterOrDigit(desktopFileName[0]) ||
            desktopFileName.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')))
            throw new ArgumentException("Supply the basename of the installed .desktop entry.", nameof(desktopFileName));
        LinuxLauncherDesktopFile = desktopFileName;
        return this;
    }
}

public sealed partial class SharpiteApp
{
    internal string? LinuxLauncherDesktopFile { get; }
}

public sealed partial class Window
{
    private bool ApplyLinuxLauncherFeature(Feature kind, int value, string text)
    {
        if (app.LinuxLauncherDesktopFile is not { } entry) return false;
        try
        {
            if (kind == Feature.Badge)
            {
                long count = 0;
                if (text.Length != 0 && !long.TryParse(text, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out count)) return false;
                return Native.sp_linux_launcher_badge(entry, count) != 0;
            }
            return value >= -1 && Native.sp_linux_launcher_progress(entry, value) != 0;
        }
        catch (EntryPointNotFoundException) { return false; }
    }
}

internal static partial class Native
{
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sp_linux_launcher_progress(string desktopFile, int percent);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sp_linux_launcher_badge(string desktopFile, long count);
}
