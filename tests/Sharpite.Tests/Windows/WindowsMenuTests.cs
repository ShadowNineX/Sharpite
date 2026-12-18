using Windows.Win32;
using Windows.Win32.UI.WindowsAndMessaging;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks native menu construction without displaying a menu.</summary>
public sealed class WindowsMenuTests
{
    /// <summary>Nested commands retain their indices and toggle metadata.</summary>
    [Fact]
    public unsafe void CreatesNestedItemsAndPreservesUncheckedToggle()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return;
        var (menu, accelerators) = WindowsMenu.Create("0\t2\t0\t\tGroup\n1\t4\t2\tA\tToggle\n1\t16\t0\t\tDisabled", true);
        Assert.NotEqual(0, menu);
        Assert.NotEqual(0, accelerators);
        try
        {
            MENUITEMINFOW group = new() { cbSize = (uint)sizeof(MENUITEMINFOW), fMask = (MENU_ITEM_MASK)4 };
            Assert.True(PInvoke.GetMenuItemInfo((HMENU)menu, 0, true, &group));
            Assert.Equal(2, PInvoke.GetMenuItemCount(group.hSubMenu));
            MENUITEMINFOW toggle = new() { cbSize = (uint)sizeof(MENUITEMINFOW), fMask = (MENU_ITEM_MASK)(0x20 | 2 | 1) };
            Assert.True(PInvoke.GetMenuItemInfo(group.hSubMenu, 0, true, &toggle));
            Assert.Equal((nuint)4, toggle.dwItemData);
            Assert.Equal((uint)1001, toggle.wID);
            Assert.Equal(0u, (uint)toggle.fState & 8);
            MENUITEMINFOW disabled = new() { cbSize = (uint)sizeof(MENUITEMINFOW), fMask = (MENU_ITEM_MASK)1 };
            Assert.True(PInvoke.GetMenuItemInfo(group.hSubMenu, 1, true, &disabled));
            Assert.NotEqual(0u, (uint)disabled.fState & 3);
        }
        finally { WindowsMenu.Destroy(menu, accelerators); }
    }

    /// <summary>Malformed nesting does not produce a menu.</summary>
    [Fact]
    public void InvalidNestingFails()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return;
        Assert.Equal((0, 0), WindowsMenu.Create("1\t0\t0\t\tInvalid", false));
    }
}
