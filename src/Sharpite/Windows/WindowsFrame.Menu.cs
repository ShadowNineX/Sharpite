using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Sharpite;

[SupportedOSPlatform("windows10.0.14393")]
internal sealed partial class WindowsFrame
{
    private HMENU detachedMenu;

    internal bool? IsMenuVisible => IsNativeChild ? null : PInvoke.GetMenu(Handle) != default;

    internal bool ReplaceMenu(string items)
    {
        if (CompositionMask) return false;
        var (menu, accelerators) = WindowsMenu.Create(items, true);
        if (menu == 0) return false;

        bool hidden = detachedMenu != default;
        var previous = hidden ? detachedMenu : PInvoke.GetMenu(Handle);
        if (hidden) detachedMenu = (HMENU)menu;
        else if (!PInvoke.SetMenu(Handle, (HMENU)menu))
        {
            WindowsMenu.Destroy(menu, accelerators);
            return false;
        }

        WindowsMenu.Destroy((nint)previous, (nint)Accelerators);
        Accelerators = (HACCEL)accelerators;
        if (!hidden) PInvoke.DrawMenuBar(Handle);
        return true;
    }

    internal bool SetMenuVisible(bool visible)
    {
        if (IsNativeChild) return false;
        var attachedMenu = PInvoke.GetMenu(Handle);
        if (visible && attachedMenu != default || !visible && detachedMenu != default) return true;
        var menu = visible ? detachedMenu : attachedMenu;
        if (menu == default || !PInvoke.SetMenu(Handle, visible ? menu : default)) return false;

        detachedMenu = visible ? default : menu;
        PInvoke.DrawMenuBar(Handle);
        return true;
    }

    internal void ReleaseMenu()
    {
        // Win32 frees attached menus on destruction, but detached menus still belong to this frame.
        WindowsMenu.Destroy((nint)detachedMenu, (nint)Accelerators);
        detachedMenu = default;
        Accelerators = default;
    }
}
