using System.Globalization;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Input.KeyboardAndMouse;

namespace Sharpite;

[SupportedOSPlatform("windows10.0")]
internal static class WindowsShortcuts
{
    internal static int Set(int index, int modifiers, string? key) => Set(Native.sp_win32_dispatch(), index, modifiers, key);

    internal static int Set(nint owner, int index, int modifiers, string? key)
    {
        if (owner == 0 || index is < 0 or > 0xbfff) return 0;
        if (key is null) return PInvoke.UnregisterHotKey((HWND)owner, index) ? 1 : 0;
        if ((modifiers & ~15) != 0) return 0;
        var vk = (uint)KeyCode(key);
        if (vk == 0) return 0;
        return PInvoke.RegisterHotKey((HWND)owner, index, (HOT_KEY_MODIFIERS)modifiers | HOT_KEY_MODIFIERS.MOD_NOREPEAT, vk) ? 1 : 0;
    }

    internal static int KeyCode(string key)
    {
        if (key.Length == 1 && (char.IsAsciiLetterUpper(key[0]) || char.IsAsciiDigit(key[0]))) return key[0];
        return key.Length is 2 or 3 && key[0] == 'F' &&
            int.TryParse(key.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= 24
            ? (int)VIRTUAL_KEY.VK_F1 + n - 1 : 0;
    }
}
