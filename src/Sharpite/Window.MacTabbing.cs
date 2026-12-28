using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

/// <summary>Controls how AppKit groups a window into native tabs.</summary>
public enum MacWindowTabbingMode
{
    /// <summary>Uses the system tabbing preference.</summary>
    Automatic = 0,
    /// <summary>Prefers grouping with windows that share the same identifier.</summary>
    Preferred = 1,
    /// <summary>Disallows automatic tabbing for this window.</summary>
    Disallowed = 2
}

public sealed partial class WindowOptions
{
    internal MacWindowTabbingMode? MacTabbingMode { get; private set; }
    internal string? MacTabbingIdentifier { get; private set; }

    /// <summary>Configures native tabbing for a macOS window before it opens.</summary>
    /// <param name="mode">The requested mode, or null to leave the existing AppKit behavior in place.</param>
    /// <param name="identifier">An optional shared identifier for related windows.</param>
    /// <returns>This configuration.</returns>
    /// <remarks>Automatic and preferred tabbing require an independent, decorated, opaque window.</remarks>
    public WindowOptions UseMacWindowTabbing(MacWindowTabbingMode? mode, string? identifier = null)
    {
        if (mode is { } value && !Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(mode));
        if (identifier is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(identifier);
            DesktopInput.Text(identifier);
            if (mode is null) throw new ArgumentException("Choose a macOS tabbing mode for a shared identifier.", nameof(mode));
        }
        MacTabbingMode = mode;
        MacTabbingIdentifier = identifier;
        return this;
    }
}

internal static partial class Native
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int sp_mac_tabbing_prepare(int id, int mode, string? identifier);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial void sp_mac_tabbing_cancel(int id);
}

public sealed partial class Window
{
    private bool PrepareMacTabbing()
    {
        if (Options.MacTabbingMode is not { } mode) return false;
        if (!OperatingSystem.IsMacOS() || app.Backend != WebViewBackend.System)
            throw new PlatformNotSupportedException("Native window tabbing requires the macOS system webview.");
        if (mode != MacWindowTabbingMode.Disallowed &&
            (IsMacNotch || Owner is not null || Options.Frameless || Options.Transparent))
            throw new InvalidOperationException("Native tab groups require independent, decorated, opaque windows.");
        try
        {
            if (Native.sp_mac_tabbing_prepare(Id, (int)mode, Options.MacTabbingIdentifier) == 0)
                throw new InvalidOperationException("Could not prepare the macOS window tabbing policy.");
            return true;
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new PlatformNotSupportedException("The native adapter does not support macOS window tabbing.", ex);
        }
    }
}
