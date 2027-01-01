using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises the palette policy without changing a desktop theme.</summary>
public sealed class WindowsFramePaletteTests
{
    /// <summary>The four effective combinations choose independent palettes.</summary>
    [Fact]
    public void SelectsByAppearanceAndActivation()
    {
        var lightActive = new WindowsFrameColors(Caption: new(1, 2, 3));
        var lightInactive = new WindowsFrameColors(Text: new(4, 5, 6));
        var darkActive = new WindowsFrameColors(Border: new(7, 8, 9));
        var darkInactive = new WindowsFrameColors(Caption: new(10, 11, 12));
        var palette = new WindowsFramePalette(lightActive, lightInactive, darkActive, darkInactive);
        Assert.Same(lightActive, palette.Select(dark: false, active: true));
        Assert.Same(lightInactive, palette.Select(dark: false, active: false));
        Assert.Same(darkActive, palette.Select(dark: true, active: true));
        Assert.Same(darkInactive, palette.Select(dark: true, active: false));
        Assert.Null(new WindowsFramePalette(DarkActive: darkActive).Select(dark: false, active: true));
        var options = new WindowOptions("palette");
        Assert.Same(options, options.UseWindowsFrameColors(palette));
        Assert.Same(palette, options.WindowsPalette);
        Assert.Null(options.UseWindowsFrameColors(null).WindowsPalette);
    }

    /// <summary>The reserved DWM flags are distinct from all opaque RGB colors.</summary>
    [Fact]
    public void EncodesOpaqueColorRef()
    {
        Assert.Equal(0x00123456u, new WindowsFrameColor(0x56, 0x34, 0x12).ColorRef);
        Assert.Equal(0x00FFFFFFu, new WindowsFrameColor(255, 255, 255).ColorRef);
        Assert.Equal(0xFFFFFFFFu, WindowsFrameColorState.SystemDefault);
    }

    /// <summary>Sparse palettes restore the system values of previously applied attributes.</summary>
    [Fact]
    public void DefaultsReplaceUnspecifiedFields()
    {
        var state = new WindowsFrameColorState();
        var native = new NativeColors();
        var first = new WindowsFrameColors(new(1, 2, 3), new(4, 5, 6), new(7, 8, 9));
        var second = new WindowsFrameColors(Text: new(21, 22, 23));
        Assert.True(state.Apply(first, native.Write));
        Assert.True(state.Apply(second, native.Write));
        Assert.Equal([WindowsFrameColorState.SystemDefault, second.Text!.Value.ColorRef, WindowsFrameColorState.SystemDefault],
            native.Values);
        Assert.True(state.HasOverrides);
        Assert.True(state.Apply(null, native.Write, verifyAll: true));
        Assert.Equal(3, native.Writes.TakeLast(3).Count(change => change.Color == WindowsFrameColorState.SystemDefault));
        Assert.False(state.HasOverrides);
    }

    /// <summary>A failed explicit reset leaves the previous palette in effect.</summary>
    [Fact]
    public void RollsBackARejectedReset()
    {
        var state = new WindowsFrameColorState();
        var native = new NativeColors();
        var palette = new WindowsFrameColors(new(1, 2, 3), new(4, 5, 6), new(7, 8, 9));
        Assert.True(state.Apply(palette, native.Write));
        var previous = native.Values.ToArray();
        native.Reject = (part, color) => part == WindowsFrameColorPart.Border && color == WindowsFrameColorState.SystemDefault;
        Assert.False(state.Apply(null, native.Write, verifyAll: true));
        Assert.Equal(previous, native.Values);
        Assert.True(state.HasOverrides);
        Assert.Equal([WindowsFrameColorPart.Caption, WindowsFrameColorPart.Text, WindowsFrameColorPart.Border,
            WindowsFrameColorPart.Text, WindowsFrameColorPart.Caption], native.Writes.TakeLast(5).Select(change => change.Part));
    }

    /// <summary>When rollback itself fails, the tracked state can retry removing the surviving override.</summary>
    [Fact]
    public void RetriesAnOverrideThatCouldNotBeRolledBack()
    {
        var state = new WindowsFrameColorState();
        var native = new NativeColors
        {
            Reject = (part, color) => part == WindowsFrameColorPart.Text ||
                color == WindowsFrameColorState.SystemDefault
        };
        var palette = new WindowsFrameColors(new(1, 2, 3), new(4, 5, 6));
        Assert.False(state.Apply(palette, native.Write));
        Assert.True(state.HasOverrides);
        Assert.Equal(palette.Caption!.Value.ColorRef, native.Values[(int)WindowsFrameColorPart.Caption]);
        native.Reject = null;
        Assert.True(state.Apply(null, native.Write));
        Assert.False(state.HasOverrides);
        Assert.All(native.Values, color => Assert.Equal(WindowsFrameColorState.SystemDefault, color));
    }

    /// <summary>Explicit reset checks native acceptance even when the tracked values already match.</summary>
    [Fact]
    public void ResetVerifiesAllAttributesEvenWithoutOverrides()
    {
        var state = new WindowsFrameColorState();
        var native = new NativeColors { Reject = (part, _) => part == WindowsFrameColorPart.Text };
        Assert.True(state.Apply(null, native.Write));
        Assert.Empty(native.Writes);
        Assert.False(state.Apply(null, native.Write, verifyAll: true));
        Assert.Equal(2, native.Writes.Count);
    }

    private sealed class NativeColors
    {
        internal readonly uint[] Values = [WindowsFrameColorState.SystemDefault,
            WindowsFrameColorState.SystemDefault, WindowsFrameColorState.SystemDefault];
        internal readonly List<(WindowsFrameColorPart Part, uint Color)> Writes = [];
        internal Func<WindowsFrameColorPart, uint, bool>? Reject;

        internal bool Write(WindowsFrameColorPart part, uint color)
        {
            Writes.Add((part, color));
            if (Reject?.Invoke(part, color) == true) return false;
            Values[(int)part] = color;
            return true;
        }
    }
}
