using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

/// <summary>Configures an opt-in macOS camera-housing notification window.</summary>
public sealed record MacNotchOptions
{
    /// <summary>Width of the web content in points; defaults to 660.</summary>
    public int Width { get; init; } = 660;
    /// <summary>Height of the web content in points; defaults to 92.</summary>
    public int Height { get; init; } = 92;
    /// <summary>Animate showing and hiding the panel.</summary>
    public bool Animated { get; init; }
    /// <summary>Show duration; hiding takes two thirds of this time. Defaults to 420 milliseconds.</summary>
    public TimeSpan AnimationDuration { get; init; } = TimeSpan.FromMilliseconds(420);
    /// <summary>Core Graphics display ID, or null for the primary display.</summary>
    public uint? DisplayId { get; init; }

    internal void Validate()
    {
        if (Width is < 1 or > 32700) throw new ArgumentOutOfRangeException(nameof(Width));
        if (Height is < 1 or > 32700) throw new ArgumentOutOfRangeException(nameof(Height));
        if (AnimationDuration <= TimeSpan.Zero || AnimationDuration > TimeSpan.FromMinutes(1))
            throw new ArgumentOutOfRangeException(nameof(AnimationDuration));
        if (DisplayId == 0) throw new ArgumentOutOfRangeException(nameof(DisplayId));
    }
}

public sealed partial class WindowOptions
{
    internal MacNotchOptions? Notch;

    /// <summary>Creates a non-activating macOS panel attached to the camera housing.</summary>
    /// <param name="options">Content dimensions, target display and animation settings.</param>
    /// <returns>This configuration.</returns>
    /// <remarks>The notch owns its size, position, frame and transparency. It starts hidden.</remarks>
    public WindowOptions MacNotch(MacNotchOptions? options = null)
    {
        options ??= new();
        options.Validate();
        Notch = options;
        Width = checked(options.Width + 60);
        Height = checked(options.Height + 12);
        Transparent = true;
        Frameless = true;
        return this;
    }
}

internal static partial class Native
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial int sp_notch_prepare(int id, int width, int height, uint display, int animated, double duration);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial void sp_notch_cancel(int id);
}

public sealed partial class Window
{
    internal bool IsMacNotch => Options.Notch is not null;

    internal void PrepareMacNotch()
    {
        if (Options.Notch is not { } options) return;
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("Notch windows require macOS.");
        Options.Width = checked(options.Width + 60);
        Options.Height = checked(options.Height + 12);
        Options.Transparent = true;
        Options.Frameless = true;
        if (Native.sp_notch_prepare(Id, options.Width, options.Height, options.DisplayId ?? 0,
            options.Animated ? 1 : 0, options.AnimationDuration.TotalSeconds) == 0)
            throw new InvalidOperationException("Could not prepare the macOS notch window.");
    }

    internal void CancelMacNotch() { if (IsMacNotch && OperatingSystem.IsMacOS()) Native.sp_notch_cancel(Id); }
}
