using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Graphics.Dwm;

namespace Sharpite;

[SupportedOSPlatform("windows10.0.14393")]
internal sealed partial class WindowsFrame
{
    private WindowsFramePalette? framePalette;
    private WindowsFrameColorState? frameColorState;
    private bool frameActive, frameDark, frameHighContrast, applyingFrameColors;

    internal bool SetFramePalette(WindowsFramePalette? palette)
    {
        if (!SupportsFrameColors || !Decorated || Fullscreen) return false;
        if (!ApplyFrameColors(SelectFrameColors(palette), verifyAll: true)) return false;
        framePalette = palette;
        RefreshFrameColors();
        return true;
    }

    private bool SupportsFrameColors =>
        !Handle.IsNull && !IsNativeChild && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);

    private WindowsFrameColors? SelectFrameColors(WindowsFramePalette? palette) =>
        Decorated && !Fullscreen && !frameHighContrast ? palette?.Select(frameDark, frameActive) : null;

    private void RefreshFrameColors()
    {
        if ((framePalette is null && frameColorState?.HasOverrides != true) || !SupportsFrameColors) return;
        ApplyFrameColors(SelectFrameColors(framePalette), verifyAll: false);
    }

    private bool ApplyFrameColors(WindowsFrameColors? colors, bool verifyAll)
    {
        if (applyingFrameColors) return false;
        if (!verifyAll && colors is null && frameColorState?.HasOverrides != true) return true;
        applyingFrameColors = true;
        try
        {
            frameColorState ??= new();
            return frameColorState.Apply(colors, WriteFrameColor, verifyAll);
        }
        finally { applyingFrameColors = false; }
    }

    private unsafe bool WriteFrameColor(WindowsFrameColorPart part, uint color) // sonda-ignore: cs/unsafe-code -- DWM reads exactly one uint during this synchronous call.
    {
        var target = Handle;
        if (target.IsNull || WindowsHost.Find(target) != this) return false;
        var attribute = part switch
        {
            WindowsFrameColorPart.Caption => DWMWINDOWATTRIBUTE.DWMWA_CAPTION_COLOR,
            WindowsFrameColorPart.Text => DWMWINDOWATTRIBUTE.DWMWA_TEXT_COLOR,
            WindowsFrameColorPart.Border => DWMWINDOWATTRIBUTE.DWMWA_BORDER_COLOR,
            _ => throw new ArgumentOutOfRangeException(nameof(part))
        };
        return PInvoke.DwmSetWindowAttribute(target, attribute, &color, sizeof(uint)).Value == 0 &&
            WindowsHost.Find(target) == this;
    }
}
